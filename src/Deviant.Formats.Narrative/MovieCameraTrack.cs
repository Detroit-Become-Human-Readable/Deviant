using System.Numerics;

namespace Deviant.Formats.Narrative;

/// <summary>A nominal forward sample of one stored primary shot, before camera modifiers.
/// Matrices use row vectors. A nonzero target key keeps the pose in target-local space.
/// No runtime scene, target matrix, depth range or viewport crop is assumed.</summary>
public sealed record MovieCameraFrame(int ActionOffset, double TimelineSeconds, double LocalSeconds,
    Vector3 Position, Vector3 RotationDegrees, double HorizontalFovDegrees, ulong RelativeTargetKey,
    Matrix4x4 LocalPose, Matrix4x4? ScriptView, bool EndpointHeld)
{
    public bool RequiresTarget => RelativeTargetKey != 0;

    // Retail ecf52321: 0x140839A00 stores sampled horizontal radians at +0x40.
    // 0x1409C06C9 -> 0x1401E8310 uses 16:9 then clamps the vertical field (+0x19C).
    // The projection query 0x1409C033B uses +0x1A4 instead. 0x1401E47F0 -> 0x1405F5190
    // consumes horizontal/vertical half-angle cotangents separately, with clip W = -Z.
    public double ReferenceVerticalRadians => Math.Clamp(VerticalRadiansForAspect(16f / 9f),
        BitConverter.UInt32BitsToSingle(0x3AE4C387), BitConverter.UInt32BitsToSingle(0x403DE44D));

    public double VerticalRadiansForAspect(double widthOverHeight)
    {
        if (!double.IsFinite(widthOverHeight) || widthOverHeight <= 0)
            throw new ArgumentOutOfRangeException(nameof(widthOverHeight));
        return 2 * Math.Atan(Math.Tan(HorizontalFovDegrees * MovieCameraTrack.RadiansPerDegree / 2) / widthOverHeight);
    }

    /// <summary>Centered unit-scale 16:9 projection only. Returns coordinates relative to the half-width
    /// and half-height, with positive Y up. Out-of-frame coordinates are not clamped.</summary>
    public bool TryProjectReference(Vector3 scriptPoint, out Vector2 normalized)
    {
        normalized = default;
        if (RequiresTarget || ScriptView is not { } view) return false;
        var eye = Vector3.Transform(scriptPoint, view);
        if (!(eye.Z < 0) || !float.IsFinite(eye.Z)) return false;
        double halfHeight = -eye.Z * Math.Tan(ReferenceVerticalRadians / 2);
        var result = new Vector2((float)(eye.X / (halfHeight * (16f / 9f))), (float)(eye.Y / halfHeight));
        if (!float.IsFinite(result.X) || !float.IsFinite(result.Y)) return false;
        normalized = result;
        return true;
    }
}

/// <summary>Explicitly selected MOV_SHOT v3, helper 7. A curve block alone cannot choose
/// among alternative shots. This reader does not resolve reverse, loop, camera blends or shake.</summary>
public sealed class MovieCameraTrack
{
    public const int MaximumKeys = 16384;
    internal static readonly float RadiansPerDegree = BitConverter.UInt32BitsToSingle(0x3C8EFA34);
    private static readonly string[] Required = ["Pos X","Pos Y","Pos Z","Rot X","Rot Y","Rot Z","Fov"];
    private readonly MovieShotCurveSampler[] channels;
    private readonly double offset;

    public int ActionOffset { get; }
    public ulong RelativeTargetKey { get; }
    public double StartSeconds { get; }
    public double EndSeconds { get; }

    private MovieCameraTrack(int actionOffset, ulong target, double start, double end,
        double offset, MovieShotCurveSampler[] channels)
    {
        ActionOffset = actionOffset;
        RelativeTargetKey = target;
        StartSeconds = start;
        EndSeconds = end;
        this.offset = offset;
        this.channels = channels;
    }

    public static MovieCameraTrack? Create(MovieTimelineAction action, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        token.ThrowIfCancellationRequested();
        if (action is not { ClassId: 0xFBC, SectionCount: 6, Shot: { OptionalShotRaw: 0,
                Shots: [{ HelperVersion: 7, Primary: { PresentRaw: 1, Curves: { Count: <= 4096 } curves } } shot] } } ||
            action.PhysicalTiming is not { StartSeconds: { } start, EndSeconds: { } end, LocalOffsetSeconds: { } local } ||
            start < 0 || end <= start) return null;
        var samplers = new MovieShotCurveSampler[Required.Length];
        int total = 0;
        foreach (var curve in curves)
        {
            token.ThrowIfCancellationRequested();
            int i = Array.IndexOf(Required, curve.Name);
            if (i < 0) continue;
            if (samplers[i] != null || curve.Keys.Count > MaximumKeys - total ||
                MovieShotCurveSampler.Create(curve, token) is not { } sampler) return null;
            total += curve.Keys.Count;
            samplers[i] = sampler;
        }
        if (samplers.Any(c => c == null)) return null;
        return new(action.StartOffset, shot.RawKey, start, end, local, samplers);
    }

    public MovieCameraFrame? Sample(double timelineSeconds, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!(timelineSeconds >= StartSeconds && timelineSeconds < EndSeconds)) return null;
        // 0x140ADA490 -> 0x1409B8D00 uses seconds. The action window and
        // the curve envelope are independently stored and need not coincide.
        double time = timelineSeconds - StartSeconds + offset;
        Span<double> values = stackalloc double[7];
        bool held = false;
        for (int i = 0; i < channels.Length; i++)
        {
            var curve = channels[i];
            values[i] = curve.Sample(time, token);
            if (!float.IsFinite((float)values[i])) return null;
            held |= curve.Start != curve.End && (time < curve.Start || time > curve.End);
        }
        var position = new Vector3((float)values[0], (float)values[1], (float)values[2]);
        var degrees = new Vector3((float)values[3], (float)values[4], (float)values[5]);
        if (values[6] is <= 0 or >= 180) return null;

        // Retail 0x140839810 -> 0x1405F68C0 writes the three signed basis rows,
        // 0x1405F8720 multiplies Z * X * Y. This differs from address HPR.
        var r = degrees * -RadiansPerDegree;
        var pose = Matrix4x4.CreateRotationZ(r.Z) * Matrix4x4.CreateRotationX(r.X) * Matrix4x4.CreateRotationY(r.Y);
        pose.Translation = position;
        Matrix4x4? view = null;
        if (RelativeTargetKey == 0)
        {
            // A helper-7 relative target would require local * resolved target (0x140839E00).
            if (!Matrix4x4.Invert(pose, out var inverse) || !float.IsFinite(inverse.Translation.LengthSquared())) return null;
            view = inverse;
        }
        return new(ActionOffset, timelineSeconds, time, position, degrees, values[6], RelativeTargetKey, pose, view, held);
    }
}

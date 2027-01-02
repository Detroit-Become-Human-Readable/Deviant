using System.IO;
using System.Numerics;
using HelixToolkit.Wpf.SharpDX;

namespace Deviant.Desktop;

/// <summary>Fits only the currently admitted pose. No sampling, source access or actor edits.</summary>
internal sealed class CinematicPreviewFraming
{
    private Vector3 center, size, initialSize;
    private bool manual;
    private CinematicShotView? shot;
    internal bool Angled {get;init;}

    public void TakeControl() => manual = true;

    public void Present(AssetViewport view, ViewportPoseFrame pose)
    {
        if (pose.FromOwnerSpace is not { } transforms)
            throw new InvalidDataException("Missing shared pose transforms.");
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        // The bounds come from the same skinned primitives and placements as the GPU upload.
        // Eight corners per part, even when scrubbing backward or across a long interval.
        foreach (var (key, part) in pose.Primitives)
        {
            if (part.Bounds is not { } bounds || !transforms.TryGetValue(key, out var placement))
                throw new InvalidDataException("Incomplete shared pose bounds.");
            for (int i = 0; i < 8; ++i)
            {
                var corner = new Vector3((i & 1) == 0 ? bounds.Minimum.X : bounds.Maximum.X,
                    (i & 2) == 0 ? bounds.Minimum.Y : bounds.Maximum.Y,
                    (i & 4) == 0 ? bounds.Minimum.Z : bounds.Maximum.Z);
                var p = Vector3.Transform(corner, placement);
                if (!float.IsFinite(p.LengthSquared())) throw new InvalidDataException("Invalid pose corner.");
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
        }
        size = max - min;
        center = min + size * .5f;
        if (!float.IsFinite(size.LengthSquared()) || !float.IsFinite(center.LengthSquared()) || size == Vector3.Zero)
            throw new InvalidDataException("Invalid shared pose bounds.");
        if (initialSize == Vector3.Zero) initialSize = size;
        if (shot is null) Fit(view);
    }

    public void SetShot(AssetViewport view, CinematicShotView? value)
    {
        if (shot is null && value is null) return;
        shot = value;
        manual = false;
        Fit(view);
    }

    public void Reset(AssetViewport view)
    {
        shot = null;
        manual = false;
        Fit(view);
    }

    public void Fit(AssetViewport view)
    {
        if (manual || initialSize == Vector3.Zero) return;
        double width = view.ActualWidth > 0 ? view.ActualWidth : 960;
        double height = view.ActualHeight > 0 ? view.ActualHeight : 540;
        if (shot != null)
        {
            // HelixToolkit.SharpDX expects vertical FOV, unlike WPF's PerspectiveCamera.
            if (view.Viewport.Camera is not PerspectiveCamera perspective)
                view.Viewport.Camera = perspective = new PerspectiveCamera();
            perspective.Position = shot.Position;
            perspective.LookDirection = shot.Forward;
            perspective.UpDirection = shot.Up;
            perspective.FieldOfView = shot.VerticalDegrees(width / height);
            perspective.NearPlaneDistance = CinematicShotView.Near;
            perspective.FarPlaneDistance = CinematicShotView.Far;
            return;
        }
        // Reserve space for the viewport toolbar. Keep scale steady through small pose changes.
        double inset = Math.Min(height * .26, width < 680 ? 80 : 50);
        var extent = Vector3.Max(initialSize * 1.18f, size * 1.06f);
        double span = Math.Max(.1, Math.Max(extent.X, extent.Y * width / (height - 2 * inset)));
        double distance = Math.Max(10, extent.Z * 2);
        if (view.Viewport.Camera is not OrthographicCamera camera)
            view.Viewport.Camera = camera = new OrthographicCamera();
        var back=Angled?Vector3.Normalize(new Vector3(-.72f,.18f,1)):Vector3.UnitZ;
        if(Angled)
        {
            var right=Vector3.Normalize(Vector3.Cross(Vector3.UnitY,back));
            var up=Vector3.Cross(back,right);
            span=Math.Max(.1,Math.Max(Vector3.Dot(extent,Vector3.Abs(right)),
                Vector3.Dot(extent,Vector3.Abs(up))*width/(height-2*inset)));
            distance=Math.Max(10,extent.Length()*2);
        }
        camera.Position = new(center.X+distance*back.X, center.Y+distance*back.Y, center.Z+distance*back.Z);
        camera.LookDirection = new(-distance*back.X, -distance*back.Y, -distance*back.Z);
        camera.UpDirection = new(0, 1, 0);
        camera.Width = span;
        camera.NearPlaneDistance = .001;
        camera.FarPlaneDistance = Math.Max(100, distance * 2);
    }
}

using System.Numerics;
using System.Windows;
using System.Windows.Media.Media3D;
using Deviant.Formats.Narrative;

namespace Deviant.Desktop;

/// <summary>One script-space camera for the rig overlay, WPF meshes and native preview.
/// The preview keeps the horizontal field of view when the window changes aspect.</summary>
internal sealed class CinematicShotView(MovieCameraFrame frame)
{
    // Preview depth limits only. No game depth range is inferred.
    public const double Near = .01, Far = 10000;
    public Point3D Position => new(frame.Position.X, frame.Position.Y, frame.Position.Z);
    // LocalPose is a row-vector pose. Forward is negative local Z, up is positive local Y.
    public Vector3D Forward => new(-frame.LocalPose.M31, -frame.LocalPose.M32, -frame.LocalPose.M33);
    public Vector3D Up => new(frame.LocalPose.M21, frame.LocalPose.M22, frame.LocalPose.M23);
    public double HorizontalDegrees => frame.HorizontalFovDegrees;
    public double VerticalDegrees(double aspect) => frame.VerticalRadiansForAspect(aspect) * (180 / Math.PI);

    public Point? Project(Vector3 point, double width, double height)
    {
        if (frame.ScriptView is not { } view) return null;
        var eye = Vector3.Transform(point, view);
        if (-eye.Z < Near || -eye.Z > Far) return null;
        double scale = width / (-2 * eye.Z * Math.Tan(HorizontalDegrees * Math.PI / 360));
        double x = width * .5 + eye.X * scale, y = height * .5 - eye.Y * scale;
        return double.IsFinite(x) && double.IsFinite(y) ? new Point(x, y) : null;
    }
}

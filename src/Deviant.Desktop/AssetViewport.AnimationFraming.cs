using System.Windows.Media.Media3D;
using Deviant.Assets;
using PerspectiveCamera = HelixToolkit.Wpf.SharpDX.PerspectiveCamera;
using Vector3 = System.Numerics.Vector3;

namespace Deviant.Desktop;

public partial class AssetViewport
{
    private GeometryBounds? isolatedPoseBounds;
    private double isolatedPoseDistance;
    private bool isolatedFramingResizeAttached;

    // Only isolated cutscene tiles opt in. Their native model occurrences are
    // identity transforms; these bounds belong to the exact admitted source pose.
    // Missing/invalid optional bounds are not a playback failure.
    internal void FrameIsolatedPose(IReadOnlyDictionary<string,MeshPrimitive> primitives)
    {
        Dispatcher.VerifyAccess();
        if(primitives.Count==0)return;
        var min=new Vector3(float.PositiveInfinity);
        var max=new Vector3(float.NegativeInfinity);
        foreach(var item in primitives.Values)
        {
            if(item.Bounds is not {} box||!ViewportGeometry.Finite(box.Minimum)||
                !ViewportGeometry.Finite(box.Maximum)||box.Minimum.X>box.Maximum.X||
                box.Minimum.Y>box.Maximum.Y||box.Minimum.Z>box.Maximum.Z)return;
            min=Vector3.Min(min,box.Minimum);max=Vector3.Max(max,box.Maximum);
        }
        isolatedPoseBounds=new(min,max);
        if(!isolatedFramingResizeAttached)
        {
            isolatedFramingResizeAttached=true;
            SizeChanged+=(_,_)=>{if(!cameraEdited){isolatedPoseDistance=0;FitIsolatedPose();}};
        }
        FitIsolatedPose();
    }

    private bool ReframeIsolatedPose()
    {
        if(isolatedPoseBounds is null)return false;
        // The Frame command is the explicit way to resume following after
        // orbiting, zooming or flying. Retain any user-selected direction.
        cameraEdited=false;isolatedPoseDistance=0;
        return FitIsolatedPose();
    }

    private bool FitIsolatedPose()
    {
        if(disposed||cameraEdited||isolatedPoseBounds is not {} box||
            RenderView.Camera is not PerspectiveCamera camera)return false;
        var forward=camera.LookDirection;
        double length=forward.Length;
        if(!double.IsFinite(length)||length<1e-9||!double.IsFinite(camera.FieldOfView)||
            camera.FieldOfView<=0||camera.FieldOfView>=179)return false;
        forward.Normalize();
        double x=(double)box.Maximum.X-box.Minimum.X;
        double y=(double)box.Maximum.Y-box.Minimum.Y;
        double z=(double)box.Maximum.Z-box.Minimum.Z;
        double radius=Math.Max(.01,Math.Sqrt(x*x+y*y+z*z)*.5);
        var center=new Point3D((double)box.Minimum.X+x*.5,(double)box.Minimum.Y+y*.5,(double)box.Minimum.Z+z*.5);
        double width=ActualWidth>0?ActualWidth:960,height=ActualHeight>0?ActualHeight:540;
        if(!double.IsFinite(width)||!double.IsFinite(height))return false;
        // Reserve the visible toolbar and fit a sphere against both frustum
        // axes (SharpDX FieldOfView is vertical). Keep scale stable on motions
        // with the same extents; grow if required, never oscillate frame-by-frame.
        double inset=Math.Min(height*.26,width<680?80:50);
        double tangent=Math.Tan(camera.FieldOfView*Math.PI/360);
        double safeTangent=Math.Min(tangent*width/height,tangent*(height-2*inset)/height);
        double required=radius*1.06/Math.Sin(Math.Atan(safeTangent));
        double distance=Math.Max(isolatedPoseDistance,required);
        if(!double.IsFinite(distance)||distance<=0)return false;
        isolatedPoseDistance=distance;
        var look=forward*distance;
        camera.Position=center-look;camera.LookDirection=look;
        camera.NearPlaneDistance=ViewportGeometry.CameraNearPlane(radius);
        camera.FarPlaneDistance=Math.Max(Math.Max(radius*100,100),distance+radius+1);
        return true;
    }

    private void ClearIsolatedPoseFraming()
    {
        isolatedPoseBounds=null;isolatedPoseDistance=0;
    }
}

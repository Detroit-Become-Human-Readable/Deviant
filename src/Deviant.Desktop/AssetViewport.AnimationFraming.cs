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
    private bool mixedTile;

    // Only isolated cutscene tiles opt in. Their native model occurrences are
    // identity transforms; these bounds belong to the exact admitted source pose.
    // Missing/invalid optional bounds are not a playback failure.
    internal void FrameIsolatedPose(IReadOnlyDictionary<string,MeshPrimitive> primitives,bool mixed=false)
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
        mixedTile=mixed;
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
        if(mixedTile)
        {
            double top=InspectionMode.Parent is System.Windows.FrameworkElement {Parent:System.Windows.FrameworkElement toolbar}
                ?toolbar.ActualHeight+toolbar.Margin.Top:0;
            if(!MixedTileFit.TryFit(box,camera.LookDirection,camera.UpDirection,camera.FieldOfView,false,
                RenderView.ActualWidth,RenderView.ActualHeight,top,isolatedPoseDistance,out var fit))return false;
            isolatedPoseDistance=fit.Look.Length;
            camera.Position=fit.Position;camera.LookDirection=fit.Look;
            camera.NearPlaneDistance=fit.Near;camera.FarPlaneDistance=fit.Far;
            return true;
        }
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
        isolatedPoseBounds=null;isolatedPoseDistance=0;mixedTile=false;
    }
}

// Mixed tiles share perspective fitting, but not camera ownership. WPF reports
// horizontal FOV and Helix reports vertical FOV. Solve against the four side
// planes at every box corner, including the depth of the corner. The top plane
// starts below the measured toolbar. The bottom does not need a second toolbar.
internal readonly record struct MixedTileFit(Point3D Position,Vector3D Look,double Near,double Far)
{
    internal static bool TryFit(GeometryBounds box,Vector3D forward,Vector3D up,double fov,
        bool horizontal,double width,double height,double top,double minimumDistance,out MixedTileFit fit)
    {
        fit=default;
        if(!double.IsFinite(width+height+top+fov)||width<2||height<2||top<0||top>=height-2||
            fov<=0||fov>=179||!(forward.Length>1e-8))return false;
        forward.Normalize();
        var right=Vector3D.CrossProduct(forward,up);
        if(!(right.Length>1e-8))return false;
        right.Normalize();up=Vector3D.CrossProduct(right,forward);
        double tan=Math.Tan(fov*Math.PI/360);
        double tx=horizontal?tan:tan*width/height,ty=horizontal?tan*height/width:tan;
        double gap=(height-top)*(horizontal ? .08 : .105);
        double topSlope=ty*(1-2*(top+gap)/height),bottomSlope=ty*(-1+2*gap/height);
        double side=tx*.84;
        var half=new Vector3D(((double)box.Maximum.X-box.Minimum.X)*.5,
            ((double)box.Maximum.Y-box.Minimum.Y)*.5,((double)box.Maximum.Z-box.Minimum.Z)*.5);
        var center=new Point3D(box.Minimum.X+half.X,box.Minimum.Y+half.Y,box.Minimum.Z+half.Z);
        double radius=Math.Max(.01,half.Length),near=ViewportGeometry.CameraNearPlane(radius);
        double distance=Math.Max(minimumDistance,near*2);
        double lower=double.NegativeInfinity,upper=double.PositiveInfinity;
        for(int i=0;i<8;i++)
        {
            var corner=new Vector3D((i&1)==0?-half.X:half.X,(i&2)==0?-half.Y:half.Y,(i&4)==0?-half.Z:half.Z);
            double x=Vector3D.DotProduct(corner,right),y=Vector3D.DotProduct(corner,up),z=Vector3D.DotProduct(corner,forward);
            distance=Math.Max(distance,Math.Max(Math.Abs(x)/side,near*2)-z);
            lower=Math.Max(lower,y-topSlope*z);
            upper=Math.Min(upper,y-bottomSlope*z);
        }
        distance=Math.Max(distance,(lower-upper)/(topSlope-bottomSlope));
        double shift=(lower+upper-distance*(topSlope+bottomSlope))*.5;
        if(!double.IsFinite(distance+shift)||distance<=0)return false;
        var look=forward*distance;
        fit=new(center+up*shift-look,look,near,Math.Max(Math.Max(radius*100,100),distance+radius+1));
        return true;
    }
}

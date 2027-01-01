using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Deviant.Browser;

namespace Deviant.Desktop;

/// <summary>One orthographic camera for every rig and the script address. No scene geometry or game camera.</summary>
public sealed class CinematicRigCanvas : Grid
{
    private static readonly Brush BackgroundBrush=Tone(17,24,34),Muted=Tone(173,194,211);
    private static readonly Brush[] ColorsByActor=[Tone(99,218,255),Tone(255,189,106),Tone(204,162,255),Tone(125,227,153),Tone(255,155,176)];
    internal static Brush ActorBrush(int index)=>ColorsByActor[index];
    private static Brush Tone(byte r,byte g,byte b)
    {
        var result=new SolidColorBrush(Color.FromRgb(r,g,b));result.Freeze();return result;
    }
    private readonly string[] labels;
    private CinematicRigLayout? layout;
    private string? unavailable;
    private double yaw,pitch,zoom=1;
    private Point? drag;
    private ulong lastAddress;
    private bool absoluteMixed;
    private int? singleRole;
    private bool sceneObjects,manualOrbit;
    private Vector3 center;
    private double radius,initialRadius;
    private readonly Overlay overlay;
    private readonly ModelVisual3D actors=new();
    private readonly OrthographicCamera lens=new();
    private readonly PerspectiveCamera perspective=new();
    private CinematicShotView? shot;
    internal event Action? ManualViewRequested;
    private readonly Viewport3D viewport=new(){IsHitTestVisible=false,Visibility=Visibility.Collapsed};
    private sealed class Overlay(CinematicRigCanvas owner):FrameworkElement
    {
        protected override void OnRender(DrawingContext drawing)=>owner.Draw(drawing);
    }

    public CinematicRigCanvas(IEnumerable<string> names)
    {
        labels=names.ToArray();
        ClipToBounds=true;Focusable=true;Background=BackgroundBrush;
        viewport.Camera=lens;
        var lights=new Model3DGroup();
        lights.Children.Add(new AmbientLight(Color.FromRgb(99,99,99)));
        lights.Children.Add(new DirectionalLight(Color.FromRgb(193,193,193),new(-.5,-.8,-.7)));
        lights.Children.Add(new DirectionalLight(Color.FromRgb(98,110,128),new(.8,-.3,.8)));
        viewport.Children.Add(new ModelVisual3D{Content=lights});
        viewport.Children.Add(actors);
        Children.Add(viewport);
        overlay=new(this){IsHitTestVisible=false};
        Children.Add(overlay);
        SizeChanged+=(_,_)=>Refresh();
        System.Windows.Automation.AutomationProperties.SetName(this,"Stored rig comparison. Arrow keys orbit, plus and minus zoom, Home resets.");
        MouseLeftButtonDown+=(_,e)=>{drag=e.GetPosition(this);CaptureMouse();Focus();e.Handled=true;};
        MouseLeftButtonUp+=(_,_)=>{drag=null;ReleaseMouseCapture();};
        LostMouseCapture+=(_,_)=>drag=null;
        MouseMove+=(_,e)=>{
            if(drag is not {} before)return;
            var point=e.GetPosition(this);drag=point;
            Orbit((point.X-before.X)*.01,(point.Y-before.Y)*.01);
        };
        MouseWheel+=(_,e)=>{Zoom(e.Delta>0?1.15:1/1.15);e.Handled=true;};
        KeyDown+=(_,e)=>{
            switch(e.Key)
            {
                case Key.Left:Orbit(-.12,0);break;
                case Key.Right:Orbit(.12,0);break;
                case Key.Up:Orbit(0,.12);break;
                case Key.Down:Orbit(0,-.12);break;
                case Key.Add:case Key.OemPlus:Zoom(1.15);break;
                case Key.Subtract:case Key.OemMinus:Zoom(1/1.15);break;
                case Key.Home:ResetView();break;
                default:return;
            }
            e.Handled=true;
        };
    }
    private void Orbit(double dx,double dy){ManualViewRequested?.Invoke();manualOrbit=true;yaw+=dx;pitch=Math.Clamp(pitch+dy,-1.55,1.55);Refresh();}
    private void Zoom(double factor){ManualViewRequested?.Invoke();manualOrbit=true;zoom=Math.Clamp(zoom*factor,.2,10);Refresh();}
    private void DefaultAngles(){yaw=sceneObjects ? .65 : 0;pitch=sceneObjects ? .15 : 0;}
    internal void ResetView(){ManualViewRequested?.Invoke();manualOrbit=false;DefaultAngles();zoom=1;Refresh();}

    internal void SetShot(CinematicShotView? value)
    {
        if(shot is null && value is null)return;
        shot=value;
        if(value==null)
        {
            yaw=pitch=0;zoom=1;
            viewport.Camera=lens;
        }
        else
        {
            perspective.Position=value.Position;
            perspective.LookDirection=value.Forward;
            perspective.UpDirection=value.Up;
            perspective.FieldOfView=value.HorizontalDegrees;
            perspective.NearPlaneDistance=CinematicShotView.Near;
            perspective.FarPlaneDistance=CinematicShotView.Far;
            viewport.Camera=perspective;
        }
        Refresh();
    }

    // Reuse the orbit camera without inventing joints for rigid objects.
    internal void PresentMixed(ulong addressId,Model3DGroup models,(Vector3 Minimum,Vector3 Maximum)? lead,
        bool absolute=false,bool withSceneObjects=false)
    {
        if(!models.IsFrozen||absolute!=(addressId==0)||labels.Length is <2 or >5||absolute&&labels.Length>3)
            throw new System.IO.InvalidDataException("Invalid shared mixed mesh frame.");
        PresentModels(addressId,models,absolute,withSceneObjects,null,lead);
    }

    internal void PresentSingle(Model3DGroup models,int role)
    {
        if(!models.IsFrozen||labels.Length!=1||role is not (0 or 1))
            throw new System.IO.InvalidDataException("Invalid isolated scene pair frame.");
        PresentModels(0,models,true,role==1,role,null);
    }

    private void PresentModels(ulong addressId,Model3DGroup models,bool absolute,bool withSceneObjects,
        int? role,(Vector3 Minimum,Vector3 Maximum)? lead)
    {
        singleRole=role;
        var b=models.Bounds;
        if(lead is {} padding)
        {
            b.Union(new Point3D(padding.Minimum.X,padding.Minimum.Y,padding.Minimum.Z));
            b.Union(new Point3D(padding.Maximum.X,padding.Maximum.Y,padding.Maximum.Z));
        }
        var midpoint=new Vector3((float)(b.X+b.SizeX*.5),(float)(b.Y+b.SizeY*.5),(float)(b.Z+b.SizeZ*.5));
        double extent=Math.Sqrt(b.SizeX*b.SizeX+b.SizeY*b.SizeY+b.SizeZ*b.SizeZ)*.5;
        if(!float.IsFinite(midpoint.LengthSquared())||!double.IsFinite(extent)||extent<1e-6)
            throw new System.IO.InvalidDataException("Invalid shared mesh bounds.");
        if(lastAddress!=addressId||initialRadius==0){lastAddress=addressId;initialRadius=extent*1.08;zoom=1;}
        absoluteMixed=absolute;
        // Axis-aligned panels are edge-on in the default front view. Keep this camera
        // preference stable through action gaps and leave a manual view untouched.
        if(sceneObjects!=withSceneObjects)
        {
            sceneObjects=withSceneObjects;
            if(!manualOrbit)DefaultAngles();
        }
        center=midpoint;radius=Math.Max(initialRadius,extent);
        layout=null;unavailable=null;
        actors.Content=models;viewport.Visibility=Visibility.Visible;
        Refresh();
    }

    public void Present(CinematicRigLayout? value,string? reason=null,CinematicMeshFrame? mesh=null)
    {
        if(value!=null&&value.Poses.Count!=labels.Length)throw new ArgumentException("Rig count changed.");
        if(mesh!=null&&!ReferenceEquals(mesh.Layout,value))throw new ArgumentException("Mesh layout changed.");
        actors.Content=mesh?.Models;
        viewport.Visibility=mesh==null?Visibility.Collapsed:Visibility.Visible;
        layout=value;unavailable=reason;
        if(value!=null)
        {
            if(value.AddressId!=lastAddress){initialRadius=0;zoom=1;lastAddress=value.AddressId;}
            var min=new Vector3(float.PositiveInfinity);
            var max=new Vector3(float.NegativeInfinity);
            void Include(Vector3 point){min=Vector3.Min(min,point);max=Vector3.Max(max,point);}
            foreach(var actor in value.Poses)
            {
                if(mesh==null)foreach(var point in actor.Joints)Include(point);
                Include(actor.Owner.Translation);
            }
            if(mesh!=null)
            {
                var b=mesh.Models.Bounds;
                Include(new((float)b.X,(float)b.Y,(float)b.Z));
                Include(new((float)(b.X+b.SizeX),(float)(b.Y+b.SizeY),(float)(b.Z+b.SizeZ)));
            }
            // A sphere around the moving group fits every orbit. The address remains a world-space marker.
            center=(min+max)*.5f;
            radius=Vector3.Distance(min,max)*.5;
            if(initialRadius==0)initialRadius=radius*1.08;
            radius=Math.Max(initialRadius,radius);
        }
        Refresh();
    }

    private Matrix4x4 CameraRotation=>Matrix4x4.CreateRotationY((float)yaw)*Matrix4x4.CreateRotationX((float)pitch);
    private double PixelsPerUnit=>Math.Min(ActualWidth-60,ActualHeight-80)*.46*zoom/Math.Max(.01,radius);
    private void Refresh()
    {
        overlay.InvalidateVisual();
        if(actors.Content==null||ActualWidth<100||ActualHeight<100)return;
        var inverse=Matrix4x4.Transpose(CameraRotation);
        var back=Vector3.TransformNormal(Vector3.UnitZ,inverse);
        var up=Vector3.TransformNormal(Vector3.UnitY,inverse);
        double distance=Math.Max(10,4*radius);
        lens.Position=new(center.X+distance*back.X,center.Y+distance*back.Y,center.Z+distance*back.Z);
        lens.LookDirection=new(-back.X,-back.Y,-back.Z);
        lens.UpDirection=new(up.X,up.Y,up.Z);
        lens.Width=ActualWidth/PixelsPerUnit;
        lens.NearPlaneDistance=.01;lens.FarPlaneDistance=distance*2;
    }

    private void Draw(DrawingContext dc)
    {
        double w=ActualWidth,h=ActualHeight;
        if(w<100||h<100)return;
        void Text(string s,Brush color,double x,double y,double width,double size=13)
        {
            var text=new FormattedText(s,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,
                new Typeface("Segoe UI"),size,color,VisualTreeHelper.GetDpi(this).PixelsPerDip)
                {MaxTextWidth=Math.Max(1,width),MaxLineCount=1,Trimming=TextTrimming.CharacterEllipsis};
            dc.DrawText(text,new(x,y));
        }
        if(layout==null&&actors.Content!=null)
        {
            double width=w/labels.Length;
            for(int i=0;i<labels.Length;i++)Text(labels[i],ColorsByActor[singleRole??i],14+i*width,10,width-22,14);
            Text(singleRole!=null?"Orbit · Scroll to zoom · Home to reset":
                (absoluteMixed?"Stored absolute roots":"Stored address estimate")+"    ·    Drag to orbit    ·    Scroll to zoom    ·    Home to reset",Muted,14,h-28,w-28);
            return;
        }
        if(layout is not {} current)
        {
            Text(unavailable??"Checking stored actor positions…",Brushes.White,20,h*.5,w-40,15);
            return;
        }
        var anchor=current.Address.Translation;
        var camera=CameraRotation;
        double scale=PixelsPerUnit;
        Point? Project(Vector3 position)
        {
            if(shot!=null)return shot.Project(position,w,h);
            var view=Vector3.TransformNormal(position-center,camera);
            return new Point(w*.5+view.X*scale,h*.5-view.Y*scale);
        }
        if(!current.UsesAbsoluteOwners&&Project(anchor) is {} origin)
        {
            var reference=new Pen(Muted,1.5);
            dc.DrawLine(reference,new(origin.X-8,origin.Y),new(origin.X+8,origin.Y));
            dc.DrawLine(reference,new(origin.X,origin.Y-8),new(origin.X,origin.Y+8));
            dc.DrawEllipse(null,reference,origin,5,5);
            Text("Script address",Muted,origin.X+12,origin.Y+4,128);
        }
        for(int i=0;i<current.Poses.Count;i++)
        {
            var actor=current.Poses[i];var brush=ColorsByActor[i];
            if(actors.Content==null)
            {
                var skeleton=new StreamGeometry();
                using(var lines=skeleton.Open())
                {
                    foreach(var joint in actor.Hierarchy)
                    {
                        if(joint.ParentOrdinal is not int parent)continue;
                        if(Project(actor.Joints[parent]) is not {} from ||
                           Project(actor.Joints[joint.NodeOrdinal]) is not {} to)continue;
                        lines.BeginFigure(from,false,false);
                        lines.LineTo(to,true,false);
                    }
                }
                skeleton.Freeze();dc.DrawGeometry(null,new Pen(brush,1.65),skeleton);
            }
            // Nested rings keep coincident owner tracks visible without moving any actor.
            if(Project(actor.Owner.Translation) is {} root)
                dc.DrawEllipse(null,new Pen(brush,2),root,4+i*3,4+i*3);
            double column=w/labels.Length;
            Text($"{i+1}   {labels[i]}   ·   root {actor.Owner.Translation.X:0.###}, {actor.Owner.Translation.Y:0.###}, {actor.Owner.Translation.Z:0.###}",
                brush,14+i*column,10,column-22,14);
        }
        var placement=current.UsesAbsoluteOwners?"Stored absolute roots":$"Address {anchor.X:0.###}, {anchor.Y:0.###}, {anchor.Z:0.###}";
        Text(placement+"    ·    Drag to orbit    ·    Scroll to zoom    ·    Home to reset",
            Muted,14,h-28,w-28);
    }
}

using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Deviant.Browser;

namespace Deviant.Desktop;

/// <summary>One orthographic camera for every rig and the script address. No scene geometry or game camera.</summary>
public sealed class CinematicRigCanvas : FrameworkElement
{
    private static readonly Brush BackgroundBrush=Tone(17,24,34),Muted=Tone(173,194,211);
    private static readonly Brush[] ColorsByActor=[Tone(99,218,255),Tone(255,189,106),Tone(204,162,255)];
    private static Brush Tone(byte r,byte g,byte b)
    {
        var result=new SolidColorBrush(Color.FromRgb(r,g,b));result.Freeze();return result;
    }
    private readonly string[] labels;
    private CinematicRigLayout? layout;
    private string? unavailable;
    private double yaw=.58,pitch=.24,zoom=1;
    private Point? drag;
    private ulong lastAddress;
    private double radius;

    public CinematicRigCanvas(IEnumerable<string> names)
    {
        labels=names.ToArray();
        ClipToBounds=true;Focusable=true;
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
                case Key.Home:yaw=.58;pitch=.24;zoom=1;InvalidateVisual();break;
                default:return;
            }
            e.Handled=true;
        };
    }
    private void Orbit(double dx,double dy){yaw+=dx;pitch=Math.Clamp(pitch+dy,-1.55,1.55);InvalidateVisual();}
    private void Zoom(double factor){zoom=Math.Clamp(zoom*factor,.2,10);InvalidateVisual();}

    public void Present(CinematicRigLayout? value,string? reason=null)
    {
        if(value!=null&&value.Poses.Count!=labels.Length)throw new ArgumentException("Rig count changed.");
        layout=value;unavailable=reason;
        if(value!=null)
        {
            if(value.AddressId!=lastAddress){radius=0;zoom=1;lastAddress=value.AddressId;}
            foreach(var actor in value.Poses)
            {
                foreach(var point in actor.Joints)
                    radius=Math.Max(radius,Vector3.Distance(point,value.Address.Translation));
                radius=Math.Max(radius,Vector3.Distance(actor.Owner.Translation,value.Address.Translation));
            }
        }
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        double w=ActualWidth,h=ActualHeight;
        if(w<100||h<100)return;
        dc.DrawRectangle(BackgroundBrush,null,new Rect(0,0,w,h));
        void Text(string s,Brush color,double x,double y,double width,double size=13)
        {
            var text=new FormattedText(s,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,
                new Typeface("Segoe UI"),size,color,VisualTreeHelper.GetDpi(this).PixelsPerDip)
                {MaxTextWidth=Math.Max(1,width),MaxLineCount=1,Trimming=TextTrimming.CharacterEllipsis};
            dc.DrawText(text,new(x,y));
        }
        if(layout is not {} current)
        {
            Text(unavailable??"Checking stored actor positions…",Brushes.White,20,h*.5,w-40,15);
            return;
        }
        var anchor=current.Address.Translation;
        var camera=Matrix4x4.CreateRotationY((float)yaw)*Matrix4x4.CreateRotationX((float)pitch);
        double scale=Math.Min(w-60,h-80)*.46*zoom/Math.Max(.01,radius);
        Point Project(Vector3 position)
        {
            var view=Vector3.TransformNormal(position-anchor,camera);
            return new(w*.5+view.X*scale,h*.5-view.Y*scale);
        }
        var origin=Project(anchor);
        var reference=new Pen(Muted,1.5);
        dc.DrawLine(reference,new(origin.X-8,origin.Y),new(origin.X+8,origin.Y));
        dc.DrawLine(reference,new(origin.X,origin.Y-8),new(origin.X,origin.Y+8));
        dc.DrawEllipse(null,reference,origin,5,5);
        Text("Script address",Muted,origin.X+12,origin.Y+4,128);
        for(int i=0;i<current.Poses.Count;i++)
        {
            var actor=current.Poses[i];var brush=ColorsByActor[i];
            var skeleton=new StreamGeometry();
            using(var lines=skeleton.Open())
            {
                foreach(var joint in actor.Hierarchy)
                {
                    if(joint.ParentOrdinal is not int parent)continue;
                    lines.BeginFigure(Project(actor.Joints[parent]),false,false);
                    lines.LineTo(Project(actor.Joints[joint.NodeOrdinal]),true,false);
                }
            }
            skeleton.Freeze();dc.DrawGeometry(null,new Pen(brush,1.65),skeleton);
            // Nested rings keep coincident owner tracks visible without moving any actor.
            var root=Project(actor.Owner.Translation);
            dc.DrawEllipse(null,new Pen(brush,2),root,4+i*3,4+i*3);
            double column=w/labels.Length;
            Text($"{i+1}   {labels[i]}   ·   root {actor.Owner.Translation.X:0.###}, {actor.Owner.Translation.Y:0.###}, {actor.Owner.Translation.Z:0.###}",
                brush,14+i*column,10,column-22,14);
        }
        Text($"Address {anchor.X:0.###}, {anchor.Y:0.###}, {anchor.Z:0.###}    ·    Drag to orbit    ·    Scroll to zoom    ·    Home to reset",
            Muted,14,h-28,w-28);
    }
}

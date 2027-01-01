using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Export.Models;
using Microsoft.Win32;

namespace Deviant.Desktop;

/// <summary>Dedicated ordinary-node rigid preview. Only the camera moves to frame the absolute source coordinates.</summary>
public sealed class RigidItemPreviewWindow : Window,IDisposable
{
    // Only in overview mode. A screen-space trace follows the root track in
    // the existing WPF camera. It neither changes vertices nor moves the mesh.
    private sealed class RootTrace(PerspectiveCamera camera):FrameworkElement
    {
        internal const int Capacity=2048;
        internal readonly Vector3[] Samples=new Vector3[Capacity];
        internal int Count;
        private StreamGeometry? path;
        private Vector3 current;
        internal Point? Marker {get;private set;}
        private static readonly Pen border=Stroke(Colors.Black,4.25);
        private static readonly Pen line=Stroke(Color.FromRgb(105,210,255),2);
        private static readonly Pen ring=Stroke(Color.FromRgb(255,207,75),2.75);
        private static Pen Stroke(Color color,double thickness)
        {
            var pen=new Pen(new SolidColorBrush(color),thickness){LineJoin=PenLineJoin.Round};
            pen.Freeze();return pen;
        }
        internal void Update(Vector3 position,bool overview,bool rebuild)
        {
            current=position;
            if(rebuild)path=null;
            Visibility=overview?Visibility.Visible:Visibility.Collapsed;
            Marker=overview?Project(position):null;
            InvalidateVisual();
        }
        private Point? Project(Vector3 p)
        {
            if(ActualWidth<2||ActualHeight<2)return null;
            var f=camera.LookDirection;f.Normalize();
            var right=Vector3D.CrossProduct(f,camera.UpDirection);right.Normalize();
            var up=Vector3D.CrossProduct(right,f);
            var v=new Point3D(p.X,p.Y,p.Z)-camera.Position;
            double depth=Vector3D.DotProduct(f,v);
            if(!(depth>camera.NearPlaneDistance&&depth<camera.FarPlaneDistance))return null;
            double scale=ActualWidth*.5/(depth*Math.Tan(camera.FieldOfView*Math.PI/360));
            return new Point(ActualWidth*.5+Vector3D.DotProduct(v,right)*scale,ActualHeight*.5-Vector3D.DotProduct(v,up)*scale);
        }
        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);path=null;Marker=Project(current);InvalidateVisual();
        }
        protected override void OnRender(DrawingContext dc)
        {
            if(path==null)
            {
                var geometry=new StreamGeometry();
                using(var draw=geometry.Open())
                {
                    bool start=true;
                    for(int i=0;i<Count;i++)
                    {
                        if(Project(Samples[i]) is not {} point){start=true;continue;}
                        if(start)draw.BeginFigure(point,false,false);
                        else draw.LineTo(point,true,false);
                        start=false;
                    }
                }
                geometry.Freeze();path=geometry;
            }
            dc.DrawGeometry(null,border,path);dc.DrawGeometry(null,line,path);
            Marker=Project(current);
            if(Marker is {} marker)
            {
                dc.DrawEllipse(null,border,marker,7,7);
                dc.DrawEllipse(null,ring,marker,7,7);
            }
        }
    }
    private readonly RootTrace? trace;
    internal Point? OverviewMarker=>trace?.Marker;
    internal int OverviewSamples=>trace?.Count??0;
    private readonly IRigidPreviewSource session;
    private NativeRigidItemAnimationSession? Item=>session as NativeRigidItemAnimationSession;
    private bool OwnerOnly=>Item?.OwnerOnly==true;
    private readonly CinematicTimelinePreview? timeline;
    private readonly List<(string Key,GeometryModel3D Model)> models=[];
    private readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromMilliseconds(1000d/30)};
    private readonly Stopwatch watch=new();
    private readonly Slider time;
    private readonly Button play,export,cancel;
    private readonly CheckBox loop;
    private readonly TextBlock status,cameraValues;
    private readonly PerspectiveCamera camera;
    private readonly Viewport3D view;
    private readonly CheckBox follow;
    private Vector3 localCenter;
    private double itemRadius;
    private readonly AssetMemoryBudget.Reservation renderMemory;
    private CancellationTokenSource? exportCancellation;
    private bool disposed,closeAfterExport,updating;
    private double startTime;
    public IReadOnlyList<Matrix4x4> CurrentWorld{get;private set;}=[];
    public int MeshCount=>models.Count;
    public bool IsProcessing=>exportCancellation is not null;
    public event EventHandler? ProcessingChanged;
    public double Position=>time.Value;
    private double PreviewDuration=>session.PreviewSegment?.Duration??session.Duration;
    private double SampleTime(double elapsed)=>session.PreviewSegment?.SourceSeconds(elapsed)??elapsed;
    public RigidItemPreviewWindow(NativeRigidItemAnimationSession source,CinematicTimelinePreview? timeline=null)
        :this((IRigidPreviewSource)source,timeline){}
    internal RigidItemPreviewWindow(IRigidPreviewSource source,CinematicTimelinePreview? timeline=null)
    {
        session=source??throw new ArgumentNullException(nameof(source));this.timeline=timeline;
        Title=$"Rigid item animation — {source.StoredLabel}";Width=1050;Height=690;MinWidth=680;MinHeight=460;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ThemePalette.ApplyWindow(this);
        var panel=new DockPanel{Margin=new Thickness(12)};panel.SetResourceReference(Panel.BackgroundProperty,"WindowBackground");Content=panel;
        var head=new StackPanel{Margin=new Thickness(0,0,0,12)};DockPanel.SetDock(head,Dock.Top);panel.Children.Add(head);
        head.Children.Add(new TextBlock{Text=source.StoredLabel,FontSize=20,FontWeight=FontWeights.SemiBold});
        head.Children.Add(new TextBlock{Text=source.ClipName,TextWrapping=TextWrapping.Wrap});
        if(source is EnvironmentRolePreview scene)
        {
            Title=$"Scene object — {source.StoredLabel}";
            var point=scene.Occurrence.StoredWorld.Translation;
            head.Children.Add(new TextBlock{Text=$"Isolated scene object · {scene.Meshes.Count} meshes · {scene.Occurrence.InstancePath.Count} catalog links. "+
                $"Stored scene position ({point.X:0.###}, {point.Y:0.###}, {point.Z:0.###}) is shown for reference only. "+
                "The preview uses the clip root and child motion. In-game placement and materials are unverified.",
                TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,0)});
        }
        else head.Children.Add(new TextBlock{Text=(source.PreviewSegment is not null
            ?"Stored cutscene segment, isolated object. Timing only; scene placement/synchronization unverified. FBX exports the full source clip. "
            :Item?.PreviewSegmentRequested==true?"Stored action timing unavailable; full source clip shown. ":"")+
            "Isolated source-space motion; cinematic RelativeTo placement is unresolved. Geometry-only preview and animated FBX (ordinary mesh nodes, no character skeleton or material textures).",TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,5,0,0)});
        if(OwnerOnly)head.Children.Add(new TextBlock{Text="One stored root track controls the object. Child nodes keep their local transforms.",
            TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,0)});
        var footer=new StackPanel{Margin=new Thickness(0,8,0,0)};DockPanel.SetDock(footer,Dock.Bottom);panel.Children.Add(footer);
        time=new Slider{Minimum=0,Maximum=PreviewDuration,Value=0,Margin=new Thickness(0,4,0,5)};time.ValueChanged+=(_,_)=>{if(!updating){Pause();SetTime(time.Value);}};footer.Children.Add(time);
        var buttons=new WrapPanel();footer.Children.Add(buttons);
        play=new Button{Content="Play",MinWidth=80,Margin=new Thickness(0,0,6,0)};play.Click+=(_,_)=>{if(timer.IsEnabled)Pause();else Start();};buttons.Children.Add(play);
        loop=new CheckBox{Content="Loop",IsChecked=true,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(4,0,14,0)};buttons.Children.Add(loop);
        follow=new CheckBox{Content="Follow item",IsChecked=true,Margin=new Thickness(0,0,14,0),VerticalAlignment=VerticalAlignment.Center,
            Visibility=OwnerOnly?Visibility.Visible:Visibility.Collapsed,ToolTip="Keep the object in view. Turn off to frame the full source motion."};
        buttons.Children.Add(follow);
        export=new Button{Content="Export animated FBX",Margin=new Thickness(0,0,6,0)};export.Click+=Export_Click;buttons.Children.Add(export);
        cancel=new Button{Content="Cancel export",IsEnabled=false};cancel.Click+=(_,_)=>exportCancellation?.Cancel();buttons.Children.Add(cancel);
        if(Item==null)export.Visibility=cancel.Visibility=Visibility.Collapsed;
        status=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,7,0,0)};footer.Children.Add(status);
        cameraValues=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new Thickness(8,3,0,0)};
        footer.Children.Add(new Expander{Header="Stored camera values",Visibility=timeline is not null&&source.PreviewSegment is not null?Visibility.Visible:Visibility.Collapsed,IsExpanded=false,Content=cameraValues,Margin=new Thickness(0,6,0,0)});
        var surface=new Border{BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(3)};
        surface.SetResourceReference(Border.BorderBrushProperty,"ControlBorder");surface.SetResourceReference(Border.BackgroundProperty,"WindowBackground");
        panel.Children.Add(surface);
        view=new Viewport3D();surface.Child=view;camera=new PerspectiveCamera{FieldOfView=38};view.Camera=camera;
        var group=new Model3DGroup();group.Children.Add(new AmbientLight(Color.FromRgb(124,124,124)));
        group.Children.Add(new DirectionalLight(Color.FromRgb(245,245,245),new Vector3D(-1,-2,-1)));
        group.Children.Add(new DirectionalLight(Color.FromRgb(100,140,185),new Vector3D(1,0,1)));
        renderMemory=source.MemoryBudget.Reserve(checked(source.Geometry.Primitives.Sum(p=>p.Positions.Count*72L+p.Indices.Count*8L)+65536+(OwnerOnly?RootTrace.Capacity*128L:0)),"rigid WPF mesh data");
        try
        {
            var mat=new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(155,185,205)));
            foreach(var part in source.Geometry.Primitives)
            {
                var mesh=new MeshGeometry3D
                {
                    Positions=new Point3DCollection(part.Positions.Select(v=>new Point3D(v.X,v.Y,v.Z))),
                    TriangleIndices=new Int32Collection(part.Indices.Select(v=>checked((int)v)))
                };
                if(part.Normals is {} normals)mesh.Normals=new Vector3DCollection(normals.Select(v=>new Vector3D(v.X,v.Y,v.Z)));
                mesh.Freeze();var model=new GeometryModel3D(mesh,mat){BackMaterial=mat};group.Children.Add(model);models.Add((part.Key,model));
            }
            view.Children.Add(new ModelVisual3D{Content=group});
            if(OwnerOnly)
            {
                MeasureOwnerMesh();
                trace=new RootTrace(camera){Visibility=Visibility.Collapsed,IsHitTestVisible=false,ClipToBounds=true};
                trace.Count=Item!.CopyOwnerPath(SampleTime(0),SampleTime(PreviewDuration),trace.Samples);
                surface.Child=null;
                var grid=new Grid();grid.Children.Add(view);grid.Children.Add(trace);surface.Child=grid;
                follow.Checked+=(_,_)=>SetTime(time.Value);
                follow.Unchecked+=(_,_)=>SetTime(time.Value);
                view.SizeChanged+=(_,_)=>FitOwner(true);
            }
            else
            {
                FitCamera();
                if(source is EnvironmentRolePreview)view.SizeChanged+=(_,_)=>{if(!disposed)FrameSceneObject();};
            }
            SetTime(0);
        }
        catch{renderMemory.Dispose();throw;}
        timer.Tick+=(_,_)=>{
            double next=startTime+watch.Elapsed.TotalSeconds;
            if(next>=PreviewDuration)
            {
                if(loop.IsChecked==true){next%=PreviewDuration;startTime=next;watch.Restart();}
                else{next=PreviewDuration;Pause();}
            }
            SetTime(next);
        };
        Closed+=(_,_)=>Dispose();
        Closing+=(_,e)=>{if(exportCancellation is not null){e.Cancel=true;closeAfterExport=true;exportCancellation.Cancel();}};
    }

    public void SetTime(double seconds)
    {
        ObjectDisposedException.ThrowIf(disposed,this);Dispatcher.VerifyAccess();
        double elapsed=Math.Clamp(seconds,0,PreviewDuration);var sourceTime=SampleTime(elapsed);
        var world=session.WorldPose(sourceTime);CurrentWorld=world;
        foreach(var p in models)
        {
            var m=session.PrimitiveWorld(p.Key,world);
            p.Model.Transform=new MatrixTransform3D(new Matrix3D(m.M11,m.M12,m.M13,m.M14,m.M21,m.M22,m.M23,m.M24,
                m.M31,m.M32,m.M33,m.M34,m.M41,m.M42,m.M43,m.M44));
        }
        if(OwnerOnly)FitOwner();
        updating=true;try{time.Value=elapsed;}finally{updating=false;}
        string clock=session.PreviewSegment is {} segment
            ?$"Cutscene {segment.TimelineStart+elapsed:0.###} / {segment.TimelineEnd:0.###} s (source {sourceTime:0.###} s)"
            :$"{time.Value:F2} / {session.Duration:F2} s";
        if(timeline is {} context&&session.PreviewSegment is {} aligned){var sample=context.Sample(aligned,elapsed);clock+=$" | {context.Name} | {sample.Shot} | {sample.Markers}";cameraValues.Text=sample.Camera?.Describe()??"Stored camera values unavailable for this shot/time.";}
        if(OwnerOnly&&follow.IsChecked!=true)clock+=" • Root path · yellow ring marks the current position";
        status.Text=$"{clock} • {models.Count} mesh primitives • native root ({world[0].M41:F3}, {world[0].M42:F3}, {world[0].M43:F3})";
    }
    // Owner-only tracks leave the entire subtree rigid. Bound it once in root
    // coordinates so camera tracking never edits a pose or changes mesh scale.
    private void MeasureOwnerMesh()
    {
        var world=session.WorldPose(0);
        if(!Matrix4x4.Invert(world[0],out var inverse))throw new InvalidDataException("Invalid rigid owner.");
        var min=new Vector3(float.PositiveInfinity);var max=new Vector3(float.NegativeInfinity);
        foreach(var part in session.Geometry.Primitives)
        {
            var relative=session.PrimitiveWorld(part.Key,world)*inverse;
            foreach(var vertex in part.Positions)
            {
                var p=Vector3.Transform(vertex,relative);
                min=Vector3.Min(min,p);max=Vector3.Max(max,p);
            }
        }
        localCenter=(min+max)*.5f;
        itemRadius=Math.Max(.001,Vector3.Distance(min,max)*.5);
        if(!double.IsFinite(itemRadius)||!float.IsFinite(localCenter.LengthSquared()))throw new InvalidDataException("Invalid item bounds.");
    }

    private void FitOwner(bool resized=false)
    {
        if(disposed||CurrentWorld.Count==0||Item?.OwnerMotionBounds is not {} path)return;
        var center=Vector3.Transform(localCenter,CurrentWorld[0]);double radius=itemRadius;
        if(follow.IsChecked!=true)
        {
            center=(path.Minimum+path.Maximum)*.5f;
            radius+=Vector3.Distance(path.Minimum,path.Maximum)*.5+localCenter.Length();
        }
        var aspect=view.ActualWidth>=2&&view.ActualHeight>=2?view.ActualWidth/view.ActualHeight:2;
        double tangent=Math.Tan(camera.FieldOfView*Math.PI/360)*Math.Min(1,1/aspect);
        double distance=radius/Math.Sin(Math.Atan(.84*tangent));
        var offset=new Vector3D(.95,.36,1.9);offset.Normalize();offset*=distance;
        camera.Position=new Point3D(center.X,center.Y,center.Z)+offset;
        camera.LookDirection=-offset;camera.UpDirection=new Vector3D(0,1,0);
        camera.NearPlaneDistance=Math.Max(.00001,radius*.01);
        camera.FarPlaneDistance=Math.Max(10,distance+radius+1);
        trace?.Update(CurrentWorld[0].Translation,follow.IsChecked!=true,resized);
    }

    private void FitCamera()
    {
        var min=new Vector3(float.PositiveInfinity);var max=new Vector3(float.NegativeInfinity);
        for(int i=0;i<=8;i++)
        {
            var world=session.WorldPose(SampleTime(i==8?PreviewDuration:PreviewDuration*i/8d));
            foreach(var part in session.Geometry.Primitives)
            {
                var m=session.PrimitiveWorld(part.Key,world);
                foreach(var point in part.Positions)
                {var p=Vector3.Transform(point,m);min=Vector3.Min(min,p);max=Vector3.Max(max,p);}
            }
        }
        var center=(min+max)/2;double d=Math.Max(.1,(max-min).Length());
        var c=new Point3D(center.X,center.Y,center.Z);var offset=new Vector3D(d*.95,d*.36,d*1.9);
        sceneCenter=c;sceneRadius=d*.5;
        // Look across the thinner horizontal dimension so a sliding panel
        // remains legible even when its modeled face runs along Z.
        sceneFacingX=max.X-min.X<max.Z-min.Z;
        camera.Position=c+offset;camera.LookDirection=-offset;camera.UpDirection=new Vector3D(0,1,0);
        camera.NearPlaneDistance=Math.Max(.001,d*.01);camera.FarPlaneDistance=Math.Max(10,d*12);
    }
    private Point3D sceneCenter;
    private double sceneRadius;
    private bool sceneFacingX;
    private void FrameSceneObject()
    {
        if(view.ActualWidth<2||view.ActualHeight<2)return;
        double tangent=Math.Tan(camera.FieldOfView*Math.PI/360)*Math.Min(1,view.ActualHeight/view.ActualWidth);
        double distance=sceneRadius/Math.Sin(Math.Atan(.9*tangent));
        var offset=sceneFacingX?new Vector3D(1.9,.29,.55):new Vector3D(.55,.29,1.9);
        offset.Normalize();offset*=distance;
        camera.Position=sceneCenter+offset;camera.LookDirection=-offset;
        camera.FarPlaneDistance=distance+sceneRadius*3;
    }

    private void Start()
    {
        if(time.Value>=PreviewDuration)SetTime(0);
        startTime=time.Value;watch.Restart();timer.Start();play.Content="Pause";
    }
    private void Pause(){timer.Stop();watch.Stop();play.Content="Play";}
    private async void Export_Click(object sender,RoutedEventArgs e)
    {
        if(Item==null||exportCancellation is not null)return;
        var name=string.Concat(session.StoredLabel.Select(c=>Path.GetInvalidFileNameChars().Contains(c)?'_':c));
        var dialog=new SaveFileDialog{Filter="FBX model (*.fbx)|*.fbx",FileName=name+"-animated.fbx",AddExtension=true,DefaultExt=".fbx",OverwritePrompt=true};
        if(dialog.ShowDialog(this)!=true)return;
        await ExportToAsync(dialog.FileName);
    }
    public async Task<bool> ExportToAsync(string path,CancellationToken token=default)
    {
        ObjectDisposedException.ThrowIf(disposed,this);Dispatcher.VerifyAccess();
        if(Item is not {} item||exportCancellation is not null)return false;
        Pause();var own=exportCancellation=CancellationTokenSource.CreateLinkedTokenSource(token);ProcessingChanged?.Invoke(this,EventArgs.Empty);export.IsEnabled=false;cancel.IsEnabled=true;play.IsEnabled=false;time.IsEnabled=false;
        status.Text="Exporting exact ordinary-node animation…";
        try
        {
            await Task.Run(()=>item.ExportFbxAsync(path,new(Overwrite:true,MediaPackaging:FbxMediaPackaging.Embedded),token:own.Token),own.Token);
            status.Text="Animated geometry FBX saved. Source transforms preserved; full scene placement and textures not exported.";return true;
        }
        catch(OperationCanceledException){status.Text="Export cancelled; no partial FBX published.";return false;}
        catch(Exception error){status.Text="Export unavailable: "+error.Message;return false;}
        finally
        {
            exportCancellation=null;ProcessingChanged?.Invoke(this,EventArgs.Empty);own.Dispose();export.IsEnabled=true;cancel.IsEnabled=false;play.IsEnabled=true;time.IsEnabled=true;
            if(closeAfterExport)Close();
        }
    }
    public void Dispose()
    {
        if(disposed)return;if(exportCancellation is not null){exportCancellation.Cancel();return;}
        disposed=true;Pause();renderMemory.Dispose();session.Dispose();
    }
}

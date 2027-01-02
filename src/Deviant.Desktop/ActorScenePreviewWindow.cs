using System.IO;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Deviant.Assets;
using Deviant.Browser;

namespace Deviant.Desktop;

/// <summary>One exact pair. The session owns its sources until this window has drained.</summary>
internal sealed class ActorScenePreviewWindow : Window,IAsyncDisposable
{
    private readonly CinematicActorSceneSession session;
    internal CinematicSurfaceView Materials {get;}
    private readonly AssetViewportService? service;
    private readonly AnimationPlaybackController controller;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationTokenRegistration registration;
    private readonly CinematicRigCanvas actor,scene,shared;
    private readonly Grid separate=new();
    private readonly TextBlock description=new(){TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,8)};
    private readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock blocked=new(){TextWrapping=TextWrapping.Wrap,HorizontalAlignment=HorizontalAlignment.Center,
        VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(16)};
    private readonly Border shield;
    internal readonly Button Play=new(){Content="Play",IsEnabled=false,MinWidth=82};
    internal readonly CheckBox Shared=new(){Content="Shared view (stored scene estimate)",IsEnabled=false,
        VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(14,0,0,0)};
    internal readonly CheckBox RestPose=new(){Content="Use object’s scene pose",Visibility=Visibility.Collapsed,
        VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(14,0,0,0)};
    internal readonly Slider Time=new(){IsEnabled=false,Margin=new Thickness(0,10,0,6)};
    private readonly Dictionary<string,MeshGeometry3D> frozenObjects=new(StringComparer.Ordinal);
    private IDisposable? objectCpu,objectGpu,frameCpu,frameGpu;
    private sealed record Models(Model3DGroup Actor,Model3DGroup Scene,Model3DGroup Both,System.Numerics.Matrix4x4 ActorRoot);
    private Model3DGroup? restObject;
    private Models? published;
    private Task? initialization,disposal;
    private bool updating;
    private double? explicitTime;
    internal double? PublishedTime {get;private set;}
    internal bool HasPublished {get;private set;}
    internal string? LastFailure {get;private set;}
    internal bool IsPlaying=>controller.IsPlaying;
    internal bool IsBlank=>shield.Visibility==Visibility.Visible;

    internal ActorScenePreviewWindow(CinematicActorSceneSession session,AssetViewportService? service,CancellationToken token,
        NativeModelSession? models=null)
    {
        token.ThrowIfCancellationRequested();
        this.session=session;this.service=service;
        Materials=new(service,models,RefreshMaterialsAsync);
        var plan=session.Plan;
        var first=Role(plan.Actor,"Actor");
        var second=Role(plan.SceneObject,"Scene object");
        Title=$"{first} + {second} — {plan.Entry.DisplayName}";
        Width=1090;Height=700;MinWidth=660;MinHeight=450;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ThemePalette.ApplyWindow(this);
        var root=new DockPanel{Margin=new Thickness(12)};
        root.SetResourceReference(Panel.BackgroundProperty,"WindowBackground");Content=root;
        var head=new StackPanel();DockPanel.SetDock(head,Dock.Top);root.Children.Add(head);
        head.Children.Add(new TextBlock{Text=Title,ToolTip=Title,FontSize=20,FontWeight=FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis});
        head.Children.Add(description);
        var foot=new StackPanel{Margin=new Thickness(0,8,0,0)};
        DockPanel.SetDock(foot,Dock.Bottom);root.Children.Add(foot);
        var controls=new WrapPanel();controls.Children.Add(Play);controls.Children.Add(Shared);controls.Children.Add(RestPose);
        controls.Children.Add(Materials.Toggle);foot.Children.Add(controls);foot.Children.Add(Materials.Status);
        RestPose.IsEnabled=session.SceneReference!=null;
        RestPose.ToolTip=session.ReferenceRefusal??"Compare the animated object with its original scene position and joint transforms. The actor and cutscene clock are unchanged.";
        ToolTipService.SetShowOnDisabled(RestPose,true);
        Time.Minimum=plan.Start;Time.Maximum=plan.End;Time.Value=plan.Start;
        System.Windows.Automation.AutomationProperties.SetName(Time,"Stored cutscene time in seconds");
        foot.Children.Add(Time);foot.Children.Add(status);
        actor=new([first]);scene=new([second]);shared=new([first,second]){Visibility=Visibility.Collapsed};
        actor.Margin=new Thickness(0,0,4,0);scene.Margin=new Thickness(4,0,0,0);
        separate.ColumnDefinitions.Add(new());separate.ColumnDefinitions.Add(new());
        Grid.SetColumn(scene,1);separate.Children.Add(actor);separate.Children.Add(scene);
        var grid=new Grid();root.Children.Add(grid);grid.Children.Add(separate);grid.Children.Add(shared);grid.Children.Add(Materials.Host);
        shield=new Border{Child=blocked};shield.SetResourceReference(Border.BackgroundProperty,"WindowBackground");grid.Children.Add(shield);
        lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
        controller=new(Dispatcher,plan.End-plan.Start,UpdateAsync){Loop=false};
        controller.Changed+=(_,_)=>Play.Content=controller.IsPlaying?"Pause":"Play";
        controller.Failed+=(_,error)=>Fail(error);
        Play.Click+=(_,_)=>{if(controller.IsPlaying)controller.Pause();else controller.Play();};
        Time.ValueChanged+=async(_,e)=>
        {
            if(updating||!Time.IsEnabled)return;
            controller.Pause();
            try{await SeekAsync(e.NewValue);}
            catch(OperationCanceledException)when(lifetime.IsCancellationRequested){}
            catch(Exception ex){Fail(ex);}
        };
        Shared.Checked+=Switch;Shared.Unchecked+=Switch;
        RestPose.Checked+=Switch;RestPose.Unchecked+=Switch;
        Loaded+=async(_,_)=>
        {
            try{await InitializeAsync();}
            catch(OperationCanceledException)when(lifetime.IsCancellationRequested){}
            catch(Exception ex){Fail(ex);}
        };
        Closing+=(_,_)=>{lifetime.Cancel();HidePose("Preview closed.");};
        registration=token.Register(()=>Dispatcher.BeginInvoke(()=>
        {
            if(disposal!=null)return;
            HidePose("Preview cancelled.");
            if(IsVisible)Close();
        }));
        HidePose("Preparing actor and scene object…");
    }

    internal static string Role(CinematicCutsceneActionClock clock,string fallback)
    {
        var name=clock.ExactRow?.RoleName;
        if(string.IsNullOrWhiteSpace(name)||name.Any(char.IsControl))return fallback;
        const string suffix=" - Alias";
        if(name.EndsWith(suffix,StringComparison.Ordinal))name=name[..^suffix.Length].Trim();
        return name.Length==0?fallback:name.Length>96?name[..96]+"…":name;
    }
    internal Task InitializeAsync()=>initialization??=InitializeCoreAsync();
    private async Task InitializeCoreAsync()
    {
        var token=lifetime.Token;
        token.ThrowIfCancellationRequested();
        var geometry=session.SceneGeometry;
        (objectCpu,objectGpu)=Reserve(geometry.Primitives,"scene object");
        await Task.Run(()=>
        {
            foreach(var part in geometry.Primitives)frozenObjects.Add(part.Key,Mesh(part,token));
        },token);
        await SeekAsync(session.Plan.Start);
        token.ThrowIfCancellationRequested();
        Play.IsEnabled=Shared.IsEnabled=Time.IsEnabled=true;
    }

    private (IDisposable Cpu,IDisposable? Gpu) Reserve(IEnumerable<MeshPrimitive> primitives,string name)
    {
        long vertices=0,indices=0,parts=0;
        foreach(var p in primitives){vertices+=p.Positions.Count;indices+=p.Indices.Count;parts++;}
        if(parts is <1 or >8192||vertices is <1 or >350000||indices is <1 or >2100000)
            throw new InvalidDataException("Preview exceeds mesh limits.");
        var cpu=session.ActorModel.MemoryBudget.Reserve(65536+128*vertices+12*indices+4096*parts,name);
        try{return (cpu,service?.ReserveGpu(65536+64*vertices+4*indices,name));}
        catch{cpu.Dispose();throw;}
    }

    private static MeshGeometry3D Mesh(MeshPrimitive p,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(p.Topology!=PrimitiveTopology.Triangles||p.Positions.Count==0||p.Indices.Count==0||p.Indices.Count%3!=0||
            p.Normals!=null&&p.Normals.Count!=p.Positions.Count)throw new InvalidDataException("Incomplete triangle mesh.");
        var points=new Point3DCollection(p.Positions.Count);
        var normals=new Vector3DCollection(p.Normals?.Count??0);
        var indices=new Int32Collection(p.Indices.Count);
        for(int i=0;i<p.Positions.Count;i++)
        {
            if((i&1023)==0)token.ThrowIfCancellationRequested();
            var v=p.Positions[i];
            if(!float.IsFinite(v.LengthSquared()))throw new InvalidDataException("Invalid vertex.");
            points.Add(new(v.X,v.Y,v.Z));
            if(p.Normals is not {} source)continue;
            var n=source[i];
            if(!float.IsFinite(n.LengthSquared()))throw new InvalidDataException("Invalid normal.");
            normals.Add(new(n.X,n.Y,n.Z));
        }
        for(int i=0;i<p.Indices.Count;i++)
        {
            if((i&2047)==0)token.ThrowIfCancellationRequested();
            if(p.Indices[i]>=points.Count)throw new InvalidDataException("Invalid triangle.");
            indices.Add((int)p.Indices[i]);
        }
        var mesh=new MeshGeometry3D{Positions=points,Normals=normals,TriangleIndices=indices};
        mesh.Freeze();return mesh;
    }

    private Models Prepare(CinematicActorSceneFrame frame,CancellationToken token)
    {
        var a=new Model3DGroup();
        var cyan=new DiffuseMaterial(CinematicRigCanvas.ActorBrush(0));
        // The actor has already been skinned in owner space. Each object matrix includes its own root once.
        foreach(var p in frame.ActorPose.Primitives.Values)
            a.Children.Add(new GeometryModel3D(Mesh(p,token),cyan){BackMaterial=cyan});
        var b=BuildObject(frame.ObjectTransforms,token);
        var both=new Model3DGroup();both.Children.Add(a);both.Children.Add(b);
        both.Freeze();
        session.EnsureCurrent();token.ThrowIfCancellationRequested();
        return new(a,b,both,frame.ActorRoot);
    }

    private Model3DGroup BuildObject(IReadOnlyDictionary<string,System.Numerics.Matrix4x4> transforms,CancellationToken token)
    {
        var b=new Model3DGroup();
        var amber=new DiffuseMaterial(CinematicRigCanvas.ActorBrush(1));
        foreach(var (key,mesh) in frozenObjects)
        {
            token.ThrowIfCancellationRequested();
            if(!transforms.TryGetValue(key,out var m))throw new InvalidDataException("Missing object part.");
            var transform=new Matrix3D(m.M11,m.M12,m.M13,m.M14,m.M21,m.M22,m.M23,m.M24,
                m.M31,m.M32,m.M33,m.M34,m.M41,m.M42,m.M43,m.M44);
            b.Children.Add(new GeometryModel3D(mesh,amber){BackMaterial=amber,Transform=new MatrixTransform3D(transform)});
        }
        b.Freeze();return b;
    }

    internal Task SeekAsync(double time)
    {
        if(!double.IsFinite(time)||time<session.Plan.Start||time>session.Plan.End)throw new ArgumentOutOfRangeException(nameof(time));
        if(disposal!=null||LastFailure!=null)throw new InvalidOperationException("Preview is no longer available.");
        explicitTime=time;HidePose("Seeking…");
        return controller.SeekAsync(time-session.Plan.Start);
    }

    private async Task UpdateAsync(double elapsed,bool _,CancellationToken token)
    {
        using var link=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token,token);
        var ct=link.Token;ct.ThrowIfCancellationRequested();
        var plan=session.Plan;
        var time=explicitTime??(elapsed>=controller.Duration?plan.End:Math.Min(Math.BitDecrement(plan.End),plan.Start+elapsed));
        explicitTime=null;
        if(time==plan.End){HidePose("End of the stored interval.");SetSlider(time);return;}
        using var frame=await Task.Run(()=>session.SampleAt(time,ct),ct);
        ct.ThrowIfCancellationRequested();
        if(!ReferenceEquals(frame.Plan,plan)||frame.ActorPose.Revision!=plan.Entry.Revision||
            frame.ObjectTransforms.Count!=frozenObjects.Count)throw new InvalidDataException("Foreign frame.");
        IDisposable? cpu=null,gpu=null;
        try
        {
            if(Materials.Toggle.IsChecked==true&&Shared.IsChecked==true)
            {
                var transforms=RestPose.IsChecked==true&&session.SceneReference is {} reference
                    ?reference.RestTransforms:frame.ObjectTransforms;
                await Materials.PresentAsync(session,null,null,new(plan,frame.ActorPose,System.Numerics.Matrix4x4.Identity,
                    null,null,transforms,[]),ct);
            }
            else if(Materials.View!=null)await Materials.ReleaseAsync();
            ct.ThrowIfCancellationRequested();
            if(Materials.View!=null)
            {
                session.EnsureCurrent();
                if(published!=null)
                {
                    actor.Present(null);scene.Present(null);shared.Present(null);published=null;
                    separate.Visibility=Visibility.Collapsed;shared.Visibility=Visibility.Hidden;
                }
                DescribeShared(frame.ActorRoot);
            }
            else
            {
                // Material setup or upload may refuse this exact sample. Build the
                // fallback before releasing the receipt, without sampling again.
                (cpu,gpu)=Reserve(frame.ActorPose.Primitives.Values,"actor and scene frame");
                var next=await Task.Run(()=>Prepare(frame,ct),ct);
                ct.ThrowIfCancellationRequested();session.EnsureCurrent();
                Present(next);published=next;
            }
            PublishedTime=time;HasPublished=true;
            status.Text=$"Cutscene {time:0.###} / {plan.End:0.###} s   ·   Actor source {frame.ActorSeconds:0.###} s   ·   Object source {frame.ObjectSeconds:0.###} s";
            SetSlider(time);shield.Visibility=Visibility.Collapsed;
        }
        catch{gpu?.Dispose();cpu?.Dispose();throw;}
        frameGpu?.Dispose();frameCpu?.Dispose();frameCpu=cpu;frameGpu=gpu;
    }

    private void SetSlider(double time)
    {
        updating=true;try{Time.Value=time;}finally{updating=false;}
    }
    private void Switch(object sender,RoutedEventArgs args)
    {
        if(!Shared.IsEnabled||lifetime.IsCancellationRequested)return;
        bool pending=Materials.Toggle.IsChecked==true||Materials.View!=null;
        Materials.Available(Shared.IsChecked==true);
        if(pending){_=RefreshMaterialsAsync();return;}
        if(published==null||IsBlank)return;
        try{session.EnsureCurrent();Present(published);}
        catch(Exception error){Fail(error);}
    }
    private async Task RefreshMaterialsAsync()
    {
        if(disposal!=null||lifetime.IsCancellationRequested)return;
        try{await SeekAsync(PublishedTime??(Time.Value==session.Plan.End?session.Plan.Start:Time.Value));}
        catch(OperationCanceledException)when(lifetime.IsCancellationRequested){}
        catch(Exception error){Fail(error);}
    }
    private void DescribeShared(System.Numerics.Matrix4x4 root)
    {
        RestPose.Visibility=Visibility.Visible;
        description.Text=session.SceneReference is {} reference?
            ScenePoseDescription.Describe(reference,root,RestPose.IsChecked==true):
            "Stored placement estimate. "+session.ReferenceRefusal;
    }
    private void Present(Models content)
    {
        RestPose.Visibility=Shared.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
        if(Shared.IsChecked==true)
        {
            var models=content.Both;
            var reference=session.SceneReference;
            bool rest=RestPose.IsChecked==true&&reference!=null;
            if(rest)
            {
                restObject??=BuildObject(reference!.RestTransforms,lifetime.Token);
                models=new Model3DGroup();
                models.Children.Add(content.Actor);models.Children.Add(restObject);models.Freeze();
            }
            shared.PresentMixed(0,models,null,true,true);
            actor.Present(null);scene.Present(null);
            separate.Visibility=Visibility.Collapsed;shared.Visibility=Visibility.Visible;
            DescribeShared(content.ActorRoot);
        }
        else
        {
            actor.PresentSingle(content.Actor,0);scene.PresentSingle(content.Scene,1);
            shared.Present(null);
            shared.Visibility=Visibility.Collapsed;separate.Visibility=Visibility.Visible;
            description.Text="Independent orbit cameras · Both roles follow the same cutscene clock. Geometry only.";
        }
    }
    private void HidePose(string reason)
    {
        PublishedTime=null;blocked.Text=reason;status.Text="";shield.Visibility=Visibility.Visible;
    }
    private void Fail(Exception error)
    {
        if(lifetime.IsCancellationRequested)return;
        controller.Pause();LastFailure=error.Message;HidePose("Preview unavailable. "+error.Message);
        Materials.Toggle.IsEnabled=Play.IsEnabled=Time.IsEnabled=Shared.IsEnabled=RestPose.IsEnabled=false;
    }
    public ValueTask DisposeAsync()=>new(disposal??=DrainAsync());
    private async Task DrainAsync()
    {
        lifetime.Cancel();
        try
        {
            await controller.DisposeAsync();
            await Materials.ReleaseAsync();
            if(initialization!=null)try{await initialization;}catch(OperationCanceledException){}catch(Exception e){Debug.WriteLine(e.Message);}
        }
        finally
        {
            HidePose("Preview closed.");
            actor.Present(null);scene.Present(null);shared.Present(null);
            published=null;restObject=null;frozenObjects.Clear();frameGpu?.Dispose();frameCpu?.Dispose();
            objectGpu?.Dispose();objectCpu?.Dispose();registration.Dispose();lifetime.Dispose();
        }
    }
}

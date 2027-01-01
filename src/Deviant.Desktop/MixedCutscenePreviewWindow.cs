using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Deviant.Assets;
using Deviant.Browser;

namespace Deviant.Desktop;

/// <summary>One exact common stored clock, two independently framed source spaces.</summary>
public sealed class MixedCutscenePreviewWindow : Window,IAsyncDisposable
{
    private readonly CinematicMixedPreviewPlan plan;
    private readonly AssetViewport actorView=new();
    private readonly Func<CancellationToken,Task> load;
    private readonly Func<double,CancellationToken,CinematicMixedPreviewFrame> sample;
    private readonly Func<ViewportPoseFrame,CancellationToken,Task<bool>> upload;
    private readonly Action ensureCurrent;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationTokenRegistration closeRegistration;
    private readonly AnimationPlaybackController controller;
    private readonly Grid tiles=new();
    private readonly Border shield;
    private readonly TextBlock status,shieldText;
    private readonly Slider slider;
    private readonly Button play;
    private readonly PerspectiveCamera camera=new(){FieldOfView=38};
    private readonly Dictionary<string,(MeshPrimitive Part,GeometryModel3D Model)> itemModels=new(StringComparer.Ordinal);
    private readonly AssetMemoryBudget.Reservation renderMemory;
    private bool disposed,refreshing,cameraFitted;
    private Task? initialization,disposal;
    private ulong serial;
    private (double Elapsed,double Absolute)? explicitSeek;
    private double displayedTime;
    private int retentionAttempts,retentionSuccesses;
    private double retentionTotalMs,retentionMaxMs;
    private readonly Dictionary<string,int> retentionRefusals=new(StringComparer.Ordinal);
    public bool HasPublished{get;private set;}
    public bool PublicationBlank=>shield.Visibility==Visibility.Visible;
    public double? PublishedTimelineSeconds{get;private set;}
    public float? PublishedActorSeconds{get;private set;}
    public float? PublishedItemSeconds{get;private set;}
    public string? LastFailure{get;private set;}
    internal Func<IDisposable?>? RetainPresentationOverride {get;set;}
    public MixedCutscenePreviewWindow(CinematicMixedPreviewSession source,AssetViewportService service,CancellationToken token=default)
        :this(source.Plan,source.ActorModel,source.ItemGeometry,source.SampleAt,source.EnsureCurrent,service,token){}
    // The existing actor tile supports the same detached load/upload overrides.
    public MixedCutscenePreviewWindow(CinematicMixedPreviewPlan plan,RenderAssetSnapshot actorModel,GeometryAsset itemGeometry,
        Func<double,CancellationToken,CinematicMixedPreviewFrame> sample,Action ensureCurrent,AssetViewportService? service,CancellationToken token=default,
        Func<CancellationToken,Task>? loadOverride=null,Func<ViewportPoseFrame,CancellationToken,Task<bool>>? uploadOverride=null)
    {
        ArgumentNullException.ThrowIfNull(plan);ArgumentNullException.ThrowIfNull(actorModel);ArgumentNullException.ThrowIfNull(itemGeometry);
        if(!double.IsFinite(plan.Start)||!double.IsFinite(plan.End)||plan.End<=plan.Start||!double.IsFinite(plan.End-plan.Start)||
            actorModel.Revision!=plan.Entry.Revision||itemGeometry.Primitives.Count is <1 or >8192||
            service is null&&(loadOverride is null||uploadOverride is null))throw new ArgumentException("Invalid mixed preview source.");
        this.plan=plan;this.sample=sample;this.ensureCurrent=ensureCurrent;displayedTime=plan.Start;
        if(service is not null)actorView.SetService(service);
        load=loadOverride??(ct=>actorView.LoadSnapshotAsync(actorModel,ct));
        upload=uploadOverride??((pose,ct)=>actorView.UpdatePoseAsync(pose,ct));
        Title=$"Actor + item preview - {plan.Entry.DisplayName}";Width=1080;Height=700;MinWidth=650;MinHeight=460;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ThemePalette.ApplyWindow(this);
        var root=new DockPanel{Margin=new Thickness(12)};root.SetResourceReference(Panel.BackgroundProperty,"WindowBackground");Content=root;
        var head=new StackPanel{Margin=new Thickness(0,0,0,9)};DockPanel.SetDock(head,Dock.Top);root.Children.Add(head);
        head.Children.Add(new TextBlock{Text=plan.Entry.DisplayName,FontSize=21,FontWeight=FontWeights.SemiBold});
        head.Children.Add(new TextBlock{Text=$"Common stored interval [{plan.Start:0.###}, {plan.End:0.###}) s. Isolated source-local motion only; runtime retargeting and animation offsets are not applied. Not a shared scene, attachment, camera or full cutscene.",TextWrapping=TextWrapping.Wrap});
        var foot=new StackPanel{Margin=new Thickness(0,8,0,0)};DockPanel.SetDock(foot,Dock.Bottom);root.Children.Add(foot);
        play=new Button{Content="Play",Width=80,HorizontalAlignment=HorizontalAlignment.Left,IsEnabled=false};
        foot.Children.Add(play);
        slider=new Slider{Minimum=plan.Start,Maximum=plan.End,Value=plan.Start,IsEnabled=false,Margin=new Thickness(0,4,0,6)};
        System.Windows.Automation.AutomationProperties.SetName(slider,"Stored cutscene time (seconds)");foot.Children.Add(slider);
        status=new TextBlock{Text="Preparing exact source poses.",TextWrapping=TextWrapping.Wrap};foot.Children.Add(status);
        var viewGrid=new Grid();root.Children.Add(viewGrid);viewGrid.Children.Add(tiles);
        tiles.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        tiles.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});
        var rigidView=new Viewport3D{Camera=camera};
        AddTile(actorView,Label(plan.Actor.ExactRow?.RoleName,"Character")+" (isolated, in place)",0);
        AddTile(rigidView,Label(plan.Item.ExactRow?.RoleName,"Rigid item")+(plan.ItemLink.Target.Kind==Deviant.Formats.Narrative.MovieStoredObjectTargetKind.Fallback?" (stored fallback; isolated, geometry only)":" (isolated, geometry only)"),1);
        var group=new Model3DGroup();group.Children.Add(new AmbientLight(Color.FromRgb(124,124,124)));
        group.Children.Add(new DirectionalLight(Color.FromRgb(245,245,245),new Vector3D(-1,-2,-1)));
        group.Children.Add(new DirectionalLight(Color.FromRgb(100,140,185),new Vector3D(1,0,1)));
        var mat=new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(155,185,205)));mat.Freeze();
        renderMemory=actorModel.MemoryBudget.Reserve(checked(itemGeometry.Primitives.Sum(p=>p.Positions.Count*72L+p.Indices.Count*8L)+65536),"mixed rigid WPF mesh data");
        try
        {
            foreach(var part in itemGeometry.Primitives)
            {
                var mesh=new MeshGeometry3D{Positions=new Point3DCollection(part.Positions.Select(v=>new Point3D(v.X,v.Y,v.Z))),
                    TriangleIndices=new Int32Collection(part.Indices.Select(v=>checked((int)v)))};
                if(part.Normals is {} normals)mesh.Normals=new Vector3DCollection(normals.Select(v=>new Vector3D(v.X,v.Y,v.Z)));
                mesh.Freeze();var model=new GeometryModel3D(mesh,mat){BackMaterial=mat};
                itemModels.Add(part.Key,(part,model));group.Children.Add(model);
            }
            rigidView.Children.Add(new ModelVisual3D{Content=group});
        }
        catch{renderMemory.Dispose();throw;}
        shieldText=new TextBlock{Text="Preparing both preview tiles.",TextWrapping=TextWrapping.Wrap,TextAlignment=TextAlignment.Center,
            HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(20)};
        shield=new Border{Child=shieldText};shield.SetResourceReference(Border.BackgroundProperty,"WindowBackground");viewGrid.Children.Add(shield);
        Hide("Preparing both preview tiles.");
        lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
        controller=new AnimationPlaybackController(Dispatcher,plan.End-plan.Start,UpdateAsync){Loop=false};
        play.Click+=(_,_)=>{if(disposed||LastFailure is not null)return;if(controller.IsPlaying)controller.Pause();else controller.Play();};
        slider.ValueChanged+=async(_,e)=>{if(refreshing||!slider.IsEnabled)return;try{await SeekAsync(e.NewValue);}catch(OperationCanceledException){}catch(Exception error){Fail(error);}};
        controller.Changed+=(_,_)=>{if(disposed)return;refreshing=true;try{if(!controller.FramePending)slider.Value=displayedTime;play.Content=controller.IsPlaying?"Pause":"Play";}finally{refreshing=false;}};
        controller.Failed+=(_,error)=>Fail(error);
        Loaded+=async(_,_)=>{try{await InitializeAsync();}catch(OperationCanceledException){}catch(Exception error){Fail(error);}};
        Closing+=(_,_)=>{if(!disposed){lifetime.Cancel();Hide("Preview closed.");}};
        closeRegistration=token.Register(()=>Dispatcher.BeginInvoke(()=>{if(!disposed&&IsVisible)Close();}));
        void AddTile(UIElement view,string name,int column)
        {
            var tile=new DockPanel{Margin=new Thickness(column==0?0:6,0,column==0?6:0,0)};
            Grid.SetColumn(tile,column);tiles.Children.Add(tile);
            var label=new TextBlock{Text=name,FontSize=15,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,5)};
            DockPanel.SetDock(label,Dock.Top);tile.Children.Add(label);
            var b=new Border{Child=view,BorderThickness=new Thickness(1)};b.SetResourceReference(Border.BorderBrushProperty,"ControlBorder");tile.Children.Add(b);
        }
    }
    private static string Label(string? value,string fallback)=>string.IsNullOrWhiteSpace(value)||value.Any(char.IsControl)?fallback:value.Length<=128?value:value[..128]+".";
    // A relative clock is used by the controller; ensure a rounded predecessor never
    // accidentally crosses the exclusive end. Exactly terminal time is explicitly blank.
    private double ToAbsolute(double elapsed)=>elapsed>=controller.Duration?plan.End:Math.Min(Math.BitDecrement(plan.End),plan.Start+elapsed);
    public Task InitializeAsync()=>initialization??=InitializeCoreAsync();
    private async Task InitializeCoreAsync()
    {
        try
        {
            await load(lifetime.Token);lifetime.Token.ThrowIfCancellationRequested();
            await SeekAsync(plan.Start);lifetime.Token.ThrowIfCancellationRequested();play.IsEnabled=slider.IsEnabled=true;
        }
        catch(Exception error)when(error is not OperationCanceledException){Fail(error);throw;}
    }
    public async Task SeekAsync(double absoluteSeconds)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(LastFailure is not null)throw new InvalidOperationException("Reopen the mixed preview after a failure.");
        if(!double.IsFinite(absoluteSeconds)||absoluteSeconds<plan.Start||absoluteSeconds>plan.End)throw new ArgumentOutOfRangeException(nameof(absoluteSeconds));
        double elapsed=absoluteSeconds==plan.End?controller.Duration:absoluteSeconds-plan.Start;
        explicitSeek=(elapsed,absoluteSeconds);
        try{await controller.SeekAsync(elapsed);}
        catch(Exception error)when(error is not OperationCanceledException){Fail(error);throw;}
    }
    private async Task UpdateAsync(double elapsed,bool _,CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token);var ct=linked.Token;
        // The controller serializes frames. Preserve an explicit absolute seek exactly,
        // even when subtract/add on its relative clock would round to another stored time.
        var request=explicitSeek;
        bool explicitRequest=request is {} requested&&requested.Elapsed==elapsed;
        double at=explicitRequest?request!.Value.Absolute:ToAbsolute(elapsed);
        explicitSeek=null;ct.ThrowIfCancellationRequested();
        if(at==plan.End){displayedTime=at;Hide("End of the common interval. Both source poses are unavailable at this exclusive boundary.");status.Text=$"Stored time {at:0.###} s (end).";return;}
        // Normal playback can retain the last complete pair and its timestamp while
        // preparing immutable data. An explicit seek still clears the visual receipt.
        if(explicitRequest||!controller.IsPlaying)Hide("Preparing both preview tiles.");
        using var preparation=AssetLoadDiagnostics.Measure("MixedPosePreparation");
        using var frame=await Task.Run(()=>sample(at,ct),ct);
        ct.ThrowIfCancellationRequested();
        if(!ReferenceEquals(frame.Plan,plan)||frame.TimelineSeconds!=at||frame.ActorPose.Revision!=plan.Entry.Revision||
            frame.ItemPrimitiveTransforms.Count!=itemModels.Count)throw new InvalidOperationException("Mixed frame source changed.");
        var transforms=new Dictionary<string,MatrixTransform3D>(StringComparer.Ordinal);
        foreach(var key in itemModels.Keys)
        {
            ct.ThrowIfCancellationRequested();
            if(!frame.ItemPrimitiveTransforms.TryGetValue(key,out var m))throw new InvalidOperationException("Mixed item primitive unavailable.");
            var transform=new MatrixTransform3D(new Matrix3D(m.M11,m.M12,m.M13,m.M14,m.M21,m.M22,m.M23,m.M24,m.M31,m.M32,m.M33,m.M34,m.M41,m.M42,m.M43,m.M44));transform.Freeze();transforms.Add(key,transform);
        }
        if(!cameraFitted)FitItem(frame.ItemPrimitiveTransforms,ct);
        preparation?.Dispose();
        ct.ThrowIfCancellationRequested();
        // The live actor mutates before its render receipt. During ordinary
        // playback, retain a real copy of its previous rendered output while
        // the item stays at the old transform. If capture cannot be admitted,
        // use the existing opaque pair shield instead of showing mixed poses.
        using var commitTiming=AssetLoadDiagnostics.Measure("MixedPoseShieldedCommit");
        using var retained=!explicitRequest&&controller.IsPlaying&&!PublicationBlank&&PublishedTimelineSeconds is not null
            ? RetainPreviousPresentation()
            : null;
        if(retained is null)Hide("Preparing both preview tiles.");
        try
        {
            if(!await upload(new(frame.ActorPose.Revision,++serial,frame.ActorPose.Primitives),ct)||actorView.LastRenderException is not null)
                throw new InvalidOperationException("Actor pose upload was unavailable.");
            await Task.Run(()=>{ct.ThrowIfCancellationRequested();ensureCurrent();},ct);
            ct.ThrowIfCancellationRequested();
            foreach(var (key,transform) in transforms)itemModels[key].Model.Transform=transform;
            cameraFitted=true;displayedTime=at;PublishedTimelineSeconds=at;PublishedActorSeconds=frame.ActorSourceSeconds;PublishedItemSeconds=frame.ItemSourceSeconds;
            status.Text=$"Stored time {at:0.###} s | Character source {frame.ActorSourceSeconds:0.###} s | Item source {frame.ItemSourceSeconds:0.###} s";
            HasPublished=true;shield.Visibility=Visibility.Collapsed;
        }
        catch
        {
            // Do not uncover a partially mutated renderer on fault, close,
            // or an explicit seek that superseded this upload.
            Hide("Preparing both preview tiles.");
            throw;
        }
    }
    private IDisposable? RetainPreviousPresentation()
    {
        var started=System.Diagnostics.Stopwatch.GetTimestamp();
        retentionAttempts++;
        try
        {
            string refusal="override unavailable";
            var lease=RetainPresentationOverride is {} retain?retain():actorView.TryRetainPosePresentation(out refusal);
            if(lease is not null)retentionSuccesses++;
            else retentionRefusals[refusal]=retentionRefusals.GetValueOrDefault(refusal)+1;
            return lease;
        }
        finally
        {
            var elapsed=System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            retentionTotalMs+=elapsed;retentionMaxMs=Math.Max(retentionMaxMs,elapsed);
        }
    }
    private void FitItem(IReadOnlyDictionary<string,Matrix4x4> transforms,CancellationToken ct)
    {
        var min=new Vector3(float.PositiveInfinity);var max=new Vector3(float.NegativeInfinity);
        foreach(var (key,part) in itemModels)
        {
            ct.ThrowIfCancellationRequested();var m=transforms[key];int n=0;
            foreach(var vertex in part.Part.Positions)
            {
                if((++n&1023)==0)ct.ThrowIfCancellationRequested();
                var v=Vector3.Transform(vertex,m);min=Vector3.Min(min,v);max=Vector3.Max(max,v);
            }
        }
        var center=(min+max)/2;double d=Math.Max(.1,(max-min).Length());
        if(!double.IsFinite(d)||!float.IsFinite(center.X)||!float.IsFinite(center.Y)||!float.IsFinite(center.Z))throw new InvalidOperationException("Rigid tile framing unavailable.");
        var c=new Point3D(center.X,center.Y,center.Z);var offset=new Vector3D(d*.95,d*.36,d*1.9);
        camera.Position=c+offset;camera.LookDirection=-offset;camera.UpDirection=new Vector3D(0,1,0);
        camera.NearPlaneDistance=Math.Max(.001,d*.01);camera.FarPlaneDistance=Math.Max(10,d*12);
    }
    private void Hide(string message)
    {
        shield.Visibility=Visibility.Visible;shieldText.Text=message;
        PublishedTimelineSeconds=null;PublishedActorSeconds=null;PublishedItemSeconds=null;
    }
    private void Fail(Exception error)
    {
        if(disposed||lifetime.IsCancellationRequested)return;
        controller.Pause();LastFailure=error.Message;Hide("Actor + item preview unavailable.");status.Text=error.Message;
        play.IsEnabled=slider.IsEnabled=false;
    }
    public ValueTask DisposeAsync()
    {
        if(disposal is not null)return new(disposal);
        disposed=true;Hide("Preview closed.");return new(disposal=DisposeCoreAsync());
    }
    private async Task DisposeCoreAsync()
    {
        try
        {
            try{lifetime.Cancel();}finally{await controller.DisposeAsync();}
            if(initialization is {} init){try{await init;}catch(OperationCanceledException){}catch(Exception error){System.Diagnostics.Debug.WriteLine(error.Message);}}
        }
        finally
        {
            if(retentionAttempts>0)
            {
                using var diagnostic=WorkflowDiagnostics.Begin("Animation.MixedPresentation");
                var fallbacks=string.Join(", ",retentionRefusals.OrderBy(p=>p.Key).Select(p=>$"{p.Key}: {p.Value}"));
                diagnostic?.Progress(FormattableString.Invariant($"Retained frame captures: average {retentionTotalMs/retentionAttempts:0.###} ms, max {retentionMaxMs:0.###} ms; fallbacks: {(fallbacks.Length==0?"none":fallbacks)}"),
                    retentionSuccesses,retentionAttempts,"frames");
                diagnostic?.Complete();
            }
            try{await actorView.DisposeAsync();}
            finally{renderMemory.Dispose();closeRegistration.Dispose();lifetime.Dispose();}
        }
    }
}

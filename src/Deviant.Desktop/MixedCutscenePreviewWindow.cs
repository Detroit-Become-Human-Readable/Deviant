using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Deviant.Assets;
using Deviant.Browser;

namespace Deviant.Desktop;

/// <summary>One exact common stored clock, one or two characters and independently framed rigid items.</summary>
public sealed partial class MixedCutscenePreviewWindow : Window,IAsyncDisposable
{
    private readonly CinematicMixedPreviewGroupPlan plan;
    private readonly CinematicMixedPreviewPlan? pair;
    private readonly AssetViewport actorView=new();
    private readonly AssetViewport? secondView;
    private readonly Func<ViewportPoseFrame,CancellationToken,Task<bool>>? secondUpload;
    private readonly Func<CancellationToken,Task> load;
    private readonly Func<double,CancellationToken,IDisposable> sample;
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
    private sealed class ItemTile(CinematicMixedItemPlan source)
    {
        public CinematicMixedItemPlan Source {get;}=source;
        public Viewport3D View {get;}=new();
        private GeometryBounds? bounds;
        internal bool HasBounds=>bounds!=null;
        private PerspectiveCamera? automatic;
        private Point3D position;
        private Vector3D look;
        internal void Fit(GeometryBounds? next=null)
        {
            if(next!=null)bounds=next;
            if(bounds is not {} box)return;
            if(automatic!=null&&(!ReferenceEquals(View.Camera,automatic)||automatic.Position!=position||
                automatic.LookDirection!=look||automatic.UpDirection!=new Vector3D(0,1,0)||automatic.FieldOfView!=38))return;
            double width=View.ActualWidth,height=View.ActualHeight;
            if(automatic==null&&(width<2||height<2)){width=960;height=540;}
            if(!MixedTileFit.TryFit(box,new(-.95,-.36,-1.9),new(0,1,0),38,true,width,height,0,0,out var fit))return;
            if(automatic==null)View.Camera=automatic=new PerspectiveCamera{FieldOfView=38,UpDirection=new(0,1,0)};
            automatic.Position=position=fit.Position;
            automatic.LookDirection=look=fit.Look;
            automatic.NearPlaneDistance=fit.Near;automatic.FarPlaneDistance=fit.Far;
        }
        public Dictionary<string,(MeshPrimitive Part,GeometryModel3D Model)> Models {get;}=new(StringComparer.Ordinal);
    }
    private readonly ItemTile[] items;
    private readonly AssetMemoryBudget.Reservation renderMemory;
    private bool disposed,refreshing;
    private Task? initialization,disposal;
    private ulong serial;
    private (double Elapsed,double Absolute)? explicitSeek;
    private double displayedTime;
    // The provider may have consumed this request before publishing it. A view
    // change replaces the work but must retain the latest exact absolute time.
    private double ViewRefreshTime=>controller.FramePending&&explicitSeek is {} requested
        ?requested.Absolute:displayedTime==plan.End?plan.Start:displayedTime;
    private int retentionAttempts,retentionSuccesses;
    private double retentionTotalMs,retentionMaxMs;
    private readonly Dictionary<string,int> retentionRefusals=new(StringComparer.Ordinal);
    public bool HasPublished{get;private set;}
    public bool PublicationBlank=>shield.Visibility==Visibility.Visible;
    public double? PublishedTimelineSeconds{get;private set;}
    public float? PublishedActorSeconds{get;private set;}
    public float? PublishedSecondActorSeconds{get;private set;}
    public IReadOnlyList<float> PublishedItemSourceSeconds{get;private set;}=[];
    public float? PublishedItemSeconds=>PublishedItemSourceSeconds.Count==1?PublishedItemSourceSeconds[0]:null;
    public string? LastFailure{get;private set;}
    internal Func<IDisposable?>? RetainPresentationOverride {get;set;}
    public MixedCutscenePreviewWindow(CinematicMixedPreviewSession source,AssetViewportService service,CancellationToken token=default)
        :this(source.Plan,source.ActorModel,source.ItemGeometry,source.SampleAt,source.EnsureCurrent,service,token){}
    public MixedCutscenePreviewWindow(CinematicMixedPreviewGroupSession source,AssetViewportService service,CancellationToken token=default)
        :this(source.Plan,source.ActorModel,source.ItemGeometries,source.SampleAt,source.EnsureCurrent,service,token,secondModel:source.SecondActorModel)
    {
        if(!source.Plan.TimingOnly)EnableStoredView(source.GetStoredLayoutAsync);
        if(source.HasSceneObjectCandidates)EnableSceneObjects(source.OpenSceneObjectsAsync);
    }
    // The existing actor tile supports the same detached load/upload overrides.
    public MixedCutscenePreviewWindow(CinematicMixedPreviewPlan plan,RenderAssetSnapshot actorModel,GeometryAsset itemGeometry,
        Func<double,CancellationToken,CinematicMixedPreviewFrame> sample,Action ensureCurrent,AssetViewportService? service,CancellationToken token=default,
        Func<CancellationToken,Task>? loadOverride=null,Func<ViewportPoseFrame,CancellationToken,Task<bool>>? uploadOverride=null)
        :this(plan,AsGroup(plan),actorModel,[itemGeometry],sample,ensureCurrent,service,token,loadOverride,uploadOverride,null){}

    private static CinematicMixedPreviewGroupPlan AsGroup(CinematicMixedPreviewPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new(plan.Entry,plan.Actor,plan.ActorBinding,[new(plan.Item,plan.ItemLink)],plan.Start,plan.End);
    }

    internal MixedCutscenePreviewWindow(CinematicMixedPreviewGroupPlan plan,RenderAssetSnapshot actorModel,IReadOnlyList<GeometryAsset> itemGeometries,
        Func<double,CancellationToken,CinematicMixedPreviewGroupFrame> sample,Action ensureCurrent,AssetViewportService? service,CancellationToken token=default,
        Func<CancellationToken,Task>? loadOverride=null,Func<ViewportPoseFrame,CancellationToken,Task<bool>>? uploadOverride=null,
        RenderAssetSnapshot? secondModel=null)
        :this(null,plan,actorModel,itemGeometries,sample,ensureCurrent,service,token,loadOverride,uploadOverride,secondModel){}

    private MixedCutscenePreviewWindow(CinematicMixedPreviewPlan? pair,CinematicMixedPreviewGroupPlan plan,
        RenderAssetSnapshot actorModel,IReadOnlyList<GeometryAsset> itemGeometries,Func<double,CancellationToken,IDisposable> sample,
        Action ensureCurrent,AssetViewportService? service,CancellationToken token,
        Func<CancellationToken,Task>? loadOverride,Func<ViewportPoseFrame,CancellationToken,Task<bool>>? uploadOverride,
        RenderAssetSnapshot? secondModel)
    {
        ArgumentNullException.ThrowIfNull(plan);ArgumentNullException.ThrowIfNull(actorModel);ArgumentNullException.ThrowIfNull(itemGeometries);
        ArgumentNullException.ThrowIfNull(sample);ArgumentNullException.ThrowIfNull(ensureCurrent);
        token.ThrowIfCancellationRequested();
        if(!double.IsFinite(plan.Start)||!double.IsFinite(plan.End)||plan.End<=plan.Start||!double.IsFinite(plan.End-plan.Start)||
            (plan.SecondActor==null)!=(secondModel==null)||secondModel!=null&&
                (secondModel.Revision!=plan.Entry.Revision||!ReferenceEquals(secondModel.MemoryBudget,actorModel.MemoryBudget))||
            actorModel.Revision!=plan.Entry.Revision||plan.Items.Count is <1 or >CinematicMixedPreviewPlanner.MaximumGroupItems||
            itemGeometries.Count!=plan.Items.Count||itemGeometries.Any(g=>g is null||g.Primitives.Count is <1 or >8192)||
            service is null&&(loadOverride is null||uploadOverride is null))throw new ArgumentException("Invalid mixed preview source.");
        this.pair=pair;
        items=plan.Items.Select(item=>new ItemTile(item)).ToArray();
        this.plan=plan;this.sample=sample;this.ensureCurrent=ensureCurrent;displayedTime=plan.Start;
        if(service is not null)actorView.SetService(service);
        if(secondModel!=null)
        {
            secondView=new AssetViewport();
            if(service!=null)secondView.SetService(service);
            secondUpload=uploadOverride??((pose,ct)=>secondView.UpdatePoseAsync(pose,ct));
        }
        load=async ct=>
        {
            if(loadOverride!=null)await loadOverride(ct);
            else await actorView.LoadSnapshotAsync(actorModel,ct);
            if(secondModel!=null)
            {
                ct.ThrowIfCancellationRequested();
                if(loadOverride!=null)await loadOverride(ct);
                else await secondView!.LoadSnapshotAsync(secondModel,ct);
            }
        };
        upload=uploadOverride??((pose,ct)=>actorView.UpdatePoseAsync(pose,ct));
        Title=$"{(secondView==null?"Actor":"Two characters")} + {(items.Length==1?"item":items.Length+" items")} preview - {plan.Entry.DisplayName}";
        Width=items.Length==1?1080:1160;Height=items.Length==1?700:760;MinWidth=650;MinHeight=secondView!=null&&items.Length==3?680:items.Length==1?460:560;
        WindowStartupLocation=WindowStartupLocation.CenterOwner;ThemePalette.ApplyWindow(this);
        var root=new DockPanel{Margin=new Thickness(12)};root.SetResourceReference(Panel.BackgroundProperty,"WindowBackground");Content=root;
        var head=new StackPanel{Margin=new Thickness(0,0,0,9)};DockPanel.SetDock(head,Dock.Top);root.Children.Add(head);
        head.Children.Add(new TextBlock{Text=plan.Entry.DisplayName,FontSize=21,FontWeight=FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis});
        viewDescription=new TextBlock{Text=plan.TimingOnly?
            $"Timing only · [{plan.Start:0.###}, {plan.End:0.###}) s. The character plays in place. The item uses its own stored motion and camera. No shared position or attachment is assumed.":
            SeparateDescription,TextWrapping=TextWrapping.Wrap};
        head.Children.Add(viewDescription);
        if(plan.SecondActor is {MaskActions.Count:>0})
            head.Children.Add(new TextBlock{Text="Second character · Separate head and body joint tracks. Facial scalar channels are not rendered.",
                TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,0)});
        if(plan.OmittedRoles.Count!=0)
        {
            coverage=new TextBlock{Text=$"{plan.CoverageLabel} · Showing only the verified roles.",
                FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,4,0,0)};
            head.Children.Add(coverage);
            string reasons="Omitted · "+string.Join(" · ",plan.OmittedRoles);
            omissions=new TextBlock{Text=reasons,ToolTip=reasons,TextTrimming=TextTrimming.CharacterEllipsis};
            head.Children.Add(omissions);
        }
        memory=actorModel.MemoryBudget;viewportService=service;
        var foot=new StackPanel{Margin=new Thickness(0,8,0,0)};DockPanel.SetDock(foot,Dock.Bottom);root.Children.Add(foot);
        play=new Button{Content="Play",Width=80,HorizontalAlignment=HorizontalAlignment.Left,IsEnabled=false};
        var controls=new WrapPanel();
        controls.Children.Add(play);controls.Children.Add(StoredView);controls.Children.Add(SceneObjectsView);
        controls.Children.Add(RestPose);foot.Children.Add(controls);
        slider=new Slider{Minimum=plan.Start,Maximum=plan.End,Value=plan.Start,IsEnabled=false,Margin=new Thickness(0,4,0,6)};
        System.Windows.Automation.AutomationProperties.SetName(slider,"Stored cutscene time (seconds)");foot.Children.Add(slider);
        status=new TextBlock{Text="Preparing exact source poses.",TextWrapping=TextWrapping.Wrap};foot.Children.Add(status);
        root.Children.Add(viewGrid);viewGrid.Children.Add(tiles);
        AddTile(actorView,Label(plan.Actor.ExactRow?.RoleName,"Character")+" (isolated, in place)");
        if(secondView!=null)AddTile(secondView,Label(plan.SecondActor!.Clock.ExactRow?.RoleName,"Second character")+" (isolated, in place)");
        var mat=new DiffuseMaterial(new SolidColorBrush(Color.FromRgb(155,185,205)));mat.Freeze();
        long bytes=itemGeometries.Sum(g=>checked(g.Primitives.Sum(p=>p.Positions.Count*72L+p.Indices.Count*8L)+65536));
        renderMemory=actorModel.MemoryBudget.Reserve(bytes,"mixed rigid WPF mesh data");
        try
        {
            for(int i=0;i<items.Length;i++)
            {
                var tile=items[i];var target=tile.Source.ItemLink.Target;
                bool fallback=target.Kind==Deviant.Formats.Narrative.MovieStoredObjectTargetKind.Fallback;
                string label=Label(tile.Source.Item.ExactRow?.RoleName,Label(target.StoredObjectLabel,"Rigid item"));
                AddTile(tile.View,items.Length==1
                    ? label+(fallback?" (stored fallback; isolated, geometry only)":" (isolated, geometry only)")
                    : $"Item {i+1} · {(fallback?"stored fallback · ":"")}{label}");
                var group=new Model3DGroup();group.Children.Add(new AmbientLight(Color.FromRgb(124,124,124)));
                group.Children.Add(new DirectionalLight(Color.FromRgb(245,245,245),new Vector3D(-1,-2,-1)));
                group.Children.Add(new DirectionalLight(Color.FromRgb(100,140,185),new Vector3D(1,0,1)));
                foreach(var part in itemGeometries[i].Primitives)
                {
                    token.ThrowIfCancellationRequested();
                    var mesh=new MeshGeometry3D{Positions=new Point3DCollection(part.Positions.Select(v=>new Point3D(v.X,v.Y,v.Z))),
                        TriangleIndices=new Int32Collection(part.Indices.Select(v=>checked((int)v)))};
                    if(part.Normals is {} normals)mesh.Normals=new Vector3DCollection(normals.Select(v=>new Vector3D(v.X,v.Y,v.Z)));
                    mesh.Freeze();var model=new GeometryModel3D(mesh,mat){BackMaterial=mat};
                    tile.Models.Add(part.Key,(part,model));group.Children.Add(model);
                }
                tile.View.Children.Add(new ModelVisual3D{Content=group});
                tile.View.SizeChanged+=(_,_)=>{if(!disposed)tile.Fit();};
            }
            ArrangeTiles(Width-24);
            tiles.SizeChanged+=(_,e)=>ArrangeTiles(e.NewSize.Width);
        }
        catch{renderMemory.Dispose();throw;}
        shieldText=new TextBlock{TextWrapping=TextWrapping.Wrap,TextAlignment=TextAlignment.Center,
            HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(20)};
        shield=new Border{Child=shieldText};shield.SetResourceReference(Border.BackgroundProperty,"WindowBackground");viewGrid.Children.Add(shield);
        Hide("Preparing preview tiles.");
        lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
        controller=new AnimationPlaybackController(Dispatcher,plan.End-plan.Start,UpdateAsync){Loop=false};
        play.Click+=(_,_)=>{if(disposed||LastFailure is not null)return;if(controller.IsPlaying)controller.Pause();else controller.Play();};
        slider.ValueChanged+=async(_,e)=>{if(refreshing||!slider.IsEnabled)return;try{await SeekAsync(e.NewValue);}catch(OperationCanceledException){}catch(Exception error){Fail(error);}};
        controller.Changed+=(_,_)=>{if(disposed)return;refreshing=true;try{if(!controller.FramePending)slider.Value=displayedTime;play.Content=controller.IsPlaying?"Pause":"Play";}finally{refreshing=false;}};
        controller.Failed+=(_,error)=>Fail(error);
        Loaded+=async(_,_)=>{try{await InitializeAsync();}catch(OperationCanceledException){}catch(Exception error){Fail(error);}};
        Closing+=(_,_)=>{if(!disposed){lifetime.Cancel();Hide("Preview closed.");}};
        closeRegistration=token.Register(()=>Dispatcher.BeginInvoke(()=>{if(!disposed){Hide("Preview closed.");if(IsVisible)Close();}}));
        void AddTile(UIElement view,string name)
        {
            var tile=new DockPanel{Margin=new Thickness(5)};
            tiles.Children.Add(tile);
            var label=new TextBlock{Text=name,ToolTip=name,FontSize=15,FontWeight=FontWeights.SemiBold,TextTrimming=TextTrimming.CharacterEllipsis,Margin=new Thickness(0,0,0,5)};
            System.Windows.Automation.AutomationProperties.SetName(view,name);
            DockPanel.SetDock(label,Dock.Top);tile.Children.Add(label);
            var b=new Border{Child=view,BorderThickness=new Thickness(1)};b.SetResourceReference(Border.BorderBrushProperty,"ControlBorder");tile.Children.Add(b);
        }
    }
    private void ArrangeTiles(double width)
    {
        int count=items.Length+plan.ActorCount;
        int columns=width>=count*310?count:count==5&&width>=930?3:2;
        if(tiles.ColumnDefinitions.Count==columns)return;
        tiles.ColumnDefinitions.Clear();tiles.RowDefinitions.Clear();
        for(int col=0;col<columns;col++)tiles.ColumnDefinitions.Add(new());
        int rows=(count+columns-1)/columns;
        for(int row=0;row<rows;row++)tiles.RowDefinitions.Add(new());
        bool spanActor=count==3&&rows==2&&secondView==null;
        for(int i=0;i<count;i++)
        {
            var tile=tiles.Children[i];
            Grid.SetColumn(tile,spanActor&&i>0?1:i%columns);
            Grid.SetRow(tile,spanActor&&i>0?i-1:i/columns);
            Grid.SetRowSpan(tile,spanActor&&i==0?2:1);
            Grid.SetColumnSpan(tile,i==count-1&&i%columns!=columns-1&&!spanActor?columns-i%columns:1);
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
            StoredView.IsEnabled=storedProvider!=null;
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
        // The superseded upload may still be draining under a retained image.
        Hide("Preparing preview tiles.");
        try{await controller.SeekAsync(elapsed);}
        catch(Exception error)when(error is not OperationCanceledException){Fail(error);throw;}
    }
    // Borrow the original frame until upload and the last source check complete. The
    // caller owns exactly one disposable even when identity or ordering is rejected.
    private readonly record struct FrameView(double TimelineSeconds,float ActorSourceSeconds,
        ModelAnimationFrame ActorPose,IReadOnlyList<CinematicMixedItemFrame> Items,CinematicMixedActorFrame? Second=null);
    private FrameView Inspect(IDisposable receipt)=>receipt switch
    {
        CinematicMixedPreviewFrame p when pair!=null&&ReferenceEquals(p.Plan,pair)=>
            new(p.TimelineSeconds,p.ActorSourceSeconds,p.ActorPose,[new(items[0].Source,p.ItemSourceSeconds,p.ItemPrimitiveTransforms)]),
        CinematicMixedPreviewGroupFrame g when pair==null&&ReferenceEquals(g.Plan,plan)=>
            new(g.TimelineSeconds,g.ActorSourceSeconds,g.ActorPose,g.Items,g.SecondActor),
        _=>throw new InvalidOperationException("Mixed frame source changed.")
    };

    private async Task UpdateAsync(double elapsed,bool _,CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token);var ct=linked.Token;
        // The controller serializes frames. Preserve an explicit absolute seek exactly,
        // even when subtract/add on its relative clock would round to another stored time.
        var request=controller.FramePending?explicitSeek:null;
        bool explicitRequest=request is {} requested&&requested.Elapsed==elapsed;
        double at=explicitRequest?request!.Value.Absolute:ToAbsolute(elapsed);
        ct.ThrowIfCancellationRequested();
        if(StoredView.IsChecked!=true||SceneObjectsView.IsChecked!=true)
        {
            Materials?.Available(false);
            if(Materials?.View!=null)await Materials.ReleaseAsync();
            ReleaseSceneObjects();
        }
        if(at==plan.End){displayedTime=at;Hide("End of the common interval. All source poses stop at this exclusive boundary.");status.Text=$"Stored time {at:0.###} s (end).";return;}
        // Normal playback can retain the last complete group and its timestamp while
        // preparing immutable data. An explicit seek still clears the visual receipt.
        if(explicitRequest||!controller.IsPlaying)Hide("Preparing preview tiles.");
        using var preparation=AssetLoadDiagnostics.Measure("MixedPosePreparation");
        using var receipt=await Task.Run(()=>sample(at,ct),ct);
        ct.ThrowIfCancellationRequested();
        var frame=Inspect(receipt);
        if(frame.TimelineSeconds!=at||frame.ActorPose.Revision!=plan.Entry.Revision||frame.ActorPose.Primitives.Count==0||
            !float.IsFinite(frame.ActorSourceSeconds)||frame.ActorSourceSeconds<0||frame.Items.Count!=items.Length)
            throw new InvalidOperationException("Mixed frame source changed.");
        if(!ReferenceEquals(frame.Second?.Plan,plan.SecondActor)||frame.Second is {} companion&&
            (!float.IsFinite(companion.SourceSeconds)||companion.SourceSeconds<0||
             companion.Pose.Revision!=plan.Entry.Revision||companion.Pose.Primitives.Count==0||
             ReferenceEquals(companion.Pose,frame.ActorPose)))
            throw new InvalidOperationException("Second character source changed.");
        var activeMask=plan.SecondActor?.ActiveMask(at);
        if((activeMask==null)!=(frame.Second?.Mask==null)||frame.Second?.Mask is {} detail&&
            (activeMask is not {} selectedMask||selectedMask.ActionIndex!=detail.ActionIndex||selectedMask.ExactRow?.Clip!=detail.Clip||
             detail.PrimarySelectors<=0||!float.IsFinite(detail.SourceSeconds)||detail.SourceSeconds<0))
            throw new InvalidOperationException("The additional character's masked action changed.");
        var transforms=new List<(GeometryModel3D Model,MatrixTransform3D Transform)>();
        int changedItems=0;
        var clocks=new float[items.Length];
        for(int i=0;i<items.Length;i++)
        {
            var item=frame.Items[i];var tile=items[i];
            if(!ReferenceEquals(item.Plan,tile.Source)||!float.IsFinite(item.SourceSeconds)||item.SourceSeconds<0||
                item.PrimitiveTransforms.Count!=tile.Models.Count)throw new InvalidOperationException("Mixed item source changed.");
            clocks[i]=item.SourceSeconds;
            foreach(var (key,part) in tile.Models)
            {
                ct.ThrowIfCancellationRequested();
                if(!item.PrimitiveTransforms.TryGetValue(key,out var m)||!Valid(m))
                    throw new InvalidOperationException("Mixed item primitive unavailable.");
                var transform=new MatrixTransform3D(new Matrix3D(m.M11,m.M12,m.M13,m.M14,m.M21,m.M22,m.M23,m.M24,m.M31,m.M32,m.M33,m.M34,m.M41,m.M42,m.M43,m.M44));
                if(!tile.HasBounds||part.Model.Transform.Value!=transform.Value)changedItems|=1<<i;
                transform.Freeze();transforms.Add((part.Model,transform));
            }

        }
        var published=Array.AsReadOnly(clocks);
        string itemTimes=items.Length==1?$"Item source {clocks[0]:0.###} s":
            string.Join(" | ",clocks.Select((time,i)=>$"Item {i+1} source {time:0.###} s"));
        string actorTimes=frame.Second is {} second?$"Characters {frame.ActorSourceSeconds:0.###} s / {second.SourceSeconds:0.###} s":
            $"Character source {frame.ActorSourceSeconds:0.###} s";
        if(frame.Second?.Mask is {} face)actorTimes+=$" | Head track {face.SourceSeconds:0.###} s";
        string message=$"Stored time {at:0.###} s | {actorTimes} | {itemTimes}";
        preparation?.Dispose();
        ct.ThrowIfCancellationRequested();
        if(StoredView.IsChecked==true&&receipt is CinematicMixedPreviewGroupFrame group)
        {
            if(await PresentStoredAsync(group,ct))
            {
                displayedTime=at;PublishedTimelineSeconds=at;PublishedActorSeconds=frame.ActorSourceSeconds;PublishedSecondActorSeconds=frame.Second?.SourceSeconds;
                PublishedItemSourceSeconds=published;status.Text=message;HasPublished=true;
                shield.Visibility=Visibility.Collapsed;return;
            }
        }
        // Prepare bounds from this exact pose. Keep the last complete fit on
        // each tile until both actor uploads and the final source check succeed.
        var bounds=changedItems==0?null:new GeometryBounds?[items.Length];
        if(bounds!=null)for(int i=0;i<items.Length;i++)
            if((changedItems&(1<<i))!=0)bounds[i]=ItemBounds(items[i],frame.Items[i].PrimitiveTransforms,ct);
        if(storedCanvas!=null)
        {
            Hide("Restoring separate views.");
            ReleaseStoredView();
        }
        // The live actor mutates before its render receipt. During ordinary
        // playback, retain a real copy of its previous rendered output while
        // every item stays at its old transform. If capture cannot be admitted,
        // use the opaque shield instead of showing mixed poses.
        using var commitTiming=AssetLoadDiagnostics.Measure("MixedPoseShieldedCommit");
        using var retained=!explicitRequest&&controller.IsPlaying&&!PublicationBlank&&PublishedTimelineSeconds is not null
            ? RetainPreviousPresentation(actorView)
            : null;
        using var retainedSecond=retained!=null&&secondView!=null?RetainPreviousPresentation(secondView):null;
        if(retained==null||secondView!=null&&retainedSecond==null)Hide("Preparing preview tiles.");
        try
        {
            if(!await upload(new(frame.ActorPose.Revision,++serial,frame.ActorPose.Primitives),ct)||actorView.LastRenderException is not null)
                throw new InvalidOperationException("Actor pose upload was unavailable.");
            ct.ThrowIfCancellationRequested();
            if(frame.Second is {} next&&(!await secondUpload!(new(next.Pose.Revision,++serial,next.Pose.Primitives),ct)||
                secondView!.LastRenderException!=null))throw new InvalidOperationException("Second character pose upload was unavailable.");
            await Task.Run(()=>{ct.ThrowIfCancellationRequested();ensureCurrent();},ct);
            ct.ThrowIfCancellationRequested();
            // Follow the admitted skinned pose rather than the original model's bind bounds.
            // The retained actor image remains in place until this whole group is published;
            // an explicit user camera edit still overrides the optional automatic framing.
            actorView.FrameIsolatedPose(frame.ActorPose.Primitives,mixed:true);
            if(frame.Second!=null)secondView!.FrameIsolatedPose(frame.Second.Pose.Primitives,mixed:true);
            // Single dispatcher commit. No awaits or cancellation points between tiles.
            if(bounds!=null)for(int i=0;i<items.Length;i++)if(bounds[i] is {} box)items[i].Fit(box);
            foreach(var (model,transform) in transforms)model.Transform=transform;
            displayedTime=at;PublishedTimelineSeconds=at;PublishedActorSeconds=frame.ActorSourceSeconds;PublishedSecondActorSeconds=frame.Second?.SourceSeconds;
            PublishedItemSourceSeconds=published;status.Text=message;
            HasPublished=true;shield.Visibility=Visibility.Collapsed;
        }
        catch
        {
            // Do not uncover a partially mutated renderer on fault, close,
            // or an explicit seek that superseded this upload.
            Hide("Preparing preview tiles.");
            throw;
        }
    }
    private IDisposable? RetainPreviousPresentation(AssetViewport view)
    {
        var started=System.Diagnostics.Stopwatch.GetTimestamp();
        retentionAttempts++;
        try
        {
            string refusal="override unavailable";
            var lease=RetainPresentationOverride is {} retain?retain():view.TryRetainPosePresentation(out refusal);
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
    private static bool Valid(Matrix4x4 m)=>m.M14==0&&m.M24==0&&m.M34==0&&m.M44==1&&
        float.IsFinite(m.M11)&&float.IsFinite(m.M12)&&float.IsFinite(m.M13)&&
        float.IsFinite(m.M21)&&float.IsFinite(m.M22)&&float.IsFinite(m.M23)&&
        float.IsFinite(m.M31)&&float.IsFinite(m.M32)&&float.IsFinite(m.M33)&&
        float.IsFinite(m.M41)&&float.IsFinite(m.M42)&&float.IsFinite(m.M43);

    private static GeometryBounds ItemBounds(ItemTile tile,IReadOnlyDictionary<string,Matrix4x4> transforms,CancellationToken ct)
    {
        var min=new Vector3(float.PositiveInfinity);var max=new Vector3(float.NegativeInfinity);
        foreach(var (key,part) in tile.Models)
        {
            ct.ThrowIfCancellationRequested();var m=transforms[key];int n=0;
            foreach(var vertex in part.Part.Positions)
            {
                if((++n&1023)==0)ct.ThrowIfCancellationRequested();
                var v=Vector3.Transform(vertex,m);min=Vector3.Min(min,v);max=Vector3.Max(max,v);
            }
        }
        if(!float.IsFinite(min.LengthSquared())||!float.IsFinite(max.LengthSquared()))
            throw new InvalidOperationException("Rigid tile framing unavailable.");
        return new(min,max);
    }
    private void Hide(string message)
    {
        shield.Visibility=Visibility.Visible;shieldText.Text=message;status.Text="";
        PublishedTimelineSeconds=null;PublishedActorSeconds=null;PublishedSecondActorSeconds=null;PublishedItemSourceSeconds=[];
    }
    private void Fail(Exception error)
    {
        if(disposed||lifetime.IsCancellationRequested)return;
        controller.Pause();LastFailure=error.Message;Hide("Mixed preview unavailable.");status.Text=error.Message;
        if(Materials!=null)Materials.Toggle.IsEnabled=false;
        RestPose.IsEnabled=SceneObjectsView.IsEnabled=StoredView.IsEnabled=play.IsEnabled=slider.IsEnabled=false;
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
            if(Materials!=null)await Materials.ReleaseAsync();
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
            ReleaseSceneObjects();
            ReleaseStoredView();
            try
            {
                try{await actorView.DisposeAsync();}
                finally{if(secondView!=null)await secondView.DisposeAsync();}
            }
            finally{renderMemory.Dispose();closeRegistration.Dispose();lifetime.Dispose();}
        }
    }
}

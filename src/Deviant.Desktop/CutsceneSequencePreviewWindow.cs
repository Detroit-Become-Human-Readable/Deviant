using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using SharedMotionSpan=Deviant.Browser.CinematicSequenceSession.SharedMotionSpan;

namespace Deviant.Desktop;

/// <summary>Separately framed, isolated actor tiles. Never composes scene placement.</summary>
public sealed class CutsceneSequencePreviewWindow : Window,IAsyncDisposable
{
    private readonly ICutscenePreviewSource sequence;
    private readonly CinematicSequenceSession? coverageSession;
    private readonly IReadOnlyList<CutscenePreviewActor> actors;
    private readonly AssetViewport[] viewports;
    private readonly Func<int,RenderAssetSnapshot,CancellationToken,Task> load;
    private readonly Func<int,ViewportPoseFrame,CancellationToken,Task<bool>> upload;
    private readonly CancellationTokenSource lifetime;
    private readonly CancellationTokenRegistration closeRegistration;
    private readonly AnimationPlaybackController controller;
    private readonly Slider slider;
    private readonly Button play,checkCoverage;
    private readonly ComboBox sharedMotion;
    private sealed record MotionChoice(string Label,SharedMotionSpan? Span);
    private SharedMotionSpan? loop;
    private bool changingMotion;
    public ComboBox SharedMotionPicker=>sharedMotion;
    public Button PlaybackButton=>play;
    private readonly CheckBox experimental,storedRoot;
    private readonly CheckBox sharedRig;
    private readonly CheckBox solidActors;
    private readonly CheckBox nativeMaterials;
    private readonly Button levelView;
    private readonly CheckBox storedShot;
    private readonly TextBlock shotStatus;
    private CinematicTimelinePreview.StoredFrame? publishedShotFrame;
    private CinematicPreviewFraming? framing;
    private readonly TextBlock materialStatus;
    private readonly Border materialHost;
    private CinematicMaterialScene? materialScene;
    private AssetViewport? materialView;
    private string? materialRefusal;
    private bool materialReady;
    public CheckBox NativeMaterialsCheckBox=>nativeMaterials;
    public string MaterialStatus=>materialStatus.Text;
    private readonly AssetViewportService? viewportService;
    private CinematicMeshFrame? sharedMeshes;
    public CheckBox SolidActorsCheckBox=>solidActors;
    public int PublishedMeshVertices=>pending?0:sharedMeshes?.VertexCount??0;
    private readonly CinematicRigCanvas rigCanvas;
    private readonly ICinematicRigLayoutSource? rigSource;
    private readonly TextBlock descriptionText;
    private readonly string isolatedDescription;
    private bool rigRequested;
    public CheckBox SharedRigCheckBox=>sharedRig;
    public CinematicRigLayout? PublishedRigLayout {get;private set;}
    private bool experimentalEnabled;
    private readonly TextBlock coverageStatus;
    private CancellationTokenSource? coverageCancellation;
    private Task? coverageTask;
    private bool sourceInvalid;
    private readonly Border shield;
    private readonly Grid coverage;
    private int shownAlternateCount;
    private readonly Border[] tileShields;
    private readonly TextBlock[] tileReasons;
    private readonly TextBlock status,shieldText,camera;
    private bool refreshing,initializing,disposed,pending=true;
    private ulong serial;
    private int isolatedRetainAttempts,isolatedRetainSuccesses;
    private readonly Dictionary<string,int> isolatedRetentionRefusals=new(StringComparer.Ordinal);
    private Task? initialization;
    public bool PublicationPending=>pending;
    internal Func<int,IDisposable?>? RetainIsolatedPresentationOverride {get;set;}
    public Button CoverageCheckButton=>checkCoverage;
    public CheckBox ExperimentalOverlapCheckBox=>experimental;
    public CheckBox StoredRootMotionCheckBox=>storedRoot;
    public IReadOnlyList<ResourceIdentity?> PublishedRootMotionSources {get;private set;}=[];
    public IReadOnlyList<string?> PublishedRootMotionRefusals {get;private set;}=[];
    public Task SetStoredRootMotionAsync(bool enabled)
    {
        if(disposed||sourceInvalid||CoverageCheckActive||!storedRoot.IsEnabled)
            throw new InvalidOperationException("Stored root motion preview unavailable.");
        controller.Pause();
        controller.InPlace=!enabled;
        if(storedRoot.IsChecked!=enabled)storedRoot.IsChecked=enabled;
        return SeekAsync(controller.Position);
    }
    public IReadOnlyList<IReadOnlyList<NativeAnimationRigBinding.ExperimentalSourceReceipt>?> PublishedExperimentalSources {get;private set;}=[];
    public Task SetExperimentalOverlapAsync(bool enabled)
    {
        if(disposed||sourceInvalid||CoverageCheckActive||!sequence.HasExperimentalOverlapCandidate)throw new InvalidOperationException("Experimental overlap preview unavailable.");
        experimentalEnabled=enabled;controller.Pause();if(experimental.IsChecked!=enabled)experimental.IsChecked=enabled;
        return controller.SeekAsync(controller.Position);
    }
    public Task? CoverageCheckTask=>coverageTask;
    public bool CoverageCheckActive=>coverageCancellation is not null;
    public string CoverageCheckStatus=>coverageStatus.Text;
    public CinematicSequenceSession.CoverageCheckProgress? CoverageProgress {get;private set;}
    public CinematicSequenceSession.CoverageCheckResult? LastCoverageCheck {get;private set;}
    public bool ActorTilesBlank=>Enumerable.Range(0,viewports.Length).All(TileIsBlank);
    public bool TileIsBlank(int index)=>shield.Visibility==Visibility.Visible||tileShields[index].Visibility==Visibility.Visible;
    public double? PublishedTimelineSeconds {get;private set;}
    public IReadOnlyList<float> PublishedSourceSeconds {get;private set;}=[];
    public IReadOnlyList<float?> PublishedActorSlots {get;private set;}=[];
    public IReadOnlyList<ResourceIdentity?> PublishedActorClips {get;private set;}=[];
    public IReadOnlyList<int?> PublishedActorActions {get;private set;}=[];
    public IReadOnlyList<string?> PublishedUnavailableReasons {get;private set;}=[];
    public string? PublishedShot {get;private set;}
    public string? LastFailure {get;private set;}
    public ulong PublishedSequence {get;private set;}
    public CutsceneSequencePreviewWindow(CinematicSequenceSession sequence,AssetViewportService? service,CancellationToken token=default,
        Func<int,RenderAssetSnapshot,CancellationToken,Task>? loadOverride=null,Func<int,ViewportPoseFrame,CancellationToken,Task<bool>>? uploadOverride=null)
        :this((ICutscenePreviewSource)sequence,service,token,loadOverride,uploadOverride) { }

    public CutsceneSequencePreviewWindow(ICutscenePreviewSource sequence,AssetViewportService? service,CancellationToken token=default,
        Func<int,RenderAssetSnapshot,CancellationToken,Task>? loadOverride=null,Func<int,ViewportPoseFrame,CancellationToken,Task<bool>>? uploadOverride=null)
    {
        this.sequence=sequence??throw new ArgumentNullException(nameof(sequence));
        viewportService=service;
        coverageSession=sequence as CinematicSequenceSession;
        rigSource=sequence as ICinematicRigLayoutSource;
        actors=sequence.PreviewActors;
        if(actors.Count is <1 or >3)throw new ArgumentException("One to three qualified source actor sessions required.",nameof(sequence));
        viewports=Enumerable.Range(0,actors.Count).Select(_=>new AssetViewport()).ToArray();tileShields=new Border[viewports.Length];tileReasons=new TextBlock[viewports.Length];
        if(service is null&&(loadOverride is null||uploadOverride is null))throw new ArgumentNullException(nameof(service));
        lifetime=CancellationTokenSource.CreateLinkedTokenSource(token);
        load=loadOverride??((i,s,ct)=>viewports[i].LoadSnapshotAsync(s,ct));upload=uploadOverride??((i,p,ct)=>viewports[i].UpdatePoseAsync(p,ct));
        Title=$"Cutscene preview - {sequence.Name}";Width=actors.Count==1?900:actors.Count==3?1420:1150;Height=740;MinWidth=760;MinHeight=520;WindowStartupLocation=WindowStartupLocation.CenterOwner;ThemePalette.ApplyWindow(this);
        var root=new DockPanel{Margin=new Thickness(12)};root.SetResourceReference(Panel.BackgroundProperty,"WindowBackground");Content=root;
        var head=new StackPanel{Margin=new Thickness(0,0,0,8)};DockPanel.SetDock(head,Dock.Top);root.Children.Add(head);
        head.Children.Add(new TextBlock{Text=sequence.Name,FontSize=21,FontWeight=FontWeights.SemiBold});
        string description=actors.Count>1
            ?$"{actors.Count} qualified character roles in one common interval ({sequence.Start:0.###}–{sequence.End:0.###} s). Separately framed source models, not scene placement or full cutscene playback."
            :"One isolated actor. "+(sequence.OmittedStoredRoles>0?$"{sequence.OmittedStoredRoles} other animation {(sequence.OmittedStoredRoles==1?"role":"roles")} omitted. ":"")+
             (sequence.HasExperimentalOverlapCandidate?"Overlapping stored actions remain blank in strict preview; enable the optional joint-only preview to check them."
                :"Clips follow the stored action times. Gaps and unverified poses stay blank. Scene placement is unavailable.");
        isolatedDescription=description;
        descriptionText=new TextBlock{Text=description,TextWrapping=TextWrapping.Wrap};
        head.Children.Add(descriptionText);
        var footer=new StackPanel{Margin=new Thickness(0,8,0,0)};DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);
        var actions=new WrapPanel();footer.Children.Add(actions);
        play=new Button{Content="Play",Width=78,IsEnabled=false,HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,0,8,0)};actions.Children.Add(play);
        checkCoverage=new Button{Content="Check animation coverage",Width=203,IsEnabled=false,HorizontalAlignment=HorizontalAlignment.Left,ToolTip="Validate exact stored motions for selected actors (bounded and cancellable)."};actions.Children.Add(checkCoverage);
        sharedMotion=new ComboBox{IsEnabled=false,DisplayMemberPath=nameof(MotionChoice.Label),Width=254,Margin=new Thickness(8,0,0,0),
            Visibility=sequence.InitialSharedMotion is null?Visibility.Collapsed:Visibility.Visible,
            ToolTip="Select an interval to jump to its start and loop all actors together. Check animation coverage to find more intervals. Seeking outside returns to the full timeline."};
        System.Windows.Automation.AutomationProperties.SetName(sharedMotion,"Synchronized playback range");
        actions.Children.Add(sharedMotion);
        levelView=new Button{Content="Level and fit",Margin=new Thickness(8,0,0,0),Visibility=Visibility.Collapsed,
            ToolTip="Reset the preview camera and follow the whole group. Orbit or zoom to adjust the view manually."};
        actions.Children.Add(levelView);
        storedShot=new CheckBox{Content="Stored camera (nominal)",Margin=new Thickness(10,0,0,0),
            VerticalAlignment=VerticalAlignment.Center,IsEnabled=false,Visibility=Visibility.Collapsed,
            ToolTip="Follow one absolute primary shot in script space. Unsupported shots return to level framing. Orbit or zoom to leave camera playback."};
        actions.Children.Add(storedShot);
        var options=new WrapPanel();footer.Children.Add(options);
        experimental=new CheckBox{Content="Experimental joint-only overlap preview",Visibility=sequence.HasExperimentalOverlapCandidate?Visibility.Visible:Visibility.Collapsed,IsChecked=false,IsEnabled=false,Margin=new Thickness(0,4,16,4),ToolTip="Offline reference-local approximation; independent scalar values, native layer blending and world placement are not rendered."};options.Children.Add(experimental);
        storedRoot=new CheckBox{Content="Show stored root motion (isolated)",IsChecked=false,IsEnabled=false,Margin=new Thickness(0,4,0,4),
            ToolTip="Apply each clip’s stored root transform within its own tile. Actors without a verified root track or complete skinning stay in place. Scene placement is unavailable."};
        options.Children.Add(storedRoot);
        sharedRig=new CheckBox{Content="Shared rig view",IsEnabled=false,Margin=new Thickness(16,4,0,4),
            Visibility=rigSource!=null&&actors.Count>1&&sequence.HasStoredClock?Visibility.Visible:Visibility.Collapsed,
            ToolTip="Compare stored absolute roots or relative motion around one literal script address. Runtime attachments are unsupported."};
        options.Children.Add(sharedRig);
        solidActors=new CheckBox{Content="Show actor meshes",Visibility=Visibility.Collapsed,Margin=new Thickness(12,4,0,4),
            ToolTip="Show the loaded skinned meshes in actor colors at the estimated script positions."};
        options.Children.Add(solidActors);
        nativeMaterials=new CheckBox{Content="Preview materials",Visibility=Visibility.Collapsed,Margin=new Thickness(12,4,0,4),
            ToolTip="Reuse native material graphs and preview textures from the loaded actors. Unsupported parts may appear neutral or use a diagnostic color."};
        options.Children.Add(nativeMaterials);
        materialStatus=new TextBlock{TextWrapping=TextWrapping.Wrap,Visibility=Visibility.Collapsed,Margin=new Thickness(0,2,0,4)};
        System.Windows.Automation.AutomationProperties.SetLiveSetting(materialStatus,System.Windows.Automation.AutomationLiveSetting.Polite);
        experimental.Checked+=ExperimentalChanged;experimental.Unchecked+=ExperimentalChanged;
        async void ExperimentalChanged(object sender,RoutedEventArgs e){if(experimentalEnabled==(experimental.IsChecked==true))return;try{await SetExperimentalOverlapAsync(experimental.IsChecked==true);}catch(OperationCanceledException){}catch(Exception error){ShowFailure(error);}}
        slider=new Slider{Maximum=sequence.KnownDuration,Minimum=0,IsEnabled=false};footer.Children.Add(slider);
        coverage=new Grid{Height=7,Margin=new Thickness(0,0,0,4)};coverage.SetResourceReference(Panel.BackgroundProperty,"ControlBackground");
        if(coverageSession is null)checkCoverage.Visibility=coverage.Visibility=Visibility.Collapsed;
        RefreshCoverage();footer.Children.Add(coverage);
        // Marker and camera text can change on every frame. Keep the transport and viewport fixed.
        var details=new StackPanel();
        var detailScroll=new ScrollViewer{Content=details,Height=112,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
        System.Windows.Automation.AutomationProperties.SetName(detailScroll,"Playback details");
        footer.Children.Add(detailScroll);
        shotStatus=new TextBlock{Visibility=Visibility.Collapsed,TextWrapping=TextWrapping.Wrap,FontWeight=FontWeights.SemiBold};
        details.Children.Add(shotStatus);
        status=new TextBlock{Text="Preparing exact actor poses…",TextWrapping=TextWrapping.Wrap};details.Children.Add(status);
        details.Children.Add(materialStatus);
        coverageStatus=new TextBlock{TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,4)};details.Children.Add(coverageStatus);
        details.Children.Add(new TextBlock{Text=(sequence.HasStoredClock?$"Known stored clock {sequence.KnownStart:0.###}-{sequence.KnownEnd:0.###} s"+(sequence.UnspecifiedEnds>0?$"; {sequence.UnspecifiedEnds} stored action end(s) unspecified.":"."):"Stored clock extent unavailable; showing verified overlap only.")+(coverageSession is null?"":" Solid: all displayed roles. Light: partial roles. Unshaded: not yet qualified or unresolved. Exact clips load on demand; no inferred blends."),TextWrapping=TextWrapping.Wrap,Margin=new Thickness(0,0,0,4)});
        camera=new TextBlock{TextWrapping=TextWrapping.Wrap};details.Children.Add(new Expander{Header="Stored camera values",IsExpanded=false,Content=camera});
        var grid=new Grid();for(int i=0;i<viewports.Length;i++)grid.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)});root.Children.Add(grid);
        for(int i=0;i<viewports.Length;i++)
        {
            if(service is not null)viewports[i].SetService(service);
            var tile=new DockPanel{Margin=new Thickness(i==0?0:5,0,i==viewports.Length-1?0:5,0)};Grid.SetColumn(tile,i);grid.Children.Add(tile);
            var label=new TextBlock{Text=actors[i].Label+" (isolated)",FontSize=16,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,5)};DockPanel.SetDock(label,Dock.Top);tile.Children.Add(label);var tileGrid=new Grid();tileGrid.Children.Add(viewports[i]);
            tileReasons[i]=new TextBlock{TextWrapping=TextWrapping.Wrap,TextAlignment=TextAlignment.Center,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(24)};
            tileShields[i]=new Border{Child=tileReasons[i],Visibility=Visibility.Visible};tileShields[i].SetResourceReference(Border.BackgroundProperty,"WindowBackground");tileGrid.Children.Add(tileShields[i]);tile.Children.Add(tileGrid);
        }
        rigCanvas=new CinematicRigCanvas(actors.Select(a=>a.Label)){Visibility=Visibility.Collapsed};
        storedShot.Checked+=(_,_)=>ApplyCamera();
        storedShot.Unchecked+=(_,_)=>ApplyCamera();
        rigCanvas.ManualViewRequested+=()=>storedShot.IsChecked=false;
        levelView.Click+=(_,_)=>{
            rigCanvas.ResetView();
            if(materialView is {} view)framing?.Reset(view);
        };
        Grid.SetColumnSpan(rigCanvas,viewports.Length);grid.Children.Add(rigCanvas);
        materialHost=new Border{Visibility=Visibility.Collapsed};Grid.SetColumnSpan(materialHost,viewports.Length);grid.Children.Add(materialHost);
        shieldText=new TextBlock{Text="Preparing actor frames…",HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};
        shield=new Border{Child=shieldText,Visibility=Visibility.Visible};shield.SetResourceReference(Border.BackgroundProperty,"WindowBackground");Grid.SetColumnSpan(shield,viewports.Length);grid.Children.Add(shield);
        controller=new AnimationPlaybackController(Dispatcher,sequence.KnownDuration,UpdateFrameAsync){Loop=false};
        sharedRig.Checked+=RigChanged;sharedRig.Unchecked+=RigChanged;
        solidActors.Checked+=RigChanged;solidActors.Unchecked+=RigChanged;
        nativeMaterials.Checked+=RigChanged;nativeMaterials.Unchecked+=RigChanged;
        async void RigChanged(object sender,RoutedEventArgs e)
        {
            if(disposed||sourceInvalid||CoverageCheckActive||rigSource is null)return;
            controller.Pause();
            bool enabled=sharedRig.IsChecked==true;
            levelView.Visibility=enabled?Visibility.Visible:Visibility.Collapsed;
            storedShot.Visibility=shotStatus.Visibility=levelView.Visibility;
            if(!enabled)storedShot.IsChecked=false;
            materialRefusal=null;
            solidActors.Visibility=enabled?Visibility.Visible:Visibility.Collapsed;
            nativeMaterials.Visibility=enabled&&solidActors.IsChecked==true?Visibility.Visible:Visibility.Collapsed;
            bool textured=nativeMaterials.Visibility==Visibility.Visible&&nativeMaterials.IsChecked==true;
            materialStatus.Visibility=textured?Visibility.Visible:Visibility.Collapsed;
            materialStatus.Text=textured?"Checking loaded material bindings…":"";
            descriptionText.Text=enabled
                ?textured?"Stored mesh estimate · Preview textures. In-game lighting, placement and camera are unverified."
                :(solidActors.IsChecked==true?"Stored mesh estimate":"Stored rig estimate")+
                 " · The rings mark actor roots. In-game placement and camera are unverified."
                :isolatedDescription;
            experimental.IsEnabled=storedRoot.IsEnabled=!enabled;
            try{await SeekAsync(controller.Position);}
            catch(OperationCanceledException){}
            catch(Exception error){ShowFailure(error);}
        }
        SetMotionChoices(sequence.InitialSharedMotion is {} initial?[initial]:[]);
        sharedMotion.SelectionChanged+=async(_,_)=>{
            if(changingMotion||!sharedMotion.IsEnabled||disposed||sourceInvalid||CoverageCheckActive)return;
            var choice=(sharedMotion.SelectedItem as MotionChoice)?.Span;
            try
            {
                loop=choice;
                var range=choice is null?null:choice with{Start=choice.Start-sequence.KnownStart,End=choice.End-sequence.KnownStart};
                await controller.ChangePlaybackRangeAsync(range is null?null:range.Wrap,range?.Start);
            }
            catch(OperationCanceledException){}
            catch(Exception error){ShowFailure(error);}
        };
        storedRoot.Checked+=StoredRootChanged;storedRoot.Unchecked+=StoredRootChanged;
        async void StoredRootChanged(object sender,RoutedEventArgs e)
        {
            bool enabled=storedRoot.IsChecked==true;
            if(controller.InPlace == !enabled)return;
            try{await SetStoredRootMotionAsync(enabled);}
            catch(OperationCanceledException){}
            catch(Exception error){ShowFailure(error);}
        }
        controller.Changed+=(_,_)=>{if(disposed)return;refreshing=true;try{if(!controller.FramePending)slider.Value=controller.PublishedPosition;play.Content=controller.IsPlaying?"Pause":"Play";}finally{refreshing=false;}};
        controller.Failed+=(_,error)=>ShowFailure(error);
        slider.ValueChanged+=async(_,e)=>{if(refreshing||!slider.IsEnabled)return;try{await SeekAsync(e.NewValue);}catch(OperationCanceledException){}catch(Exception error){ShowFailure(error);}};
        play.Click+=(_,_)=>{if(controller.IsPlaying)controller.Pause();else controller.Play();};
        checkCoverage.Click+=async(_,_)=>{if(coverageCancellation is {} active){active.Cancel();return;}if(disposed||sourceInvalid)return;coverageTask=RunCoverageCheckAsync();await coverageTask;};
        Loaded+=async(_,_)=>{try{await InitializeAsync();}catch(OperationCanceledException){}catch(Exception error){ShowFailure(error);}};
        Closing+=(_,_)=>{if(!disposed)lifetime.Cancel();};
        closeRegistration=token.Register(()=>Dispatcher.BeginInvoke(()=>{if(!disposed&&IsVisible)Close();}));
    }
    private void ClearMotionLoop()
    {
        changingMotion=true;
        try{loop=null;controller.LoopPosition=null;sharedMotion.SelectedIndex=0;}
        finally{changingMotion=false;}
    }
    private void SetMotionChoices(IReadOnlyList<SharedMotionSpan> spans)
    {
        ClearMotionLoop();
        changingMotion=true;
        try
        {
            var choices=new List<MotionChoice>{new("Full timeline",null)};
            foreach(var span in spans)
            {
                if(!double.IsFinite(span.Start)||!double.IsFinite(span.End)||span.Start<sequence.KnownStart||
                    span.End>sequence.KnownEnd||span.End<=span.Start||span.Start-sequence.KnownStart>=span.End-sequence.KnownStart||
                    actors.Count!=(span.Third is null?2:3))continue;
                choices.Add(new($"Loop {span.Start:0.###}–{span.End:0.###} s · {actors.Count} actors",span));
            }
            sharedMotion.ItemsSource=choices;sharedMotion.SelectedIndex=0;
            sharedMotion.Visibility=choices.Count>1?Visibility.Visible:Visibility.Collapsed;
        }
        finally{changingMotion=false;}
    }
    private void RefreshCoverage()
    {
        coverage.Children.Clear();coverage.ColumnDefinitions.Clear();if(sourceInvalid||coverageSession is null)return;
        var primary=coverageSession.RoleCoverage;var alternate=coverageSession.VerifiedAlternateCoverage;var checkedIntervals=LastCoverageCheck?.Intervals??[];
        var points=primary.SelectMany(s=>new[]{s.Start,s.End}).Concat(alternate.SelectMany(s=>new[]{s.Start,s.End})).Concat(checkedIntervals.SelectMany(s=>new[]{s.Start,s.End})).Append(sequence.KnownStart).Append(sequence.KnownEnd).Distinct().Order().ToArray();
        for(int n=0;n+1<points.Length;n++)
        {
            double at=points[n],width=points[n+1]-at;if(width<=0)continue;
            var initial=primary.FirstOrDefault(s=>s.Start<=at&&at<s.End);var active=new bool[viewports.Length];
            if(initial is not null){active[0]=initial.FirstAction is not null;if(active.Length>=2)active[1]=initial.SecondAction is not null;if(active.Length==3)active[2]=initial.ThirdAction is not null;}
            foreach(var s in alternate.Where(s=>s.Start<=at&&at<s.End))active[s.ActorIndex]=true;
            if(checkedIntervals.FirstOrDefault(s=>s.Start<=at&&at<s.End) is {} checkedSpan)for(int i=0;i<active.Length;i++)active[i]=checkedSpan.Verified[i];
            int verified=active.Count(a=>a),col=coverage.ColumnDefinitions.Count;coverage.ColumnDefinitions.Add(new(){Width=new GridLength(width,GridUnitType.Star)});
            if(verified>0){var shade=new Border{Opacity=verified==viewports.Length?1:.25+.5*verified/viewports.Length};shade.SetResourceReference(Border.BackgroundProperty,"AccentBrush");Grid.SetColumn(shade,col);coverage.Children.Add(shade);}
        }
        shownAlternateCount=coverageSession.VerifiedAlternateActionCount;
    }
    private async Task RunCoverageCheckAsync()
    {
        if(coverageSession is null)return;
        double restore=controller.Position;
        controller.Pause();SetMotionChoices(sequence.InitialSharedMotion is {} initial?[initial]:[]);sharedMotion.IsEnabled=false;
        using var own=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);coverageCancellation=own;
        nativeMaterials.IsEnabled=solidActors.IsEnabled=sharedRig.IsEnabled=play.IsEnabled=slider.IsEnabled=experimental.IsEnabled=storedRoot.IsEnabled=false;checkCoverage.Content="Cancel coverage check";
        LastCoverageCheck?.Dispose();LastCoverageCheck=null;CoverageProgress=null;coverageStatus.Text="Preparing selected actor coverage check.";RefreshCoverage();
        CinematicSequenceSession.CoverageCheckResult? pendingResult=null;
        try
        {
            // Cancel/settle any in-flight frame first; the checker then owns the same clock gate.
            await controller.SeekAsync(restore);lifetime.Token.ThrowIfCancellationRequested();
            pending=true;shield.Visibility=Visibility.Visible;shieldText.Text="Checking animation coverage.";
            ClearPublication();
            var progress=new Progress<CinematicSequenceSession.CoverageCheckProgress>(p=>{
                if(disposed||!ReferenceEquals(coverageCancellation,own))return;
                CoverageProgress=p;coverageStatus.Text=$"Checking animation coverage: {p.CheckedIntervals}/{p.TotalIntervals} intervals.";
            });
            pendingResult=await Task.Run(()=>coverageSession.CheckCoverageAsync(progress,own.Token));
            if(disposed||lifetime.IsCancellationRequested)return;
            coverageSession.EnsureCoverageSourceCurrent();
            // Restore the exact previously requested time even after a partial or cancelled check.
            await controller.SeekAsync(restore);
            coverageSession.EnsureCoverageSourceCurrent();
            LastCoverageCheck=pendingResult;pendingResult=null;CoverageProgress=new(LastCoverageCheck.CheckedIntervals,LastCoverageCheck.TotalIntervals);
            coverageStatus.Text=DescribeCoverage(LastCoverageCheck);RefreshCoverage();
            SetMotionChoices(CinematicSequenceSession.SharedMotion(LastCoverageCheck.Intervals,actors.Count));
        }
        catch(ArchiveException error)when(error.Code=="SourceChanged"){ShowFailure(error);}
        catch(OperationCanceledException)when(lifetime.IsCancellationRequested){}
        catch(Exception error)
        {
            if(disposed||lifetime.IsCancellationRequested)return;
            LastCoverageCheck?.Dispose();LastCoverageCheck=null;CoverageProgress=null;coverageStatus.Text="Coverage check unavailable: "+error.Message;
            try{await controller.SeekAsync(restore);}catch(OperationCanceledException)when(lifetime.IsCancellationRequested){}catch(Exception restoreError){ShowFailure(restoreError);}
        }
        finally
        {
            pendingResult?.Dispose();
            if(ReferenceEquals(coverageCancellation,own))coverageCancellation=null;
            if(!disposed&&!lifetime.IsCancellationRequested)
            {
                checkCoverage.Content="Check animation coverage";
                nativeMaterials.IsEnabled=solidActors.IsEnabled=sharedRig.IsEnabled=sharedMotion.IsEnabled=play.IsEnabled=slider.IsEnabled=checkCoverage.IsEnabled=!sourceInvalid;
                experimental.IsEnabled=storedRoot.IsEnabled=!sourceInvalid&&sharedRig.IsChecked!=true;
                ApplyCamera();
            }
        }
    }
    private static string DescribeCoverage(CinematicSequenceSession.CoverageCheckResult value)
    {
        string heading=value.Complete?"Coverage checked":$"Partial coverage check ({value.PartialReason??"Incomplete"})";
        return $"{heading}: {value.CheckedIntervals}/{value.TotalIntervals} intervals; {(value.Roles.Count==1?"strict source motion":"shared motion")} {value.VerifiedCommonSeconds:0.##}/{value.CandidateCommonSeconds:0.##} s of retained candidates. "+
            string.Join(" | ",value.Roles.Select(r=>$"{r.Label}: {r.VerifiedSeconds:0.##}/{r.CandidateSeconds:0.##} s verified"))+
            $". {value.RejectedSlots} rejected, {value.UnboundSlots} unbound, {value.UncheckedIntervals} unchecked. Isolated source poses, not scene placement.";
    }
    public Task InitializeAsync()=>initialization??=InitializeCoreAsync();
    private async Task InitializeCoreAsync()
    {
        initializing=true;
        try{for(int i=0;i<viewports.Length;i++)await load(i,actors[i].Model,lifetime.Token);await controller.SeekAsync(sequence.Start-sequence.KnownStart);lifetime.Token.ThrowIfCancellationRequested();sharedRig.IsEnabled=sharedMotion.IsEnabled=slider.IsEnabled=play.IsEnabled=experimental.IsEnabled=storedRoot.IsEnabled=true;checkCoverage.IsEnabled=coverageSession is not null;}
        finally{initializing=false;}
    }
    public async Task SeekAsync(double elapsed)
    {
        if(CoverageCheckActive)throw new InvalidOperationException("Animation coverage check is active.");
        if(sourceInvalid)throw new InvalidOperationException("Preview source changed; reopen the cutscene.");
        if(loop is {} span&&(elapsed<span.Start-sequence.KnownStart||elapsed>=span.End-sequence.KnownStart))ClearMotionLoop();
        try{await controller.SeekAsync(elapsed);}
        catch(ArchiveException error)when(error.Code=="SourceChanged"){ShowFailure(error);throw;}
    }
    private async Task ReleaseMaterialsAsync()
    {
        materialReady=false;materialHost.Visibility=Visibility.Collapsed;
        var view=materialView;materialView=null;
        framing=null;
        materialHost.Child=null;
        try{if(view!=null)await view.DisposeAsync();}
        finally{materialScene?.Dispose();materialScene=null;}
    }

    private async Task ShowMaterialsAsync(CinematicRigLayout layout,ICutscenePreviewFrame frame,ulong current,CancellationToken token)
    {
        if(viewportService==null)throw new System.IO.InvalidDataException("The native material renderer is unavailable.");
        if(materialScene?.AddressId!=layout.AddressId)
        {
            await ReleaseMaterialsAsync();
            token.ThrowIfCancellationRequested();
            materialScene=await Task.Run(()=>CinematicMaterialScene.Create(actors,layout,frame.Slots,token),token);
            token.ThrowIfCancellationRequested();
            var view=materialView=new AssetViewport{UseSelectionTint=false};
            view.SetService(viewportService);
            materialHost.Child=view;materialHost.Visibility=Visibility.Visible;
            await view.LoadSnapshotAsync(materialScene.Snapshot,token);
            var fit=framing=new CinematicPreviewFraming();
            view.SizeChanged+=(_,_)=>fit.Fit(view);
            void Manual()
            {
                if(!ReferenceEquals(materialView,view))return;
                storedShot.IsChecked=false;
                fit.TakeControl();
            }
            view.Viewport.PreviewMouseDown+=(_,_)=>Manual();
            view.Viewport.PreviewMouseWheel+=(_,_)=>Manual();
            view.Viewport.PreviewKeyDown+=(_,_)=>Manual();
            materialReady=true;
        }
        materialHost.Visibility=Visibility.Visible;
        var scene=materialScene;
        var viewport=materialView!;
        var pose=scene.Pose(layout,frame.Slots,current,token);
        if(!await viewport.UpdatePoseAsync(pose,token)||viewport.LastRenderException!=null)
            throw new System.IO.InvalidDataException("Material viewport could not accept the complete pose.");
        token.ThrowIfCancellationRequested();
        framing!.Present(viewport,pose);
        var issues=viewport.RendererIssues;
        materialStatus.Text=(layout.UsesAbsoluteOwners?"Stored absolute roots · ":"")+
            $"Native material inputs {scene.PreparedParts}/{scene.TotalParts} parts · {scene.ColorTextureParts} with color textures · {scene.TextureCount} preview maps"+
            (scene.PreparedParts<scene.TotalParts?$" · {scene.TotalParts-scene.PreparedParts} neutral fallback parts":"")+
            (issues.Count>0?$" · {issues.Count} renderer warnings. {issues[0].Message}":"");
    }

    private async Task UpdateFrameAsync(double elapsed,bool inPlace,CancellationToken token)
    {
        try{await PublishFrameAsync(elapsed,inPlace,token);}
        catch(OperationCanceledException)when(materialReady&&token.IsCancellationRequested&&!lifetime.IsCancellationRequested)
        {
            // Superseding seeks reuse the same completed material bindings. They may not show the superseded pose.
            materialHost.Visibility=Visibility.Hidden;
            throw;
        }
        catch
        {
            if(materialView!=null||materialScene!=null)await ReleaseMaterialsAsync();
            throw;
        }
    }
    private async Task PublishFrameAsync(double elapsed,bool inPlace,CancellationToken token)
    {
        using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token);token=linked.Token;
        bool showRig=sharedRig.IsChecked==true&&rigSource!=null;
        bool meshes=showRig&&solidActors.IsChecked==true;
        bool materials=meshes&&nativeMaterials.IsChecked==true;
        // Keep the last fully published isolated actor set during ordinary
        // sampling; explicit seeks, mode switches and incomplete receipts
        // still use the existing full shield.
        bool retainIsolated=!showRig&&!rigRequested&&materialView is null&&!pending&&
            controller.IsPlaying&&!controller.FramePending&&shield.Visibility==Visibility.Collapsed&&PublishedTimelineSeconds is not null;
        using var held=new IsolatedPresentationRetention(retainIsolated?CoverForUpdate:null);
        pending=true;
        if(!retainIsolated)
        {
            if(!meshes||sharedMeshes==null&&!materialReady||!controller.IsPlaying||controller.FramePending)CoverForUpdate();
            else ClearPublication();
        }
        if(!materials&&(materialView!=null||materialScene!=null))await ReleaseMaterialsAsync();
        if(materials&&sharedMeshes!=null&&materialRefusal==null)ClearRigVisual();
        bool useExperimental=experimentalEnabled&&!showRig;
        if(showRig){inPlace=false;rigRequested=true;}
        else if(rigRequested)
        {
            ClearRigVisual();rigCanvas.Visibility=Visibility.Collapsed;
            rigSource?.ReleaseRigLayout();rigRequested=false;
        }
        using var frame=await Task.Run(()=>sequence.SamplePreviewAsync(elapsed,useExperimental,inPlace,token),token);
        token.ThrowIfCancellationRequested();
        if(frame.Slots.Count!=actors.Count||frame.UnavailableReasons.Count!=actors.Count)
            throw new System.IO.InvalidDataException("Preview frame does not match the selected actors.");
        if(loop is {} span&&(frame.TimelineSeconds<span.Start||frame.TimelineSeconds>=span.End||
            !span.Matches(frame.Slots.Select(s=>s?.ActionIndex).ToArray())||frame.Slots.Any(s=>s?.ExperimentalSources is not null)))
        {
            controller.Pause();ClearMotionLoop();
            throw new System.IO.InvalidDataException("The selected interval no longer has all its exact actor poses.");
        }
        ulong current=++serial;
        // Qualify only available slots; blank covers and all upload receipts are published as one state.
        string? rigReason=null;
        if(showRig)
        {
            CinematicRigLayout? layout=null;
            CinematicMeshFrame? next=null;
            try
            {
                try
                {
                    layout=await Task.Run(()=>rigSource!.GetRigLayoutAsync(frame,token),token);
                    if(materials&&materialRefusal==null)
                    {
                        try{await ShowMaterialsAsync(layout,frame,current,token);}
                        catch(Exception ex)when(ex is ViewportGpuBudgetException or System.IO.InvalidDataException or TimeoutException||
                            ex is ArchiveException {Code:"AssetMemoryLimit"})
                        {
                            await ReleaseMaterialsAsync();
                            token.ThrowIfCancellationRequested();
                            materialRefusal=ex is ArchiveException or ViewportGpuBudgetException
                                ?"Not enough memory for material preview.":"Material preview unavailable. "+ex.Message;
                        }
                    }
                    if(meshes&&materialView==null)
                    {
                        if(materials)materialStatus.Text=materialRefusal+" Using actor colors.";
                        next=await CinematicMeshFrame.CreateAsync(layout,frame.Slots,actors[0].Model.MemoryBudget,viewportService,token);
                    }
                    if(meshes&&coverageSession!=null)await Task.Run(coverageSession.EnsureCoverageSourceCurrent,token);
                }
                catch(ArchiveException error)when(error.Code=="AssetMemoryLimit"){rigReason="Insufficient memory for this shared view.";}
                catch(ViewportGpuBudgetException){rigReason="Insufficient graphics memory for actor meshes.";}
                catch(System.IO.InvalidDataException error){rigReason=error.Message;}
                token.ThrowIfCancellationRequested();
                if(materials&&rigReason!=null)
                {
                    await ReleaseMaterialsAsync();token.ThrowIfCancellationRequested();
                    materialStatus.Text=layout==null?"No shared material pose at this time.":"Showing rigs only.";
                }
                if(meshes&&next==null&&layout!=null&&materialView==null)rigReason="Showing rigs only. "+rigReason;
                rigCanvas.Present(materialView==null?layout:null,rigReason,next);
                sharedMeshes?.Dispose();sharedMeshes=next;next=null;
                rigCanvas.Visibility=materialView==null?Visibility.Visible:Visibility.Collapsed;PublishedRigLayout=layout;
            }
            finally{next?.Dispose();}
        }
        else
        {
            if(retainIsolated)
            {
                // Only currently visible tiles that will mutate need a rendered
                // snapshot. Prior unavailable tiles remain covered; slots
                // becoming unavailable stay at their old pose until commit.
                for(int i=0;i<viewports.Length;i++)
                {
                    if(frame.Slots[i] is null||TileIsBlank(i))continue;
                    string refusal="override unavailable";isolatedRetainAttempts++;
                    var lease=RetainIsolatedPresentationOverride is {} retain?retain(i):viewports[i].TryRetainPosePresentation(out refusal);
                    if(lease is not null){isolatedRetainSuccesses++;held.Add(lease);continue;}
                    isolatedRetentionRefusals[refusal]=isolatedRetentionRefusals.GetValueOrDefault(refusal)+1;
                    // An optional capture failure must not expose one changing
                    // actor beside other old ones. Cover before dropping leases.
                    CoverForUpdate();held.Release();break;
                }
            }
            var uploads=Enumerable.Range(0,viewports.Length).Where(i=>frame.Slots[i] is not null).Select(UploadAsync).ToArray();
            var accepted=await Task.WhenAll(uploads);token.ThrowIfCancellationRequested();
            if(accepted.Any(a=>!a)||current!=serial)throw new InvalidOperationException("Not all actor tiles accepted the shared frame.");
        }
        for(int i=0;i<viewports.Length;i++)
        {
            tileReasons[i].Text=frame.UnavailableReasons[i]??"Actor pose unavailable.";
            tileShields[i].Visibility=showRig||frame.Slots[i] is null?Visibility.Visible:Visibility.Collapsed;
        }
        PublishedExperimentalSources=frame.Slots.Select(s=>s?.ExperimentalSources).ToArray();PublishedTimelineSeconds=frame.TimelineSeconds;PublishedSourceSeconds=frame.SourceSeconds.ToArray();PublishedActorSlots=frame.Slots.Select(s=>(float?)s?.SourceSeconds).ToArray();PublishedActorClips=frame.Slots.Select(s=>s?.Clip).ToArray();PublishedActorActions=frame.Slots.Select(s=>(int?)s?.ActionIndex).ToArray();PublishedUnavailableReasons=frame.UnavailableReasons.ToArray();PublishedShot=frame.Stored?.Shot;PublishedSequence=current;
        PublishedRootMotionSources=frame.Slots.Select(s=>s?.Pose.StoredRootMotionSource).ToArray();
        PublishedRootMotionRefusals=frame.Slots.Select(s=>s?.Pose.StoredRootMotionRefusal).ToArray();
        status.Text=$"Stored cutscene {frame.TimelineSeconds:0.###} / {sequence.KnownEnd:0.###} s | "+
            (rigReason??string.Join(" | ",Enumerable.Range(0,viewports.Length).Select(i=>$"{actors[i].Label}: {ActorStatus(i)}")))+StoredStatus(frame.Stored);
        publishedShotFrame=frame.Stored;
        ApplyCamera();
        if(coverageSession is not null&&shownAlternateCount!=coverageSession.VerifiedAlternateActionCount)RefreshCoverage();
        LastFailure=null;pending=false;shield.Visibility=Visibility.Collapsed;held.Commit();
        string ActorStatus(int index)
        {
            if(frame.Slots[index] is not {} slot)return frame.UnavailableReasons[index]??"Unavailable";
            var times=slot.ExperimentalSources is {} sources
                ?string.Join(" + ",sources.Select(source=>$"{source.SourceSeconds:0.###} s"))+" (experimental joints only; scalars/world not rendered)"
                :$"{slot.SourceSeconds:0.###} s";
            if(inPlace||showRig)return times;
            return slot.Pose.StoredRootMotionRefusal is {} reason?$"{times} · In place. {reason}":times+" · Stored root (isolated)";
        }
        async Task<bool> UploadAsync(int index)
        {
            var slot=frame.Slots[index]!;
            viewports[index].FrameIsolatedPose(slot.Pose.Primitives);
            return await upload(index,new(slot.Pose.Revision,current,slot.Pose.Primitives),token);
        }
    }
    private void CoverForUpdate()
    {
        pending=true;shield.Visibility=Visibility.Visible;shieldText.Text="Preparing actor frames.";
        status.Text="Updating synchronized preview.";camera.Text="Camera values pending.";
        ClearPublication();
    }
    private sealed class IsolatedPresentationRetention(Action? abort):IDisposable
    {
        private readonly List<IDisposable> leases=[];
        private bool committed;
        public void Add(IDisposable lease)=>leases.Add(lease);
        public void Commit()=>committed=true;
        public void Release()
        {
            foreach(var lease in leases)lease.Dispose();
            leases.Clear();
        }
        public void Dispose()
        {
            try{if(!committed)abort?.Invoke();}
            finally{Release();}
        }
    }
    private void ApplyCamera()
    {
        var stored=publishedShotFrame;
        var pose=stored?.CameraPose;
        bool shared=sharedRig.IsChecked==true && PublishedRigLayout!=null;
        bool eligible=shared && pose is { RequiresTarget:false, ScriptView:not null } &&
            pose.TimelineSeconds==PublishedTimelineSeconds && stored!.TimelineSeconds==pose.TimelineSeconds;
        storedShot.IsEnabled=eligible && !sourceInvalid && !CoverageCheckActive;
        var shot=eligible && storedShot.IsChecked==true ? new CinematicShotView(pose!) : null;
        rigCanvas.SetShot(materialView==null ? shot : null);
        if(materialView is {} view)framing?.SetShot(view,shot);
        shotStatus.Text=!shared ? "Stored camera needs a shared actor pose." :
            !eligible ? (storedShot.IsChecked==true?"Level view. ":"Stored camera unavailable. ")+(stored?.CameraIssue??"No matching shot sample.") :
            shot!=null ? "Following the stored primary shot in script space. Runtime effects and framing are unverified." :
            "Stored primary shot available.";
        camera.Text=stored?.Camera?.Describe(shot!=null)??"Stored camera values unavailable for this shot/time.";
    }

    private void ClearPublication()
    {
        publishedShotFrame=null;
        PublishedRigLayout=null;
        PublishedRootMotionSources=[];PublishedRootMotionRefusals=[];
        PublishedExperimentalSources=[];PublishedTimelineSeconds=null;PublishedSourceSeconds=[];PublishedActorSlots=new float?[viewports.Length];PublishedActorClips=new ResourceIdentity?[viewports.Length];PublishedActorActions=new int?[viewports.Length];PublishedUnavailableReasons=new string?[viewports.Length];PublishedShot=null;
    }
    private void ClearRigVisual()
    {
        rigCanvas.Present(null);sharedMeshes?.Dispose();sharedMeshes=null;
    }
    private static string StoredStatus(CinematicTimelinePreview.StoredFrame? stored)=>stored is {} t?$"\n{t.Shot}"+(t.Markers.Length==0?"":$" | {t.Markers}"):"\nShared shot timing unavailable.";
    private void ShowFailure(Exception e)
    {
        if(disposed)return;
        controller.Pause();ClearMotionLoop();ClearRigVisual();
        if(e is ArchiveException {Code:"SourceChanged"})
        {
            rigSource?.ReleaseRigLayout();rigRequested=false;
            sourceInvalid=true;LastCoverageCheck?.Dispose();LastCoverageCheck=null;CoverageProgress=null;coverageCancellation?.Cancel();
            coverageStatus.Text="Coverage source changed. Reopen the cutscene to check again.";RefreshCoverage();
            nativeMaterials.IsEnabled=solidActors.IsEnabled=sharedRig.IsEnabled=sharedMotion.IsEnabled=play.IsEnabled=slider.IsEnabled=checkCoverage.IsEnabled=experimental.IsEnabled=storedRoot.IsEnabled=false;
        }
        LastFailure=e.Message;pending=true;shield.Visibility=Visibility.Visible;shieldText.Text="Preview unavailable";
        status.Text=e.Message;camera.Text="Camera values unavailable.";ClearPublication();ApplyCamera();
    }
    public async ValueTask DisposeAsync()
    {
        if(disposed)return;disposed=true;lifetime.Cancel();CoverForUpdate();
        try{try{coverageCancellation?.Cancel();if(coverageTask is {} checking)await checking;if(initializing&&initialization is {} init)await init;}catch(OperationCanceledException){}catch(Exception error){System.Diagnostics.Debug.WriteLine(error.Message);}finally{await controller.DisposeAsync();}}
        finally{try{await ReleaseMaterialsAsync();ClearRigVisual();PublishedRigLayout=null;if(rigRequested)rigSource?.ReleaseRigLayout();LastCoverageCheck?.Dispose();LastCoverageCheck=null;foreach(var viewport in viewports)await viewport.DisposeAsync();}finally
        {
            closeRegistration.Dispose();lifetime.Dispose();
            if(isolatedRetainAttempts>0)
            {
                using var diagnostic=WorkflowDiagnostics.Begin("Animation.IsolatedPresentation");
                var fallbacks=string.Join(", ",isolatedRetentionRefusals.OrderBy(p=>p.Key).Select(p=>$"{p.Key}: {p.Value}"));
                diagnostic?.Progress("Previous actor captures; fallbacks: "+(fallbacks.Length==0?"none":fallbacks),
                    isolatedRetainSuccesses,isolatedRetainAttempts,"tiles");
                diagnostic?.Complete();
            }
        }}
    }
}

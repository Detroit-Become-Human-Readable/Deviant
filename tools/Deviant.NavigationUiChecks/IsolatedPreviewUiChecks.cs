using System.Numerics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Desktop;
using Slot=Deviant.Browser.CinematicSequenceSession.SlotFrame;

internal static class IsolatedPreviewUiChecks
{
    private static void Check(bool valid,string label)
    {
        if(!valid)throw new InvalidOperationException(label);
        Console.WriteLine("PASS isolated UI: "+label);
    }
    private sealed class Lease(Action release):IDisposable
    {
        private Action? callback=release;
        public void Dispose()=>Interlocked.Exchange(ref callback,null)?.Invoke();
    }
    private sealed class Frame(double elapsed,Slot?[] slots):ICutscenePreviewFrame
    {
        public double TimelineSeconds=>elapsed;
        public IReadOnlyList<Slot?> Slots=>slots;
        public IReadOnlyList<float> SourceSeconds=>slots.OfType<Slot>().Select(s=>s.SourceSeconds).ToArray();
        public IReadOnlyList<string?> UnavailableReasons=>slots.Select(s=>s is null?"No stored pose.":null).ToArray();
        public CinematicTimelinePreview.StoredFrame? Stored=>null;
        public void Dispose(){foreach(var slot in slots)slot?.Pose.Dispose();}
    }
    private sealed class Source(int count,RenderAssetSnapshot model,Func<double,int,Slot> make):ICutscenePreviewSource
    {
        public string Name=>"Detached isolated playback";
        public IReadOnlyList<CutscenePreviewActor> PreviewActors{get;}=Enumerable.Range(0,count).Select(i=>new CutscenePreviewActor($"Actor {i}",model)).ToArray();
        public double Start=>0;public double End=>10;public double KnownStart=>0;public double KnownEnd=>10;
        public bool HasStoredClock=>true;public bool HasExperimentalOverlapCandidate=>false;
        public int UnspecifiedEnds=>0;public int OmittedStoredRoles=>0;
        public Func<CancellationToken,Task>? Delay;
        public int Missing=-1;
        public async Task<ICutscenePreviewFrame> SamplePreviewAsync(double elapsed,bool experimental,bool inPlace,CancellationToken token)
        {
            if(Interlocked.Exchange(ref Delay,null) is {} delay)await delay(token);
            token.ThrowIfCancellationRequested();
            return new Frame(elapsed,Enumerable.Range(0,count).Select(i=>i==Missing||elapsed>=End?null:make(elapsed,i)).ToArray());
        }
    }
    internal static int Run()
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new("pack://application:,,,/Deviant;component/ControlStyles.xaml")});
        ThemePalette.Initialize(app,false);
        var dispatch=Dispatcher.CurrentDispatcher;var pump=new DispatcherFrame();var previous=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatch));
        try
        {
            var work=RunAsync();
            _=work.ContinueWith(_=>dispatch.BeginInvoke(new Action(()=>pump.Continue=false)),TaskScheduler.Default);
            Dispatcher.PushFrame(pump);work.GetAwaiter().GetResult();return 0;
        }
        finally{SynchronizationContext.SetSynchronizationContext(previous);ThemePalette.Dispose();}
    }
    private static async Task RunAsync()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));var token=deadline.Token;
        using var noReads=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,_)=>throw new InvalidOperationException("Unexpected archive read "+stage));
        var budget=new AssetMemoryBudget(8L*1024*1024);
        var revision=new SourceRevision(new string('b',64),"fixture");
        var part=new MeshPrimitive("actor",PrimitiveTopology.Triangles,[Vector3.Zero,Vector3.UnitX,Vector3.UnitY],[0u,1u,2u],IndexElementFormat.UInt32,[]);
        using var model=new RenderAssetSnapshot(revision,new Dictionary<string,RenderMesh>(),[],new Dictionary<ResourceIdentity,RenderMaterial>(),
            new(Vector3.Zero,Vector3.One),[],[],new(0,0,0,0,0,0),[],budget);
        var ctor=typeof(ModelAnimationFrame).GetConstructors(BindingFlags.Instance|BindingFlags.NonPublic).Single();
        Slot Make(double time,int i)=>new(i,(float)(time+i*.125),(ModelAnimationFrame)ctor.Invoke([revision,new Dictionary<string,MeshPrimitive>{{"actor",part}},budget.Reserve(1024,"fixture actor frame")]),new ResourceIdentity(revision.IndexContentId,i));
        static TaskCompletionSource Signal()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach(int count in new[]{1,2,3})
        {
            var source=new Source(count,model,Make);
            bool hold=false,refuse=false;int retains=0,releases=0,uploads=0;
            var entered=Signal();var released=Signal();var sampleEntered=Signal();var sampleReleased=Signal();
            await using var window=new CutsceneSequencePreviewWindow(source,null,token,(_,_,_)=>Task.CompletedTask,
                async(i,p,ct)=>{uploads++;if(hold){entered.TrySetResult();await released.Task;}ct.ThrowIfCancellationRequested();return true;});
            window.RetainIsolatedPresentationOverride=i=>{if(refuse&&i==count-1)return null;retains++;return new Lease(()=>releases++);};
            await window.InitializeAsync();
            Check(!window.ActorTilesBlank&&window.PublishedTimelineSeconds==0&&!window.PublicationPending,$"{count}: first pose published");
            int before=uploads;
            source.Delay=async ct=>{sampleEntered.TrySetResult();await sampleReleased.Task.WaitAsync(ct);};
            hold=true;window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                await sampleEntered.Task.WaitAsync(token);
                Check(window.PublicationPending&&!window.ActorTilesBlank&&window.PublishedTimelineSeconds==0&&uploads==before,
                    $"{count}: ordinary sampling retains previous complete actor publication");
                sampleReleased.TrySetResult();
                await entered.Task.WaitAsync(token);
                Check(window.PublicationPending&&!window.ActorTilesBlank&&window.PublishedTimelineSeconds==0&&retains==count&&releases==0,
                    $"{count}: all prior visible tiles retained across live upload");
                window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));hold=false;released.TrySetResult();
                while(window.PublicationPending)await Task.Delay(5,token);
                Check(window.PublishedTimelineSeconds>0&&releases==count&&!window.ActorTilesBlank,$"{count}: synchronized new poses release all held presentations");
            }
            finally{hold=false;sampleReleased.TrySetResult();released.TrySetResult();}
            // An explicit seek still clears the complete prior receipt, and real gaps stay blank.
            source.Missing=count-1;await window.SeekAsync(4);
            Check(window.TileIsBlank(count-1)&&window.PublishedActorSlots[count-1] is null&&window.PublishedTimelineSeconds==4,
                $"{count}: absent pose stays blank at explicit seek");
            source.Missing=-1;await window.SeekAsync(0);
            int initialRetains=retains,initialReleases=releases;
            entered=Signal();released=Signal();hold=true;refuse=true;
            window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                await entered.Task.WaitAsync(token);
                Check(window.ActorTilesBlank&&window.PublishedTimelineSeconds is null&&retains-initialRetains==count-1&&releases-initialReleases==count-1,
                    $"{count}: one optional retention refusal clears whole pair before releasing any captured tiles");
                window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));hold=false;released.TrySetResult();
                while(window.PublicationPending)await Task.Delay(5,token);
                Check(!window.ActorTilesBlank&&window.PublishedTimelineSeconds>0,$"{count}: refusal still permits validated playback");
            }
            finally{hold=refuse=false;released.TrySetResult();}
            // Supersede a retained upload with an exact explicit seek. The old
            // frame must not be published late after the seek's cancellation.
            entered=Signal();released=Signal();hold=true;
            window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                await entered.Task.WaitAsync(token);
                Check(retains-releases==count&&!window.ActorTilesBlank,$"{count}: superseded upload holds all previous tiles");
                window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var replacement=window.SeekAsync(2);
                hold=false;released.TrySetResult();await replacement.WaitAsync(token);
                Check(releases==retains&&!window.PublicationPending&&!window.ActorTilesBlank&&window.PublishedTimelineSeconds==2&&
                    window.PublishedSourceSeconds.SequenceEqual(Enumerable.Range(0,count).Select(i=>2f+i*.125f)),
                    $"{count}: explicit replacement rejects stale upload and publishes exact clocks");
            }
            finally{hold=false;released.TrySetResult();}
            // Closed while an already retained frame is in flight: no late receipt, all leases freed.
            entered=Signal();released=Signal();hold=true;
            window.PlaybackButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                await entered.Task.WaitAsync(token);
                Check(!window.ActorTilesBlank&&retains-releases==count,$"{count}: close begins with retained prior actor tiles");
                var closing=window.DisposeAsync().AsTask();
                Check(window.ActorTilesBlank&&!closing.IsCompleted&&window.PublishedTimelineSeconds is null,$"{count}: close hides prior receipt and drains update");
                hold=false;released.TrySetResult();await closing.WaitAsync(token);
                Check(releases==retains&&budget.UsedBytes==0&&window.ActorTilesBlank,$"{count}: close releases every retained tile and pose");
            }
            finally{hold=false;released.TrySetResult();}
        }

        // Exercise the real detached viewport camera, not a fabricated camera receipt.
        // Each tile's source-local actor translates vertically and later grows.
        // Old fixed framing must leave the target at its initial point.
        Slot Moving(double time,int i)
        {
            var offset=new Vector3(i*8,(float)time*3,0);
            float scale=time>=6?2:1;
            var posed=part with {Positions=[offset,offset+Vector3.UnitX*scale,offset+Vector3.UnitY*scale],
                Bounds=time==5?null:time==7?new(offset+Vector3.One,offset):new(offset,offset+new Vector3(scale,scale,0))};
            return new(i,(float)time,(ModelAnimationFrame)ctor.Invoke([revision,new Dictionary<string,MeshPrimitive>{{"actor",posed}},budget.Reserve(1024,"moving actor")]),new ResourceIdentity(revision.IndexContentId,i));
        }
        var motion=new Source(3,model,Moving);
        await using(var window=new CutsceneSequencePreviewWindow(motion,null,token,(_,_,_)=>Task.CompletedTask,(_,_,_)=>Task.FromResult(true)))
        {
            var views=(AssetViewport[])typeof(CutsceneSequencePreviewWindow).GetField("viewports",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(window)!;
            var cameras=views.Select(view=>view.Viewport.Camera as HelixToolkit.Wpf.SharpDX.PerspectiveCamera??throw new InvalidOperationException("Expected perspective viewport camera")).ToArray();
            static System.Windows.Media.Media3D.Point3D Target(HelixToolkit.Wpf.SharpDX.PerspectiveCamera camera)=>camera.Position+camera.LookDirection;
            static bool Near(double a,double b)=>Math.Abs(a-b)<.001;
            await window.InitializeAsync();
            Check(cameras.Select((c,i)=>Near(Target(c).X,i*8+.5)&&Near(Target(c).Y,.5)).All(x=>x),"automatic isolated camera covers each initial posed actor");
            var distance=cameras[0].LookDirection.Length;
            var direction=cameras[0].LookDirection;direction.Normalize();
            await window.SeekAsync(4);
            Check(cameras.Select((c,i)=>Near(Target(c).X,i*8+.5)&&Near(Target(c).Y,12.5)).All(x=>x),"all three cameras follow translated actors independently");
            Check(Near(cameras[0].LookDirection.Length,distance),"translation does not change the frame scale");

            // A narrow tile needs more margin; returning to the original aspect
            // should restore useful scale instead of trapping the tiny view.
            views[1].Measure(new Size(160,540));views[1].Arrange(new Rect(0,0,160,540));views[1].UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            double narrow=cameras[1].LookDirection.Length;
            Check(narrow>distance&&Near(Target(cameras[1]).Y,12.5),"narrow resized tile keeps the actor framed");
            views[1].Measure(new Size(960,540));views[1].Arrange(new Rect(0,0,960,540));views[1].UpdateLayout();
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            Check(cameras[1].LookDirection.Length<narrow&&Near(Target(cameras[1]).Y,12.5),"expanded tile refits without retaining narrow zoom");
            var movedDirection=cameras[0].LookDirection;movedDirection.Normalize();
            Check((direction-movedDirection).Length<.001,"automatic framing preserves orbit direction");
            views[0].RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,120){RoutedEvent=System.Windows.Input.Mouse.PreviewMouseWheelEvent});
            var manualTarget=Target(cameras[0]);
            await window.SeekAsync(6);
            Check(Target(cameras[0])==manualTarget&&Near(Target(cameras[1]).Y,19),"manual orbit or zoom ownership remains local to its tile");
            Check(cameras[1].LookDirection.Length>distance,"larger pose increases camera extent");
            views[0].FrameRegion();
            Check(Near(Target(cameras[0]).Y,19),"Frame resumes following current admitted pose");
            await window.SeekAsync(2);
            Check(Near(Target(cameras[0]).Y,6.5)&&Near(Target(cameras[1]).Y,6.5),"reverse seek restores posed camera target");
            var validTarget=Target(cameras[0]);var validDistance=cameras[0].LookDirection.Length;
            await window.SeekAsync(5);
            Check(Target(cameras[0])==validTarget&&Near(cameras[0].LookDirection.Length,validDistance)&&!window.ActorTilesBlank,"missing optional bounds do not reject playback or move camera");
            await window.SeekAsync(7);
            Check(Target(cameras[0])==validTarget&&!window.ActorTilesBlank,"malformed optional bounds do not move camera or reject playback");
            motion.Missing=0;await window.SeekAsync(8);
            Check(window.TileIsBlank(0)&&Target(cameras[0])==validTarget&&Near(Target(cameras[1]).Y,25),"missing pose does not move camera or affect other tiles");
        }
        Check(budget.UsedBytes==0,"camera framing releases all fixture pose reservations");
        Check(Application.Current.Windows.Cast<Window>().All(w=>!w.IsVisible),"all fixture windows stayed detached");
    }
}

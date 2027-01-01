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
        Check(Application.Current.Windows.Cast<Window>().All(w=>!w.IsVisible),"all fixture windows stayed detached");
    }
}

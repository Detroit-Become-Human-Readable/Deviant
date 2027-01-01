using System.IO;
using System.Numerics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Desktop;
using Deviant.Formats.Narrative;

internal static class MixedPreviewUiChecks
{
    private static void Check(bool condition,string label)
    {
        if(!condition)throw new InvalidOperationException(label);
        Console.WriteLine("PASS mixed UI: "+label);
    }
    private sealed class CallbackLease(Action callback):IDisposable
    {
        private Action? release=callback;
        public void Dispose()=>Interlocked.Exchange(ref release,null)?.Invoke();
    }
    internal static int Run()
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml")});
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
    private static IEnumerable<DependencyObject> Descendants(DependencyObject root){yield return root;foreach(object child in LogicalTreeHelper.GetChildren(root))if(child is DependencyObject node)foreach(var value in Descendants(node))yield return value;}
    private static async Task RunAsync()
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(15));var ct=deadline.Token;
        using var noReads=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,_)=>throw new InvalidOperationException("Unexpected archive read "+stage));
        var budget=new AssetMemoryBudget(8L*1024*1024);
        var revision=new SourceRevision(new string('a',64),"fixture");var id=new ResourceIdentity(revision.IndexContentId,0);
        var entry=new CinematicCutsceneEntry(revision,id,"",0,"",0,0,"","Detached test",2,2,true,2,[]);
        var fallback=new CinematicStoredItemLink(new MovieStoredObjectTarget(2,MovieStoredObjectTargetKind.Fallback,7,"Broom",new(MovieAliasTargetContextStatus.Text,0,"",2),5,2,3,4,5),null!,null!,[]);
        var plan=new CinematicMixedPreviewPlan(entry,new(0,1,.1,.3,true,null),null!,new(1,2,.1,.3,true,null),fallback,.1,.3);
        var part=new MeshPrimitive("item",PrimitiveTopology.Triangles,[Vector3.Zero,Vector3.UnitX,Vector3.UnitY],[0u,1u,2u],IndexElementFormat.UInt32,[]);
        var geometry=new GeometryAsset(new("fixture","1"),[],[part],new Dictionary<string,string>());
        using var snapshot=new RenderAssetSnapshot(revision,new Dictionary<string,RenderMesh>(),[],new Dictionary<ResourceIdentity,RenderMaterial>(),
            new(Vector3.Zero,Vector3.One),[],[],new(0,0,0,0,0,0),[],budget);
        var actorCtor=typeof(ModelAnimationFrame).GetConstructors(BindingFlags.Instance|BindingFlags.NonPublic).Single();
        var mixedCtor=typeof(CinematicMixedPreviewFrame).GetConstructors(BindingFlags.Instance|BindingFlags.NonPublic).Single();
        bool hold=false,holdSample=false,failSample=false,stale=false,failUpload=false;int loads=0,uploads=0,samples=0;
        TaskCompletionSource enter=new(TaskCreationOptions.RunContinuationsAsynchronously),release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource sampleEnter=new(TaskCreationOptions.RunContinuationsAsynchronously),sampleRelease=new(TaskCreationOptions.RunContinuationsAsynchronously);
        CinematicMixedPreviewFrame Sample(double at,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();samples++;
            if(holdSample){sampleEnter.TrySetResult();sampleRelease.Task.WaitAsync(token).GetAwaiter().GetResult();}
            if(failSample)throw new InvalidDataException("fixture stale during preparation");
            var actor=(ModelAnimationFrame)actorCtor.Invoke([revision,new Dictionary<string,MeshPrimitive>{{"actor",part with{Key="actor"}}},budget.Reserve(1024,"fixture actor frame")]);
            return (CinematicMixedPreviewFrame)mixedCtor.Invoke([plan,at,(float)(at*2),(float)(at+1),actor,
                new Dictionary<string,Matrix4x4>{{"item",Matrix4x4.CreateTranslation((float)at,0,0)}},budget.Reserve(1024,"fixture mixed frame")]);
        }
        MixedCutscenePreviewWindow Open(CancellationToken token=default)=>new(plan,snapshot,geometry,Sample,
            ()=>{if(stale)throw new InvalidDataException("fixture stale after upload");},null,token,
            _=>{loads++;return Task.CompletedTask;},async(_,c)=>{
                uploads++;if(hold){enter.TrySetResult();await release.Task;}c.ThrowIfCancellationRequested();return !failUpload;});
        var library=new CinematicAnimationLibraryView();
        var mixedButton=(Button)library.FindName("PreviewMixedCutscene");var ordinaryButton=(Button)library.FindName("PreviewCutscene");
        Check(mixedButton.Visibility==Visibility.Collapsed&&!mixedButton.IsEnabled&&ordinaryButton.Visibility==Visibility.Visible,
            "ordinary cutscene preview preserved; mixed option hidden without strict candidate");
        await using(var window=Open(ct))
        {
            Check(!window.IsVisible&&window.PublicationBlank&&window.PublishedTimelineSeconds is null,"no native window shown, initial pair blank");
            Check(Descendants(window).OfType<TextBlock>().Any(t=>t.Text.Contains("stored fallback",StringComparison.Ordinal)),"fallback labelled as stored source, not runtime selection");
            await window.InitializeAsync();
            Check(window.HasPublished&&!window.PublicationBlank&&window.PublishedTimelineSeconds==plan.Start&&
                window.PublishedActorSeconds==(float)(plan.Start*2)&&window.PublishedItemSeconds==(float)(plan.Start+1)&&loads==1,
                "single geometry load, both initial source clocks publish together");
            await window.SeekAsync(.2);
            Check(!window.PublicationBlank&&window.PublishedTimelineSeconds==.2&&window.PublishedActorSeconds==.4f&&window.PublishedItemSeconds==1.2f&&loads==1,
                "one seek changes both clocks without reloading geometry");
            int before=samples;await window.SeekAsync(plan.End);
            Check(window.PublicationBlank&&window.PublishedTimelineSeconds is null&&window.PublishedItemSeconds is null&&samples==before,
                "exclusive terminal boundary clears both, no unqualified sample");
            await window.SeekAsync(Math.BitDecrement(plan.End));
            Check(!window.PublicationBlank&&window.PublishedTimelineSeconds==Math.BitDecrement(plan.End),"exact exclusive predecessor remains in interval");
            hold=true;var seeking=window.SeekAsync(.15);await enter.Task.WaitAsync(ct);
            Check(window.PublicationBlank&&window.PublishedTimelineSeconds is null&&window.PublishedActorSeconds is null,"whole pair shielded during asynchronous upload");
            hold=false;var newer=window.SeekAsync(.25);release.TrySetResult();
            await seeking;await newer;
            Check(!window.PublicationBlank&&window.PublishedTimelineSeconds==.25&&window.PublishedItemSeconds==1.25f,"superseded seek cannot publish old source clocks");
            stale=true;try{await window.SeekAsync(.22);throw new InvalidOperationException("expected stale");}
            catch(InvalidDataException e)when(e.Message=="fixture stale after upload"){}
            Check(window.PublicationBlank&&window.PublishedTimelineSeconds is null&&window.LastFailure=="fixture stale after upload","late source fault leaves both blank and surfaced");
            stale=false;
        }
        Check(budget.UsedBytes==0,"stale pair release frees both frame and geometry reservations");
        await using(var window=Open(ct))
        {
            await window.InitializeAsync();failUpload=true;
            try{await window.SeekAsync(.2);throw new InvalidOperationException("expected upload refusal");}
            catch(InvalidOperationException e)when(e.Message=="Actor pose upload was unavailable."){}
            Check(window.PublicationBlank&&window.PublishedTimelineSeconds is null&&window.LastFailure is not null,"actor upload refusal leaves both blank");
            failUpload=false;
        }
        Check(budget.UsedBytes==0,"faulted pair released");
        await using(var window=Open(ct))
        {
            await window.InitializeAsync();hold=true;enter=new(TaskCreationOptions.RunContinuationsAsynchronously);release=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var seeking=window.SeekAsync(.22);await enter.Task.WaitAsync(ct);
            var closing=window.DisposeAsync().AsTask();var concurrent=window.DisposeAsync().AsTask();
            Check(!closing.IsCompleted&&!concurrent.IsCompleted&&window.PublicationBlank,"close waits in-flight upload with pair hidden");
            hold=false;release.TrySetResult();try{await seeking;}catch(OperationCanceledException){}
            await closing;await concurrent;
            Check(window.PublicationBlank&&window.PublishedTimelineSeconds is null&&budget.UsedBytes==0,"concurrent close prevents late publication and frees all reservations");
        }
        await using(var window=Open(ct))
        {
            await window.InitializeAsync();
            var play=Descendants(window).OfType<Button>().Single(b=>Equals(b.Content,"Play"));
            int oldUploads=uploads;
            holdSample=true;hold=true;enter=new(TaskCreationOptions.RunContinuationsAsynchronously);release=new(TaskCreationOptions.RunContinuationsAsynchronously);
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                await sampleEnter.Task.WaitAsync(ct);
                Check(!window.PublicationBlank&&window.PublishedTimelineSeconds==plan.Start&&
                    window.PublishedActorSeconds==(float)(plan.Start*2)&&window.PublishedItemSeconds==(float)(plan.Start+1)&&uploads==oldUploads,
                    "ordinary playback sampling retains the complete old pair and its published timestamp");
                play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                holdSample=false;sampleRelease.TrySetResult();
                await enter.Task.WaitAsync(ct);
                Check(window.PublicationBlank&&window.PublishedTimelineSeconds is null,
                    "shield starts before live actor mutation and covers the upload receipt");
            }
            finally{holdSample=hold=false;sampleRelease.TrySetResult();release.TrySetResult();}
            await window.SeekAsync(.2);
            Check(!window.PublicationBlank&&window.PublishedTimelineSeconds==.2,"latest explicit seek still publishes the exact common clock");
        }
        Check(budget.UsedBytes==0,"playback sampling and mutation phases release all reservations");
        await using(var window=Open(ct))
        {
            await window.InitializeAsync();
            int oldUploads=uploads;
            sampleEnter=new(TaskCreationOptions.RunContinuationsAsynchronously);sampleRelease=new(TaskCreationOptions.RunContinuationsAsynchronously);
            holdSample=true;
            Descendants(window).OfType<Button>().Single(b=>Equals(b.Content,"Play")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                await sampleEnter.Task.WaitAsync(ct);
                Check(!window.PublicationBlank&&window.PublishedTimelineSeconds==plan.Start,"pending preparation retains only the known old pair");
                failSample=true;holdSample=false;sampleRelease.TrySetResult();
                while(window.LastFailure is null)await Task.Delay(10,ct);
                Check(window.LastFailure=="fixture stale during preparation"&&window.PublicationBlank&&window.PublishedTimelineSeconds is null&&uploads==oldUploads,
                    "pre-mutation source failure hides the old pair without uploading");
            }
            finally{holdSample=failSample=false;sampleRelease.TrySetResult();}
        }
        Check(budget.UsedBytes==0,"preparation failure releases all reservations");
        await using(var window=Open(ct))
        {
            await window.InitializeAsync();
            int oldUploads=uploads;
            sampleEnter=new(TaskCreationOptions.RunContinuationsAsynchronously);sampleRelease=new(TaskCreationOptions.RunContinuationsAsynchronously);
            holdSample=true;
            Descendants(window).OfType<Button>().Single(b=>Equals(b.Content,"Play")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                await sampleEnter.Task.WaitAsync(ct);
                var closing=window.DisposeAsync().AsTask();
                await closing.WaitAsync(ct);
                Check(window.PublicationBlank&&window.PublishedTimelineSeconds is null&&uploads==oldUploads&&budget.UsedBytes==0,
                    "close during retained-pair preparation cancels and clears before mutation");
            }
            finally{holdSample=false;sampleRelease.TrySetResult();}
        }
        // Hold a real publication while the actor backend changes, without allowing
        // an unqualified source or canceled frame to become the published pair.
        await using(var window=Open(ct))
        {
            await window.InitializeAsync();
            int retained=0,released=0;
            window.RetainPresentationOverride=()=>{retained++;return new CallbackLease(()=>released++);};
            hold=true;enter=new(TaskCreationOptions.RunContinuationsAsynchronously);release=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var play=Descendants(window).OfType<Button>().Single(b=>Equals(b.Content,"Play"));
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                await enter.Task.WaitAsync(ct);
                Check(retained==1&&released==0&&!window.PublicationBlank&&window.PublishedTimelineSeconds==plan.Start&&window.PublishedItemSeconds==(float)(plan.Start+1),
                    "ordinary upload retains the last complete rendered pair when available");
                play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                hold=false;release.TrySetResult();
                while(released==0)await Task.Delay(5,ct);
                Check(released==1&&!window.PublicationBlank&&window.PublishedTimelineSeconds>plan.Start,
                    "new qualified pair replaces and releases retained presentation");
            }
            finally{hold=false;release.TrySetResult();}
            // Resuming and a later source failure must clear the retained visual receipt.
            stale=true;hold=true;enter=new(TaskCreationOptions.RunContinuationsAsynchronously);release=new(TaskCreationOptions.RunContinuationsAsynchronously);
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                await enter.Task.WaitAsync(ct);
                Check(retained==2&&released==1&&!window.PublicationBlank,"second ordinary upload retains independently");
                hold=false;release.TrySetResult();
                while(window.LastFailure is null)await Task.Delay(5,ct);
                Check(released==2&&window.PublicationBlank&&window.PublishedTimelineSeconds is null,"late source fault clears retained rendered pair");
            }
            finally{stale=hold=false;release.TrySetResult();}
        }
        Check(budget.UsedBytes==0,"retained-presentation lifecycle frees frame reservations");
        await using(var window=Open(ct))
        {
            await window.InitializeAsync();
            int retained=0,released=0;
            window.RetainPresentationOverride=()=>{retained++;return new CallbackLease(()=>released++);};
            hold=true;enter=new(TaskCreationOptions.RunContinuationsAsynchronously);release=new(TaskCreationOptions.RunContinuationsAsynchronously);
            var play=Descendants(window).OfType<Button>().Single(b=>Equals(b.Content,"Play"));
            play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            try
            {
                await enter.Task.WaitAsync(ct);
                Check(retained==1&&released==0&&!window.PublicationBlank,"close begins with retained actual presentation");
                var closing=window.DisposeAsync().AsTask();
                Check(window.PublicationBlank&&!closing.IsCompleted,"close hides old receipt before waiting for mutation");
                hold=false;release.TrySetResult();
                await closing.WaitAsync(ct);
                Check(released==1&&window.PublicationBlank&&window.PublishedTimelineSeconds is null&&budget.UsedBytes==0,
                    "close during retention releases visual and memory without late publication");
            }
            finally{hold=false;release.TrySetResult();}
        }
        Check(Application.Current.Windows.Cast<Window>().All(w=>!w.IsVisible),"all preview fixtures remained unshown");
    }
}

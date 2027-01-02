using System.IO;
using System.Numerics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Media3D;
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
            // Retail fixture requires an explicit local index. Ordinary UI checks are archive-free.
            var work=Environment.GetEnvironmentVariable("DEVIANT_TEST_MIXED_SCENE_INDEX") is {Length:>0} index
                ?MixedSceneObjectChecks.RunAsync(index):RunAsync();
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
        await CheckGroupsAsync(plan,snapshot,geometry,actorCtor,ct);
        Check(Application.Current.Windows.Cast<Window>().All(w=>!w.IsVisible),"all preview fixtures remained unshown");
    }

    private static async Task CheckGroupsAsync(CinematicMixedPreviewPlan pair,RenderAssetSnapshot snapshot,
        GeometryAsset geometry,ConstructorInfo actorCtor,CancellationToken ct)
    {
        Check(typeof(MixedCutscenePreviewWindow).GetConstructor([typeof(CinematicMixedPreviewGroupSession),
            typeof(AssetViewportService),typeof(CancellationToken)])!=null,"window accepts the actual group session");
        Check(typeof(MixedCutscenePreviewWindow).GetProperty("StoredView")!=null,"optional shared address view has a user control");
        var frameCtor=typeof(CinematicMixedPreviewGroupFrame).GetConstructors(BindingFlags.Instance|BindingFlags.NonPublic).Single();
        var budget=snapshot.MemoryBudget;
        var revision=snapshot.Revision;
        var part=geometry.Primitives.Single();
        var items=Enumerable.Range(0,3).Select(i=>
        {
            ulong role=(ulong)(i+2);
            var target=pair.ItemLink.Target with{AliasKey=role,ObjectGuid=(ulong)(20+i),StoredObjectLabel="Apple"};
            return new CinematicMixedItemPlan(pair.Item with{ActionIndex=i+1,RoleKey=role,End=6.3},
                pair.ItemLink with{Target=target});
        }).ToArray();
        var geometries=items.Select((_,i)=>geometry with
        {
            Primitives=[part with{Positions=part.Positions.Select(v=>v*(i+1)).ToArray()}]
        }).ToArray();
        CinematicMixedPreviewGroupPlan Plan(int n)=>new(pair.Entry,pair.Actor with{End=6.3},pair.ActorBinding,
            Array.AsReadOnly(items[..n]),pair.Start,6.3);
        var plan=Plan(3);
        int samples=0,uploads=0,loads=0,retained=0,released=0;
        bool stale=false,uploadFailure=false;
        int secondUploadCount=0;
        string invalid="";
        TaskCompletionSource? sampling=null,preparing=null,uploading=null,finish=null;
        static TaskCompletionSource Signal()=>new(TaskCreationOptions.RunContinuationsAsynchronously);
        static float Seconds(double at,int i)=>(float)(at*(i+1)+i);
        static float Offset(double at,int i)=>i==1?17:Seconds(at,i);
        CinematicMixedPreviewGroupFrame Sample(double at,CancellationToken token)
        {
            samples++;
            if(sampling is {} signal){signal.TrySetResult();preparing!.Task.WaitAsync(token).GetAwaiter().GetResult();}
            var props=plan.Items.Select((p,i)=>new CinematicMixedItemFrame(p,Seconds(at,i),
                new Dictionary<string,Matrix4x4>{{"item",Matrix4x4.CreateTranslation(Offset(at,i),i,0)}})).ToArray();
            switch(invalid)
            {
                case "count": props=props[..^1];break;
                case "identity": props[^1]=props[^1] with{Plan=props[^1].Plan with{}};break;
                case "order": Array.Reverse(props);break;
                case "keys": props[^1]=props[^1] with{PrimitiveTransforms=new Dictionary<string,Matrix4x4>{{"different",Matrix4x4.Identity}}};break;
                case "matrix": props[^1]=props[^1] with{PrimitiveTransforms=new Dictionary<string,Matrix4x4>{{"item",Matrix4x4.Identity with{M41=float.NaN}}}};break;
                case "perspective": props[^1]=props[^1] with{PrimitiveTransforms=new Dictionary<string,Matrix4x4>{{"item",Matrix4x4.Identity with{M14=.1f}}}};break;
                case "clock": props[^1]=props[^1] with{SourceSeconds=float.NaN};break;
            }
            var actor=(ModelAnimationFrame)actorCtor.Invoke([invalid=="actor"?revision with{PhysicalSourceStamp="foreign"}:revision,
                new Dictionary<string,MeshPrimitive>{{"actor",part with{Key="actor",Positions=part.Positions.Select(v=>v+new Vector3(0,(float)at,0)).ToArray(),Bounds=new(new Vector3(0,(float)at,0),new Vector3(1,1+(float)at,0))}}},
                budget.Reserve(1024,"fixture group actor")]);
            CinematicMixedActorFrame? second=null;
            if(plan.SecondActor is {} companion&&invalid!="missingSecond")
            {
                var pose=(ModelAnimationFrame)actorCtor.Invoke([invalid=="foreignSecond"?revision with{PhysicalSourceStamp="other"}:revision,
                    new Dictionary<string,MeshPrimitive>{{"actor",part with{Key="actor",Bounds=new(Vector3.Zero,Vector3.One)}}},
                    budget.Reserve(1024,"second actor")]);
                second=new(invalid=="wrongSecond"?companion with{}:companion,(float)(at*2),pose);
                if(companion.ActiveMask(at) is {} active)
                    second=second with{Mask=new(invalid=="mask"?-1:active.ActionIndex,active.ExactRow!.Clip!,
                        (float)(at-active.Start!.Value),58,14)};
            }
            return (CinematicMixedPreviewGroupFrame)frameCtor.Invoke([invalid=="plan"?plan with{}:plan,at,(float)(at*.5),actor,
                Array.AsReadOnly(props),budget.Reserve(1024,"fixture group frame"),second]);
        }
        void Ensure(){if(stale)throw new InvalidDataException("fixture stale group");}
        Task Load(CancellationToken token){loads++;return Task.CompletedTask;}
        async Task<bool> Upload(ViewportPoseFrame pose,CancellationToken token)
        {
            uploads++;
            if(uploading is {} signal){signal.TrySetResult();await finish!.Task.WaitAsync(ct);}
            token.ThrowIfCancellationRequested();
            if(invalid=="secondUpload"&&++secondUploadCount==2)return false;
            return !uploadFailure;
        }
        MixedCutscenePreviewWindow Open()=>new(plan,snapshot,geometries[..plan.Items.Count],Sample,Ensure,null,ct,Load,Upload,
            plan.SecondActor==null?null:snapshot);
        static Viewport3D[] Views(Window window)=>Descendants(window).OfType<Viewport3D>().ToArray();
        static GeometryModel3D Model(Viewport3D v)=>((Model3DGroup)((ModelVisual3D)v.Children[0]).Content).Children.OfType<GeometryModel3D>().Single();
        static bool Hidden(MixedCutscenePreviewWindow w)=>w.PublicationBlank&&w.PublishedTimelineSeconds==null&&
            w.PublishedActorSeconds==null&&w.PublishedItemSeconds==null&&w.PublishedItemSourceSeconds.Count==0;
        bool Published(MixedCutscenePreviewWindow w,double at)=>!w.PublicationBlank&&w.PublishedTimelineSeconds==at&&
            w.PublishedActorSeconds==(float)(at*.5)&&w.PublishedItemSourceSeconds.SequenceEqual(Enumerable.Range(0,plan.Items.Count).Select(i=>Seconds(at,i)))&&
            Views(w).Select(v=>Model(v).Transform.Value.OffsetX).SequenceEqual(Enumerable.Range(0,plan.Items.Count).Select(i=>(double)Offset(at,i)));

        try
        {
            await using var wrong=new MixedCutscenePreviewWindow(plan,snapshot,geometries[..2],Sample,Ensure,null,ct,Load,Upload);
            throw new InvalidOperationException("Admitted wrong geometry count.");
        }
        catch(ArgumentException){Check(budget.UsedBytes==0,"wrong geometry count refused before allocation");}
        using(var pressure=budget.Reserve(budget.MaximumBytes-120_000,"detached group pressure"))
        {
            try{await using var rejected=Open();throw new InvalidOperationException("Group ignored aggregate budget.");}
            catch(Deviant.Core.ArchiveException e)when(e.Code=="AssetMemoryLimit")
            {Check(budget.UsedBytes==pressure.Bytes,"all rigid tiles admitted against one budget or none allocated");}
        }

        foreach(int count in new[]{1,2,3})
        {
            plan=Plan(count);int loaded=loads;
            await using(var w=Open())
            {
                Check(!w.IsVisible&&Hidden(w)&&Views(w).Length==count,$"{count} detached prop views start completely hidden");
                await w.InitializeAsync();
                var actorView=Descendants(w).OfType<AssetViewport>().Single();
                var poseBounds=typeof(AssetViewport).GetField("isolatedPoseBounds",BindingFlags.Instance|BindingFlags.NonPublic)!;
                Check(poseBounds.GetValue(actorView) is GeometryBounds first&&first.Minimum.Y==(float)plan.Start,
                    "mixed actor frames the exact initial skinned pose rather than bind geometry");
                var views=Views(w);
                Check(Published(w,plan.Start)&&views.Select(v=>v.Camera).Distinct().Count()==count&&
                    views.Select(v=>((MeshGeometry3D)Model(v).Geometry).Positions[1].X).SequenceEqual(Enumerable.Range(1,count).Select(i=>(double)i)),
                    $"{count} independent geometries and cameras with identical primitive keys");
                if(count>1)Check(Enumerable.Range(1,count).All(i=>Descendants(w).OfType<TextBlock>().Any(t=>t.Text.Contains($"Item {i}"))),
                    "same-catalog item labels are unambiguous");
                var root=(FrameworkElement)w.Content;
                foreach(int width in new[]{680,1400,680})
                {
                    var size=new Size(width,560);
                    root.Measure(size);root.Arrange(new Rect(size));root.UpdateLayout();
                    var all=views.Cast<FrameworkElement>().Append(Descendants(w).OfType<AssetViewport>().Single()).ToArray();
                    var bounds=all.Select(v=>v.TransformToAncestor(root).TransformBounds(new Rect(v.RenderSize))).ToArray();
                    Check(bounds.All(b=>b.Width>=240&&b.Height>=100&&new Rect(size).Contains(b))&&
                        !bounds.Where((b,i)=>bounds.Skip(i+1).Any(b.IntersectsWith)).Any()&&
                        bounds.Select(b=>b.Left).Distinct().Count()==(width==680?2:count+1),
                        $"{count} item arrangement at {width}px fits without overlap");
                }
                await w.SeekAsync(4.125);await w.SeekAsync(.75);
                Check(poseBounds.GetValue(actorView) is GeometryBounds sought&&sought.Minimum.Y==.75f,
                    "mixed actor follows exact pose bounds after forward and reverse seek");
                Check(Published(w,.75)&&loads==loaded+1,$"{count} clocks survive reverse seek, stored static item stays static");
                int before=samples;await w.SeekAsync(plan.End);
                Check(Hidden(w)&&samples==before,"exclusive group endpoint clears every clock without sampling");
                await w.SeekAsync(Math.BitDecrement(plan.End));
                Check(Published(w,Math.BitDecrement(plan.End)),"exact group predecessor survives elapsed-time rounding");
            }
            Check(budget.UsedBytes==0,$"{count} items release all render and frame reservations");
        }

        plan=Plan(2) with{OmittedRoles=["first object (unmatched key 0x12345678)","second character (one-character view)"]};
        await using(var partial=Open())
        {
            var choice=new CinematicAnimationLibraryView.CutsceneChoice(plan.Entry,1,2){MixedGroup=plan};
            Check(choice.DisplayLabel.StartsWith("Partial roles · 3 of 5")&&
                Descendants(partial).OfType<TextBlock>().Any(t=>t.Text.Contains("Partial roles · 3 of 5"))&&
                Descendants(partial).OfType<TextBlock>().Any(t=>t.Text.Contains("0x12345678")&&t.Text.Contains("second character")),
                "partial cast visible in list and preview with specific omitted roles");
            await partial.InitializeAsync();
            Check(Published(partial,plan.Start),"partial roles preserve independent preview");
        }
        var clockOnly=items[0] with{ItemLink=items[0].ItemLink with{
            Tracks=new CinematicItemTrackMetadata(new string('a',64),1,[0u],"owner"){SingleOwnerFlags=0x17}}};
        plan=Plan(1) with{Items=[clockOnly]};
        await using(var separate=Open())
        {
            var choice=new CinematicAnimationLibraryView.CutsceneChoice(plan.Entry,1,1){MixedGroup=plan};
            var query=new CinematicActionReference(plan.Entry.Script,new string('0',64),0,1,new string('a',64),"X_FALLBACK_ITEM_WALK",new(2,0),
                new(2033,1),plan.Entry.Script,new(true,14,"fixture"),MovieAliasResolutionStatus.Unique,new(2,"Item role",0),null,null,null,null,null)
                {StoredItems=[clockOnly.ItemLink]};
            var search=plan.Entry with{ExactIndexedAnimations=[query]};
            Check(CinematicAnimationLibraryView.MatchesCutsceneFilter(search,"fallback_item_walk",false,true)&&
                !CinematicAnimationLibraryView.MatchesCutsceneFilter(search,"fallback_item_walk",false,false),
                "exact animation-name search is available only in mixed mode");
            Check(choice.DisplayLabel.StartsWith("Timing only |")&&Descendants(separate).OfType<TextBlock>()
                .Any(t=>t.Text.Contains("No shared position"))&&separate.StoredView.Visibility==Visibility.Collapsed,
                "timing-only browse and preview distinguish positions and offer no shared camera");
            try{separate.EnableStoredView((_,_)=>throw new Exception("unexpected placement"));throw new Exception("shared enabled");}
            catch(InvalidOperationException){Check(true,"timing-only view refuses a shared provider");}
            await separate.InitializeAsync();await separate.SeekAsync(2);await separate.SeekAsync(.7);
            Check(Published(separate,.7)&&separate.PublishedStoredLayout==null,"owner-only detached clocks and reverse seek");
        }
        Check(budget.UsedBytes==0,"timing-only detached playback releases all leases");
        var pinType=typeof(CinematicRegistryRoleIndex).GetNestedType("AddressPin",BindingFlags.NonPublic)!;
        var layoutCtor=typeof(CinematicMixedStoredLayout).GetConstructors(BindingFlags.Instance|BindingFlags.NonPublic).Single();
        var pin=Activator.CreateInstance(pinType,1UL,new DecodedExtent(pair.Entry.Script,0,8),pair.Entry.Script,new SourceExtent("fixture",0,8))!;
        var anchor=Matrix4x4.CreateRotationZ(MathF.PI/2)*Matrix4x4.CreateTranslation(10,20,0);
        int requests=0;bool refuse=false;
        TaskCompletionSource? pending=null;
        async Task<CinematicMixedStoredLayout> Project(CinematicMixedPreviewGroupFrame frame,CancellationToken token)
        {
            requests++;
            if(pending is {} started){started.TrySetResult();await Task.Delay(Timeout.Infinite,token);}
            if(refuse)throw new InvalidDataException("Unresolved moving reference.");
            var layout=(CinematicMixedStoredLayout)layoutCtor.Invoke([pin,anchor,Matrix4x4.CreateTranslation(2,0,0)*anchor,
                frame.Items.Select(i=>i.PrimitiveTransforms["item"]*anchor).ToArray(),frame.TimelineSeconds,null]);
            if(frame.SecondActor!=null)typeof(CinematicMixedStoredLayout).GetProperty("SecondActorFromInPlace")!
                .SetValue(layout,Matrix4x4.CreateTranslation(3,0,0)*anchor);
            return layout;
        }
        async Task SetMode(MixedCutscenePreviewWindow window,bool enabled)
        {
            window.StoredView.IsChecked=enabled;
            while(window.PublicationBlank&&window.LastFailure==null)await Task.Delay(5,ct);
            if(window.LastFailure!=null)throw new InvalidOperationException(window.LastFailure);
        }
        var absoluteTime=new CinematicOwnerTiming(true,new(new(.1,6.3,6.2,0),new(1,1,0,186)));
        var alias=new MovieAliasEntry(1,"Character",20){NestedKey=new(MovieAliasNestedKeyStatus.Unique,42,28)
            {Context=new(MovieAliasTargetContextStatus.Numeric,0,ValueOffset:40)}};
        var absoluteRow=new CinematicActionReference(plan.Entry.Script,new string('0',64),0,1,new string('a',64),"actor",new(1,0),
            new(2033,1),plan.Entry.Script,new(true,14,"fixture"),MovieAliasResolutionStatus.Unique,alias,null,null,null,null,null)
            {OwnerTiming=absoluteTime};
        var absoluteItem=clockOnly with{Item=clockOnly.Item with{ExactRow=absoluteRow with{Keys=new(2,0),PrimaryRole=new(2,"Item",0)}}};
        plan=plan with{Actor=plan.Actor with{ExactRow=absoluteRow},Items=[absoluteItem]};
        foreach(var bad in new object?[][]
        {
            [pin,Matrix4x4.Identity,Matrix4x4.Identity,new[]{Matrix4x4.Identity},.1,plan.Entry.Script],
            [null,anchor,Matrix4x4.Identity,new[]{Matrix4x4.Identity},.1,plan.Entry.Script],
            [null,Matrix4x4.Identity,Matrix4x4.CreateScale(2),new[]{Matrix4x4.Identity},.1,plan.Entry.Script],
            [null,Matrix4x4.Identity,Matrix4x4.Identity,new[]{anchor with{M42=float.NaN}},.1,plan.Entry.Script],
            [null,Matrix4x4.Identity,Matrix4x4.Identity,Array.Empty<Matrix4x4>(),.1,plan.Entry.Script]
        })
        {
            try{_=layoutCtor.Invoke(bad);throw new InvalidOperationException("Accepted invalid absolute pose");}
            catch(TargetInvocationException ex)when(ex.InnerException is InvalidDataException)
            {Check(true,"absolute profile rejects fabricated address, extra transform, invalid scale, nonfinite item or missing role");}
        }
        await using(var window=Open())
        {
            window.EnableStoredView((frame,_)=>Task.FromResult((CinematicMixedStoredLayout)layoutCtor.Invoke(
                [null,Matrix4x4.Identity,Matrix4x4.CreateTranslation(11,4,0),
                    new[]{frame.Items[0].PrimitiveTransforms["item"]},frame.TimelineSeconds,plan.Entry.Script])));
            int attempts=0;
            var loadingScene=Signal();
            window.EnableSceneObjects(async token=>
            {
                if(++attempts==1)throw new InvalidDataException("Unqualified scene object.");
                loadingScene.TrySetResult();
                await Task.Delay(Timeout.Infinite,token);
                throw new InvalidOperationException("Scene load escaped cancellation.");
            });
            await window.InitializeAsync();
            Check(attempts==0&&window.SceneObjectsView.Visibility==Visibility.Collapsed,"no scene lookup on isolated initialization");
            Check(plan.AbsoluteCandidate&&window.StoredView.IsChecked!=true&&window.StoredView.Content.ToString()!.Contains("absolute roots")&&
                new CinematicAnimationLibraryView.CutsceneChoice(plan.Entry,1,1){MixedGroup=plan}.DisplayLabel.StartsWith("Absolute roots"),
                "absolute roots are explicitly labeled and disabled by default");
            await SetMode(window,true);await window.SeekAsync(4);await window.SeekAsync(.75);
            Check(attempts==0&&window.SceneObjectsView.Visibility==Visibility.Visible&&window.SceneObjectsView.IsChecked!=true,
                "scene objects require separate opt-in");
            window.SceneObjectsView.IsChecked=true;
            while(window.PublicationBlank&&window.LastFailure==null)await Task.Delay(5,ct);
            Check(attempts==1&&window.SceneObjectsView.IsChecked==false&&window.SceneDiagnostic=="Unqualified scene object."&&
                !window.PublicationBlank&&window.PublishedStoredLayout?.TimelineSeconds==.75&&window.PublishedTimelineSeconds==.75&&
                window.PublishedSceneObjects.Count==0&&window.StoredView.IsChecked==true,
                "optional scene refusal preserves absolute actors and items");
            window.SceneObjectsView.IsChecked=true;
            await loadingScene.Task.WaitAsync(ct);
            Check(window.PublicationBlank&&window.PublishedSceneObjects.Count==0,"pending scene has no half-published geometry");
            window.SceneObjectsView.IsChecked=false;
            while(window.PublicationBlank&&window.LastFailure==null)await Task.Delay(5,ct);
            Check(window.PublishedStoredLayout?.TimelineSeconds==.75&&window.PublishedSceneObjects.Count==0&&
                window.LastFailure==null&&attempts==2,"switching off cancels scene loading without failing the actor preview");
            var viewport=Views(window).Single(v=>v.Camera is OrthographicCamera);
            var models=(Model3DGroup)((ModelVisual3D)viewport.Children[1]).Content;
            Check(models.Children.Count==2&&models.Children[0].Transform.Value.OffsetX==11&&
                models.Children[1].Transform.Value.OffsetX==.75&&window.PublishedStoredLayout is
                    {UsesAbsoluteOwners:true,AddressId:0,Group:null,Collection:null},
                "absolute actors project once while item geometry keeps the native hierarchy transform");
            await SetMode(window,false);
            Check(Published(window,.75)&&window.PublishedStoredLayout==null,"separate views restored after absolute playback");
            var scrub=Descendants(window).OfType<Slider>().Single(s=>
                System.Windows.Automation.AutomationProperties.GetName(s)=="Stored cutscene time (seconds)");
            // Consume the explicit seek on the worker, but keep the upload in flight.
            // Replacing the view must transfer the pending time, even through a newer queued seek.
            foreach(bool supersede in new[]{false,true})
            {
                uploading=Signal();finish=Signal();
                Task switchView;
                double latest=supersede?Math.BitDecrement(plan.End):.35;
                try
                {
                    scrub.Value=supersede?1.5:latest;
                    await uploading.Task.WaitAsync(ct);
                    if(supersede)scrub.Value=latest;
                    switchView=SetMode(window,true);
                    Check(Hidden(window),"pending view change stays shielded during scrub");
                }
                finally{uploading=null;finish.TrySetResult();}
                await switchView.WaitAsync(ct);
                Check(window.PublishedTimelineSeconds==latest&&window.PublishedStoredLayout?.TimelineSeconds==latest&&
                    window.PublishedActorSeconds==(float)(latest*.5)&&window.PublishedItemSeconds==Seconds(latest,0)&&
                    scrub.Value==latest,"view switch preserves "+(supersede?"newest queued seek":"in-flight seek"));
                await SetMode(window,false);
                Check(Published(window,latest),"settled view switch keeps exact time after scrub");
            }
        }
        Check(budget.UsedBytes==0,"absolute view releases mesh and frame ledger");
        var bodyClock=plan.Actor with{RoleKey=91,ActionIndex=2,ExactRow=absoluteRow with{Keys=new(91,0),
            Clip=plan.Entry.Script with{Ordinal=9},PrimaryRole=alias with{Key=91,StoredName="Additional character"}}};
        var maskRow=bodyClock.ExactRow! with{Clip=plan.Entry.Script with{Ordinal=12}};
        var a=bodyClock with{Start=.1,End=2,ActionIndex=4,ExactRow=maskRow};
        var b=bodyClock with{Start=2,End=6.3,ActionIndex=3,ExactRow=maskRow};
        plan=plan with{SecondActor=new(bodyClock,pair.ActorBinding){MaskActions=[a,b]}};
        await using(var layered=Open())
        {
            layered.EnableStoredView((frame,_)=>
            {
                var layout=(CinematicMixedStoredLayout)layoutCtor.Invoke([null,Matrix4x4.Identity,
                    Matrix4x4.CreateTranslation(2,0,0),new[]{frame.Items[0].PrimitiveTransforms["item"]},frame.TimelineSeconds,plan.Entry.Script]);
                typeof(CinematicMixedStoredLayout).GetProperty("SecondActorFromInPlace")!.SetValue(layout,Matrix4x4.CreateTranslation(4,0,0));
                return Task.FromResult(layout);
            });
            await layered.InitializeAsync();
            Check(Published(layered,plan.Start)&&Descendants(layered).OfType<TextBlock>().Any(t=>t.Text.Contains("scalar channels")),
                "separate view discloses joint-only masked playback");
            await SetMode(layered,true);
            await layered.SeekAsync(2.2);await layered.SeekAsync(2);
            var viewport=Views(layered).Single(v=>v.Camera is OrthographicCamera);
            var models=(Model3DGroup)((ModelVisual3D)viewport.Children[1]).Content;
            Check(models.Children.Count==3&&models.Children[1].Transform.Value.OffsetX==4&&
                Descendants(layered).OfType<TextBlock>().Any(t=>t.Text.Contains("Head track 0 s")),
                "second absolute actor switches the head clock at the exact boundary");
            invalid="mask";
            try{await layered.SeekAsync(1);throw new Exception("Wrong mask published.");}
            catch(InvalidOperationException)when(layered.LastFailure!=null){}
            finally{invalid="";}
            Check(Hidden(layered),"foreign mask receipt shields the entire view");
        }
        Check(budget.UsedBytes==0,"masked view releases both characters and items");
        foreach(int n in new[]{1,2,3})
        {
            plan=Plan(n);requests=0;
            await using(var window=Open())
            {
                window.EnableStoredView(Project);
                await window.InitializeAsync();
                long held=budget.UsedBytes;int baseline=uploads;
                Check(requests==0&&window.StoredView.IsChecked!=true&&Published(window,plan.Start),
                    "opening mixed preview requests no optional address or shared geometry");
                await SetMode(window,true);
                await window.SeekAsync(4.125);await window.SeekAsync(.75);
                var canvas=Descendants(window).OfType<CinematicRigCanvas>().Single();
                var viewport=Descendants(canvas).OfType<Viewport3D>().Single();
                var models=(Model3DGroup)((ModelVisual3D)viewport.Children[1]).Content;
                var origin=models.Children[0].Transform.Transform(new Point3D(1,2,0));
                Check(window.PublishedStoredLayout?.TimelineSeconds==.75&&uploads==baseline&&models.IsFrozen&&
                    models.Children.Count==n+1&&Math.Abs(origin.X-8)<1e-5&&Math.Abs(origin.Y-23)<1e-5&&
                    models.Children.Skip(1).Select((m,i)=>Math.Abs(m.Transform.Value.OffsetY-(20+Offset(.75,i)))<1e-5).All(x=>x),
                    $"{n} same-key items and actor rendered together with one owner and address after reverse seek");
                await window.SeekAsync(plan.End);
                Check(Hidden(window)&&window.PublishedStoredLayout==null,"shared endpoint clears the entire frame");
                await SetMode(window,false);
                Check(budget.UsedBytes==held&&Published(window,plan.Start)&&window.PublishedStoredLayout==null,
                    "switching off restores independent clocks, poses and reservation count");
                refuse=true;
                await SetMode(window,true);refuse=false;
                Check(window.StoredView.IsChecked==false&&Published(window,plan.Start)&&
                    Descendants(window).OfType<TextBlock>().Any(t=>t.Text.Contains("Unresolved moving reference.")),
                    "unsupported shared placement explains refusal and preserves separate preview");
                pending=Signal();window.StoredView.IsChecked=true;
                await pending.Task.WaitAsync(ct);
                Check(Hidden(window),"shared address loading cannot expose a partial frame");
                await SetMode(window,false);pending=null;
                Check(Published(window,plan.Start)&&budget.UsedBytes==held,"cancelled address request cannot republish after switch off");
                using(var pressure=budget.Reserve(budget.MaximumBytes-held-32768,"optional view pressure"))
                {
                    await SetMode(window,true);
                    Check(window.StoredView.IsChecked==false&&Published(window,plan.Start)&&window.LastFailure==null&&
                        budget.UsedBytes==held+pressure.Bytes,"shared memory refusal preserves independent view");
                }
                await SetMode(window,true);
                stale=true;
                try{await window.SeekAsync(.55);throw new Exception("Stale shared frame published.");}
                catch(InvalidDataException)when(window.LastFailure=="fixture stale group"){}
                finally{stale=false;}
                Check(Hidden(window)&&window.PublishedStoredLayout==null&&window.LastFailure=="fixture stale group",
                    "late source change shields shared frame and invalidates playback");
            }
            Check(budget.UsedBytes==0,"shared view releases its mesh and frame reservations");
        }

        var actorTwo=new CinematicMixedActorPlan(pair.Actor with{ActionIndex=5,RoleKey=90,End=6.3},pair.ActorBinding);
        // Use the actual nested client grid. Helix's perspective projection is
        // read from its camera core, WPF's item FieldOfView is horizontal.
        async Task CheckFits(int propCount,bool two)
        {
            plan=Plan(propCount) with{SecondActor=two?actorTwo:null,OmittedRoles=two?["unmatched bottle"]:[]};
            static Vector3[] Box(float w,float h,float d)=>Enumerable.Range(0,8).Select(i=>
                new Vector3((i&1)==0?-w:w,(i&2)==0?0:h,(i&4)==0?-d:d)).ToArray();
            var tall=Box(.012f,.44f,.012f);
            var wide=Box(.45f,.045f,.03f);
            var shaped=geometries[..propCount].Select((g,i)=>g with{Primitives=[part with{Positions=i%2==0?tall:wide}]}).ToArray();
            var people=Box(.195f,1.76f,.135f);
            CinematicMixedPreviewGroupFrame SampleFit(double at,CancellationToken token)
            {
                using var source=Sample(at,token);
                ModelAnimationFrame Person()=>(ModelAnimationFrame)actorCtor.Invoke([revision,
                    new Dictionary<string,MeshPrimitive>{{"actor",part with{Key="actor",Positions=people,
                        Bounds=new(new(-.195f,0,-.135f),new(.195f,1.76f,.135f))}}},budget.Reserve(1024,"tall actor")]);
                var second=plan.SecondActor==null?null:new CinematicMixedActorFrame(plan.SecondActor,(float)at,Person());
                return (CinematicMixedPreviewGroupFrame)frameCtor.Invoke([plan,at,(float)at,Person(),source.Items,
                    budget.Reserve(1024,"fit frame"),second]);
            }
            await using var window=new MixedCutscenePreviewWindow(plan,snapshot,shaped,SampleFit,Ensure,null,ct,Load,Upload,two?snapshot:null);
            var root=(FrameworkElement)window.Content;
            var actorViews=Descendants(window).OfType<AssetViewport>().ToArray();
            var props=Views(window);
            async Task SizeTo(double width,double height)
            {
                var size=new Size(width,height);root.Measure(size);root.Arrange(new Rect(size));root.UpdateLayout();
                await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            }
            await SizeTo(1144,721);
            await window.InitializeAsync();
            foreach(var size in new[]{new Size(1144,721),new Size(670,610),new Size(0,0),new Size(1570,730),new Size(1144,721)})
            {
                await SizeTo(size.Width,size.Height);
                if(size.Width==0)continue;
                foreach(var view in actorViews)
                {
                    var v=view.Viewport;var camera=(HelixToolkit.SharpDX.ICamera)v.CameraCore!;
                    double aspect=v.ActualWidth/v.ActualHeight;
                    var projection=camera.CreateViewMatrix()*camera.CreateProjectionMatrix((float)aspect);
                    var points=people.Select(p=>Vector4.Transform(new Vector4(p,1),projection)).ToArray();
                    var toolbar=(FrameworkElement)((FrameworkElement)((FrameworkElement)view.FindName("InspectionMode")).Parent).Parent;
                    double inset=toolbar.ActualHeight+toolbar.Margin.Top;
                    double y0=points.Min(p=>(1-p.Y/p.W)*.5*v.ActualHeight),y1=points.Max(p=>(1-p.Y/p.W)*.5*v.ActualHeight);
                    double fill=(y1-y0)/(v.ActualHeight-inset);
                    Console.WriteLine($"ACTOR FIT {plan.ActorCount}+{propCount} {size} tile={v.ActualWidth:F0}x{v.ActualHeight:F0} top={inset:F0} y={y0:F1}..{y1:F1} fill={fill:P1}");
                    Check(points.All(p=>p.W>0&&Math.Abs(p.X/p.W)<1)&&y0>=inset&&y1<v.ActualHeight&&fill is >=.50 and <=.81,
                        "character fills usable height below the toolbar without clipping");
                }
                for(int i=0;i<props.Length;i++)
                {
                    var v=props[i];var model=Model(v);
                    var camera=(PerspectiveCamera)v.Camera;
                    var f=camera.LookDirection;f.Normalize();var right=Vector3D.CrossProduct(f,camera.UpDirection);right.Normalize();
                    var up=Vector3D.CrossProduct(right,f);
                    double tx=Math.Tan(camera.FieldOfView*Math.PI/360),ty=tx*v.ActualHeight/v.ActualWidth;
                    double fit=0;
                    foreach(var point in ((MeshGeometry3D)model.Geometry).Positions)
                    {
                        var q=model.Transform.Transform(point)-camera.Position;
                        double z=Vector3D.DotProduct(q,f);
                        if(z<=camera.NearPlaneDistance||z>=camera.FarPlaneDistance)throw new Exception("Prop outside depth bounds.");
                        fit=Math.Max(fit,Math.Max(Math.Abs(Vector3D.DotProduct(q,right)/(tx*z)),Math.Abs(Vector3D.DotProduct(q,up)/(ty*z))));
                    }
                    Check(fit is >.38 and <.96,$"WPF {i} fits both axes at {v.ActualWidth:F0}x{v.ActualHeight:F0}, limiting projected fraction {fit:F3}");
                }
            }
            var subject=actorViews[0];
            var broad=Box(2.5f,.35f,.1f);
            subject.FrameIsolatedPose(new Dictionary<string,MeshPrimitive>{{"wide",part with{
                Positions=broad,Bounds=new(new(-2.5f,0,-.1f),new(2.5f,.35f,.1f))}}},mixed:true);
            var lens=(HelixToolkit.SharpDX.ICamera)subject.Viewport.CameraCore!;
            var viewProjection=lens.CreateViewMatrix()*lens.CreateProjectionMatrix(
                (float)(subject.Viewport.ActualWidth/subject.Viewport.ActualHeight));
            var corners=broad.Select(p=>Vector4.Transform(new Vector4(p,1),viewProjection)).ToArray();
            Check(corners.All(p=>p.W>0&&Math.Abs(p.X/p.W)<.86&&Math.Abs(p.Y/p.W)<1),
                "wide actor pose also fits the horizontal field of view");
            var manual=(HelixToolkit.Wpf.SharpDX.PerspectiveCamera)actorViews[0].Viewport.Camera!;
            actorViews[0].RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice,0,120)
                {RoutedEvent=System.Windows.Input.Mouse.PreviewMouseWheelEvent});
            manual.Position=new(8,3,2);manual.LookDirection=new(-5,-2,-1);
            var propCamera=(PerspectiveCamera)props[0].Camera;propCamera.Position=new(10,0,0);
            await SizeTo(690,650);await window.SeekAsync(3.2);
            Check(manual.Position==new Point3D(8,3,2)&&manual.LookDirection==new Vector3D(-5,-2,-1)&&
                props[0].Camera==propCamera&&propCamera.Position==new Point3D(10,0,0),"manual camera survives tile resize and seek");
            actorViews[0].FrameRegion();
            var direction=manual.LookDirection;direction.Normalize();var desired=new Vector3D(-5,-2,-1);desired.Normalize();
            Check(manual.Position!=new Point3D(8,3,2)&&(direction-desired).Length<.0001,"explicit Frame resumes fitting along the chosen heading");
        }
        await CheckFits(2,true);
        await CheckFits(3,false);
        await CheckFits(1,false);
        Check(budget.UsedBytes==0,"resized and restored cameras retain no frame or mesh leases");
        foreach(int count in new[]{1,2,3})
        {
            plan=Plan(count) with{SecondActor=actorTwo,OmittedRoles=["Another object (unmatched key)"]};
            int beforeLoads=loads;
            await using(var window=Open())
            {
                window.EnableStoredView(Project);
                await window.InitializeAsync();
                Check(loads==beforeLoads+2&&window.PublishedSecondActorSeconds==(float)(plan.Start*2)&&Published(window,plan.Start),
                    $"two actors and {count} items start in independent cameras with separate clocks");
                Check(new CinematicAnimationLibraryView.CutsceneChoice(plan.Entry,1,1){MixedGroup=plan}.DisplayLabel
                    .Contains($"Partial roles · {2+count} of {3+count} | 2 characters"),"browser counts both visible characters");
                var root=(FrameworkElement)window.Content;
                foreach(double width in new[]{680d,1024,1620,680})
                {
                    var size=new Size(width,700);
                    root.Measure(size);root.Arrange(new Rect(size));root.UpdateLayout();
                    var bounds=Descendants(window).Where(d=>d is Viewport3D or AssetViewport).Cast<FrameworkElement>()
                        .Select(v=>v.TransformToAncestor(root).TransformBounds(new Rect(v.RenderSize))).ToArray();
                    Check(bounds.Length==count+2&&bounds.All(b=>b.Width>185&&b.Height>70&&new Rect(size).Contains(b))&&
                        !bounds.Where((b,i)=>bounds.Skip(i+1).Any(b.IntersectsWith)).Any(),
                        $"two actor and {count} item tiles fit at width {width}");
                }
                await SetMode(window,true);
                await window.SeekAsync(4.1);await window.SeekAsync(.78);
                var canvas=Descendants(window).OfType<CinematicRigCanvas>().Single();
                var view=Descendants(canvas).OfType<Viewport3D>().Single();
                var models=(Model3DGroup)((ModelVisual3D)view.Children[1]).Content;
                Check(models.IsFrozen&&models.Children.Count==2+count&&
                    Math.Abs(models.Children[0].Transform.Value.OffsetY-22)<1e-5&&
                    Math.Abs(models.Children[1].Transform.Value.OffsetY-23)<1e-5&&
                    window.PublishedSecondActorSeconds==(float)(.78*2)&&window.PublishedStoredLayout?.SecondActorFromInPlace!=null,
                    $"two same-key actor meshes and {count} items apply distinct placements in one shared camera");
                root.Measure(new Size(1100,700));root.Arrange(new Rect(0,0,1100,700));root.UpdateLayout();
                var lens=(OrthographicCamera)view.Camera;
                double widthBefore=lens.Width;
                canvas.PresentMixed(1,models,(new(-50,-1,0),new(80,1,1)));
                Check(lens.Width>widthBefore&&lens.Width>130&&ReferenceEquals(((ModelVisual3D)view.Children[1]).Content,models),
                    "camera lead widens framing without replacing the visible meshes");
                await SetMode(window,false);
                Check(Published(window,.78)&&window.PublishedSecondActorSeconds==(float)(.78*2),
                    "two independent character clocks survive view changes");
                await window.SeekAsync(plan.End);
                Check(Hidden(window)&&window.PublishedSecondActorSeconds==null,"second actor clears at exclusive end");
            }
            Check(budget.UsedBytes==0,"both character view leases released");
        }
        foreach(string failure in new[]{"missingSecond","wrongSecond","foreignSecond","secondUpload"})
        {
            await using(var w=Open())
            {
                await w.InitializeAsync();
                int before=uploads;
                invalid=failure;
                try{await w.SeekAsync(2);throw new Exception("Invalid second actor published.");}
                catch(InvalidOperationException)when(w.LastFailure!=null){}
                finally{invalid="";}
                Check(Hidden(w)&&w.PublishedSecondActorSeconds==null&&uploads-before==(failure=="secondUpload"?2:0),
                    $"two-character receipt refused and fully shielded on {failure}");
            }
            Check(budget.UsedBytes==0,"second actor failure releases both frames and all props");
        }
        plan=Plan(3);
        foreach(string fault in new[]{"count","plan","identity","order","keys","matrix","perspective","clock","actor","stale","upload"})
        {
            await using(var w=Open())
            {
                await w.InitializeAsync();
                var old=Views(w).Select(v=>Model(v).Transform).ToArray();
                int before=uploads;
                invalid=fault;stale=fault=="stale";uploadFailure=fault=="upload";
                try{await w.SeekAsync(2.3);throw new Exception("Invalid group admitted: "+fault);}
                catch(Exception)when(w.LastFailure!=null){}
                finally{invalid="";stale=uploadFailure=false;}
                Check(Hidden(w)&&Views(w).Select(v=>Model(v).Transform).SequenceEqual(old)&&
                    uploads-before==(fault is "stale" or "upload"?1:0),$"group {fault} refusal cannot mutate a subset or publish clocks");
            }
            Check(budget.UsedBytes==0,$"group {fault} rejection releases its owner");
        }

        foreach(bool dual in new[]{false,true})
        foreach(string end in new[]{"publish","seek","close"})
        {
            plan=Plan(3) with{SecondActor=dual?actorTwo:null};
            await using var w=Open();
            await w.InitializeAsync();
            long held=budget.UsedBytes;
            w.RetainPresentationOverride=()=>{retained++;return new CallbackLease(()=>released++);};
            sampling=Signal();preparing=Signal();uploading=Signal();finish=Signal();
            var play=Descendants(w).OfType<Button>().Single(b=>Equals(b.Content,"Play"));
            try
            {
                play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await sampling.Task.WaitAsync(ct);
                Check(Published(w,plan.Start)&&retained==released,"group preparation keeps the prior complete presentation");
                sampling=null;preparing.TrySetResult();
                await uploading.Task.WaitAsync(ct);
                Check(Published(w,plan.Start)&&retained==released+plan.ActorCount&&budget.UsedBytes==held+(1+plan.ActorCount)*1024&&
                    (!dual||w.PublishedSecondActorSeconds==(float)(plan.Start*2)),
                    "actor mutation retains prior image, all original item poses, clocks and frame owner");
                play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if(end=="publish")
                {
                    uploading=null;finish.TrySetResult();
                    while(retained!=released)await Task.Delay(5,ct);
                    Check(w.PublishedTimelineSeconds is {} at&&at>plan.Start&&Published(w,at)&&budget.UsedBytes==held&&
                        (!dual||w.PublishedSecondActorSeconds==(float)(at*2)),
                        "retained image hands off to one qualified group and releases its frame");
                }
                else
                {
                    bool close=end=="close";
                    var next=close?w.DisposeAsync().AsTask():w.SeekAsync(2.25);
                    Check(Hidden(w)&&!next.IsCompleted,"explicit seek or close immediately shields a pending group");
                    uploading=null;finish.TrySetResult();await next.WaitAsync(ct);
                    Check(retained==released&&(close?Hidden(w)&&budget.UsedBytes==0:Published(w,2.25)&&budget.UsedBytes==held),
                        close?"group close drains retained presentation and source":"superseded group upload cannot publish over a seek");
                }
            }
            finally{sampling=uploading=null;preparing.TrySetResult();finish.TrySetResult();}
        }
        Check(budget.UsedBytes==0,"all group transactions settled");
    }
}

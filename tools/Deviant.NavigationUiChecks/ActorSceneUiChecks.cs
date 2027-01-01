using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using Choice=Deviant.Desktop.CinematicAnimationLibraryView.CutsceneChoice;

internal static class ActorSceneUiChecks
{
    private static void Need(bool ok,string reason)
    {if(!ok)throw new InvalidDataException(reason);}
    private static void Inject(object target,string field,object value)=>
        target.GetType().GetField(field,BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(target,value);

    // Never call Show, ShowDialog or screen capture. The detached provider below takes the
    // same selected entry through the full production session and WPF preview.
    public static void Run(string input)
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml")});
        ThemePalette.Initialize(app,false);
        var dispatcher=Dispatcher.CurrentDispatcher;var pump=new DispatcherFrame();
        var previous=SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        try
        {
            var run=CheckAsync(input);
            _=run.ContinueWith(_=>dispatcher.BeginInvoke(new Action(()=>pump.Continue=false)),TaskScheduler.Default);
            Dispatcher.PushFrame(pump);run.GetAwaiter().GetResult();
            Need(app.Windows.Cast<Window>().All(w=>!w.IsVisible),"A foreground window was shown.");
        }
        finally{SynchronizationContext.SetSynchronizationContext(previous);ThemePalette.Dispose();}
    }
    private static async Task CheckAsync(string input)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(180));var ct=deadline.Token;
        var watch=Stopwatch.StartNew();
        var budget=new AssetMemoryBudget(768L<<20);
        var path=ArchiveReader.ResolveIndex(input);
        using var idx=SourceIdentity.OpenPinned(path);using var dep=SourceIdentity.OpenPinned(Path.ChangeExtension(path,".dep"));
        Need(RandomAccess.GetLength(idx)==10465049&&RandomAccess.GetLength(dep)==26030856,"metadata size");
        long charged=2*10465049+(128L<<20);
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,bytes)=>
        {
            ct.ThrowIfCancellationRequested();
            if(bytes<=0||Interlocked.Add(ref charged,bytes)>(1280L<<20))throw new InvalidOperationException("Read cap");
        });
        try
        {
            var source=await Task.Run(()=>new ArchiveReader().OpenAsync(path,cancellationToken:ct),ct);
            Need(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"&&source.ReliableVolumeStamps,"revision");
            using var index=await Task.Run(()=>MovieCinematicBulkIndex.ReadAsync(source,budget,token:ct),ct);
            using var registry=await Task.Run(()=>CinematicRegistryRoleIndex.ReadAsync(source,index,budget,ct),ct);
            using var compatibility=await Task.Run(()=>CinematicRigCompatibilityIndex.ReadAsync(source,index,registry,budget,ct),ct);
            Need(index.CompleteCandidateScope&&!registry.AuthoredPathsPartial,"metadata coverage");
            long start=budget.UsedBytes;
            Console.WriteLine($"BASE reads={charged} retained={start}");
            var research=new MovieActorRoleView();
            research.Bind(source,budget);
            Inject(research,"bulkIndex",index);Inject(research,"registryRoleIndex",registry);Inject(research,"rigCompatibilityIndex",compatibility);
            var library=new CinematicAnimationLibraryView();
            library.Bind(research,budget);
            Inject(library,"projectedCinematic",index);Inject(library,"projectedRegistry",registry);Inject(library,"projectedCompatibility",compatibility);
            T Named<T>(string name) where T:FrameworkElement=>(T)library.FindName(name)!;
            var list=Named<ListBox>("CutsceneList");
            var filter=Named<CheckBox>("ActorSceneCandidates");var mixed=Named<CheckBox>("MixedActorItemCandidates");
            var search=Named<TextBox>("CutsceneSearch");var button=Named<Button>("PreviewActorScene");
            var mixedButton=Named<Button>("PreviewMixedCutscene");
            Choice[] Page()=>list.Items.Cast<Choice>().ToArray();
            void Find(string term){search.Text=term;library.RefreshIfIndexed();}
            int attempts=0;
            CinematicCutsceneEntry? requested=null;
            Exception? fault=null;
            bool cancel=false;
            research.MixedSequenceProvider=(_,_,_,_,_)=>throw new Exception("Wrong provider");
            research.ActorSceneProvider=async (i,r,k,e,t)=>
            {
                attempts++;
                if(cancel){await Task.Delay(Timeout.Infinite,t);return;}
                try
                {
                    Need(ReferenceEquals(i,index)&&ReferenceEquals(r,registry)&&ReferenceEquals(k,compatibility)&&ReferenceEquals(requested,e),"selection drift");
                    using var linked=CancellationTokenSource.CreateLinkedTokenSource(t,ct);
                    await using var refs=new CatalogReferenceProvider(source,budget);
                    await using var catalog=new TextureCatalogSession(source,e.Revision,referenceProvider:refs);
                    using var paused=catalog.PauseBackgroundDiscovery();await using var texture=new NativeTextureSession(catalog);
                    var models=new NativeModelSession(texture,budget);
                    using var session=await Task.Run(()=>CinematicActorSceneSession.OpenAsync(source,i,r,k,e,refs,models,budget,linked.Token),linked.Token);
                    await CheckWindow(session,linked.Token);
                }
                catch(Exception error){fault=error;throw;}
            };
            try
            {
                using(AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>throw new Exception("Read while filtering")))
                {
                    Named<RadioButton>("BrowseByCutscene").IsChecked=true;
                    Need(filter.IsChecked!=true&&button.Visibility==Visibility.Collapsed&&Page().All(p=>p.ActorScene==null),"default changed");
                    filter.IsChecked=true;Find("");
                    Need(Page().Length==9&&Page().All(x=>x.ActorScene!=null)&&attempts==0&&!button.IsEnabled,"candidate scope");
                    Console.WriteLine("PASS list "+string.Join(" | ",Page().Select(p=>p.DisplayLabel)));
                    foreach(var (term,ordinal) in new[]{("MusicStoreDoor",114000),("StudioDoor",240469)})
                    {
                        mixed.IsChecked=true;Find(term);
                        list.SelectedItem=Page().Single(p=>p.Entry.Script.Ordinal==ordinal);
                        Need(filter.IsChecked!=true&&button.Visibility==Visibility.Collapsed&&mixedButton.IsEnabled,"mixed path changed");
                        filter.IsChecked=true;Find(term);
                        Need(mixed.IsChecked!=true&&Page().Length==0&&button.Visibility==Visibility.Collapsed,"stale selection");
                    }
                    Find("obChairHank");
                    var one=Page().Single(x=>x.Entry.Script.Ordinal==292428&&x.Entry.ListStart==732);
                    list.SelectedItem=one;Need(button.IsEnabled&&one.DisplayLabel.Contains("Hank + obChairHank"),"pair label");
                    var locator=new CinematicCutsceneLocator(one.Entry.Revision,one.Entry.Script,one.Entry.ScriptSha256,one.Entry.TrailerStart,
                        one.Entry.TrailerSha256,one.Entry.ListStart,one.Entry.ListEnd,one.Entry.ListSha256,one.Entry.DeclaredActions,one.Entry.QualifiedActions,true);
                    Need(library.TryRevealExactCutscene(locator)&&filter.IsChecked==false&&button.Visibility==Visibility.Collapsed,"linked navigation");
                    filter.IsChecked=true;Find("mRunAtDoor");
                    list.SelectedItem=Page().Single(x=>x.Entry.Script.Ordinal==304568);
                    cancel=true;button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Need(library.IsProcessing,"busy gate");
                    library.Cancel();while(library.IsProcessing)await Task.Delay(5,ct);
                    Need(attempts==1&&!research.IsProcessing&&!button.IsEnabled,"provider cancellation");
                    cancel=false;
                }
                foreach(var (ordinal,listOffset,term,expected) in new[]{(304568,427,"obArmouredDoor","Luther + obArmouredDoor"),(292428,732,"obChairHank","Hank + obChairHank")})
                {
                    ThemePalette.Dispose();ThemePalette.Initialize(Application.Current,ordinal==292428);
                    Find(term);
                    var choice=Page().Single(p=>p.Entry.Script.Ordinal==ordinal&&p.Entry.ListStart==listOffset);
                    list.SelectedItem=choice;
                    Need(choice.DisplayLabel.StartsWith(expected,StringComparison.Ordinal)&&button.IsEnabled&&!mixedButton.IsEnabled,"wrong choice");
                    var plan=choice.ActorScene!;
                    var entry=choice.Entry;var activity=entry.Activity!;
                    foreach(var bad in new[]{entry with{Complete=false},entry with{ExactIndexedAnimations=[plan.Actor.ExactRow!]},
                        entry with{Activity=activity with{Actions=[plan.Actor,plan.SceneObject with{Start=plan.Start+.1}]}},
                        entry with{Activity=activity with{Actions=[plan.Actor,plan.SceneObject,plan.SceneObject]}}})
                        Need(CinematicActorScenePlan.TryPlan(bad,registry,compatibility)==null,"gap, duplicate or missing role admitted");
                    requested=entry;
                    long held=budget.UsedBytes;
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    while(library.IsProcessing)await Task.Delay(10,ct);
                    if(fault!=null)throw new InvalidOperationException("Detached provider failed.",fault);
                    Need(button.IsEnabled&&library.ActivityStatus.Contains("preview complete")&&budget.UsedBytes==held,"return or ledger "+library.ActivityStatus);
                }
                Need(attempts==3,"duplicate preview");
            }
            finally{library.Bind(null,null);}
            Need(budget.UsedBytes==start,"browse lease leak");
        }
        finally
        {
            Console.WriteLine($"BUDGET charged={charged} peak={budget.PeakBytes} final={budget.UsedBytes} elapsed={watch.Elapsed.TotalSeconds:F2}");
            Need(budget.UsedBytes==0,"undisposed leases");
        }
    }

    private static async Task CheckWindow(CinematicActorSceneSession session,CancellationToken ct)
    {
        var plan=session.Plan;var budget=session.ActorModel.MemoryBudget;long held=budget.UsedBytes;
        using var close=CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var noReads=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>throw new InvalidOperationException("read while sampling"));
        await using(var w=new ActorScenePreviewWindow(session,null,close.Token))
        {
            var root=(FrameworkElement)w.Content;
            Need(!w.IsVisible&&w.IsBlank&&!w.Play.IsEnabled&&w.Shared.IsChecked!=true,"detached start");
            await w.InitializeAsync();
            Need(w.PublishedTime==plan.Start&&w.Time.Value==plan.Start&&!w.IsBlank&&w.HasPublished,"first frame");
            var canvases=Tree(root).OfType<CinematicRigCanvas>().ToArray();
            Need(canvases.Length==3,"canvas count");
            static Model3DGroup Models(CinematicRigCanvas c)=>(Model3DGroup)((ModelVisual3D)c.Children.OfType<Viewport3D>().Single().Children[1]).Content;
            void Arrange(double width,double height)
            {
                root.Measure(new Size(width,height));root.Arrange(new Rect(0,0,width,height));root.UpdateLayout();
            }
            Arrange(1040,660);
            var original=Models(canvases[0]);var initial=Models(canvases[1]);
            Need(original.IsFrozen&&initial.IsFrozen&&initial.Children.Count==session.SceneGeometry.Primitives.Count,"isolated mesh receipt");
            var initialMatrices=initial.Children.Select(p=>p.Transform.Value).ToArray();
            using(var proof=session.SampleAt(plan.Start,ct))
                SceneReferenceChecks.Verify(session.SceneReference,session.SceneGeometry,proof.ActorRoot,plan.SceneObject.ExactRow!.ActionStart);
            Need(w.RestPose.Visibility==Visibility.Collapsed&&w.RestPose.IsChecked==false,"comparison defaults");
            w.Shared.IsChecked=true;
            var shared=Models(canvases[2]);
            Need(ReferenceEquals(original,shared.Children[0])&&ReferenceEquals(initial,shared.Children[1]),"toggle resampled frame");
            Need(w.RestPose.IsEnabled&&w.RestPose.Visibility==Visibility.Visible,"comparison unavailable");
            w.RestPose.IsChecked=true;
            var comparison=Models(canvases[2]);
            var rest=(Model3DGroup)comparison.Children[1];
            Need(w.PublishedTime==plan.Start&&ReferenceEquals(comparison.Children[0],original),"comparison resampled actor");
            if(session.UsesAbsoluteObject)
                Need(!initialMatrices.SequenceEqual(rest.Children.Select(p=>p.Transform.Value)),"absolute object override was not shown");
            int part=0;
            foreach(var key in session.SceneGeometry.Primitives.Select(p=>p.Key))
            {
                var m=session.SceneReference!.RestTransforms[key];
                var actual=rest.Children[part++].Transform.Value;
                Need(actual.OffsetX==m.M41&&actual.OffsetY==m.M42&&actual.OffsetZ==m.M43,"wrong rest render");
            }
            w.RestPose.IsChecked=false;
            Need(ReferenceEquals(Models(canvases[2]),shared),"original frame not restored");
            Arrange(696,482);
            var bitmap=new RenderTargetBitmap(560,320,96*560/canvases[2].ActualWidth,96*320/canvases[2].ActualHeight,PixelFormats.Pbgra32);
            bitmap.Render(canvases[2]);var buffer=new byte[560*320*4];bitmap.CopyPixels(buffer,560*4,0);
            int cyan=0,amber=0;
            for(int y=40;y<280;y++)for(int x=0;x<560;x++)
            {
                int i=4*(y*560+x);int b=buffer[i],g=buffer[i+1],r=buffer[i+2];
                if(b>r+30&&g>r+26&&b>g)cyan++;
                if(r>g+16&&g>b+23)amber++;
            }
            Need(cyan>0&&amber>0,"missing mesh pixels");
            double mid=(plan.Start+plan.End)*.5;
            w.Time.Value=mid;while(w.IsBlank&&w.LastFailure==null)await Task.Delay(5,ct);
            Need(w.PublishedTime==mid&&w.LastFailure==null,"slider seek");
            w.Play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            while(w.PublishedTime<=mid&&w.IsPlaying)await Task.Delay(10,ct);
            w.Play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Need(w.PublishedTime>mid&&!w.IsPlaying&&!w.IsBlank,"timed play and pause");
            await w.SeekAsync(Math.BitDecrement(plan.End));
            Need(w.PublishedTime==Math.BitDecrement(plan.End),"predecessor rounded");
            await w.SeekAsync(plan.End);Need(w.IsBlank&&w.PublishedTime==null,"exclusive end retained receipt");
            await w.SeekAsync(plan.Start);w.Shared.IsChecked=false;Arrange(1040,660);
            Need(initialMatrices.SequenceEqual(Models(canvases[1]).Children.Select(p=>p.Transform.Value))&&w.PublishedTime==plan.Start,"reverse");
            var older=w.SeekAsync(mid);var latest=w.SeekAsync(plan.Start);
            await Task.WhenAll(older,latest);Need(w.PublishedTime==plan.Start,"stale seek publication");
            var pending=w.SeekAsync(mid);close.Cancel();
            try{await pending;}catch(OperationCanceledException){}
            Need(w.IsBlank&&w.LastFailure==null,"cancel shield");
            Console.WriteLine($"PASS UI {plan.Entry.Script.Ordinal}/{plan.Entry.ListStart} title={w.Title} cyan={cyan} amber={amber} play/pause, seek, switch, close");
        }
        Need(budget.UsedBytes==held,"window lease leak");
    }

    private static IEnumerable<DependencyObject> Tree(DependencyObject node)
    {
        yield return node;
        foreach(var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach(var next in Tree(child))yield return next;
    }
}

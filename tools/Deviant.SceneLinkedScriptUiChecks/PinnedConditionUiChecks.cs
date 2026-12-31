using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using Deviant.Formats.Narrative;

internal static partial class Program
{
    // No window or navigation outside the test. Only seed the scene-to-script lookup with
    // two individually verified links, avoiding the all-script census.
    private sealed class ConditionNavigation : IAssetNavigator
    {
        public ResourceIdentity? Id;
        public SourceRevision? Revision;
        public Task OpenAsync(ResourceIdentity id,SourceRevision revision,CancellationToken token=default)
        {
            token.ThrowIfCancellationRequested();
            Id=id;Revision=revision;return Task.CompletedTask;
        }
    }

    private static async Task CheckConditions(string path,CancellationToken token)
    {
        static void Check(bool ok,string label)
        {
            if(!ok)throw new InvalidDataException("Condition UI: "+label);
        }
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
        static T Get<T>(FrameworkElement element,string name) where T:FrameworkElement => (T)element.FindName(name);
        static void Click(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static void Field(object owner,string name,object value)=>owner.GetType().GetField(name,flags)!.SetValue(owner,value);
        const int indexBytes=10465049;
        Check(Path.IsPathFullyQualified(path)&&new FileInfo(path).Length==indexBytes&&
            new FileInfo(Path.ChangeExtension(path,".dep")).Length==26030856,"pinned metadata sizes");
        long bytes=2L*indexBytes+26030856;
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,n)=>{
            token.ThrowIfCancellationRequested();
            if(n<0||Interlocked.Add(ref bytes,n)>192L<<20)throw new Exception("Read limit");
        });
        var snapshot=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        Check(snapshot.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"&&
            snapshot.IndexStamp.Reliable,"pinned index");
        var budget=new AssetMemoryBudget(512L<<20);
        await using var pin=ArchiveSourceSession.Acquire(snapshot,budget.Reserve);
        using var registry=await SceneGameObjectRegistryIndex.ReadAsync(snapshot,budget,token);
        var outside=await ReadSection(snapshot,61016,token);
        var car=await ReadSection(snapshot,64905,token);
        using var catalog=new ActualSectionFixture(snapshot,[outside,car]);
        var nav=new ConditionNavigation();
        var view=new SceneView{LinkedScriptBudgetProvider=()=>budget,AssetNavigator=nav,
            FontFamily=new FontFamily("Segoe UI"),FontSize=13,UseLayoutRounding=true};
        TextOptions.SetTextFormattingMode(view,TextFormattingMode.Display);
        var fields=typeof(SceneView);
        T Private<T>(string name)=>(T)fields.GetField(name,flags)!.GetValue(view)!;
        var links=Get<ListBox>(view,"LinkedScriptRowsList");
        var timelines=Get<ListBox>(view,"LinkedTimelineList");
        var actions=Get<TextBox>(view,"LinkedTimelineActions");
        var inspector=Get<TabControl>(view,"SceneInspectorTabs");
        var column=(ColumnDefinition)view.FindName("InspectorColumn");
        var linkedTab=inspector.Items.OfType<TabItem>().Single(t=>Equals(t.Header,"Linked scripts"));
        var scroll=Private<ScrollViewer>("linkedScroll");
        var size=new Size();
        async Task Settle()
        {
            for(int i=0;i<4;i++)
            {
                view.Measure(size);view.Arrange(new Rect(size));view.UpdateLayout();
                await view.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background,token);
            }
        }
        async Task Layout(int clientWidth,int clientHeight,int inspectorWidth)
        {
            // Measured desktop chrome at 96 dpi: explorer rail and scene workspace headers.
            size=new Size(clientWidth-228,clientHeight-91);
            inspector.SelectedItem=linkedTab;
            await Settle();
            if(Get<DockPanel>(view,"SceneInspector").Visibility!=Visibility.Visible)Click(Get<Button>(view,"InspectorToggle"));
            column.Width=new GridLength(inspectorWidth);
            await Settle();
            Check(!view.IsVisible&&column.ActualWidth==inspectorWidth&&scroll.ViewportHeight>100&&scroll.ScrollableWidth<1,
                $"actual unshown scene inspector size {column.ActualWidth}, scroll {scroll.ViewportHeight} x {scroll.ScrollableWidth}");
            if(actions.Visibility==Visibility.Visible)
                Check(links.ActualHeight>=70&&timelines.ActualHeight>=85&&actions.ActualHeight>=100&&
                    timelines.Items.Count>0&&
                    actions.ViewportHeight>50,"full pane and inner viewports");
            Console.WriteLine($"PASS {clientWidth}x{clientHeight} @ {column.ActualWidth}: scripts {links.ActualHeight}, list {timelines.ActualHeight}, actions {actions.ActualHeight}, scroll {scroll.ScrollableHeight}.");
        }
        void Visible(FrameworkElement item,string label)
        {
            var point=item.TranslatePoint(default,scroll);
            Check(item.Visibility==Visibility.Visible&&item.ActualWidth>0&&item.ActualHeight>0&&point.Y>=-1&&
                point.Y+item.ActualHeight<=scroll.ViewportHeight+1&&point.X>=-1&&point.X+item.ActualWidth<=scroll.ViewportWidth+1,
                $"{label} at {point} size {item.ActualWidth}x{item.ActualHeight} viewport {scroll.ViewportWidth}x{scroll.ViewportHeight} offset {scroll.VerticalOffset}");
        }
        async Task CheckWheel()
        {
            scroll.ScrollToTop();await Settle();
            var title=Get<TextBlock>(view,"LinkedScriptStatus");
            Visible(title,"reachable header");
            // Raise only a routed event in the unshown control. The one-row inner list
            // has no vertical range and must pass the wheel on to its enclosing pane.
            var item=(ListBoxItem)links.ItemContainerGenerator.ContainerFromIndex(0)!;
            item.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice,0,-120){RoutedEvent=Mouse.PreviewMouseWheelEvent});
            await Settle();
            Check(scroll.VerticalOffset>0,"nested wheel at the end of the script list");
        }
        void SelectedRow()
        {
            var item=(ListBoxItem)timelines.ItemContainerGenerator.ContainerFromItem(timelines.SelectedItem)!;
            var top=item.TranslatePoint(default,timelines).Y;
            Check(item.IsSelected&&top>=0&&item.ActualHeight>0&&top+item.ActualHeight<=timelines.ActualHeight,
                $"selected cutscene row inside the list, top {top} height {item.ActualHeight} of {timelines.ActualHeight}");
        }
        async Task ReachControls()
        {
            long before=bytes;
            foreach(var control in new FrameworkElement[]{Get<Button>(view,"IndexLinkedScriptsButton"),
                Get<TextBox>(view,"LinkedScriptSearch"),links,Get<Button>(view,"FindLinkedTimelinesButton"),
                Get<Button>(view,"FindLinkedAnimationsButton"),timelines,actions,Private<Button>("conditionButton")})
            {
                control.BringIntoView();
                await Settle();
                Visible(control,control.Name);
            }
            Check(bytes==before,"scrolling must not acquire data");
        }
        var theme=fields.Assembly.GetType("Deviant.Desktop.ThemePalette",true)!;
        void Palette(bool light)
        {
            theme.GetMethod("Dispose")!.Invoke(null,null);
            theme.GetMethod("Initialize")!.Invoke(null,[Application.Current,light]);
        }
        void Readable(SceneConditionPanel element,bool light)
        {
            // The unshown control has no Window to propagate a live palette switch.
            foreach(string key in new[]{"WindowForeground","SurfaceBackground","ControlForeground","ControlBackground"})
                element.Resources[key]=Application.Current.Resources[key];
            var panel=Get<TextBlock>(element,"Title");
            var fg=(SolidColorBrush)panel.Foreground;
            var bg=(SolidColorBrush)element.Background;
            static double L(Color c)=>.2126*c.ScR+.7152*c.ScG+.0722*c.ScB;
            double l1=L(fg.Color),l2=L(bg.Color);
            Check((Math.Max(l1,l2)+.05)/(Math.Min(l1,l2)+.05)>=4.5&&(SystemParameters.HighContrast||light==(l1<l2)),
                $"contrast light={light} {fg.Color}/{bg.Color}");
            Check(panel.ActualHeight>0&&Get<ScrollViewer>(element,"Scroll").ScrollableWidth<1,"narrow wrapped layout");
            Console.WriteLine($"PASS unshown {element.ActualWidth}px panel {fg.Color}/{bg.Color}, contrast {(Math.Max(l1,l2)+.05)/(Math.Min(l1,l2)+.05):F2}.");
        }
        async Task Drain()
        {
            await Task.WhenAll(Private<HashSet<Task>>("conditionWork").ToArray());
            await view.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background,token);
        }
        try
        {
            Palette(false);
            Field(view,"session",catalog);
            Field(view,"linkedIndex",registry);
            async Task SelectScript(SceneLoadedSection scene,int ordinal,string hash)
            {
                var document=scene.Result.Value!;
                var sourceLinks=await registry.ReadScriptAsync(ordinal,token);
                var link=sourceLinks.First(l=>l.ScriptSha256==hash&&registry.MatchesDecodedScene(l,document));
                Check(link.Root!.DependencySha256=="c47f0fde7bd550ac88fca73ce67c97500460b788af5add98d18e756892ffee9e","scene root source");
                Field(registry,"linksByScene",new Dictionary<ResourceIdentity,SceneScriptGameObjectLink[]>{{document.SourceContainer,[link]}});
                Field(view,"section",scene);
                Get<TextBlock>(view,"LinkedScriptRange").Text="1–1 / 1";
                var row=Activator.CreateInstance(fields.GetNestedType("LinkedScriptRow",BindingFlags.NonPublic)!,link)!;
                links.ItemsSource=new[]{row};links.SelectedIndex=0;
                await view.FindSceneLinkedTimelinesAsync(token);
                Check(timelines.Items.Count>0,"verified scene script timeline");
            }
            void SelectTimeline(int start)
            {
                long before=bytes;
                timelines.SelectedItem=timelines.Items.Cast<object>().Single(x=>
                    ((SceneLinkedTimelineEntry)x.GetType().GetProperty("Timeline")!.GetValue(x)!).Offset==start);
                Check(bytes==before,"selection made no reads");
            }
            await SelectScript(outside,232613,"75e332e1cdffdc81d5a36cc1d48dde04626603a3c5c992fc456e8bec166ec71b");
            // Keep the wrapped status from the packaged test without indexing unrelated scripts.
            Get<TextBlock>(view,"Footer").Text="2 entities without supported node placement";
            Get<TextBlock>(view,"LinkedScriptStatus").Text="112 stored script references. 14 distinct known authored targets. 13 verified in this loaded view; 1 unverified. Select a script to find its cutscenes. Runtime activation and actor placement unverified.";
            await Layout(1584,861,272);
            await CheckWheel();
            SelectTimeline(16919);
            await Layout(1584,861,272);
            Visible(timelines,"selected cutscene");
            SelectedRow();
            Visible(actions,"selected action list");
            await Layout(1280,720,244);
            await Layout(1024,600,202);
            await ReachControls();
            await Layout(2560,1365,408);
            var button=Private<Button>("conditionButton");
            var panel=Private<SceneConditionPanel>("conditionPanel");
            var details=Get<Expander>(panel,"Source");
            var declaration=Get<StackPanel>(panel,"Declaration");
            string Text(string id)=>Get<TextBlock>(panel,id).Text;
            await Layout(1280,720,244);
            inspector.SelectedIndex=0;await Settle();inspector.SelectedItem=linkedTab;await Settle();
            SelectTimeline(513);SelectTimeline(16919);await Settle();
            Check(ReferenceEquals(linkedTab.Content,scroll)&&((Panel)button.Parent).Children.OfType<Button>().Count()==3&&
                Get<Button>(view,"LinkedTimelinePrevious").Visibility==Visibility.Collapsed&&
                Get<Button>(view,"LinkedTimelineNext").Visibility==Visibility.Collapsed&&
                ((Panel)panel.Parent).Children.OfType<SceneConditionPanel>().Count()==1,"single pane across tab changes");
            Visible(button,"condition action");
            SelectedRow();
            async Task Open(int expectedBytes)
            {
                Check(button.Visibility==Visibility.Visible,"action available");
                long start=bytes;
                Click(button);await Drain();await Settle();
                Check(panel.Visibility==Visibility.Visible&&!details.IsExpanded&&declaration.Visibility==Visibility.Collapsed&&
                    Text("Status").StartsWith("Reference resolved.")&&bytes-start==expectedBytes,
                    $"verified condition ({Text("Status")}, {bytes-start} bytes)");
                Check(!string.IsNullOrWhiteSpace(Text("Title"))&&!Text("Title").Contains('<')&&
                    Text("Notice").Contains("unknown")&&Text("Timing").Contains("Action"),"safe condition text");
            }
            long baseline=budget.UsedBytes;
            await Open(102333);
            Check(Text("Owner").Contains("in this script")&&Text("Timing").Contains("Action 17"),"local expression");
            Visible(panel,"condition detail viewport");
            Readable(panel,false);Palette(true);await Settle();Readable(panel,true);
            var local=Private<MovieConditionInspection>("conditionResult").GetCurrent();
            var sample=local.References.Single();
            // Isolate presentation controls from the actual source graph.
            var simulated=new SceneConditionPanel{Visibility=Visibility.Visible};
            var ambiguous=sample with {Status=MovieConditionStatus.Ambiguous,Declaration=null,Reason="Duplicate"};
            var unknown=sample with {Status=MovieConditionStatus.IncompleteScope,Declaration=null};
            var unsafeLabel=sample with {Declaration=sample.Declaration! with {Name="<tag>",OwnerLabel="<owner>"}};
            var testGraph=local with {References=[ambiguous,unknown,unsafeLabel]};
            typeof(SceneConditionPanel).GetMethod("Present",flags)!.Invoke(simulated,[testGraph,new[]{0,1,2},false]);
            var choices=Get<ComboBox>(simulated,"Entries");
            Check(Get<Button>(simulated,"ViewOwner").Visibility==Visibility.Collapsed&&
                Get<TextBlock>(simulated,"Owner").Text.Contains("More than one"),"ambiguous owner withheld");
            choices.SelectedIndex=1;
            Check(Get<TextBlock>(simulated,"Owner").Text.Contains("could not rule out")&&
                Get<Button>(simulated,"ViewOwner").Visibility==Visibility.Collapsed,"incomplete scope withheld");
            choices.SelectedIndex=2;
            Check(!Get<TextBlock>(simulated,"Title").Text.Contains('<')&&!Get<TextBlock>(simulated,"Owner").Text.Contains('<'),
                "untrusted labels suppressed");
            long beforeNavigation=bytes;
            Click(Get<Button>(panel,"ViewOwner"));
            Check(Text("OwnerDetails").Contains("AF74424EAEF9E6C3")&&Text("OwnerDetails").Contains("102057"),"local owner focus");
            Click(Get<Button>(panel,"OpenRecord"));
            Check(nav.Id==new ResourceIdentity(snapshot.IndexContentId,232613)&&nav.Revision==catalog.Revision,"local revision navigation");
            details.IsExpanded=true;
            Check(Get<TextBox>(panel,"SourceText").Text.Contains("21578"),"exact key location");
            Click(Get<Button>(panel,"Jump"));
            await Settle();
            Visible(actions,"action 17 viewport");
            SelectedRow();
            int line=actions.GetLineIndexFromCharacterIndex(actions.SelectionStart);
            Check(line>0&&line>=actions.GetFirstVisibleLineIndex()&&line<=actions.GetLastVisibleLineIndex()&&
                actions.IsTabStop&&actions.Focusable&&actions.IsEnabled&&actions.SelectedText.Contains("17.333"),
                $"wrapped action 17 scroll target {line}, visible {actions.GetFirstVisibleLineIndex()}..{actions.GetLastVisibleLineIndex()}");
            Check(bytes==beforeNavigation&&panel.Visibility==Visibility.Collapsed&&actions.SelectionLength>0&&
                actions.SelectedText.Contains("Script condition",StringComparison.Ordinal)&&budget.UsedBytes==baseline,
                "action focus and release: "+actions.SelectedText);
            string priorTimeline=actions.Text;
            using(AssetLoadDiagnostics.UseArchiveReadAdmission((_,_)=>throw new InvalidDataException("Refusal test")))
            {
                Click(button);await Drain();
                Check(Text("Status").Contains("could not be verified")&&budget.UsedBytes==baseline,"failure notice and release");
                Click(button);
                Check(actions.Text==priorTimeline&&actions.Visibility==Visibility.Visible&&button.Visibility==Visibility.Visible,
                    "original timeline restored");
            }
            SelectTimeline(513);
            await Layout(1584,861,272);
            await Open(102333+197739);
            Check(Text("Owner").Contains("external group 5103"),"external expression");
            Click(Get<Button>(panel,"ViewOwner"));
            Check(Text("OwnerDetails").Contains("5B2707BDE4184542"),"exact group object");
            Click(Get<Button>(panel,"OpenRecord"));
            Check(nav.Id==new ResourceIdentity(snapshot.IndexContentId,894)&&nav.Revision==catalog.Revision,"group revision navigation");
            details.IsExpanded=true;
            Check(Get<TextBox>(panel,"SourceText").Text.Contains("full-width"),"marker qualification disclosed");
            var hold=Private<MovieConditionInspection>("conditionResult");
            SelectTimeline(16919);
            try{hold.GetCurrent();throw new Exception("stale publication");}catch(ObjectDisposedException){}
            Check(budget.UsedBytes==baseline&&panel.Visibility==Visibility.Collapsed,"selection retirement");
            // Hold the already requested script at admission so a scheduling race cannot
            // attribute the button's read to the subsequent selection change.
            foreach(bool cancel in new[]{true,false})
            {
                var admitted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var resume=new ManualResetEventSlim(false);
                long before=bytes;
                using var pause=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,n)=>{
                    Check(stage=="ArchiveRead"&&n==102333&&admitted.TrySetResult(),"only the selected script admitted");
                    Check(resume.Wait(TimeSpan.FromSeconds(8),token),"condition read barrier");
                });
                try
                {
                    Click(button);
                    await admitted.Task.WaitAsync(TimeSpan.FromSeconds(5),token);
                    await Settle();
                    Visible(button,"cancel during lookup");
                    Check(Equals(button.Content,"Cancel inspection"),"pending lookup really cancellable");
                    if(cancel)Click(button);else SelectTimeline(513);
                }
                finally{resume.Set();}
                await Drain();
                for(int i=0;i<100&&budget.UsedBytes!=baseline;i++)await Task.Delay(10,token);
                Check(bytes==before+102333&&panel.Visibility==Visibility.Collapsed&&budget.UsedBytes==baseline&&
                    Text("Owner")=="","late lookup discarded");
            }
            await (Task)fields.GetMethod("RetireLinkedConditionsAsync",flags)!.Invoke(view,null)!;
            Check(button.Visibility==Visibility.Visible,"preserved timeline still inspectable after suspension");
            await SelectScript(car,232195,"76979aee2cbc283756ba75223276003c34fa266d05a5841660cef7e5bf0268a4");
            Get<TextBlock>(view,"Footer").Text="1 entities without supported node placement";
            Get<TextBlock>(view,"LinkedScriptStatus").Text="8 stored script references. 3 distinct known authored targets. 3 verified in this loaded view; 0 unverified. Select a script to find its cutscenes. Runtime activation and actor placement unverified.";
            Get<TextBlock>(view,"LinkedScriptRange").Text="1–4 / 4";
            await Layout(1024,600,202);
            SelectTimeline(81409);
            await Settle();Visible(button,"compact inspection");SelectedRow();
            await Open(328682);
            Visible(button,"return button");
            Check(Text("Status").Contains("Partial timeline"),"prefix caveat");
            Click(Get<Button>(panel,"Jump"));
            await Settle();
            Visible(actions,"compact action viewport");
            Check(actions.SelectedText.Contains("Script condition")&&actions.GetLineIndexFromCharacterIndex(actions.SelectionStart)
                >=actions.GetFirstVisibleLineIndex(),"compact jump");
            SelectTimeline(94994);
            await Open(328682);
            Check(!Text("Status").Contains("Partial timeline"),"complete control");
            await view.UnloadAsync();
            Check(budget.UsedBytes==0&&panel.Visibility==Visibility.Collapsed&&button.Visibility==Visibility.Collapsed,
                "unload and memory release");
            Console.WriteLine($"PASS unshown WPF: local, external, exact action/owner navigation, two themes, cancellation, partial and complete timelines. Requested {bytes}, peak {budget.PeakBytes}, final {budget.UsedBytes}.");
        }
        finally
        {
            await view.DisposeAsync();
            theme.GetMethod("Dispose")!.Invoke(null,null);
        }
    }
}

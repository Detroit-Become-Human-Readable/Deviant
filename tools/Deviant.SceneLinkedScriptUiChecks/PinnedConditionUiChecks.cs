using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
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
        var view=new SceneView{LinkedScriptBudgetProvider=()=>budget,AssetNavigator=nav};
        var fields=typeof(SceneView);
        T Private<T>(string name)=>(T)fields.GetField(name,flags)!.GetValue(view)!;
        var links=Get<ListBox>(view,"LinkedScriptRowsList");
        var timelines=Get<ListBox>(view,"LinkedTimelineList");
        var actions=Get<TextBox>(view,"LinkedTimelineActions");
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
            element.Measure(new Size(244,224));element.Arrange(new Rect(0,0,244,224));element.UpdateLayout();
            var panel=Get<TextBlock>(element,"Title");
            var fg=(SolidColorBrush)panel.Foreground;
            var bg=(SolidColorBrush)element.Background;
            static double L(Color c)=>.2126*c.ScR+.7152*c.ScG+.0722*c.ScB;
            double l1=L(fg.Color),l2=L(bg.Color);
            Check((Math.Max(l1,l2)+.05)/(Math.Min(l1,l2)+.05)>=4.5&&(SystemParameters.HighContrast||light==(l1<l2)),
                $"contrast light={light} {fg.Color}/{bg.Color}");
            Check(panel.ActualHeight>0&&Get<ScrollViewer>(element,"Scroll").ScrollableWidth<1,"narrow wrapped layout");
            Console.WriteLine($"PASS unshown 244px panel {fg.Color}/{bg.Color}, contrast {(Math.Max(l1,l2)+.05)/(Math.Min(l1,l2)+.05):F2}.");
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
            SelectTimeline(16919);
            var button=Private<Button>("conditionButton");
            var panel=Private<SceneConditionPanel>("conditionPanel");
            var details=Get<Expander>(panel,"Source");
            var declaration=Get<StackPanel>(panel,"Declaration");
            string Text(string id)=>Get<TextBlock>(panel,id).Text;
            async Task Open(int expectedBytes)
            {
                Check(button.Visibility==Visibility.Visible,"action available");
                long start=bytes;
                Click(button);await Drain();
                Check(panel.Visibility==Visibility.Visible&&!details.IsExpanded&&declaration.Visibility==Visibility.Collapsed&&
                    Text("Status").StartsWith("Reference resolved.")&&bytes-start==expectedBytes,
                    $"verified condition ({Text("Status")}, {bytes-start} bytes)");
                Check(!string.IsNullOrWhiteSpace(Text("Title"))&&!Text("Title").Contains('<')&&
                    Text("Notice").Contains("unknown")&&Text("Timing").Contains("Action"),"safe condition text");
            }
            long baseline=budget.UsedBytes;
            await Open(102333);
            Check(Text("Owner").Contains("in this script")&&Text("Timing").Contains("Action 17"),"local expression");
            Readable(panel,false);Palette(true);Readable(panel,true);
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
            Click(button);SelectTimeline(513);await Drain();
            Check(panel.Visibility==Visibility.Collapsed&&budget.UsedBytes==baseline&&Text("Owner")=="","late lookup discarded");
            await (Task)fields.GetMethod("RetireLinkedConditionsAsync",flags)!.Invoke(view,null)!;
            Check(button.Visibility==Visibility.Visible,"preserved timeline still inspectable after suspension");
            await SelectScript(car,232195,"76979aee2cbc283756ba75223276003c34fa266d05a5841660cef7e5bf0268a4");
            SelectTimeline(81409);
            await Open(328682);
            Check(Text("Status").Contains("Partial timeline"),"prefix caveat");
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

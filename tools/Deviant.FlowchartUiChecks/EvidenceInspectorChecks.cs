using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Op=Deviant.Formats.Narrative.FlowchartVariableOperation;
using Match=Deviant.Browser.FlowchartAccessMatch;

// Load the real WPF control from the supplied local assembly. The checks project links
// individual projection sources and does not reference the desktop executable.
internal static class EvidenceInspectorChecks
{
    private const BindingFlags Private=BindingFlags.Instance|BindingFlags.NonPublic;
    public static int Run(string desktop)
    {
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var assembly=Assembly.LoadFrom(Path.GetFullPath(desktop));
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri(
            $"pack://application:,,,/{assembly.GetName().Name};component/ControlStyles.xaml",UriKind.Absolute)});
        int exit=1;
        app.Dispatcher.BeginInvoke(async()=>{
            try{await Exercise(assembly.GetType("Deviant.Desktop.FlowchartView",true)!);exit=0;}
            catch(Exception error){Console.Error.WriteLine(error);}
            finally{app.Shutdown(exit);}
        });
        app.Run();return exit;
    }

    private static async Task Exercise(Type type)
    {
        using var noReads=AssetLoadDiagnostics.UseArchiveReadAdmission((_,_)=>throw new Exception("Unexpected archive read."));
        using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var budget=new AssetMemoryBudget(16L<<20);
        var menu=new ResourceRecord(0,18002,0,42,1,0,100,0,"fixture");
        byte[] menuBytes=new byte[100];
        var snapshot=new ArchiveSnapshot("fixture.idx","fixture",18,0,[],1,[menu],[],new(true,"fixture",1,0,0,true),"stamp",[]);
        var xml=new FlowchartXmlElement("node",new Dictionary<string,string>(),[],"");
        var chart=new FlowchartMenuDocument("MENU_FLOWCHART_TEST.gfx","TestChapter",0,0,0,0,0,0,0,new string('a',64),new string('b',64),xml,
            [new("1","event",0,0,0,"Open Gate","TEST_openGate",null,xml),
             new("2","choice",450,0,0,"A choice",null,null,xml),
             new("3","subchoice",null,null,null,"Take path","TEST_takePath","2",xml)],[]);
        var view=(UserControl)Activator.CreateInstance(type)!;
        using var owner=(IDisposable)view;
        T Control<T>(string name) where T:FrameworkElement=>(T)view.FindName(name);
        void Set(string name,object value)=>type.GetField(name,Private)!.SetValue(view,value);
        object? Get(string name)=>type.GetField(name,Private)!.GetValue(view);
        void Invoke(string name,params object[] args)=>type.GetMethod(name,Private|BindingFlags.Public)!.Invoke(view,args);
        static void Check(bool pass,string message){if(!pass)throw new Exception(message);Console.WriteLine("PASS "+message);}
        static void Click(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task Until(Func<bool> finished){while(!finished())await Task.Delay(10,limit.Token);}
        var action=Control<Button>("InspectScriptEvidence");
        var panel=Control<Grid>("EvidencePanel");
        var list=Control<ListBox>("EvidenceList");
        var filter=Control<ComboBox>("EvidenceFilter");
        var search=Control<TextBox>("EvidenceSearch");
        var summary=Control<TextBlock>("EvidenceStatus");
        var details=Control<TextBlock>("EvidenceDetails");
        var go=Control<Button>("GoToEvidenceNode");
        var hidden=Control<CheckBox>("ShowHiddenNodes");
        var sound=Control<CheckBox>("Sounds");
        var readCategory=Control<ComboBoxItem>("ExternalReadFilter");
        var sources=Control<TextBlock>("EvidenceSources");
        var sourceDetails=Control<Expander>("EvidenceSourceSection");
        FlowchartAccessEvidence[] external=[];
        int calls=0;string mode="ok";
        var entered=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken pending=default;
        async Task<FlowchartArchiveInspection> Provider(ArchiveSnapshot source,SourceRevision revision,ResourceRecord record,
            ReadOnlyMemory<byte> bytes,FlowchartMenuDocument selected,long generation,AssetMemoryBudget shared,Func<long,bool> current,CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            if(source!=snapshot||record!=menu||selected!=chart||revision!=new SourceRevision("fixture","stamp")||
                !bytes.Equals(menuBytes.AsMemory())||!ReferenceEquals(shared,budget)||!current(generation))throw new Exception("Incorrect evidence request.");
            static FlowchartArchiveInspection Inspection(FlowchartDiscoveryStatus status,FlowchartEvidenceResult? data=null)
            {
                var discovery=new FlowchartDiscoveryResult(status,new(3,3,48,1,100,1,100,1,status==FlowchartDiscoveryStatus.Incomplete),null,null);
                return (FlowchartArchiveInspection)typeof(FlowchartArchiveInspection).GetConstructors(Private).Single().Invoke([discovery,data]);
            }
            if(mode=="late"){pending=token;entered.TrySetResult();await release.Task;}
            if(mode=="empty")return Inspection(FlowchartDiscoveryStatus.NoMatchInScope);
            if(mode=="partial")return Inspection(FlowchartDiscoveryStatus.Incomplete);
            if(mode=="ambiguous")return Inspection(FlowchartDiscoveryStatus.Ambiguous);
            if(mode=="fail")throw new InvalidDataException("private diagnostic");
            ResourceIdentity Id(long n)=>new("fixture",n);
            var extent=new DecodedExtent(Id(1),0,1);var address=new FlowchartVariableOwner(1,"");
            FlowchartVariableBinding Binding(string name)=>new(name,Guid.NewGuid(),0,0,extent,extent,extent,extent,null);
            var mapped=Binding("TEST_openGate");var option=Binding("TEST_takePath");var only=Binding("TEST_signalBeacon");
            var ambiguous=Binding("TEST_shared");var elsewhere=Binding("TEST_other");
            var container=new FlowchartVariableContainer(Id(1),revision,1,new("fixture",0,1),address,extent,null,extent,
                [mapped,option,only,ambiguous,elsewhere]);
            FlowchartAccessEvidence Write(int pc,FlowchartVariableBinding variable,int? number,bool? flag,Match match,string? node=null)=>
                new(new(Id(2),pc,extent),number.HasValue?Op.WriteInt:Op.WriteBool,address,variable.Id,number,flag,[],match,node);
            // One GUID is reused across owners and contexts. Only the current
            // container declares its local name. The two external owners do not.
            FlowchartAccessEvidence Read(int pc,Op op,FlowchartVariableOwner owner)=>new(
                new(new("fixture",12,"script/chunk/1/proto/0/3"),pc,new(Id(12),100+pc*4,4)),
                op,owner,mapped.Id,null,null,[],Match.OtherOwner,null);
            external=[Read(9,Op.ReadBool,new(2,"")),Read(13,Op.ReadInt,new(2,"B")),Read(21,Op.ReadBool,new(2,""))];
            FlowchartAccessEvidence[] local=[
                Write(1,mapped,2,null,Match.SelectedNode,"1"),Write(2,option,1,null,Match.SelectedNode,"3"),
                Write(3,only,null,true,Match.ScriptOnly),Write(4,only,null,false,Match.ScriptOnly),
                Write(5,only,null,true,Match.ScriptOnly),Write(6,ambiguous,1,null,Match.AmbiguousNode),
                Write(7,elsewhere,2,null,Match.OtherChart),
                Read(22,Op.ReadBool,address) with {Match=Match.UnmatchedRead},
                Read(23,Op.ReadInt,address) with {Match=Match.SelectedNode,NodeId="1"},
                Write(24,mapped,2,null,Match.OtherOwner) with {Owner=new(2,"B")}];
            FlowchartAccessEvidence[] accesses=mode switch
            {
                "reads-only"=>external,
                "writes-only"=>local,
                _=>[..local,..external]
            };
            var evidence=new FlowchartChapterEvidence(revision,generation,true,new(Id(1),address,extent,extent,extent,Id(0)),
                chart.InputSha256,0,chart.ChapterClass,mode=="wrong"?"wrong":chart.ContentSha256,
                mapped,option,container,[],[],accesses,[],[new(Id(2),8,"unknown operand")]);
            var result=(FlowchartEvidenceResult)typeof(FlowchartEvidenceResult).GetConstructors(Private).Single()
                .Invoke([evidence,budget.Reserve(4096,"synthetic evidence"),null,current]);
            if(mode=="late")returned.TrySetResult();
            return Inspection(FlowchartDiscoveryStatus.Matched,result);
        }
        Func<ArchiveSnapshot,SourceRevision,ResourceRecord,ReadOnlyMemory<byte>,FlowchartMenuDocument,long,AssetMemoryBudget,
            Func<long,bool>,CancellationToken,Task<FlowchartArchiveInspection>> provider=Provider;
        var property=type.GetProperty("EvidenceProvider",Private)!;
        _=typeof(FlowchartEvidenceArchiveSource).GetMethod("InspectAsync")!.CreateDelegate(property.PropertyType);
        property.SetValue(view,provider.Method.CreateDelegate(property.PropertyType,provider.Target));
        void SelectChart()
        {
            Set("snapshot",snapshot);Set("localizationBudget",budget);Set("selectedMenuRecord",menu);Set("chart",chart);Set("selectedMenuBytes",menuBytes);
            Set("selectedNode","1");Invoke("PublishChart");
        }
        Check(!action.IsEnabled,"no chapter disables evidence");
        SelectChart();var session=Get("graphSession");
        Check(calls==0&&action.IsEnabled&&panel.Visibility==Visibility.Collapsed,"chapter selection does not start evidence reads");
        Click(action);await Until(()=>list.Items.Count>0);
        Check(list.Items.Count==1&&summary.Text.Contains("Partial")&&summary.Text.Contains("1 script-only")&&summary.Text.Contains("2 mapped"),
            "one click shows script-only first, typed writes grouped and partial coverage visible");
        Check(details.Text.Contains("true")&&details.Text.Contains("false")&&!go.IsEnabled&&Equals(Get("selectedNode"),"1")&&Equals(session,Get("graphSession")),
            "script-only values preserve event and graph session");
        var audio=Get("audio");var soundActive=Get("soundActive");var rendered=Get("renderedSession");var sounds=sound.IsChecked;
        var initialRows=Control<ListBox>("FallbackList").ItemsSource;
        var retained=budget.UsedBytes;
        filter.SelectedItem=readCategory;
        Check(list.Items.Count==3&&summary.Text.Contains("3 external reads")&&list.Items.Cast<object>().Select(
            item=>item.GetType().GetProperty("Access")!.GetValue(item)).SequenceEqual(external),
            "only external Boolean and integer reads appear, retaining repeated sites and exact identities");
        Check(AutomationProperties.GetName(list)=="External variable reads"&&AutomationProperties.GetName(search)=="Find type or instruction"&&
            list.SelectedItem!.ToString()!.Contains("Boolean")&&list.SelectedItem.ToString()!.Contains("Instruction 9"),
            "accessible category, list, filter and typed site labels");
        Check(!go.IsEnabled&&go.Visibility==Visibility.Collapsed&&!sourceDetails.IsExpanded&&Equals(sourceDetails.Header,"Read details")&&
            !details.Text.Contains("Open Gate")&&!sources.Text.Contains("TEST_openGate")&&sources.Text.Contains("Context (local)")&&
            sources.Text.Contains("Bundle 12")&&sources.Text.Contains("script/chunk/1/proto/0/3")&&sources.Text.Contains("byte 136")&&
            sources.Text.Contains(external[0].VariableId.ToString("D"))&&sources.Text.Contains("0x0000000000000002"),
            "external GUID cannot borrow the chart name, value or event; details identify the exact read");
        search.Text="Integer";
        Check(list.Items.Count==1&&sources.Text.Contains("Context B")&&sources.Text.Contains("instruction 13",StringComparison.OrdinalIgnoreCase),
            "external context remains separate on type search");
        search.Text="Instruction 21";
        Check(list.Items.Count==1&&sources.Text.Contains("byte 184"),"locate another read of the same external variable");
        search.Text="Open Gate";
        Check(list.Items.Count==0&&sources.Text.Length==0&&details.Text.Length==0,"no local-name inference or stale read details");
        search.Text="";list.SelectedIndex=2;sourceDetails.IsExpanded=true;
        foreach(var color in new[]{Colors.White,Colors.Black})
        {
            view.Resources["SurfaceBackground"]=new SolidColorBrush(color);
            view.Resources["WindowForeground"]=new SolidColorBrush(color==Colors.White?Colors.Black:Colors.White);
            var wrapper=Control<Grid>("FlowchartSplit");
            wrapper.ColumnDefinitions[2].Width=new GridLength(200);
            view.Measure(new Size(1000,640));view.Arrange(new Rect(0,0,1000,640));view.UpdateLayout();
            Console.WriteLine($"Panel {panel.RenderSize}, list {list.RenderSize}, search {search.RenderSize}");
            Check(!view.IsVisible&&panel.ActualWidth is >120 and <=175&&list.ActualHeight>=97&&search.ActualWidth<=174&&
                list.Background is SolidColorBrush background&&background.Color==color&&
                list.Foreground is SolidColorBrush foreground&&foreground.Color!=color,
                "unshown narrow inspector layout "+color);
        }
        Check(calls==1&&budget.UsedBytes==retained&&ReferenceEquals(initialRows,Control<ListBox>("FallbackList").ItemsSource)&&
            Equals(Get("selectedNode"),"1")&&Equals(session,Get("graphSession"))&&hidden.IsChecked==false&&
            ReferenceEquals(audio,Get("audio"))&&Equals(soundActive,Get("soundActive"))&&Equals(rendered,Get("renderedSession"))&&sounds==sound.IsChecked,
            "external reads preserve graph, selection, audio and reservations without further acquisition");
        await RelatedEvidenceInspectorChecks.Exercise(view,snapshot,budget,external,limit.Token);
        filter.SelectedIndex=0;
        Check(Equals(sourceDetails.Header,"Writer details")&&!sourceDetails.IsExpanded&&AutomationProperties.GetName(list)=="Script states"&&
            list.Items.Count==1&&!sources.Text.Contains("Context B"),"writer presentation restored when leaving external reads");
        sourceDetails.IsExpanded=true;
        view.Measure(new Size(1000,490));view.Arrange(new Rect(0,0,1000,490));view.UpdateLayout();
        Check(Control<ScrollViewer>("EvidenceScroll").ScrollableHeight>0&&list.ActualHeight>=97&&
            Control<TextBlock>("EvidenceSources").Text.Contains("instruction 3")&&
            !details.Text.Contains("TEST_signalBeacon"),"short inspector scrolls, writer provenance stays in details");
        search.Text="false";Check(list.Items.Count==1,"search includes literal values");
        search.Text="missing";Check(list.Items.Count==0&&details.Text==""&&!go.IsEnabled,"no-match clears stale details");
        search.Text="signal beacon";Check(list.Items.Count==1,"readable name search");
        search.Text="TEST_signalBeacon";Check(list.Items.Count==1,"stored key search");
        search.Text="";filter.SelectedIndex=1;
        Check(list.Items.Count==2&&go.IsEnabled,"only selected-chart writers map to events");
        search.Text="Take path";Click(go);
        Check(Equals(Get("selectedNode"),"3")&&hidden.IsChecked==false&&Equals(Get("graphSession"),session),
            "hidden option navigation preserves toggle and session");
        Click(action);search.Text="Open Gate";Click(go);
        Check(Equals(Get("selectedNode"),"1")&&calls==1&&Equals(Get("graphSession"),session)&&
            ((TextBlock)Control<StackPanel>("Inspector").Children[0]).Text=="Open Gate","ordinary navigation and cached reopen without discovery");
        Invoke("CancelActivity");Check(budget.UsedBytes==0&&panel.Visibility==Visibility.Collapsed,"retire releases result");
        mode="late";Click(action);await entered.Task.WaitAsync(limit.Token);Click(action);
        Check(pending.IsCancellationRequested,"cancel reaches provider");
        release.TrySetResult();await returned.Task.WaitAsync(limit.Token);await Until(()=>budget.UsedBytes==0&&calls==2);
        Check(list.Items.Count==0&&budget.UsedBytes==0,"late cancelled result discarded and disposed");
        foreach(var (outcome,expected) in new[]{("wrong","Could not verify"),("empty","No matching"),("partial","Partial coverage"),
                     ("ambiguous","More than one"),("fail","Could not verify")})
        {
            mode=outcome;Click(action);await Until(()=>Get("evidenceCancellation")==null);
            Check(list.Items.Count==0&&budget.UsedBytes==0&&summary.Text.Contains(expected)&&!summary.Text.Contains("private diagnostic"),
                outcome+" explains the result without publishing a stale state");
        }
        mode="ok";Click(action);await Until(()=>list.Items.Count>0);
        var picker=Control<ComboBox>("ChartPicker");
        var next=Activator.CreateInstance(type.GetNestedType("ChartChoice",BindingFlags.NonPublic)!,chart with{ChartIndex=1})!;
        picker.Items.Add(next);picker.SelectedItem=next;
        Check(budget.UsedBytes==0&&list.Items.Count==0&&panel.Visibility==Visibility.Collapsed,"subchart change retires the previous selection");
        SelectChart();Click(action);await Until(()=>list.Items.Count>0);
        Invoke("PrepareSource",snapshot with{PhysicalSourceStamp="next"});
        Check(budget.UsedBytes==0&&!action.IsEnabled&&list.Items.Count==0&&panel.Visibility==Visibility.Collapsed,"archive replacement retires results");
        entered=new(TaskCreationOptions.RunContinuationsAsynchronously);release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        returned=new(TaskCreationOptions.RunContinuationsAsynchronously);
        mode="late";SelectChart();Click(action);await entered.Task.WaitAsync(limit.Token);
        Invoke("PrepareSource",snapshot with{PhysicalSourceStamp="replacement"});
        Check(pending.IsCancellationRequested&&!action.IsEnabled,"changing archive cancels pending request");
        release.TrySetResult();await returned.Task.WaitAsync(limit.Token);await Until(()=>budget.UsedBytes==0);
        Check(list.Items.Count==0&&panel.Visibility==Visibility.Collapsed,"old archive cannot publish after replacement");
        mode="reads-only";SelectChart();Click(action);await Until(()=>list.Items.Count>0);
        Check(filter.SelectedItem==readCategory&&list.Items.Count==3&&summary.Text.Contains("0 mapped")&&
            summary.Text.Contains("0 script-only")&&!go.IsEnabled,"external reads remain discoverable on a chart without mapped writes");
        Invoke("CancelActivity");
        Check(((Array)Get("externalReads")!).Length==0&&budget.UsedBytes==0&&sources.Text=="","retire drops all read references");
        mode="writes-only";SelectChart();Click(action);await Until(()=>list.Items.Count>0);
        Check(filter.SelectedIndex==0&&!summary.Text.Contains("external read"),"unchanged writer-first presentation without external reads");
        filter.SelectedItem=readCategory;
        Check(list.Items.Count==0&&Control<TextBlock>("EvidenceCount").Text=="No reads in this category."&&!go.IsEnabled,
            "empty external category cannot navigate");
        Invoke("CancelActivity");
        mode="ok";
        SelectChart();Click(action);await Until(()=>list.Items.Count>0);
        owner.Dispose();Check(budget.UsedBytes==0&&calls==13,"dispose releases the final reservation");
    }
}

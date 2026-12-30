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
using Status=Deviant.Browser.FlowchartRelatedStatus;

internal static class RelatedEvidenceInspectorChecks
{
    private sealed class SyntheticSource(SourceRevision revision):IFlowchartDiscoverySource
    {
        public SourceRevision Revision=>revision;
        public bool Reliable {get;set;}=true;
        public void EnsureCurrent(){if(!Reliable)throw new InvalidOperationException("Retired source");}
        public ValueTask<FlowchartEvidenceInput> ReadAsync(ResourceRecord row,int length,CancellationToken token)=>
            throw new Exception("Synthetic UI must not acquire resources.");
    }

    internal static async Task Exercise(UserControl view,ArchiveSnapshot snapshot,AssetMemoryBudget budget,
        FlowchartAccessEvidence[] reads,CancellationToken token)
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=view.GetType();
        T Named<T>(string key) where T:FrameworkElement=>(T)view.FindName(key);
        object? Get(string name)=>type.GetField(name,flags)!.GetValue(view);
        static void Check(bool ok,string label){if(!ok)throw new Exception(label);Console.WriteLine("PASS "+label);}
        var action=Named<Button>("FindRelatedEvidence");var list=Named<ListBox>("EvidenceList");
        var sites=Named<ListBox>("RelatedSites");var panel=Named<StackPanel>("RelatedPanel");
        var title=Named<TextBlock>("RelatedTitle");var status=Named<TextBlock>("RelatedStatus");
        var guards=Named<TextBlock>("RelatedGuards");var sourceText=Named<TextBlock>("RelatedSourceText");
        var category=Named<ComboBox>("EvidenceFilter");
        var existing=((FlowchartArchiveInspection)Get("evidenceResult")!).Evidence!;
        var chapter=existing.GetCurrent();long baseline=budget.UsedBytes;
        var graph=Get("graphSession");var selected=Get("selectedNode");var audio=Get("audio");
        var table=Named<ListBox>("FallbackList").ItemsSource;
        void Click()=>action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        string Row(int i)=>sites.Items[i].ToString()!;
        var property=type.GetProperty("RelatedProvider",flags)!;
        var original=property.GetValue(view) as Delegate;
        Check(original is {Target:null}&&original.Method==typeof(FlowchartRelatedEvidenceArchiveSource).GetMethod("InspectAsync")&&
            action.IsEnabled&&panel.Visibility==Visibility.Collapsed&&Get("relatedInspection")==null&&Get("relatedCancellation")==null,
            "production provider is wired but browsing does not start a lookup");
        string mode="ok";int calls=0;Lua51Site? last=null;CancellationToken pending=default;
        var source=new SyntheticSource(chapter.Revision);
        var release=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<FlowchartRelatedInspection> Lookup(ArchiveSnapshot archive,FlowchartEvidenceResult parent,Lua51Site site,
            long generation,AssetMemoryBudget memory,Func<long,bool> current,CancellationToken ct)
        {
            if(!ReferenceEquals(archive,snapshot)||!ReferenceEquals(existing,parent)||!ReferenceEquals(memory,budget)||!current(generation))
                throw new Exception("Wrong related request");
            string scenario=mode;
            calls++;last=site;
            var access=reads.Single(r=>r.Call==site);
            if(scenario=="late"){pending=ct;await release.Task.WaitAsync(token);}
            if(scenario=="failure")throw new InvalidOperationException("private source message");
            var state=scenario switch{"none"=>Status.NoPairInScope,"unresolved"=>Status.Unresolved,"ambiguous"=>Status.Ambiguous,_=>Status.Matched};
            bool boolean=access.Operation==Op.ReadBool;
            FlowchartEvidenceSource Resource(int ordinal,uint kind)=>new(new("fixture",ordinal),kind,(uint)ordinal,new("fixture",0,2000,chapter.MenuSha256));
            var group=Resource(22,19000);var span=new DecodedExtent(group.Identity,0,4);
            var binding=chapter.ActiveReference with{Name=boolean?"External flag":"External counter",Id=access.VariableId,
                ValueTypeHash=boolean?0x0773788Cu:0x073E7C12u};
            Lua51Site At(int pc)=>site with{Pc=pc,Extent=site.Extent with{Offset=site.Extent.Offset+(pc-site.Pc)*4}};
            FlowchartNodeDispatch Branch(int pc,bool required,Lua51Site input)=>new(At(pc),0,"Block"+pc,"Run",
                [new(At(site.Pc+1),"TEST",required,input)]);
            FlowchartRelatedSite Make(FlowchartAccessEvidence row,bool writer)
            {
                var bundle=Resource(writer?23:12,63);
                var chunk=new Lua51EvidenceSource(bundle.Identity,chapter.Revision,new(bundle.Identity,0,2000),new string('d',64),[bundle.Extent]);
                return new(row,chunk,bundle,group,new(group.Identity,access.Owner,span,span,span,bundle.Identity),
                    writer?null:new(Resource(0,18002),group,chapter.MenuLink,chapter.ActiveReference),
                    writer||!boolean?[]:[Branch(32,true,site),Branch(36,false,site),Branch(40,true,At(2))]);
            }
            var write=access with{Operation=boolean?Op.WriteBool:Op.WriteInt,BooleanValue=boolean?true:null,
                IntegerValue=boolean?null:-7,Call=new(new("fixture",23,"script/chunk/0/proto/0/1"),17,new(new("fixture",23),90,4))};
            var result=new FlowchartRelatedEvidenceResult(chapter.Revision,access.Owner,access.VariableId,state,true,
                group,span,null,binding,[Make(access,false)],state==Status.Matched?[Make(write,true)]:[],[]);
            if(scenario=="foreign")result=result with{Owner=access.Owner with{Context="foreign"}};
            if(scenario=="revision")result=result with{Revision=chapter.Revision with{PhysicalSourceStamp="stale"}};
            if(scenario=="guid")result=result with{VariableId=Guid.NewGuid()};
            typeof(FlowchartRelatedEvidenceResult).GetProperty("SelectedAccess")!.SetValue(result,scenario=="site"?At(site.Pc+1):site);
            typeof(FlowchartRelatedEvidenceResult).GetProperty("Coverage")!.SetValue(result,new FlowchartRelatedCoverage(4,6,6,960,2,320,1,400,1,3,true));
            var lease=(FlowchartRelatedInspection)typeof(FlowchartRelatedInspection).GetConstructors(flags).Single()
                .Invoke([result,parent,null,budget.Reserve(4096,"synthetic related sites"),generation,current,source]);
            if(scenario=="late")returned.TrySetResult();
            return lease;
        }

        Func<ArchiveSnapshot,FlowchartEvidenceResult,Lua51Site,long,AssetMemoryBudget,Func<long,bool>,CancellationToken,
            Task<FlowchartRelatedInspection>> lookup=Lookup;
        property.SetValue(view,lookup.Method.CreateDelegate(property.PropertyType,lookup.Target));
        list.SelectedIndex=0;
        Check(calls==0&&action.IsEnabled&&AutomationProperties.GetName(action)=="Find related references",
            "lookup requires an explicit action for the selected read");
        Click();
        Check(calls==1&&last==reads[0].Call&&budget.UsedBytes==baseline+4096&&title.Text=="External flag"&&
            status.Text.Contains("Partial")&&sites.Items.Count==2&&Row(0).Contains("This chapter")&&
            Row(1).Contains("Chapter unresolved")&&Row(1).Contains("Writes true"),"separate read and literal write with no writer chapter inference");
        Check(guards.Text.Contains("true")&&guards.Text.Contains("Block32.Run")&&guards.Text.Contains("false")&&
            guards.Text.Contains("Block36.Run")&&!guards.Text.Contains("Block40")&&sourceText.Text.Contains("instruction 9")&&
            !sourceText.Text.Contains("Block40")&&sourceText.Text.Contains("2 of 6"),"guard display follows the exact producer and reports partial scope");
        foreach(var color in new[]{Colors.White,Colors.Black})
        {
            view.Resources["SurfaceBackground"]=new SolidColorBrush(color);
            view.Resources["WindowForeground"]=new SolidColorBrush(color==Colors.White?Colors.Black:Colors.White);
            view.Measure(new Size(960,520));view.Arrange(new Rect(0,0,960,520));view.UpdateLayout();
            Check(!view.IsVisible&&sites.ActualWidth is >100 and <=174&&sites.ActualHeight>0&&
                sites.Background is SolidColorBrush b&&b.Color==color&&sites.Foreground is SolidColorBrush f&&f.Color!=color&&
                AutomationProperties.GetName(sites)=="Read and write sites","narrow related panel in "+color);
        }
        sites.SelectedIndex=1;
        Check(guards.Text==""&&sourceText.Text.Contains("Bundle 23")&&calls==1,"changing related sites clears the previous guard and does not acquire");
        Click();
        Check(budget.UsedBytes==baseline&&ReferenceEquals(chapter,existing.GetCurrent())&&panel.Visibility==Visibility.Collapsed,
            "closing references releases only the supplemental lease");
        foreach(var scenario in new[]{"none","unresolved","ambiguous","foreign","guid","site","revision","failure"})
        {
            mode=scenario;Click();
            bool single=scenario=="none";
            Check(sites.Items.Count==(single?1:0)&&budget.UsedBytes==baseline+(single?4096:0)&&
                !status.Text.Contains("private source message")&&status.Text.Contains(scenario switch
                {"none"=>"No matching write","unresolved"=>"could not establish","ambiguous"=>"Conflicting",_=>"Could not verify"}),
                scenario+" related response handled without false writer or stale sites");
            if(single)Click();
        }
        mode="late";Click();Click();
        Check(pending.IsCancellationRequested&&status.Text.Contains("cancelled"),"explicit cancel reaches the related provider");
        release.TrySetResult();await returned.Task.WaitAsync(token);await view.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background,token);
        Check(budget.UsedBytes==baseline&&sites.Items.Count==0,"cancelled supplemental completion disposed");
        release=new(TaskCreationOptions.RunContinuationsAsynchronously);returned=new(TaskCreationOptions.RunContinuationsAsynchronously);
        Click();list.SelectedIndex=1;
        Check(pending.IsCancellationRequested&&panel.Visibility==Visibility.Collapsed,"different selected read cancels prior lookup");
        mode="ok";Click();release.TrySetResult();await returned.Task.WaitAsync(token);
        await view.Dispatcher.InvokeAsync(()=>{},DispatcherPriority.Background,token);
        Check(last==reads[1].Call&&title.Text=="External counter"&&Row(1).Contains("Writes -7")&&
            budget.UsedBytes==baseline+4096&&sourceText.Text.Contains(" · B"),"latest exact site wins with signed integer and full context");
        source.Reliable=false;sites.SelectedIndex=1;
        Check(sites.Items.Count==0&&budget.UsedBytes==baseline&&status.Text.Contains("expired"),"expired supplemental source leaves chapter available");
        source.Reliable=true;Click();
        Named<Button>("EvidenceBack").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(budget.UsedBytes==baseline&&Get("relatedInspection")==null&&sites.Items.Count==0&&ReferenceEquals(chapter,existing.GetCurrent()),
            "back to event retires supplemental sites only");
        Named<Button>("InspectScriptEvidence").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(action.IsEnabled&&panel.Visibility==Visibility.Collapsed&&budget.UsedBytes==baseline,
            "cached chapter reopen does not repeat related acquisition");
        Click();category.SelectedIndex=0;
        Check(budget.UsedBytes==baseline&&panel.Visibility==Visibility.Collapsed&&!action.IsEnabled&&ReferenceEquals(chapter,existing.GetCurrent())&&
            Equals(Get("graphSession"),graph)&&Equals(Get("selectedNode"),selected)&&ReferenceEquals(Get("audio"),audio)&&
            ReferenceEquals(Named<ListBox>("FallbackList").ItemsSource,table),"category retirement preserves chapter, graph, audio and selection");
        property.SetValue(view,original);
    }
}

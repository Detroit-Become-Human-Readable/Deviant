using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Deviant.Browser;
using Deviant.Formats.Narrative;
using Op=Deviant.Formats.Narrative.FlowchartVariableOperation;

internal static partial class PinnedEvidenceInspectorChecks
{
    // The same Jericho chapter pins as --pinned-evidence-inspector, plus exactly
    // one variable declaration group, one script group and its keyed Lua bundle.
    private static Pin[] RelatedPins=>
    [
        ..Chapters.Single(c=>c.Code=="05M").Pins,
        new(339,19000,6049,0,4374528,89337,"51d0ecd0c19a5869fac1e489e3f9c5b749339f3d6f72fd51f687ef20a8acf881"),
        new(787,19000,7563,0,43612160,8252,"6b73487c9be3275544644d5563f9b3167c22ccaa9c68e30c5d105c3ade050e41"),
        new(196025,63,1180,14,1139648512,142588,"5a3d9f4561984b3b28b2366c810d6f050cae2be9297cc7c4529deb56bab59060")
    ];
    private const int RelatedUnique=IndexBytes+1_088_209;
    private const int RelatedChapterBytes=11_313_081+149_600; // includes normal inspector discovery
    private const int SupplementalBytes=240_497;
    private const int RelatedCap=23_256_436;

    private static async Task ExerciseRelated(UserControl view,FlowchartEvidenceResult existing,Guard guard,
        AssetMemoryBudget budget,Action checkHost,CancellationToken token)
    {
        const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Instance;
        var type=view.GetType();
        object? Get(string name)=>type.GetField(name,flags)!.GetValue(view);
        T Control<T>(string name) where T:FrameworkElement=>(T)view.FindName(name);
        var filter=Control<ComboBox>("EvidenceFilter");
        var list=Control<ListBox>("EvidenceList");
        var action=Control<Button>("FindRelatedEvidence");
        var caption=Control<TextBlock>("RelatedActionLabel");
        var status=Control<TextBlock>("RelatedStatus");
        var sites=Control<ListBox>("RelatedSites");
        var details=Control<TextBlock>("RelatedSourceText");
        var guards=Control<TextBlock>("RelatedGuards");
        var panel=Control<StackPanel>("RelatedPanel");
        var selectedNode=Get("selectedNode");var session=Get("graphSession");
        var hidden=Control<CheckBox>("ShowHiddenNodes").IsChecked;
        var sound=Control<CheckBox>("Sounds").IsChecked;var active=Get("soundActive");
        var graph=Control<ListBox>("FallbackList").ItemsSource;
        long retained=budget.UsedBytes;
        var chapter=existing.GetCurrent();
        var variable=Guid.Parse("16380b6e-3afd-4145-abef-9b5e264212ce");
        var owner=new FlowchartVariableOwner(0x15d77ed32e94a855,"");
        static bool At(Lua51Site call,long bundle,int proto,int pc,long offset)=>
            call.Prototype.Ordinal==bundle&&call.Prototype.MemberPath==$"script/chunk/0/proto/0/0/{proto}"&&
            call.Pc==pc&&call.Extent.Offset==offset&&call.Extent.Length==4;
        var seed=chapter.Accesses.Single(a=>At(a.Call,137265,3,9,4605));
        Require(seed.Owner==owner&&seed.VariableId==variable&&seed.Match==FlowchartAccessMatch.OtherOwner&&
            seed.Operation==Op.ReadBool&&seed.NodeId==null,"exact external Jericho read");
        foreach(var (node,proto,offset) in new[]{("31",22,10938),("32",23,11263)})
            Require(chapter.Accesses.Count(a=>a.NodeId==node&&a.Match==FlowchartAccessMatch.SelectedNode&&
                a.Operation==Op.WriteInt&&a.IntegerValue==2&&At(a.Call,137265,proto,10,offset))==1,"magazine writer "+node);
        Require(type.GetProperty("RelatedProvider",flags)!.GetValue(view) is Delegate {Target:null} loader&&
            loader.Method==typeof(FlowchartRelatedEvidenceArchiveSource).GetMethod("InspectAsync"),"real related provider");
        filter.SelectedItem=Control<ComboBoxItem>("ExternalReadFilter");
        list.SelectedItem=list.Items.Cast<object>().Single(item=>item.GetType().GetProperty("Access")!.GetValue(item)
            is FlowchartAccessEvidence access&&access.Call==seed.Call);
        action.BringIntoView();
        await view.Dispatcher.InvokeAsync(checkHost,DispatcherPriority.Background,token);
        Require(guard.Complete&&guard.Bytes==RelatedChapterBytes&&action.IsEnabled&&action.IsVisible&&!panel.IsVisible&&
            Get("relatedInspection")==null&&Control<TextBlock>("EvidenceSources").Text.Contains("byte 4605")&&
            !Control<Button>("GoToEvidenceNode").IsEnabled,"no speculative reads or event navigation");

        // Exercise the real cancel action as soon as the pending caption is published.
        // The cancellation token is already signalled before any archive worker can read.
        void Click()=>action.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var property=DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty,typeof(TextBlock))!;
        CancellationToken cancelled=default;
        void CancelOnStart(object? sender,EventArgs e)
        {
            if(caption.Text!="Cancel lookup"||Get("relatedCancellation") is not CancellationTokenSource pending)return;
            cancelled=pending.Token;
            Click();
        }
        property.AddValueChanged(caption,CancelOnStart);
        try{Click();}
        finally{property.RemoveValueChanged(caption,CancelOnStart);}
        await view.Dispatcher.InvokeAsync(checkHost,DispatcherPriority.Background,token);
        Require(cancelled.IsCancellationRequested&&guard.Complete&&guard.Bytes==RelatedChapterBytes&&
            budget.UsedBytes==retained&&Get("relatedInspection")==null&&status.Text.Contains("cancelled"),
            "pre-read cancellation retained only chapter evidence");

        guard.BeginRelated();
        Click();
        while(Get("relatedCancellation")!=null)await Task.Delay(10,token);
        await view.Dispatcher.InvokeAsync(checkHost,DispatcherPriority.Background,token);
        view.UpdateLayout();
        var inspection=Get("relatedInspection") as FlowchartRelatedInspection??
            throw new InvalidOperationException("Related lookup unavailable. "+status.Text);
        long generation=(long)Get("relatedGeneration")!;
        var result=inspection.GetCurrent();
        Require(guard.Complete&&guard.Count==19&&guard.Bytes==RelatedChapterBytes+SupplementalBytes&&
            result.Status==FlowchartRelatedStatus.Matched&&result.SelectedAccess==seed.Call&&
            result.Owner==owner&&result.VariableId==variable&&result.Revision==chapter.Revision&&result.IsPartial&&
            result.Coverage is {ReusedResources:4,CandidateGroups:2,Prefixes:2,PrefixBytes:320,FullGroups:2,
                GroupBytes:97589,Bundles:1,BundleBytes:142588,IsPartial:true},"five supplemental reads and no baseline rereads");
        Require(result.Sources.Count==7&&RelatedPins.All(p=>result.Sources.Count(s=>s.Identity.Ordinal==p.Ordinal&&
            s.Identity.IndexContentId==IndexSha&&s.Type==p.Type&&s.Id==p.Id&&s.Extent.Offset==p.Offset&&s.Extent.Length==p.Size&&
            s.Extent.PayloadSha256==p.Sha)==1),"all seven source receipts");
        Require(result.VariableGroup?.Identity.Ordinal==339&&result.Variable is {Name:"GM 0401KHighwaySeen",ValueTypeHash:0x0773788C}&&
            result.UnrelatedCollisions.Count==2&&result.UnrelatedCollisions.All(x=>x.Kind==FlowchartVariableCollisionKind.ExactName)&&
            result.Issues.Count(x=>x.Reason.StartsWith("Unassigned script slot",StringComparison.Ordinal))==2,
            "typed declaration, unrelated collisions and unassigned slots");
        var read=result.Reads.Single();var write=result.Writes.Single();
        Require(read.Access.Call==seed.Call&&read.Bundle.Identity.Ordinal==137265&&read.Group.Identity.Ordinal==245&&
            read.Chapter?.Menu.Identity.Ordinal==137593&&read.GuardedDispatches.Count==2&&
            write.Access.Operation==Op.WriteBool&&write.Access.BooleanValue==true&&At(write.Access.Call,196025,138,10,51885)&&
            write.Group.Identity.Ordinal==787&&write.Bundle.Identity.Ordinal==196025&&write.Chapter==null&&
            result.SupplementalChunks is [{Key:>0,DeclarationKeyExtent.Length:8,BundleKeyExtent.Length:8} proof]&&
            proof.Chunk.ChunkSha256==write.Chunk.ChunkSha256,"exact typed sites and unattributed writer");
        Require(panel.IsVisible&&sites.IsVisible&&sites.ActualHeight>0&&sites.Items.Count==2&&sites.SelectedIndex==0&&
            Control<TextBlock>("RelatedTitle").Text=="GM 0401KHighwaySeen"&&status.Text.Contains("Partial coverage")&&
            sites.Items[0].ToString()!.Contains("This chapter")&&details.Text.Contains("instruction 9")&&details.Text.Contains("byte 4605"),
            "partial UI, selected read and verified name");
        foreach(var (pc,field,required) in new[]{(16,"SCRIPT_BLOCK_26",true),(22,"SCRIPT_BLOCK_27",false)})
        {
            var dispatch=read.GuardedDispatches.Single(d=>d.Call.Pc==pc);
            Require(dispatch.Call.Prototype==seed.Call.Prototype&&dispatch.Method=="Run"&&dispatch.Field==field&&
                dispatch.Guards is [{Operation:"TEST",Site.Pc:10} test]&&test.Required==required&&test.DirectCallResult==seed.Call&&
                guards.Text.Contains($"If {(required?"true":"false")} · {field}.Run"),"direct opposite guard "+pc);
        }
        sites.SelectedIndex=1;
        Control<Expander>("RelatedDetails").IsExpanded=true;
        view.UpdateLayout();checkHost();
        Require(sites.Items[1].ToString()!.Contains("Writes true")&&sites.Items[1].ToString()!.Contains("Chapter unresolved")&&
            guards.Text==""&&details.Text.Contains("Bundle 196025")&&details.Text.Contains("instruction 10")&&
            details.Text.Contains("byte 51885"),"no borrowed chapter or reader guards on the writer");
        Require(budget.UsedBytes-retained is >0 and <=8L<<20,"bounded supplemental retention");
        Console.WriteLine($"PASS Jericho PC9, opposite guards at 16 and 22, true write at PC10 with chapter unresolved. "+
            $"Extra reads {guard.Bytes-RelatedChapterBytes}, supplemental reservation {budget.UsedBytes-retained}.");
        filter.SelectedIndex=1;
        Require(!(bool)type.GetMethod("RelatedCurrent",flags)!.Invoke(view,[generation])!&&sites.Items.Count==0&&
            !panel.IsVisible&&budget.UsedBytes==retained&&ReferenceEquals(existing.GetCurrent(),chapter),
            "category change retires only related evidence");
        try{inspection.GetCurrent();throw new InvalidOperationException("Retired references accepted.");}
        catch(ObjectDisposedException){}
        Require(Equals(session,Get("graphSession"))&&Equals(selectedNode,Get("selectedNode"))&&
            ReferenceEquals(graph,Control<ListBox>("FallbackList").ItemsSource)&&Control<CheckBox>("ShowHiddenNodes").IsChecked==hidden&&
            Control<CheckBox>("Sounds").IsChecked==sound&&Equals(Get("soundActive"),active)&&Get("audio")==null&&
            Get("renderedSession")==null&&guard.Complete,"graph, selection, sound settings and source accounting unchanged");
        Console.WriteLine("PASS real two-button provider, magazine writers 31/32, exact seven resources, pre-read cancel and stale release.");
    }
}

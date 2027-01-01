using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Desktop;

public partial class FlowchartView
{
    internal delegate Task<FlowchartArchiveInspection> EvidenceLoader(ArchiveSnapshot snapshot,
        SourceRevision revision,ResourceRecord menu,ReadOnlyMemory<byte> menuBytes,FlowchartMenuDocument chart,
        long generation,AssetMemoryBudget budget,Func<long,bool> isCurrent,CancellationToken token);

    // The provider runs off the dispatcher. The view owns each returned lease, including
    // late completions. Chart.InputSha256 and ContentSha256 pin both menu and subchart.
    private EvidenceLoader? evidenceProvider;
    internal EvidenceLoader? EvidenceProvider
    {
        get=>evidenceProvider;
        set
        {
            if(evidenceProvider==value)return;
            RetireEvidence();
            evidenceProvider=value;
            RefreshEvidenceAction();
        }
    }

    private long evidenceGeneration;
    private CancellationTokenSource? evidenceCancellation;
    private FlowchartArchiveInspection? evidenceResult;
    private EvidenceState[] evidenceRows=[];
    private ExternalRead[] externalReads=[];
    // Keep individual call sites. A GUID in the active container cannot name a
    // variable belonging to a different object or context.
    private sealed record ExternalRead(FlowchartAccessEvidence Access,int Number)
    {
        public string Title=>Access.Operation==FlowchartVariableOperation.ReadBool?$"Boolean read {Number}":$"Integer read {Number}";
        public string Summary=>$"Instruction {Access.Call.Pc}";
        public string AccessibleName=>$"{Title}. {Summary}";
        public override string ToString()=>AccessibleName;
        public bool Matches(string query)
        {
            bool Contains(string? text)=>text?.Contains(query,StringComparison.OrdinalIgnoreCase)==true;
            return Contains(Title)||Contains(Summary)||Contains(Access.Call.Prototype.MemberPath)||
                Contains(Access.Owner.Context)||Contains(Access.VariableId.ToString("D"))||Contains($"0x{Access.Owner.ObjectId:X16}");
        }
    }
    private sealed record EvidenceState(string Title,string Variable,string? EventId,string Values,FlowchartAccessEvidence[] Writes)
    {
        public string Summary=>$"Writes {Values}";
        public string AccessibleName=>$"{Title}. {Summary}";
        public override string ToString()=>AccessibleName;
    }

    private void RefreshEvidenceAction()
    {
        bool selected=snapshot!=null&&chart!=null&&selectedMenuRecord!=null&&selectedMenuBytes!=null;
        InspectScriptEvidence.IsEnabled=!disposed&&selected&&evidenceProvider!=null&&localizationBudget!=null;
        InspectScriptEvidence.Content=evidenceCancellation!=null?"Cancel inspection":"Inspect script evidence";
        InspectScriptEvidence.ToolTip=!selected?"Select a chapter first.":
            !InspectScriptEvidence.IsEnabled?"Script inspection is unavailable in this workspace.":
            evidenceCancellation!=null?"Cancel the current inspection.":"Inspect state writes, external reads and messages in this chart's scripts.";
    }

    private void EvidenceVisibilityChanged(object sender,DependencyPropertyChangedEventArgs e)
    {
        if(!IsVisible)RetireEvidence();
    }

    private void ShowEventInspector()
    {
        if(MessageOptions.Visibility==Visibility.Visible)ResetMessages();
        if(HandlerOptions.Visibility==Visibility.Visible){RetireHandlers();EvidenceList.ItemsSource=null;ClearEvidenceDetails();}
        RetireRelated();
        EvidencePanel.Visibility=Visibility.Collapsed;
        EventInspector.Visibility=Visibility.Visible;
    }

    private void ReturnToEvent(object sender,RoutedEventArgs e)
    {
        if(evidenceCancellation!=null)RetireEvidence();
        ShowEventInspector();
        InspectScriptEvidence.Focus();
    }

    private void RetireEvidence()
    {
        Interlocked.Increment(ref evidenceGeneration);
        var request=evidenceCancellation;
        evidenceCancellation=null;
        request?.Cancel();
        RetireMessages();
        RetireHandlers();
        chartMessages=null;
        RetireRelated();
        evidenceResult?.Dispose();
        evidenceResult=null;
        evidenceRows=[];
        externalReads=[];
        EvidenceList.ItemsSource=null;
        EvidenceSearch.Clear();
        EvidenceFilter.SelectedIndex=-1;
        EvidenceFilters.Visibility=EvidenceList.Visibility=Visibility.Collapsed;
        ClearEvidenceDetails();
        EvidenceStatus.Text="";
        ShowEventInspector();
        RefreshEvidenceAction();
    }

    private void EvidenceNotice(string message)
    {
        RetireEvidence();
        EventInspector.Visibility=Visibility.Collapsed;
        EvidencePanel.Visibility=Visibility.Visible;
        EvidenceScroll.ScrollToTop();
        EvidenceStatus.Text=message;
    }

    private bool EvidenceCurrent(long value)=>Interlocked.Read(ref evidenceGeneration)==value;
    private async void InspectEvidenceClicked(object sender,RoutedEventArgs args)
    {
        if(disposed)return;
        if(evidenceCancellation!=null){EvidenceNotice("Inspection cancelled.");return;}
        if(snapshot is not {} source||chart is not {} selected||selectedMenuRecord is not {} menu||selectedMenuBytes is not {} bytes||
           localizationBudget is not {} budget||evidenceProvider is not {} load)return;
        EventInspector.Visibility=Visibility.Collapsed;
        EvidencePanel.Visibility=Visibility.Visible;
        EvidenceScroll.ScrollToTop();
        if(evidenceResult!=null)
        {
            if(CheckEvidenceSource()){if(EvidenceFilter.SelectedItem==MessageFilter||EvidenceFilter.SelectedItem==HandlerFilter)FilterEvidence();RefreshRelatedAction();EvidenceSearch.Focus();}
            return;
        }
        var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        long ticket=Interlocked.Increment(ref evidenceGeneration);
        using var request=new CancellationTokenSource();
        evidenceCancellation=request;
        RefreshEvidenceAction();
        EvidenceStatus.Text="Checking scripts for this chart…";
        FlowchartArchiveInspection? pending=null;
        try
        {
            pending=await load(source,revision,menu,bytes,selected,ticket,budget,EvidenceCurrent,request.Token);
            if(!EvidenceCurrent(ticket)||request.IsCancellationRequested||disposed||
                !ReferenceEquals(snapshot,source)||!ReferenceEquals(chart,selected)||selectedMenuRecord!=menu||
                !ReferenceEquals(selectedMenuBytes,bytes))return;
            if(pending.Evidence is not {} result)
            {
                EvidenceNotice(pending.Discovery.Status switch
                {
                    FlowchartDiscoveryStatus.Ambiguous=>"More than one source matched. The chart could not be linked to a single script.",
                    FlowchartDiscoveryStatus.Incomplete=>"Partial coverage. The inspection could not verify a script for this chart.",
                    _=>"No matching script was found in the checked sources. Other scripts may contain more states."
                });
                return;
            }
            var evidence=result.GetCurrent();
            if(!evidence.FromArchive||evidence.Generation!=ticket||evidence.Revision!=revision||evidence.ActiveContainer.Revision!=revision||
                evidence.MenuLink.Target!=new ResourceIdentity(source.IndexContentId,menu.Ordinal)||evidence.MenuSha256!=selected.InputSha256||
                evidence.ChartIndex!=selected.ChartIndex||evidence.ChapterClass!=selected.ChapterClass||evidence.ContentSha256!=selected.ContentSha256)
                throw new InvalidDataException("Evidence selection mismatch.");
            ShowEvidence(evidence,selected,pending.Discovery.Coverage);
            evidenceResult=pending;pending=null;
            RefreshRelatedAction();
        }
        catch(OperationCanceledException)
        {
            if(EvidenceCurrent(ticket))EvidenceNotice("Inspection stopped. Select the chart again to retry.");
        }
        catch(Exception error)
        {
            if(EvidenceCurrent(ticket))
            {
                System.Diagnostics.Trace.TraceWarning("Script evidence unavailable: "+error.Message);
                EvidenceNotice(error is ArchiveException {Code:"SourceChanged"}?"The archive changed. Reopen it to inspect this chart.":
                    "Could not verify script evidence for this chart. You can retry the inspection.");
            }
        }
        finally
        {
            pending?.Dispose();
            if(ReferenceEquals(request,evidenceCancellation)){evidenceCancellation=null;RefreshEvidenceAction();}
        }
    }

    private bool CheckEvidenceSource()
    {
        if(evidenceResult?.Evidence is not {} result)return false;
        try{result.GetCurrent();return true;}
        catch(Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Script evidence expired: "+error.Message);
            EvidenceNotice("Script evidence expired. Reopen the chapter to check again.");return false;
        }
    }

    private static string WrittenValue(FlowchartAccessEvidence access)=>access.Operation switch
    {
        FlowchartVariableOperation.WriteInt when access.IntegerValue is int n=>n.ToString(CultureInfo.InvariantCulture),
        FlowchartVariableOperation.WriteBool when access.BooleanValue is bool b=>b?"true":"false",
        _=>"unknown"
    };

    private void ShowEvidence(FlowchartChapterEvidence evidence,FlowchartMenuDocument selected,FlowchartDiscoveryCoverage coverage)
    {
        var variables=evidence.ActiveContainer.Variables.ToDictionary(v=>v.Id);
        var nodes=selected.Nodes.ToDictionary(n=>n.Id,StringComparer.Ordinal);
        string menuName=Path.GetFileNameWithoutExtension(selected.MenuName);
        string? chapterPrefix=menuName.StartsWith("MENU_FLOWCHART_",StringComparison.Ordinal)
            ?menuName["MENU_FLOWCHART_".Length..]+"_":null;
        var writes=evidence.Accesses.Where(a=>a.Operation is FlowchartVariableOperation.WriteInt or FlowchartVariableOperation.WriteBool).ToArray();
        var rows=new List<EvidenceState>();
        static bool Other(FlowchartAccessEvidence a)=>a.Match is FlowchartAccessMatch.OtherOwner or FlowchartAccessMatch.OtherChart;
        int unresolved=0,elsewhere=writes.Count(Other);
        foreach(var group in writes.Where(a=>!Other(a)).GroupBy(a=>a.VariableId))
        {
            var sites=group.ToArray();var first=sites[0];
            if(!variables.TryGetValue(group.Key,out var variable)||sites.Any(a=>a.Owner!=evidence.ActiveContainer.Owner||
                a.Match!=first.Match||a.NodeId!=first.NodeId)){unresolved+=sites.Length;continue;}
            string title;
            if(first.Match==FlowchartAccessMatch.SelectedNode&&first.NodeId is {} id&&nodes.TryGetValue(id,out var node)&&
                string.Equals(node.Variable,variable.Name,StringComparison.OrdinalIgnoreCase))title=NodeLabel(node);
            else if(first.Match==FlowchartAccessMatch.ScriptOnly&&first.NodeId==null)
            {
                string name=variable.Name;
                if(chapterPrefix!=null&&name.StartsWith(chapterPrefix,StringComparison.OrdinalIgnoreCase)&&name.Length>chapterPrefix.Length)
                    name=name[chapterPrefix.Length..];
                title=Friendly(name);
            }
            else{unresolved+=sites.Length;continue;}
            var values=sites.Select(WrittenValue).Distinct().ToArray();
            rows.Add(new(title,variable.Name,first.NodeId,string.Join(", ",values.Take(6))+(values.Length>6?" …":""),sites));
        }
        evidenceRows=rows.OrderBy(r=>r.Title,StringComparer.CurrentCultureIgnoreCase).ToArray();
        externalReads=evidence.Accesses
            .Where(a=>a.Match==FlowchartAccessMatch.OtherOwner&&
                a.Operation is FlowchartVariableOperation.ReadBool or FlowchartVariableOperation.ReadInt)
            .Select((a,i)=>new ExternalRead(a,i+1)).ToArray();
        int only=rows.Count(row=>row.EventId==null);
        EvidenceStatus.Text=$"{only:N0} script-only · {rows.Count-only:N0} mapped"+
            (externalReads.Length==0?"":externalReads.Length==1?" · 1 external read":$" · {externalReads.Length:N0} external reads")+
            (evidence.IsPartial||coverage.IsPartial||unresolved!=0?"\nPartial coverage.":"\nChecked scripts only.")+
            (unresolved>0?$" {unresolved:N0} unresolved {(unresolved==1?"write":"writes")}.":"")+
            (elsewhere>0?$" {elsewhere:N0} writes outside this chart.":"")+
            (evidence.Diagnostics.Count>0?$" {evidence.Diagnostics.Count:N0} analysis {(evidence.Diagnostics.Count==1?"issue":"issues")}.":"");
        chartMessages=evidence.Messages;
        sceneHints=evidence.MessageCandidateCount;
        MessageKind.SelectedIndex=0;
        EvidenceFilters.Visibility=EvidenceList.Visibility=Visibility.Visible;
        EvidenceFilter.SelectedIndex=only>0?0:rows.Count>0?1:externalReads.Length>0?2:3;
        EvidenceSearch.Focus();
    }

    private void EvidenceSearchChanged(object sender,TextChangedEventArgs args)=>FilterEvidence();
    private void EvidenceFilterChanged(object sender,SelectionChangedEventArgs args)=>FilterEvidence();
    private void FilterEvidence()
    {
        if(EvidenceFilter.SelectedIndex<0||chartMessages==null)return;
        if(EvidenceFilter.SelectedItem==HandlerFilter){RetireMessages();FilterHandlers();return;}
        RetireHandlers();
        if(EvidenceFilter.SelectedItem==MessageFilter){FilterMessages(chartMessages);return;}
        RetireMessages();
        bool reads=EvidenceFilter.SelectedItem==ExternalReadFilter;
        bool only=EvidenceFilter.SelectedIndex==0;
        EvidenceExplanation.Text=reads?"These scripts read variables owned outside this chart’s state container. Each row is one read site.":
            only?"No matching menu event. These states may still be used in play.":
            "Scripts write these values to states linked to events. Player progress is unknown.";
        EvidenceSearchLabel.Content=reads?"_Find type or instruction":"_Find state or value";
        AutomationProperties.SetName(EvidenceSearch,reads?"Find type or instruction":"Find state or value");
        AutomationProperties.SetName(EvidenceList,reads?"External variable reads":"Script states");
        string query=EvidenceSearch.Text.Trim();
        bool Contains(string s)=>s.Contains(query,StringComparison.OrdinalIgnoreCase);
        object[] visible=reads?externalReads.Where(r=>r.Matches(query)).ToArray():
            evidenceRows.Where(row=>(row.EventId==null)==only&&
                (Contains(row.Title)||Contains(row.Variable)||row.Writes.Any(w=>Contains(WrittenValue(w))))).ToArray();
        string noun=reads?"read":"state";
        EvidenceCount.Text=visible.Length==0?(query.Length==0?$"No {noun}s in this category.":$"No matching {noun}s."):
            visible.Length==1?$"1 {noun}":$"{visible.Length:N0} {noun}s";
        EvidenceList.ItemsSource=visible;
        EvidenceList.SelectedIndex=visible.Length==0?-1:0;
        if(visible.Length==0)ClearEvidenceDetails();
    }

    private void ClearEvidenceDetails()
    {
        RetireRelated();
        EvidenceSelection.Visibility=GoToEvidenceNode.Visibility=Visibility.Collapsed;
        EvidenceSourceSection.Header="Writer details";
        EvidenceSourceSection.IsExpanded=GoToEvidenceNode.IsEnabled=false;
        EvidenceDetails.Text=EvidenceSources.Text="";
    }
    private void EvidenceSelected(object sender,SelectionChangedEventArgs args)
    {
        ClearEvidenceDetails();
        if(EvidenceFilter.SelectedItem==HandlerFilter){CancelHandlerRequest();ShowHandler();return;}
        if(EvidenceList.SelectedItem is MessageRow message){ShowMessage(message);return;}
        if(EvidenceList.SelectedItem is ExternalRead read)
        {
            var access=read.Access;
            EvidenceSelection.Visibility=Visibility.Visible;
            EvidenceSelection.ScrollToTop();
            EvidenceDetails.Text="This read site does not establish the variable name or its value at runtime.";
            EvidenceSourceSection.Header="Read details";
            EvidenceSources.Text=$"Bundle {access.Call.Prototype.Ordinal} · {access.Call.Prototype.MemberPath??"script"}\n"+
                $"Instruction {access.Call.Pc} · byte {access.Call.Extent.Offset}\n"+
                $"Owner 0x{access.Owner.ObjectId:X16}\nContext {(access.Owner.Context.Length==0?"(local)":access.Owner.Context)}\n"+
                $"Variable {access.VariableId:D}";
            RefreshRelatedAction();
            return;
        }
        if(EvidenceList.SelectedItem is not EvidenceState row)return;
        EvidenceSelection.Visibility=Visibility.Visible;
        EvidenceSelection.ScrollToTop();
        EvidenceDetails.Text=$"{row.Writes.Length:N0} {(row.Writes.Length==1?"write":"writes")} · {row.Values}";
        EvidenceSources.Text=row.Variable+"\n"+string.Join("\n",row.Writes.Take(8).Select(w=>
            $"Bundle {w.Call.Prototype.Ordinal} · {w.Call.Prototype.MemberPath ?? "script"} · instruction {w.Call.Pc} → {WrittenValue(w)}"+
            (w.Guards.Count==0?"":$" ({w.Guards.Count} guards)")))+(row.Writes.Length>8?"\nShowing the first eight writes.":"");
        if(row.EventId is not {} id)return;
        GoToEvidenceNode.Visibility=Visibility.Visible;GoToEvidenceNode.IsEnabled=true;
        if(!nativePlacements.ContainsKey(id)&&ShowHiddenNodes.IsChecked!=true)
            EvidenceDetails.Text+="\nTurn on Show hidden nodes to highlight a nested option.";
    }
    private void ViewEvidenceEvent(object sender,RoutedEventArgs args)
    {
        if(EvidenceList.SelectedItem is not EvidenceState {EventId:{} id}||!CheckEvidenceSource())return;
        ShowEventInspector();EventInspector.ScrollToTop();
        if(FallbackList.Items.OfType<NodeChoice>().SingleOrDefault(item=>item.Node.Id==id) is {} choice)
        {
            selectedNode=id;
            if(web!=null)PublishChart();
            else
            {
                if(ReferenceEquals(FallbackList.SelectedItem,choice))ShowInspector(id);
                else FallbackList.SelectedItem=choice;
                FallbackList.ScrollIntoView(choice);
            }
        }
        else ShowInspector(id);
    }
}

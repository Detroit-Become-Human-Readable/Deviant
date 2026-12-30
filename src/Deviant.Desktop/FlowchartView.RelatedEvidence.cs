using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Op=Deviant.Formats.Narrative.FlowchartVariableOperation;

namespace Deviant.Desktop;

public partial class FlowchartView
{
    internal delegate Task<FlowchartRelatedInspection> RelatedLoader(ArchiveSnapshot snapshot,
        FlowchartEvidenceResult existing,Lua51Site selectedAccess,long generation,AssetMemoryBudget budget,
        Func<long,bool> isCurrent,CancellationToken token);

    private RelatedLoader? relatedProvider;
    internal RelatedLoader? RelatedProvider
    {
        get=>relatedProvider;
        set
        {
            if(relatedProvider==value)return;
            RetireRelated();
            relatedProvider=value;
            RefreshRelatedAction();
        }
    }

    // A lookup borrows the existing chapter. Only the supplemental lease is owned here.
    private FlowchartRelatedInspection? relatedInspection;
    private CancellationTokenSource? relatedCancellation;
    private long relatedGeneration;
    private bool RelatedCurrent(long value)=>Interlocked.Read(ref relatedGeneration)==value;
    private sealed record ReferenceRow(FlowchartRelatedSite Site,string Title,string Location)
    {
        public string AccessibleName=>$"{Title}. {Location}";
        public override string ToString()=>AccessibleName;
    }

    private void RefreshRelatedAction()
    {
        bool ready=!disposed&&relatedProvider!=null&&evidenceResult?.Evidence!=null&&
            EvidencePanel.Visibility==Visibility.Visible&&EvidenceList.SelectedItem is ExternalRead;
        FindRelatedEvidence.Visibility=ready?Visibility.Visible:Visibility.Collapsed;
        FindRelatedEvidence.IsEnabled=ready;
        RelatedActionLabel.Text=relatedCancellation!=null?"Cancel lookup":
            relatedInspection!=null?"Close references":"Find related references";
        AutomationProperties.SetName(FindRelatedEvidence,RelatedActionLabel.Text);
    }

    private void RetireRelated()
    {
        Interlocked.Increment(ref relatedGeneration);
        var pending=relatedCancellation;
        relatedCancellation=null;
        pending?.Cancel();
        relatedInspection?.Dispose();
        relatedInspection=null;
        RelatedSites.ItemsSource=null;
        RelatedPanel.Visibility=RelatedSites.Visibility=RelatedDetails.Visibility=FindRelatedEvidence.Visibility=Visibility.Collapsed;
        FindRelatedEvidence.IsEnabled=RelatedDetails.IsExpanded=false;
        RelatedTitle.Text=RelatedStatus.Text=RelatedGuards.Text=RelatedSourceText.Text="";
    }

    private void RelatedNotice(string message)
    {
        RetireRelated();
        RelatedTitle.Text="Related references";
        RelatedStatus.Text=message;
        RelatedPanel.Visibility=Visibility.Visible;
        RefreshRelatedAction();
    }

    private async void FindRelatedClicked(object sender,RoutedEventArgs args)
    {
        if(relatedCancellation!=null){RelatedNotice("Lookup cancelled.");return;}
        if(relatedInspection!=null){RetireRelated();RefreshRelatedAction();return;}
        if(disposed||snapshot is not {} source||localizationBudget is not {} budget||relatedProvider is not {} load||
           evidenceResult?.Evidence is not {} existing||EvidenceList.SelectedItem is not ExternalRead selected||
           EvidencePanel.Visibility!=Visibility.Visible||!CheckEvidenceSource())return;
        var read=selected.Access;
        long ticket=Interlocked.Increment(ref relatedGeneration);
        using var request=new CancellationTokenSource();
        relatedCancellation=request;
        RelatedPanel.Visibility=Visibility.Visible;
        RelatedTitle.Text="Related references";
        RelatedStatus.Text="Checking references to this variable…";
        RefreshRelatedAction();
        FlowchartRelatedInspection? pending=null;
        try
        {
            pending=await load(source,existing,read.Call,ticket,budget,RelatedCurrent,request.Token);
            if(!RelatedCurrent(ticket)||request.IsCancellationRequested||disposed||
                !ReferenceEquals(source,snapshot)||!ReferenceEquals(existing,evidenceResult?.Evidence)||
                !ReferenceEquals(selected,EvidenceList.SelectedItem))return;
            var result=pending.GetCurrent();
            var chapter=existing.GetCurrent();
            if(result.Revision!=chapter.Revision||result.Owner!=read.Owner||result.VariableId!=read.VariableId||
                result.SelectedAccess!=read.Call||result.Variable is {} variable&&variable.Id!=read.VariableId)
                throw new InvalidDataException("Related evidence selection mismatch.");
            relatedInspection=pending;pending=null;
            PresentReferences(result,chapter,read);
        }
        catch(OperationCanceledException)
        {
            if(RelatedCurrent(ticket)&&CheckEvidenceSource())RelatedNotice("Lookup stopped. Select the read to try again.");
        }
        catch(Exception error)
        {
            if(!RelatedCurrent(ticket)||!CheckEvidenceSource())return;
            System.Diagnostics.Trace.TraceWarning("Related references unavailable: "+error.Message);
            RelatedNotice(error is ArchiveException {Code:"AssetMemoryLimit"}?"Not enough memory to inspect more scripts.":
                "Could not verify related references. The original read is still available.");
        }
        finally
        {
            pending?.Dispose();
            if(ReferenceEquals(request,relatedCancellation)){relatedCancellation=null;RefreshRelatedAction();}
        }
    }

    private void PresentReferences(FlowchartRelatedEvidenceResult result,FlowchartChapterEvidence chapter,FlowchartAccessEvidence selected)
    {
        bool partial=chapter.IsPartial||result.IsPartial||result.Coverage?.IsPartial==true;
        string coverage=partial?"Partial coverage. ":"Checked sources only. ";
        if(result.Status is FlowchartRelatedStatus.Unresolved or FlowchartRelatedStatus.Ambiguous)
        {
            RelatedNotice(coverage+(result.Status==FlowchartRelatedStatus.Ambiguous?
                "Conflicting sources prevent a unique match.":"The available sources could not establish a match."));
            return;
        }
        bool boolean=selected.Operation==Op.ReadBool;
        if(result.Status is not (FlowchartRelatedStatus.Matched or FlowchartRelatedStatus.NoPairInScope)||
           result.Variable is not {} binding||result.VariableGroup==null||
           result.Reads.Count(r=>r.Access.Call==selected.Call)!=1||
           result.Reads.Any(r=>r.Access.Operation!=selected.Operation)||
           result.Writes.Any(w=>w.Access.Operation!=(boolean?Op.WriteBool:Op.WriteInt))||
           result.Reads.Concat(result.Writes).Any(s=>s.Access.VariableId!=selected.VariableId||s.Access.Owner!=selected.Owner)||
           (result.Status==FlowchartRelatedStatus.Matched)!=(result.Writes.Count>0))
            throw new InvalidDataException("Related sites differ from the selected read.");

        RelatedTitle.Text=string.IsNullOrWhiteSpace(binding.Name)?"Related references":binding.Name;
        string Count(int count,string noun)=>count==1?$"1 {noun}":$"{count:N0} {noun}s";
        RelatedStatus.Text=coverage+(result.Status==FlowchartRelatedStatus.NoPairInScope?
            "No matching write was found in these sources.":$"{Count(result.Reads.Count,"read")} · {Count(result.Writes.Count,"write")}.")+
            "\nThese are script locations. Execution order is unknown.";
        var rows=result.Reads.Concat(result.Writes).Select(site=>
        {
            var access=site.Access;
            string title=access.Operation switch
            {
                Op.ReadBool=>"Boolean read",
                Op.ReadInt=>"Integer read",
                _=>"Writes "+WrittenValue(access)
            };
            string location=site.Chapter is not {} known?"Chapter unresolved":
                known.Menu.Identity==chapter.MenuLink.Target&&known.Menu.Extent.PayloadSha256==chapter.MenuSha256?
                "This chapter":"Other verified menu";
            return new ReferenceRow(site,title,$"{location} · instruction {access.Call.Pc}");
        }).ToArray();
        RelatedSites.Visibility=Visibility.Visible;
        RelatedSites.ItemsSource=rows;
        RelatedSites.SelectedItem=rows.Single(row=>row.Site.Access.Call==selected.Call);
        RelatedSites.ScrollIntoView(RelatedSites.SelectedItem);
        RelatedTitle.BringIntoView();
    }

    private void RelatedSiteChanged(object sender,SelectionChangedEventArgs args)
    {
        RelatedGuards.Text=RelatedSourceText.Text="";
        RelatedDetails.Visibility=Visibility.Collapsed;
        RelatedDetails.IsExpanded=false;
        if(RelatedSites.SelectedItem is not ReferenceRow row||relatedInspection==null)return;
        try
        {
            var result=relatedInspection.GetCurrent();
            var site=row.Site;var access=site.Access;
            var guards=site.GuardedDispatches.SelectMany(call=>call.Guards
                .Where(g=>g.DirectCallResult==access.Call)
                .Select(g=>access.Operation==Op.ReadBool&&g.Operation=="TEST"
                    ?$"If {(g.Required?"true":"false")} · {call.Field}.{call.Method}"
                    :$"{g.Operation} ({(g.Required?"positive":"negative")}) · {call.Field}.{call.Method}")).Take(9).ToArray();
            RelatedGuards.Text=string.Join("\n",guards.Take(8))+(guards.Length>8?"\nShowing the first eight guards.":"");
            var lines=new List<string>
            {
                $"Bundle {site.Bundle.Identity.Ordinal} · group {site.Group.Identity.Ordinal}",
                $"{access.Call.Prototype.MemberPath??"Script"} · instruction {access.Call.Pc} · byte {access.Call.Extent.Offset}",
                $"Owner 0x{access.Owner.ObjectId:X16} · {(access.Owner.Context.Length==0?"local":access.Owner.Context)}",
                $"Variable {access.VariableId:D}"
            };
            foreach(var guard in access.Guards.Take(8))
                lines.Add($"Guard {guard.Operation} at {guard.Site.Pc}, required {guard.Required}");
            foreach(var call in site.GuardedDispatches.Where(c=>c.Guards.Any(g=>g.DirectCallResult==access.Call)).Take(8))
                lines.Add($"{call.Field}.{call.Method} at instruction {call.Call.Pc}");
            if(result.Coverage is {} coverage)
                lines.Add($"Checked {coverage.FullGroups:N0} of {coverage.CandidateGroups:N0} additional groups. "+
                    $"{coverage.Bundles:N0} bundles, {coverage.Chunks:N0} chunks, {coverage.UnsupportedOperations:N0} unsupported operations.");
            if(result.Issues.Count!=0)lines.Add($"{result.Issues.Count:N0} unresolved observations.");
            RelatedSourceText.Text=string.Join("\n",lines);
            RelatedDetails.Visibility=Visibility.Visible;
        }
        catch(Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Related references expired: "+error.Message);
            if(CheckEvidenceSource())RelatedNotice("References expired. Run the lookup again.");
        }
    }
}

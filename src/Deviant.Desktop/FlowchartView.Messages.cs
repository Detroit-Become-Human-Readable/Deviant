using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Deviant.Browser;
using Deviant.Formats.Narrative;

namespace Deviant.Desktop;

public partial class FlowchartView
{
    private FlowchartMessageReport? chartMessages;
    private int sceneHints;
    private CancellationTokenSource? messageCancellation;
    private FlowchartMessageInspection? messageInspection;
    private string messageNotice="";

    private sealed record MessageRow(FlowchartMessageEntry Entry)
    {
        public string Title=>Entry.Name;
        private string Kind=>Entry.Kind switch
        {
            FlowchartMessageKind.Listener=>"Listener setup",
            FlowchartMessageKind.Instance=>"Instance dispatch",
            _=>"Service dispatch"
        };
        public string Summary=>$"{Kind} · {Entry.Update?.SourceLabel??$"Bundle {Entry.Source.Chunk.Ordinal}"}";
        public string AccessibleName=>$"{Title}. {Summary}";
        public override string ToString()=>AccessibleName;

        public bool Matches(string query)=>query.Length==0||AccessibleName.Contains(query,StringComparison.OrdinalIgnoreCase)||
            Source.Contains(query,StringComparison.OrdinalIgnoreCase);

        public string Source
        {
            get
            {
                static string Owner(FlowchartVariableOwner owner)=>$"0x{owner.ObjectId:X16} " +
                    (owner.Context.Length==0?"(local)":owner.Context);
                var call=Entry.Call;
                var text=$"Bundle {call.Prototype.Ordinal} · {call.Prototype.MemberPath}\n"+
                    $"Instruction {call.Pc} · byte {call.Extent.Offset} · literal byte {Entry.Literal.Offset}\n"+
                    $"Group {Entry.Declaration.Group.Ordinal} · script key {Entry.ChunkKey:X16}\n"+
                    $"Source object {Owner(Entry.Declaration.Owner)}";
                if(Entry.Update is {} update)
                    text+=$"\nReferences update object {Owner(update.Target)} at byte {update.ObjectId.Offset}";
                if(Entry.Handler is {} handler)text+=$"\nOnMessage · {handler.MemberPath}";
                if(Entry is {Container:{} container,ObjectOperand:{} operand})
                    text+=$"\nInstance variable {Entry.InstanceId:D}\nContainer {Owner(container)} · instruction {Entry.Getter!.Pc}"+
                        $"\nGetCI object {Owner(operand)} · instruction {Entry.GetCI!.Pc}";
                return text;
            }
        }
    }

    private void RetireMessages()
    {
        var pending=messageCancellation;
        messageCancellation=null;
        pending?.Cancel();
        messageInspection?.Dispose();
        messageInspection=null;
        messageNotice=MessageStatus.Text="";
        MessageOptions.Visibility=Visibility.Collapsed;
    }

    private void ResetMessages()
    {
        RetireMessages();
        EvidenceList.ItemsSource=null;
        ClearEvidenceDetails();
    }

    private void MessageKindChanged(object sender,SelectionChangedEventArgs args)
    {
        if(chartMessages!=null&&EvidenceFilter.SelectedItem==MessageFilter)FilterEvidence();
    }

    private void FilterMessages(FlowchartMessageReport local)
    {
        FlowchartMessageReport? linked;
        try { linked=messageInspection?.GetCurrent(); }
        catch(Exception) { EvidenceNotice("Message evidence expired. Reopen this chart to check again.");return; }
        MessageOptions.Visibility=Visibility.Visible;
        CheckLinkedMessages.Visibility=sceneHints==0?Visibility.Collapsed:Visibility.Visible;
        MessageActionLabel.Text=messageCancellation!=null?"Cancel lookup":
            linked!=null?"Close linked scripts":"Check linked scripts";
        AutomationProperties.SetName(CheckLinkedMessages,MessageActionLabel.Text);
        int issues=local.Issues+(linked?.Issues??0);
        int unresolved=local.UnresolvedMessages+(linked?.UnresolvedMessages??0);
        int scripts=local.Scripts+(linked?.Scripts??0);
        MessageStatus.Text=messageCancellation!=null?"Checking linked scene scripts…":
            messageNotice.Length>0?messageNotice:
            $"{scripts} {(scripts==1?"script":"scripts")} checked"+
            (linked==null?(sceneHints==0?" · no scene candidates":" · chart only"):$" · {linked.Groups} of {sceneHints} candidate groups")+
            (unresolved>0?$" · {unresolved} unresolved message {(unresolved==1?"call":"calls")}":"")+
            (issues>unresolved?$" · {issues-unresolved} analysis warnings":"");
        EvidenceExplanation.Text="Partial coverage. "+(issues>0?"Unresolved code may hide calls. ":"")+
            "Matching names cannot prove delivery or execution.";
        EvidenceSearchLabel.Content="_Find message or source";
        AutomationProperties.SetName(EvidenceSearch,"Find message or source");
        AutomationProperties.SetName(EvidenceList,"Script messages");
        var query=EvidenceSearch.Text.Trim();
        var visible=local.Entries.Concat(linked?.Entries??[])
            .Where(e=>MessageKind.SelectedIndex<=0||MessageKind.SelectedIndex==(int)e.Kind+1)
            .Select(e=>new MessageRow(e)).Where(r=>r.Matches(query))
            .OrderBy(r=>r.Title,StringComparer.OrdinalIgnoreCase).ToArray();
        EvidenceCount.Text=visible.Length switch
        {
            0=>query.Length==0?"No verified calls in this scope.":"No matching calls.",
            1=>"1 message call",
            _=>$"{visible.Length:N0} message calls"
        };
        EvidenceList.ItemsSource=visible;
        EvidenceList.SelectedIndex=visible.Length==0?-1:0;
        if(visible.Length==0)ClearEvidenceDetails();
    }

    private void ShowMessage(MessageRow row)
    {
        EvidenceSelection.Visibility=Visibility.Visible;
        EvidenceSelection.ScrollToTop();
        EvidenceDetails.Text=row.Entry.Kind switch
        {
            FlowchartMessageKind.Listener=>"Listener setup with an OnMessage handler. Activation is unknown.",
            FlowchartMessageKind.Instance=>"Dispatch via a component instance variable. Its runtime recipient is unknown.",
            _=>"Dispatch through the message service. No recipient is established."
        };
        EvidenceSourceSection.Header="Message source";
        EvidenceSources.Text=row.Source;
    }

    private async void CheckMessagesClicked(object sender,RoutedEventArgs args)
    {
        if(messageCancellation!=null||messageInspection!=null)
        {
            bool cancelled=messageCancellation!=null;
            RetireMessages();
            if(cancelled)messageNotice="Lookup cancelled. Showing chart scripts only.";
            FilterEvidence();return;
        }
        if(disposed||sceneHints==0||EvidenceFilter.SelectedItem!=MessageFilter||EvidencePanel.Visibility!=Visibility.Visible||
            snapshot is not {} source||localizationBudget is not {} budget||
            evidenceResult?.Evidence is not {} existing||!CheckEvidenceSource())return;
        using var request=new CancellationTokenSource();
        messageCancellation=request;
        FilterEvidence();
        FlowchartMessageInspection? pending=null;
        try
        {
            pending=await FlowchartMessageInspection.InspectAsync(source,existing,budget,request.Token);
            if(!ReferenceEquals(messageCancellation,request)||request.IsCancellationRequested||disposed||
                !ReferenceEquals(existing,evidenceResult?.Evidence)||!ReferenceEquals(snapshot,source))return;
            pending.GetCurrent();
            messageInspection=pending;pending=null;
            messageNotice="";
        }
        catch(OperationCanceledException){if(ReferenceEquals(request,messageCancellation))messageNotice="Lookup cancelled.";}
        catch(Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Message lookup unavailable: "+error.Message);
            if(ReferenceEquals(request,messageCancellation))messageNotice="Could not verify linked scripts. Showing chart scripts only.";
        }
        finally
        {
            pending?.Dispose();
            if(ReferenceEquals(request,messageCancellation))
            {
                messageCancellation=null;
                if(CheckEvidenceSource())FilterEvidence();
            }
        }
    }
}

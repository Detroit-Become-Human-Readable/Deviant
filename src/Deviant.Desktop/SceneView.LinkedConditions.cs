using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Narrative;

namespace Deviant.Desktop;

public partial class SceneView
{
    private Button? conditionButton;
    private SceneConditionPanel? conditionPanel;
    private CancellationTokenSource? conditionRequest;
    private MovieConditionInspection? conditionResult;
    private readonly HashSet<Task> conditionWork=[];
    private bool openingConditionRecord;

    // The existing cutscene pane owns the timeline list and its action pager.
    // Use the same space for details so neither short nor narrow panes gain a second sidebar.
    private void SelectLinkedConditions()
    {
        CloseLinkedConditions(clearSelection:true);
        if(LinkedTimelineList.SelectedItem is not LinkedTimelineRow row ||
           LinkedTimelinePrevious.Parent is not WrapPanel pager || LinkedTimelineList.Parent is not Grid host)return;
        int count=row.Timeline.Actions.Count(a=>a.Condition!=null);
        if(count==0)return;
        if(conditionButton==null)
        {
            conditionButton=new Button{Margin=new Thickness(4,0,0,0)};
            pager.Children.Add(conditionButton);
            conditionPanel=new SceneConditionPanel();
            SizeLinkedLists();
            Grid.SetRowSpan(conditionPanel,2);
            host.Children.Add(conditionPanel);
            conditionButton.Click+=ConditionClicked;
            conditionPanel.Jump.Click+=JumpToCondition;
            conditionPanel.ViewOwner.Click+=ViewConditionOwner;
            conditionPanel.OpenRecord.Click+=OpenConditionRecord;
            conditionPanel.Source.Expanded+=ExpandConditionSource;
            host.Unloaded+=(_,_)=>CloseLinkedConditions();
            host.IsVisibleChanged+=(_,_)=>{if(!host.IsVisible)CloseLinkedConditions();};
        }
        conditionButton.Visibility=Visibility.Visible;
        SetConditionButton(count==1?"Inspect condition":$"Inspect conditions ({count})");
    }

    private void SetConditionButton(string text)
    {
        conditionButton!.Content=text;
        AutomationProperties.SetName(conditionButton,text);
    }

    private void ShowConditionPane(bool open)
    {
        conditionPanel!.Visibility=open?Visibility.Visible:Visibility.Collapsed;
        var old=open?Visibility.Collapsed:Visibility.Visible;
        LinkedTimelineList.Visibility=LinkedTimelineActions.Visibility=old;
        LinkedTimelineRange.Visibility=old;
        UpdateLinkedPagers();
        LinkedTimelineStatus.Visibility=FindLinkedTimelinesButton.Visibility=FindLinkedAnimationsButton.Visibility=old;
    }

    private void CloseLinkedConditions(bool clearSelection=false)
    {
        var pending=conditionRequest;
        conditionRequest=null;
        conditionCurrent=null;
        pending?.Cancel();
        pending?.Dispose();
        conditionResult?.Dispose();
        conditionResult=null;
        if(conditionPanel==null)return;
        conditionPanel.Reset();
        ShowConditionPane(false);
        if(clearSelection)conditionButton!.Visibility=Visibility.Collapsed;
        else if(LinkedTimelineList.SelectedItem is LinkedTimelineRow selected)
        {
            int count=selected.Timeline.Actions.Count(a=>a.Condition!=null);
            SetConditionButton(count==1?"Inspect condition":$"Inspect conditions ({count})");
        }
    }

    private async Task RetireLinkedConditionsAsync()
    {
        // Suspend can preserve the timeline for a later return to this workspace.
        CloseLinkedConditions();
        await Task.WhenAll(conditionWork.ToArray());
    }

    private async void ConditionClicked(object sender,RoutedEventArgs args)
    {
        if(conditionRequest!=null){CloseLinkedConditions();RevealLinked(conditionButton!);return;}
        if(linkedScriptsActive || linkedCutsceneOpening || timelineCancel!=null ||
           timelineResult is not {} result || linkedIndex is not {} registry ||
           LinkedTimelineList.SelectedItem is not LinkedTimelineRow row ||
           LinkedScriptRowsList.SelectedItem is not LinkedScriptRow script ||
           !ReferenceEquals(script.Link,result.Link) || !result.Timelines.Any(t=>ReferenceEquals(t,row.Timeline)) ||
           session is not {} current || section?.Result.Value is not {} document)return;
        var work=InspectConditionsAsync(result.Link,row.Timeline,registry,current.Snapshot,
            ()=>ReferenceEquals(session,current)&&ReferenceEquals(document,section?.Result.Value)&&
                ReferenceEquals(LinkedTimelineList.SelectedItem,row)&&ReferenceEquals(LinkedScriptRowsList.SelectedItem,script)&&
                ReferenceEquals(timelineResult,result)&&ReferenceEquals(linkedIndex,registry)&&
                registry.MatchesDecodedScene(result.Link,document));
        conditionWork.Add(work);
        try{await work;}finally{conditionWork.Remove(work);}
    }

    private Func<bool>? conditionCurrent;

    private async Task InspectConditionsAsync(SceneScriptGameObjectLink link,SceneLinkedTimelineEntry timeline,
        SceneGameObjectRegistryIndex registry,Deviant.Core.ArchiveSnapshot snapshot,Func<bool> current)
    {
        var panel=conditionPanel!;
        var request=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token=request.Token;
        conditionRequest=request;
        conditionCurrent=()=>ReferenceEquals(conditionRequest,request)&&!token.IsCancellationRequested&&current();
        ShowConditionPane(true);
        SetConditionButton("Cancel inspection");
        panel.Reset($"Conditions · {SceneConditionPanel.Safe(timeline.DisplayName,"selected cutscene")}","Checking the selected script…");
        RevealLinked(conditionButton!);
        MovieConditionInspection? pending=null;
        try
        {
            if(!conditionCurrent() || registry.Revision!=link.Revision ||
                link.Revision!=new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp))
                throw new InvalidDataException("The selected script changed.");
            var actions=timeline.Actions;
            int[] ordinals=Enumerable.Range(0,actions.Count).Where(i=>actions[i].Condition!=null)
                .Take(MovieConditionReader.MaximumActions+1).ToArray();
            if(ordinals.Length>MovieConditionReader.MaximumActions)
            {
                panel.Status.Text="This timeline exceeds the condition inspection limit.";
                return;
            }
            var offsets=ordinals.Select(i=>actions[i].Condition!.StartOffset).ToArray();
            pending=await Task.Run(()=>registry.ReadConditionsAsync(link.Script,link.ScriptSha256,offsets,token),token);
            if(!ReferenceEquals(conditionRequest,request))return;
            if(!conditionCurrent()){CloseLinkedConditions();return;}
            var graph=pending.GetCurrent();
            if(graph.Revision!=link.Revision||graph.Script!=link.Script||graph.Source.PayloadSha256!=link.ScriptSha256||
                graph.TrailerOffset!=link.TrailerStart||graph.TrailerSha256!=link.TrailerSha256||
                graph.References.Count!=ordinals.Length)throw new InvalidDataException("Condition source changed.");
            for(int i=0;i<ordinals.Length;i++)
            {
                var action=actions[ordinals[i]];
                var site=action.Condition!;
                var edge=graph.References[i];
                if(edge.StartOffset<timeline.Offset||edge.EndOffset>timeline.End||edge.StartOffset!=site.StartOffset||
                    edge.EndOffset!=site.EndOffset||edge.Keys!=site.Keys||edge.Timing!=action.PhysicalTiming)
                    throw new InvalidDataException("Condition action changed.");
            }
            panel.Present(graph,ordinals,timeline.Complete);
            RevealLinked(panel);
            conditionResult=pending;
            pending=null;
        }
        catch(OperationCanceledException){if(ReferenceEquals(conditionRequest,request))CloseLinkedConditions();}
        catch(Exception error)
        {
            if(ReferenceEquals(conditionRequest,request))
            {
                System.Diagnostics.Trace.TraceWarning("Condition inspection: "+error.Message);
                panel.Reset("Conditions",error is Deviant.Core.ArchiveException{Code:"AssetMemoryLimit"}
                    ?"Not enough free memory to inspect conditions.":"The condition source could not be verified. The timeline is still available.");
            }
        }
        finally
        {
            pending?.Dispose();
            if(ReferenceEquals(conditionRequest,request))SetConditionButton("Back to cutscene");
        }
    }

    private bool CheckCondition(out MovieConditionGraph graph,out MovieConditionReference edge)
    {
        graph=null!;edge=null!;
        try
        {
            if(conditionPanel?.Selected is not {} selected||conditionResult==null)return false;
            if(conditionCurrent?.Invoke()!=true||session is not {} current||linkedIndex is not {} registry)
                throw new InvalidDataException("Condition selection changed.");
            registry.EnsureCurrent(current.Snapshot);
            var value=conditionResult.GetCurrent();
            if(value.Revision!=current.Revision||!value.References.Any(r=>ReferenceEquals(r,selected)))
                throw new InvalidDataException("Condition receipt changed.");
            graph=value;edge=selected;
            return true;
        }
        catch(Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Condition source expired: "+error.Message);
            CloseLinkedConditions();
            LinkedTimelineStatus.Text="The condition source changed. Reopen the cutscene.";
            return false;
        }
    }

    private void JumpToCondition(object sender,RoutedEventArgs args)
    {
        if(!CheckCondition(out _,out var edge)||LinkedTimelineList.SelectedItem is not LinkedTimelineRow row)return;
        int ordinal=conditionPanel!.SelectedOrdinal;
        if(ordinal<0||ordinal>=row.Timeline.Actions.Count||row.Timeline.Actions[ordinal].Condition?.StartOffset!=edge.StartOffset)return;
        CloseLinkedConditions();
        timelinePage=ordinal/TimelineActionPageSize;
        RenderTimelineActions(ordinal);
    }

    private void ViewConditionOwner(object sender,RoutedEventArgs args)
    {
        if(CheckCondition(out _,out var edge)&&edge.Declaration is {} owner)
            conditionPanel!.ShowOwner(owner,AssetNavigator!=null);
    }

    private void ExpandConditionSource(object sender,RoutedEventArgs args)
    {
        if(CheckCondition(out var graph,out var edge))conditionPanel!.ShowSource(graph,edge);
    }

    private async void OpenConditionRecord(object sender,RoutedEventArgs args)
    {
        if(openingConditionRecord||AssetNavigator is not {} navigator||!CheckCondition(out var graph,out var edge)||
            edge.Declaration is not {} owner||conditionRequest is not {} request)return;
        openingConditionRecord=true;
        try{await navigator.OpenAsync(owner.Resource,graph.Revision,request.Token);}
        catch(OperationCanceledException){}
        catch(Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Opening condition owner: "+error.Message);
            if(ReferenceEquals(request,conditionRequest))conditionPanel!.Status.Text="Could not open the owner record.";
        }
        finally{openingConditionRecord=false;}
    }
}

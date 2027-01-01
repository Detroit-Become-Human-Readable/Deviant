using System.Windows;
using Deviant.Browser;

namespace Deviant.Desktop;
public partial class MovieActorRoleView
{
    private bool authoredActionActive;private CancellationTokenSource? authoredActionCancellation;
    private void CancelAuthoredAction(){if(authoredActionCancellation is not null){authoredActionCancellation.Cancel();RoleStatus.Text="Authored clip operation cancelled.";}}
    public Func<AuthoredCinematicClipRequest,bool,CancellationToken,Task>? AuthoredClipProvider{get;set;}
    public Func<CinematicSequenceRequest,CancellationToken,Task>? SequenceProvider{get;set;}
    public Func<MovieCinematicBulkIndex,CinematicRegistryRoleIndex,CinematicRigCompatibilityIndex,CinematicCutsceneEntry,CancellationToken,Task>? MixedSequenceProvider{get;set;}
    public Func<MovieCinematicBulkIndex,CinematicRegistryRoleIndex,CinematicRigCompatibilityIndex,CinematicCutsceneEntry,CancellationToken,Task>? ActorSceneProvider{get;set;}
    public Task RunLibraryMixedSequenceAsync(CinematicCutsceneEntry entry,CancellationToken token=default)=>RunPairAsync(entry,false,token);
    public Task RunLibraryActorSceneAsync(CinematicCutsceneEntry entry,CancellationToken token=default)=>RunPairAsync(entry,true,token);
    private async Task RunPairAsync(CinematicCutsceneEntry entry,bool scene,CancellationToken token)
    {
        if(authoredActionActive||itemWindowProcessing||cancellation is not null||snapshot is not {} source||bulkIndex is not {} cinematic||registryRoleIndex is not {} registry||rigCompatibilityIndex is not {} compatibility||(scene?ActorSceneProvider:MixedSequenceProvider) is not {} provider||entry.Revision.IndexContentId!=source.IndexContentId||!cinematic.Cutscenes.Any(e=>ReferenceEquals(e,entry))||
            (scene?CinematicActorScenePlan.TryPlan(entry,registry,compatibility)==null:
                CinematicMixedPreviewPlanner.TryPlanGroup(entry,registry,compatibility,token)==null))
            throw new InvalidOperationException(scene?"Actor and scene object preview unavailable.":"Exact actor + item preview is unavailable.");
        long current=generation;using var own=CancellationTokenSource.CreateLinkedTokenSource(token);authoredActionCancellation=own;authoredActionActive=true;UpdateButtons();RoleStatus.Text=scene?"Checking actor and scene object actions.":"Checking exact stored character and item actions.";
        try{await provider(cinematic,registry,compatibility,entry,own.Token);own.Token.ThrowIfCancellationRequested();if(current==generation)RoleStatus.Text=scene?"Actor and scene object preview complete.":"Isolated actor + item preview complete.";}
        catch(OperationCanceledException){if(current==generation)RoleStatus.Text=scene?"Pair preview cancelled.":"Actor + item preview cancelled.";}
        catch(Exception error){if(current==generation)RoleStatus.Text=(scene?"Actor and scene object unavailable. ":"Actor + item preview unavailable: ")+error.Message;}
        finally{if(ReferenceEquals(authoredActionCancellation,own))authoredActionCancellation=null;authoredActionActive=false;UpdateButtons();}
    }
    public async Task RunLibrarySequenceAsync(CinematicCutsceneEntry entry,CancellationToken token=default)
    {
        if(authoredActionActive||itemWindowProcessing||cancellation is not null||snapshot is not {} source||bulkIndex is not {} cinematic||registryRoleIndex is not {} registry||rigCompatibilityIndex is not {} compatibility||SequenceProvider is not {} provider)throw new InvalidOperationException("Cutscene preview is unavailable.");
        long current=generation;using var own=CancellationTokenSource.CreateLinkedTokenSource(token);authoredActionCancellation=own;authoredActionActive=true;UpdateButtons();RoleStatus.Text="Checking stored actor actions and rig compatibility.";
        try{var request=CinematicSequenceRequest.Create(source,cinematic,registry,compatibility,entry);await provider(request,own.Token);own.Token.ThrowIfCancellationRequested();if(current==generation)RoleStatus.Text="Independently qualified actor previews complete.";}
        catch(OperationCanceledException){if(current==generation)RoleStatus.Text="Cutscene preview cancelled.";}
        catch(Exception error){if(current==generation)RoleStatus.Text="Cutscene preview unavailable: "+error.Message;}
        finally{if(ReferenceEquals(authoredActionCancellation,own))authoredActionCancellation=null;authoredActionActive=false;UpdateButtons();}
    }
    private void UpdateAuthoredClipButtons()
    {
        if(PreviewAuthoredClip is null||ExportAuthoredClip is null||RoleRows is null||BulkPrevious is null||IndexRigCompatibility is null)return;
        RoleRows.IsEnabled=RoleFilter.IsEnabled=BulkEvidenceFilter.IsEnabled=BulkSort.IsEnabled=BulkDescending.IsEnabled=!authoredActionActive;
        if(authoredActionActive){IndexAll.IsEnabled=FindSelected.IsEnabled=ReadScripts.IsEnabled=OpenClip.IsEnabled=IndexRegistryRoles.IsEnabled=IndexRigCompatibility.IsEnabled=BulkPrevious.IsEnabled=BulkNext.IsEnabled=false;}
        else if(bulkMode){BulkPrevious.IsEnabled=page>0;BulkNext.IsEnabled=(page+1)*BulkPageSize<matches.Length;}
        bool available=!authoredActionActive&&!itemWindowProcessing&&cancellation is null&&bulkMode&&AuthoredClipProvider is not null&&RoleRows.SelectedItem is BulkRow row&&AuthoredCinematicClipRequest.CanAttempt(row.Registry,row.RigCompatibility);
        PreviewAuthoredClip.IsEnabled=ExportAuthoredClip.IsEnabled=available;
        PreviewAuthoredClip.ToolTip=available?"Validate the exact authored variant and full inline motion before opening isolated preview.":"Requires exact authored catalog, matching nonroot keys and qualified root/track metadata. Unsupported profiles remain inspectable.";
        ExportAuthoredClip.ToolTip="Opens the exact variant and validates actual preview, then attempts bounded animated FBX sampling. Export may be rejected if the strict interpolation profile cannot be represented.";
    }
    private async void PreviewAuthoredClip_Click(object sender,RoutedEventArgs e)=>await RunAuthoredAsync(false);
    private async void ExportAuthoredClip_Click(object sender,RoutedEventArgs e)=>await RunAuthoredAsync(true);
    public async Task RunAuthoredAsync(bool export,CancellationToken token=default)
    {
        if(RoleRows.SelectedItem is not BulkRow row)return;
        try{await RunLibraryAuthoredAsync(row.Evidence,export,token);}
        catch(Exception ex){RoleStatus.Text="Animation unavailable: "+ex.Message;}
    }
    public async Task RunLibraryAuthoredAsync(CinematicActionReference action,bool export,CancellationToken token=default,bool previewStoredSegment=false,CinematicCutsceneEntry? cutscene=null)
    {
        if(authoredActionActive||itemWindowProcessing||cancellation is not null||snapshot is not {} source||bulkIndex is not {} cinematic||registryRoleIndex is not {} registry||rigCompatibilityIndex is not {} compatibility||
            AuthoredClipProvider is not {} provider||!AuthoredCinematicClipRequest.CanAttempt(registry.ForAction(action),compatibility.ForAction(action,registry)))throw new InvalidOperationException("Selected animation is no longer available; refresh animations.");
        long current=generation;using var own=CancellationTokenSource.CreateLinkedTokenSource(token);authoredActionCancellation=own;
        authoredActionActive=true;UpdateButtons();RoleStatus.Text="Validating the exact authored clip and model source before preview.";
        try
        {
            var request=AuthoredCinematicClipRequest.Create(source,cinematic,registry,compatibility,action,previewStoredSegment&&!export,cutscene);
            await provider(request,export,own.Token);own.Token.ThrowIfCancellationRequested();
            if(current==generation)RoleStatus.Text=export?"Animated FBX export complete.":"Exact authored variant opened in Characters.";
        }
        catch(OperationCanceledException){if(current==generation)RoleStatus.Text="Authored clip operation cancelled.";}
        catch(Exception error){if(current==generation)RoleStatus.Text="Authored clip unavailable: "+error.Message;}
        finally{if(ReferenceEquals(authoredActionCancellation,own))authoredActionCancellation=null;authoredActionActive=false;UpdateButtons();}
    }
}

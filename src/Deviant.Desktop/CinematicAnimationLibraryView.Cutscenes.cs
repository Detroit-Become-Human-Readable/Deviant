using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using CompatibilityKey=Deviant.Browser.CinematicOverlapQualification.ExactOccurrenceKey;
using CompatibilityOutcome=Deviant.Browser.CinematicOverlapQualification.Qualification;

namespace Deviant.Desktop;

public partial class CinematicAnimationLibraryView
{
    public const int CutscenePageSize=128;
    public sealed record CutsceneChoice(CinematicCutsceneEntry Entry,int Version,int Versions,CinematicSequenceOpportunity? Opportunity=null,CinematicOverlapCensus.ListCandidate? Combined=null,CheckedOverlap? Checked=null)
    {
        public bool ShowCameraTracks {get;init;}
        public CinematicMixedPreviewGroupPlan? MixedGroup {get;init;}
        public CinematicActorScenePlan? ActorScene {get;init;}
        private string PairLabel(CinematicActorScenePlan pair)=>
            $"{ActorScenePreviewWindow.Role(pair.Actor,"Actor")} + {ActorScenePreviewWindow.Role(pair.SceneObject,"Object")} · "+
            $"{pair.End-pair.Start:0.##} s · {Entry.DisplayName}"+(Versions>1?$" v{Version}":"")+CameraLabel;
        public string MixedLabel
        {
            get
            {
                if(MixedGroup is not {} group)return "";
                string coverage=group.OmittedRoles.Count==0?"":group.CoverageLabel+" | ";
                string actors=group.ActorCount==2?"2 characters":SafeCutsceneLabel(group.Actor.ExactRow?.RoleName,"Character");
                string version=Versions>1?$" v{Version}":"";
                if(group.TimingOnly||group.AbsoluteCandidate)
                    return $"{(group.AbsoluteCandidate?"Absolute roots":"Timing only")} | {group.End-group.Start:0.##} s | {SafeCutsceneLabel(group.Items[0].ItemLink.Target.StoredObjectLabel,"Item")} | {actors} | {coverage}{Entry.DisplayName}{version}";
                return $"{coverage}{actors} + {group.Items.Count} {(group.Items.Count==1?"item":"items")} | {Entry.DisplayName}{version}";
            }
        }
        public string CameraLabel=>ShowCameraTracks&&Entry.CameraTracks is {ObservedActions:>0} c?$" | {c.ObservedActions:N0} camera {(c.ObservedActions==1?"action":"actions")}{(c.Complete?"":" (partial census)") }":"";
        public string DisplayLabel=>ActorScene is {} pair?PairLabel(pair):MixedGroup is not null?MixedLabel+CameraLabel:$"{Entry.DisplayName}{(Versions>1?$" · version {Version}":"")} · {Entry.QualifiedActions}/{Entry.DeclaredActions} actions ({(Entry.Complete?"complete":"partial")})"+(Opportunity is {} candidate?$" | {Math.Min(candidate.MaximumRoles,3)} actor candidates, {candidate.OverlapSeconds:0.##} s overlap":"")+(Combined is {} combined?$" | {combined.SingleStoredRoleLabel??$"{combined.Roles} stored {(combined.Roles==1?"role":"roles")}"}, {combined.ActorSeconds:0.##} s of potential actor animation (unverified)":"")+(Checked is {} checkedOverlap?$" | {checkedOverlap.Sampled} sampled compatible, {checkedOverlap.Refused} refused"+(checkedOverlap.Retryable>0?$", {checkedOverlap.Retryable} budget-deferred":""):"")+CameraLabel;
    }
    public sealed record CutsceneActionChoice(CinematicActionReference Action,int Occurrence)
    {
        public string DisplayName=>$"{Occurrence}. {SafeCutsceneLabel(Action.StoredActionName,"Unnamed animation")} · {SafeCutsceneLabel(Action.RoleName,"Unknown role")}";
    }
    public sealed record CutsceneModelChoice(ModelChoice Model,ClipChoice ExactClip)
    {
        public string DisplayLabel=>Model.AssociatedDisplayLabel;
    }
    private static string SafeCutsceneLabel(string? value,string fallback)=>string.IsNullOrWhiteSpace(value)||value.Any(char.IsControl)?fallback:value.Length<=512?value:value[..512]+"…";
    private bool cutsceneModeActive,cutsceneSearchPending;
    private CinematicCutsceneLocator? linkedSceneLocator;
    private DispatcherTimer? cutsceneSearchDebounce;
    private CutsceneChoice[] cutscenePage=[];
    private CutsceneActionChoice[] cutsceneActionPage=[];
    private CutsceneModelChoice[] cutsceneCandidates=[];
    private AssetMemoryBudget.Reservation? cutscenePageLease,cutsceneActionLease,cutsceneCandidateLease;
    private sealed record CombinedRankCache(MovieCinematicBulkIndex Cinematic,CinematicRegistryRoleIndex Registry,CinematicRigCompatibilityIndex Compatibility,
        AssetMemoryBudget Budget,string Query,CinematicCutsceneEntry[] Alphabetic,CinematicOverlapCensus.Result Result,AssetMemoryBudget.Reservation Reservation){public bool CameraOnly{get;init;}}
    private sealed record MixedRankCache(MovieCinematicBulkIndex Cinematic,CinematicRegistryRoleIndex Registry,CinematicRigCompatibilityIndex Compatibility,
        AssetMemoryBudget Budget,string Query,bool CameraOnly,CinematicCutsceneEntry[] Alphabetic,CinematicMixedPreviewCensus.Result Result,AssetMemoryBudget.Reservation Reservation);
    private MixedRankCache? mixedRankCache;
    private void ClearMixedRankCache(){mixedRankCache?.Reservation.Dispose();mixedRankCache=null;}
    private CombinedRankCache? combinedRankCache;
    private void ClearCombinedRankCache()
    {
        combinedRankCache?.Reservation.Dispose();combinedRankCache=null;
    }
    public sealed record CheckedOverlap(int Sampled,int Refused,int Retryable=0);
    private sealed record CombinedCheckResults(MovieCinematicBulkIndex Cinematic,CinematicRegistryRoleIndex Registry,CinematicRigCompatibilityIndex Compatibility,
        string Query,IReadOnlyDictionary<CompatibilityKey,CompatibilityOutcome> Receipts,int CandidateSpans,IReadOnlyDictionary<(ResourceIdentity Script,int Start,int End,string Sha),CheckedOverlap> Lists,AssetMemoryBudget.Reservation Reservation){public bool CameraOnly{get;init;}}
    private CombinedCheckResults? combinedChecks;
    private CancellationTokenSource? combinedCheckOperation;
    private void ClearCombinedChecks()
    {
        bool hadChecks=combinedCheckOperation is not null||combinedChecks is not null;
        combinedCheckOperation?.Cancel();combinedCheckOperation=null;combinedChecks?.Reservation.Dispose();combinedChecks=null;
        if(hadChecks&&LibraryStatus is not null)LibraryStatus.Text=ReadyStatus();
    }
    private bool CurrentCombinedChecks(string term)
    {
        if(combinedChecks is not {} checkedRows||research?.LibrarySnapshot is not {} source||!CurrentCutsceneSources()||
            !ReferenceEquals(checkedRows.Cinematic,projectedCinematic)||!ReferenceEquals(checkedRows.Registry,projectedRegistry)||!ReferenceEquals(checkedRows.Compatibility,projectedCompatibility)||
            checkedRows.CameraOnly!=CameraOnly||!StringComparer.OrdinalIgnoreCase.Equals(checkedRows.Query,term))return false;
        try{checkedRows.Cinematic.EnsureCurrent(source);checkedRows.Registry.EnsureCurrent(source);return true;}
        catch(ArchiveException ex)when(ex.Code=="SourceChanged"){return false;}
        catch(ObjectDisposedException){return false;}
    }    private CheckedOverlap? CheckedFor(CinematicCutsceneEntry e)=>combinedChecks?.Lists.GetValueOrDefault((e.Script,e.ListStart,e.ListEnd,e.ListSha256));
    private void UpdateCombinedCheckButton()
    {
        if(CheckCombinedCompatibility is null)return;
        bool shown=IsCutsceneFirst&&PotentialCombinedAnimations?.IsChecked==true&&ActorPreviewCandidates?.IsChecked!=true;
        CheckCombinedCompatibility.Visibility=shown?Visibility.Visible:Visibility.Collapsed;
        CheckCombinedCompatibility.Content=combinedChecks is null?"Check compatibility":"Check more";
        bool pending=combinedChecks is not {} state||state.Receipts.Values.Count(CinematicOverlapQualification.Settled)<state.CandidateSpans&&
            (state.Receipts.Count<CinematicOverlapQualification.MaximumRetainedOccurrences||state.CandidateSpans<=state.Receipts.Count);
        CheckCombinedCompatibility.IsEnabled=shown&&pending&&operation is null&&CurrentCutsceneSources()&&!cutsceneSearchPending&&cutscenePage.Any(r=>r.Combined is not null);
    }
    private async void CheckCombinedCompatibility_Click(object sender,RoutedEventArgs e)=>await CheckCombinedCompatibilityAsync();
    public async Task CheckCombinedCompatibilityAsync(CancellationToken token=default,string? expectedManifestDigest=null)
    {
        if(operation is not null||CheckCombinedCompatibility?.IsEnabled!=true||!CurrentCutsceneSources()||research is not {} owner||owner.LibrarySnapshot is not {} source||
            projectedCinematic is not {} cinematic||projectedRegistry is not {} registry||projectedCompatibility is not {} compatibility||budget is not {} memory)return;
        string term=CutsceneSearch.Text.Trim();bool cameraOnly=CameraOnly;var cached=combinedRankCache;long current=generation;
        var prior=CurrentCombinedChecks(term)?combinedChecks:null;
        if(prior is null&&combinedChecks is not null){ClearCombinedChecks();RefreshCutsceneList((CutsceneList.SelectedItem as CutsceneChoice)?.Entry);}
        IReadOnlyDictionary<CompatibilityKey,CompatibilityOutcome> receipts=prior?.Receipts??new Dictionary<CompatibilityKey,CompatibilityOutcome>();
        using var own=CancellationTokenSource.CreateLinkedTokenSource(token);operation=combinedCheckOperation=own;UpdateButtons();
        LibraryStatus.Text="Preparing a bounded compatibility check for the current search.";
        bool Current()=>current==generation&&ReferenceEquals(operation,own)&&ReferenceEquals(combinedCheckOperation,own)&&ReferenceEquals(research,owner)&&ReferenceEquals(owner.LibrarySnapshot,source)&&
            CurrentCutsceneSources()&&ReferenceEquals(cinematic,projectedCinematic)&&ReferenceEquals(registry,projectedRegistry)&&ReferenceEquals(compatibility,projectedCompatibility)&&IsCutsceneFirst&&PotentialCombinedAnimations.IsChecked==true&&
            CameraOnly==cameraOnly&&StringComparer.OrdinalIgnoreCase.Equals(CutsceneSearch.Text.Trim(),term);
        try
        {
            cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);
            using var activeResultMemory=memory.Reserve(2L*1024*1024,"active compatibility query result");
            var result=await Task.Run(async()=>
            {
                own.Token.ThrowIfCancellationRequested();
                var reused=cached is not null&&ReferenceEquals(cached.Cinematic,cinematic)&&ReferenceEquals(cached.Registry,registry)&&ReferenceEquals(cached.Compatibility,compatibility)&&cached.CameraOnly==cameraOnly&&StringComparer.OrdinalIgnoreCase.Equals(cached.Query,term);
                using var scratch=reused?null:memory.Reserve(checked(4096L+cinematic.Cutscenes.Count*160L),"compatibility query scratch");
                var matched=reused?cached!.Alphabetic:cinematic.Cutscenes.Where(e=>MatchesCutsceneFilter(e,term,cameraOnly)).OrderBy(e=>e.DisplayName,StringComparer.OrdinalIgnoreCase).ThenBy(e=>e.Script.Ordinal).ThenBy(e=>e.ListStart).ToArray();
                // First batch retains existing cached ranking; subsequent batches rank the complete
                // retained metadata, excluding exact prior attempts and retrying deferred outcomes only
                // once fresh eligibility is exhausted.
                var next=receipts.Count==0&&reused?new CinematicOverlapQualification.ContinuationRank(cached!.Result,false,CinematicOverlapQualification.MaximumOccurrences):
                    CinematicOverlapQualification.RankContinuation(matched,a=>CinematicOverlapCensus.FromRetained(a,registry,compatibility),receipts,memory,own.Token);
                var census=next.Census;int maximumOccurrences=next.MaximumOccurrences;
                int candidateSpans=census.Spans[CinematicOverlapCensus.Outcome.ExactMetadataCandidate];                if(maximumOccurrences<=0||census.Ranked.Count==0)return (Batch:(CinematicOverlapQualification.BatchResult?)null,GroupCount:0,CandidateSpans:candidateSpans,EligibleSpans:census.RankedEligibleSpans);
                long allowance=CinematicOverlapQualification.ResourceAllowanceForIndex(source.IndexStamp);
                var manifest=CinematicOverlapQualification.BuildManifest(source,cinematic,registry,compatibility,census,memory,own.Token,allowance,maximumOccurrences);
                string digest=CinematicOverlapQualification.Digest(manifest);
                if(expectedManifestDigest is not null&&digest!=expectedManifestDigest)throw new ArchiveException("SourceChanged","Reviewed compatibility batch changed.");
                var indexed=CinematicOverlapQualification.ChargeIndexVerification(manifest,source.IndexStamp,digest,source.IndexStamp.Length);
                if(indexed.Groups.Count==0)return (Batch:(CinematicOverlapQualification.BatchResult?)null,GroupCount:0,CandidateSpans:candidateSpans,EligibleSpans:census.RankedEligibleSpans);
                var guard=new CinematicOverlapQualification.RequestGuard(indexed.RequestedBytes);
                using var admission=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(guard.Admit);
                int started=0;
                void Progress(CinematicOverlapQualification.Group? group)
                {
                    if(group is null){guard.End();return;}
                    guard.Begin(group);int number=++started;
                    Dispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>{if(Current())LibraryStatus.Text=$"Checking compatibility: rig {number} of {indexed.Groups.Count}. Sampled reference-local motion only.";}));
                }
                var batch=await CinematicOverlapQualification.QualifyAsync(source,cinematic,registry,compatibility,census,digest,source.IndexStamp.Length,memory,Progress,own.Token,allowance,maximumOccurrences).ConfigureAwait(false);
                if(guard.Active)throw new InvalidOperationException("Compatibility group was not released.");
                return (Batch:(CinematicOverlapQualification.BatchResult?)batch,GroupCount:indexed.Groups.Count,CandidateSpans:candidateSpans,EligibleSpans:census.RankedEligibleSpans);
            });
            if(!Current())return;
            cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);
            if(result.Batch is not {} batch)
            {
                int uncheckedCount=Math.Max(0,result.CandidateSpans-receipts.Values.Count(CinematicOverlapQualification.Settled));
                LibraryStatus.Text=uncheckedCount==0?"All retained metadata candidates in this search have been sampled or refused. Rendering and complete playback are not verified.":
                    $"No bounded exact compatibility batch fits the remaining scope ({uncheckedCount:N0} untested or deferred). Narrow the search or retry when resources are available.";
                return;
            }
            var merged=CinematicOverlapQualification.MergeReceipts(receipts,batch,cinematic.Revision);
            if(merged.Count==0){LibraryStatus.Text="Compatibility check cancelled before a batch was settled.";return;}
            int sampled=merged.Values.Count(q=>q==CompatibilityOutcome.SampledReferenceLocal),refused=merged.Values.Count(q=>CinematicOverlapQualification.Settled(q)&&q!=CompatibilityOutcome.SampledReferenceLocal),retryable=merged.Values.Count(q=>q==CompatibilityOutcome.BudgetRefused);
            int remaining=Math.Max(0,result.CandidateSpans-sampled-refused);
            var checkedLists=merged.GroupBy(r=>(r.Key.Script,r.Key.ListStart,r.Key.ListEnd,r.Key.ListSha256))
                .ToDictionary(g=>g.Key,g=>new CheckedOverlap(g.Count(r=>r.Value==CompatibilityOutcome.SampledReferenceLocal),g.Count(r=>CinematicOverlapQualification.Settled(r.Value)&&r.Value!=CompatibilityOutcome.SampledReferenceLocal),g.Count(r=>r.Value==CompatibilityOutcome.BudgetRefused)));
            string summary=$"{sampled:N0} overlaps sampled compatible, {refused:N0} refused, across {batch.Groups.Count:N0}/{result.GroupCount:N0} planned rigs in the last batch."+ (remaining>0?$" {remaining:N0} retained metadata candidates unchecked{(retryable>0?$" ({retryable:N0} budget-deferred)":"")}.":" All retained candidate spans in this search checked.")+
                " Three reference-local samples per compatible occurrence; other candidates, rendering and complete playback are not verified."+ (batch.Cancelled?" Check cancelled.":"")+
                (merged.Count>=CinematicOverlapQualification.MaximumRetainedOccurrences&&remaining>0?" Retained receipt limit reached; narrow the search.":"");
            var held=prior?.Reservation??memory.Reserve(CinematicOverlapQualification.ContinuationReceiptBytes,"cutscene compatibility receipts");
            combinedChecks=new(cinematic,registry,compatibility,term,merged,result.CandidateSpans,checkedLists,held){CameraOnly=cameraOnly};
            LibraryStatus.Text=summary;
            var selected=(CutsceneList.SelectedItem as CutsceneChoice)?.Entry;RefreshCutsceneList(selected);
        }
        catch(OperationCanceledException){if(Current())LibraryStatus.Text="Compatibility check cancelled before a new batch was settled. Previous results retained.";}
        catch(ArchiveException error)when(error.Code=="SourceChanged")
        {
            if(Current())
            {
                // A reviewed plan mismatch is not a changed physical source. Preserve prior results
                // on a failed new plan but never leave stale source receipts on screen.
                bool stillCurrent=true;
                try{cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);}catch(ArchiveException ex)when(ex.Code=="SourceChanged"){stillCurrent=false;}catch(ObjectDisposedException){stillCurrent=false;}
                if(!stillCurrent){ClearCombinedChecks();RefreshCutsceneList();}
                LibraryStatus.Text="Compatibility check unavailable: "+error.Message;
            }
        }        catch(Exception error){if(Current())LibraryStatus.Text="Compatibility check unavailable: "+error.Message;}
        finally{if(ReferenceEquals(combinedCheckOperation,own))combinedCheckOperation=null;if(ReferenceEquals(operation,own))operation=null;UpdateButtons();}
    }
    private int cutscenePageIndex,cutsceneResultCount,cutsceneActionPageIndex,cutsceneActionCount;
    public bool IsCutsceneFirst=>BrowseByCutscene?.IsChecked==true;
    private bool CameraOnly=>StoredCameraTracks?.IsChecked==true;
    internal static bool MatchesCutsceneFilter(CinematicCutsceneEntry entry,string term,bool cameraOnly,bool mixedRoles=false)=>
        (!cameraOnly||entry.CameraTracks is {ObservedActions:>0})&&
        (term.Length==0||entry.StoredName?.Contains(term,StringComparison.OrdinalIgnoreCase)==true||entry.DisplayName.Contains(term,StringComparison.OrdinalIgnoreCase)||
         mixedRoles&&entry.ExactIndexedAnimations.Count<=CinematicIntervalSweep.MaximumActions&&
         entry.ExactIndexedAnimations.Any(row=>row.StoredItems.Count==1)&&
         entry.ExactIndexedAnimations.Any(row=>row.RoleName.Contains(term,StringComparison.OrdinalIgnoreCase)||
             row.StoredActionName?.Contains(term,StringComparison.OrdinalIgnoreCase)==true||
             row.StoredItems.Count==1&&row.StoredItems[0].Target.StoredObjectLabel.Contains(term,StringComparison.OrdinalIgnoreCase)));
    private void InitializeCutsceneBrowse()
    {
        cutsceneSearchDebounce=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(200)};
        cutsceneSearchDebounce.Tick+=(_,_)=>{cutsceneSearchDebounce.Stop();RefreshPendingCutsceneSearch();};
        Unloaded+=(_,_)=>{StopCutsceneSearch();ClearCutsceneResults(true);};
        UpdateCutsceneHeadings();
    }
    private void UpdateCutsceneHeadings()
    {
        if(CutscenePickerPanel is null||ModelPickerPanel is null||CutsceneModelPicker is null||CutsceneActionPaging is null)return;
        bool active=IsCutsceneFirst;
        CutsceneCard.Visibility=CutscenePickerPanel.Visibility=CutsceneModelPicker.Visibility=active?Visibility.Visible:Visibility.Collapsed;
        ModelCard.Visibility=ModelPickerPanel.Visibility=active?Visibility.Collapsed:Visibility.Visible;
        if(active){AnimationHeading.Text="Animation actions";AnimationSearchHeading.Text="Search animation or role";AnimationSearch.ToolTip="Filter exact stored animation occurrences in the selected cutscene.";}
    }
    private void StopCutsceneSearch()=>cutsceneSearchDebounce?.Stop();
    private void RefreshPendingCutsceneSearch()
    {
        if(cutsceneSearchPending&&IsCutsceneFirst){cutsceneSearchPending=false;RefreshCutsceneList();}
        else if(IsCutsceneFirst&&cutscenePage.Length==0&&projectedCinematic is not null)RefreshCutsceneList();
    }
    private void ClearCutsceneCandidates()
    {
        CutscenePlacement?.Clear();
        if(SceneObjectPreview is not null)SceneObjectPreview.Visibility=Visibility.Collapsed;
        if(CutsceneModels is not null)CutsceneModels.Visibility=Visibility.Visible;
        cutsceneCandidateLease?.Dispose();cutsceneCandidateLease=null;cutsceneCandidates=[];
        if(CutsceneModels is null)return;bool old=updating;updating=true;
        try{CutsceneModels.ItemsSource=null;CutsceneModels.SelectedItem=null;CutsceneCandidateStatus.Text="Select a stored animation.";}
        finally{updating=old;}
    }
    private void ClearCutsceneActions(bool resetPage)
    {
        cutsceneActionLease?.Dispose();cutsceneActionLease=null;cutsceneActionPage=[];cutsceneActionCount=0;if(resetPage)cutsceneActionPageIndex=0;
        ClearCutsceneCandidates();if(!IsCutsceneFirst||Animations is null)return;bool old=updating;updating=true;
        try{Animations.ItemsSource=null;Animations.SelectedItem=null;}
        finally{updating=old;}
        AnimationCount.Text="";UpdateCutscenePaging();
    }
    private void ClearCutsceneSelection()
    {
        ClearLinkedSceneContext();
        if(CutsceneList is null)return;bool old=updating;updating=true;
        try{CutsceneList.SelectedItem=null;ClearCutsceneActions(true);}
        finally{updating=old;}
        UpdateButtons();
    }
    private void ClearCutsceneResults(bool resetPage)
    {
        ClearLinkedSceneContext();
        StopCutsceneSearch();cutsceneSearchPending=false;cutscenePageLease?.Dispose();cutscenePageLease=null;cutscenePage=[];cutsceneResultCount=0;if(resetPage){cutscenePageIndex=0;ClearMixedRankCache();ClearCombinedRankCache();ClearCombinedChecks();}
        if(CutsceneList is null)return;bool old=updating;updating=true;
        try{CutsceneList.ItemsSource=null;CutsceneList.SelectedItem=null;ClearCutsceneActions(true);}
        finally{updating=old;}
        UpdateCutscenePaging();
    }
    private bool CurrentCutsceneSources()=>research is {} r&&projectedCinematic is {} c&&projectedRegistry is {} g&&projectedCompatibility is {} k&&
        ReferenceEquals(c,r.CurrentCinematicIndex)&&ReferenceEquals(g,r.CurrentRegistryRoleIndex)&&ReferenceEquals(k,r.CurrentRigCompatibilityIndex)&&c.Revision==g.Revision&&c.Revision==k.Revision;
    /// <summary>Reveal the unique retained reference, not the first matching display name.
    /// No archive work; an unavailable or capped library remains unavailable.</summary>
    internal bool TryRevealExactCutscene(CinematicCutsceneLocator locator)
    {
        if(operation is not null||!CurrentCutsceneSources()||projectedCinematic is not {} index||locator.ResolveUnique(index.Cutscenes) is not {} entry)return false;
        bool old=updating;updating=true;
        try
        {
            ClearGlobalResults(true);ClearCutsceneResults(true);BrowseByCutscene.IsChecked=true;cutsceneModeActive=true;
            Models.ItemsSource=null;Animations.ItemsSource=null;CutsceneSearch.Text="";ActorPreviewCandidates.IsChecked=false;PotentialCombinedAnimations.IsChecked=false;SequentialActorCandidates.IsChecked=false;MixedActorItemCandidates.IsChecked=false;ActorSceneCandidates.IsChecked=false;StoredCameraTracks.IsChecked=false;AnimationSearch.Text="";ModelSearch.Text="";IncludeAliases.IsChecked=false;
        }
        finally{updating=old;}
        UpdateBrowseHeadings();RefreshCutsceneList(entry);UpdateButtons();
        bool revealed=CutsceneList.SelectedItem is CutsceneChoice shown&&ReferenceEquals(shown.Entry,entry);
        if(revealed&&locator.SceneContext is {} context&&context.Revision==entry.Revision&&context.SceneOwner.IndexContentId==entry.Revision.IndexContentId)
        {linkedSceneLocator=locator;UpdateLinkedSceneContext();}
        return revealed;
    }
    internal void ClearLinkedSceneContext(CinematicCutsceneLocator? expected=null)
    {
        if(expected is not null&&linkedSceneLocator!=expected)return;
        linkedSceneLocator=null;UpdateLinkedSceneContext();
    }
    private void UpdateLinkedSceneContext()
    {
        if(LinkedSceneContext is null)return;
        var context=IsCutsceneFirst&&CurrentCutsceneSources()&&CutsceneList.SelectedItem is CutsceneChoice chosen&&
            linkedSceneLocator is {} locator&&locator.Matches(chosen.Entry)?locator.SceneContext:null;
        LinkedSceneContext.Text=context?.DisplayText??"";
        LinkedSceneContext.Visibility=context is null?Visibility.Collapsed:Visibility.Visible;
    }
    internal static int? ExactCutscenePageIndex(IReadOnlyList<CinematicCutsceneEntry> sorted,CinematicCutsceneEntry preferred)
    {
        for(int i=0;i<sorted.Count;i++)if(ReferenceEquals(sorted[i],preferred))return i/CutscenePageSize;
        return null;
    }
    private void RefreshCutsceneList(CinematicCutsceneEntry? preferred=null)
    {
        if(!IsCutsceneFirst||CutsceneList is null)return;
        ClearCutsceneResults(false);
        if(!CurrentCutsceneSources()||projectedCinematic is not {} index||budget is not {} memory)
        {ClearMixedRankCache();ClearCombinedRankCache();ClearCombinedChecks();CutsceneCoverage.Text="Find animations for this open archive first.";CutsceneCount.Text="No cutscene library loaded.";UpdateButtons();return;}
        var all=index.Cutscenes;
        int omissions=Math.Max(0,index.Scope.Candidates.Count-index.CutsceneScriptsIndexed);
        CutsceneCoverage.Text=$"{index.CutsceneScriptsIndexed:N0}/{index.Scope.Candidates.Count:N0} animation-dependent scripts checked. {all.Count(r=>r.Complete):N0} complete, {all.Count(r=>!r.Complete):N0} partial cutscene lists. Not every game cutscene is in this scope."+
            (omissions>0?$" {omissions:N0} scripts unavailable or omitted.":"")+(index.CutsceneRejectedHeaders>0?$" {index.CutsceneRejectedHeaders:N0} headers rejected.":"")+
            (index.CutsceneCoverageDiagnostic is {} why?" "+(why.StartsWith("Optional cutscene metadata unavailable:",StringComparison.Ordinal)?(why.Contains("cap",StringComparison.OrdinalIgnoreCase)?"Some scripts reached their per-script cutscene limit.":"Some optional metadata was unavailable."):why):"");
        if(all.Count==0){ClearMixedRankCache();ClearCombinedRankCache();ClearCombinedChecks();CutsceneCount.Text="Cutscene names unavailable in this library. Reopen the archive and explicitly Find animations with spare memory; no automatic rebuild.";UpdateButtons();return;}
        try
        {
            string term=CutsceneSearch.Text.Trim();bool cameraOnly=CameraOnly;
            bool scenePairs=ActorSceneCandidates.IsChecked==true;
            bool mixed=!scenePairs&&MixedActorItemCandidates.IsChecked==true;
            bool sequential=!scenePairs&&!mixed&&SequentialActorCandidates.IsChecked==true;
            bool wantsCombined=!scenePairs&&!mixed&&!sequential&&PotentialCombinedAnimations.IsChecked==true&&ActorPreviewCandidates.IsChecked!=true;
            if(combinedChecks is not null&&(!wantsCombined||!CurrentCombinedChecks(term)))ClearCombinedChecks();
            var mixedCached=mixedRankCache;
            if(mixedCached is not null&&(!mixed||!ReferenceEquals(mixedCached.Cinematic,index)||!ReferenceEquals(mixedCached.Registry,projectedRegistry)||
                !ReferenceEquals(mixedCached.Compatibility,projectedCompatibility)||!ReferenceEquals(mixedCached.Budget,memory)||mixedCached.CameraOnly!=cameraOnly||
                !StringComparer.OrdinalIgnoreCase.Equals(mixedCached.Query,term))){ClearMixedRankCache();mixedCached=null;}
            var cached=combinedRankCache;
            if(cached is not null&&(!wantsCombined||!ReferenceEquals(cached.Cinematic,index)||!ReferenceEquals(cached.Registry,projectedRegistry)||!ReferenceEquals(cached.Compatibility,projectedCompatibility)||!ReferenceEquals(cached.Budget,memory)||cached.CameraOnly!=cameraOnly||!StringComparer.OrdinalIgnoreCase.Equals(cached.Query,term)))
            {ClearCombinedRankCache();cached=null;}
            using var scratch=memory.Reserve(cached is not null||mixedCached is not null?checked(4096L+all.Count*16L):checked(4096L+all.Count*160L+all.Sum(e=>8L*Math.Min(512,e.StoredName?.Length??0))),"cutscene search scratch");
            // Exact source identity stays on each entry; the cache holds only one budgeted query
            // result and its version-name ordering. A page turn never reruns the overlap sweep.
            var alphabetic=cached?.Alphabetic??mixedCached?.Alphabetic??all.Where(e=>
                MatchesCutsceneFilter(e,term,cameraOnly,mixed)||scenePairs&&(!cameraOnly||e.CameraTracks is {ObservedActions:>0})&&
                e.ExactIndexedAnimations.Count==2&&e.ExactIndexedAnimations.Any(a=>
                    a.RoleName.Contains(term,StringComparison.OrdinalIgnoreCase)||a.StoredActionName?.Contains(term,StringComparison.OrdinalIgnoreCase)==true)).OrderBy(e=>e.DisplayName,StringComparer.OrdinalIgnoreCase).ThenBy(e=>e.Script.Ordinal).ThenBy(e=>e.ListStart).ToArray();
            var sorted=alphabetic;
            CinematicSequenceDiscoveryResult? ranked=null;CinematicOverlapCensus.Result? combined=null;
            CinematicMixedPreviewCensus.Result? mixedResult=null;
            if(scenePairs&&projectedRegistry is {} sceneRegistry&&projectedCompatibility is {} sceneRigs)
                sorted=alphabetic.Where(e=>CinematicActorScenePlan.TryPlan(e,sceneRegistry,sceneRigs)!=null).ToArray();
            else if(mixed&&projectedRegistry is {} mixedRegistry&&projectedCompatibility is {} mixedCompatibility)
            {
                mixedResult=mixedCached?.Result??CinematicMixedPreviewCensus.Scan(alphabetic,mixedRegistry,mixedCompatibility,memory,includeGroups:true);
                sorted=mixedResult.Candidates.ToArray();
                if(mixedCached is null)
                {
                    try
                    {
                        var held=memory.Reserve(checked(4096L+term.Length*2L+alphabetic.Length*16L+sorted.Length*1024L+mixedResult.GroupPlans.Sum(g=>g.OmittedRoles.Count*384L)),"cutscene mixed candidate ranking");
                        mixedRankCache=new(index,mixedRegistry,mixedCompatibility,memory,term,cameraOnly,alphabetic,mixedResult,held);
                    }
                    catch(ArchiveException ex)when(ex.Code=="AssetMemoryLimit"){}
                }
            }
            else if(sequential)
            {
                using var planScratch=memory.Reserve(65536,"single actor candidate selection");
                sorted=projectedRegistry is {} roles&&projectedCompatibility is {} rigs
                    ?alphabetic.Where(entry=>CinematicSequenceDiscovery.FindSequentialAnchor(entry,
                        row=>CinematicOverlapCensus.FromRetained(row,roles,rigs)) is not null).ToArray():[];
            }
            else if(ActorPreviewCandidates.IsChecked==true&&projectedRegistry is {} registry&&projectedCompatibility is {} compatibility)
            {
                ranked=CinematicSequenceDiscovery.Rank(sorted,a=>CinematicSequenceRequest.CandidateObjectGuid(a,registry,compatibility),memory);
                sorted=ranked.Ranked.Select(r=>r.Entry).ToArray();
            }
            else if(wantsCombined&&projectedRegistry is {} combinedRegistry&&projectedCompatibility is {} combinedCompatibility)
            {
                combined=cached?.Result??CinematicOverlapCensus.Analyze(sorted,a=>CinematicOverlapCensus.FromRetained(a,combinedRegistry,combinedCompatibility),memory);
                sorted=combined.RankedLists.Select(r=>r.Entry).ToArray();
            }            cutsceneResultCount=sorted.Length;
            if(preferred is not null&&ExactCutscenePageIndex(sorted,preferred) is int pageIndex)cutscenePageIndex=pageIndex;
            cutscenePageIndex=Math.Clamp(cutscenePageIndex,0,Math.Max(0,(sorted.Length-1)/CutscenePageSize));
            int start=cutscenePageIndex*CutscenePageSize,end=Math.Min(start+CutscenePageSize,sorted.Length);var page=new List<CutsceneChoice>(end-start);
            if(mixedResult is not null||sequential||ranked is not null||combined is not null)
            {
                for(int at=start;at<end;at++)
                {
                    var entry=sorted[at];var same=alphabetic.Where(e=>StringComparer.OrdinalIgnoreCase.Equals(e.DisplayName,entry.DisplayName)).ToArray();
                    page.Add(new(entry,Array.FindIndex(same,e=>ReferenceEquals(e,entry))+1,same.Length,ranked?.Ranked[at],combined?.RankedLists[at],combined is null?null:CheckedFor(entry)){ShowCameraTracks=cameraOnly,MixedGroup=mixedResult?.GroupPlans[at]});
                }
            }
            else for(int i=0;i<sorted.Length;)
            {
                int j=i+1;while(j<sorted.Length&&StringComparer.OrdinalIgnoreCase.Equals(sorted[i].DisplayName,sorted[j].DisplayName))j++;
                for(int at=Math.Max(i,start);at<Math.Min(j,end);at++)page.Add(new(sorted[at],at-i+1,j-i){ShowCameraTracks=cameraOnly,
                    ActorScene=scenePairs?CinematicActorScenePlan.TryPlan(sorted[at],projectedRegistry!,projectedCompatibility!):null});
                if(j>=end)break;i=j;
            }
            long pageBytes=checked(4096L+page.Count*(!scenePairs&&combined is null&&mixedResult is null?512L:2048L));
            try{cutscenePageLease=memory.Reserve(pageBytes,"cutscene search page");}
            catch(ArchiveException ex)when(ex.Code=="AssetMemoryLimit"&&combinedRankCache is not null){ClearCombinedRankCache();cutscenePageLease=memory.Reserve(pageBytes,"cutscene search page");}
            cutscenePage=page.ToArray();
            if(combined is not null&&cached is null&&projectedRegistry is {} cacheRegistry&&projectedCompatibility is {} cacheCompatibility)
            {
                // Optional acceleration: if spare memory is insufficient, keep the current page
                // usable and let the next request recalculate instead of failing the search.
                try
                {
                    long bytes=checked(4096L+term.Length*2L+alphabetic.Length*16L+combined.Ranked.Count*2048L+combined.RankedLists.Count*2048L);
                    var held=memory.Reserve(bytes,"cutscene combined ranking");
                    combinedRankCache=new(index,cacheRegistry,cacheCompatibility,memory,term,alphabetic,combined,held){CameraOnly=cameraOnly};
                }
                catch(ArchiveException ex)when(ex.Code=="AssetMemoryLimit"){}
            }
            bool old=updating;updating=true;try{CutsceneList.ItemsSource=cutscenePage;CutsceneList.SelectedItem=preferred is null?null:cutscenePage.SingleOrDefault(e=>ReferenceEquals(e.Entry,preferred));}finally{updating=old;}
            if(CutsceneList.SelectedItem is CutsceneChoice)RefreshCutsceneActions(true);
            if(scenePairs)CutsceneCount.Text=sorted.Length==0?"No matching actor and scene object pairs.":
                $"{sorted.Length:N0} actor + scene object {(sorted.Length==1?"candidate":"candidates")}. Geometry and motion are checked on opening.";
            else if(mixedResult is {} census)
                CutsceneCount.Text=$"{sorted.Length:N0} actor + item {(sorted.Length==1?"candidate":"candidates")} from {census.Visited:N0}/{census.Matches:N0} matching retained lists checked. Up to two characters and three stored items. Source and motion are validated when opened."+
                    (!census.Complete?" Partial scan reached its work limit; narrow the cutscene, role or item search.":"");
            else if(sequential)CutsceneCount.Text=sorted.Length==0?"No single actor sequences match the retained timing and rig data."
                :$"{sorted.Length:N0} single actor {(sorted.Length==1?"candidate":"candidates")}. Preview checks each clip on demand.";
            else CutsceneCount.Text=combined is not null?(sorted.Length==0?"No retained metadata candidates for combined animations match your search.":$"{(sorted.Length<combined.CandidateLists?$"Showing {sorted.Length:N0} of ":"")}{combined.CandidateLists:N0} cutscenes with potential combined animations (metadata only). Preview availability and motion are checked separately.")+(combined.MissingActivityLists>0||combined.BoundedOmissions>0?" Some lists have incomplete or unavailable timing.":""):ranked is not null?(sorted.Length==0?"No actor preview candidates with retained timing match your search.":$"Showing {sorted.Length:N0} of {ranked.Qualified:N0} stored overlap candidates; model and motion validated when opened.")+(ranked.WithActivity<ranked.Visited?" Timing is not retained for every cutscene.":""):sorted.Length==0?"No cutscenes match your search.":$"{sorted.Length:N0} stored {(sorted.Length==1?"cutscene":"cutscenes")}.";
            if(cameraOnly)CutsceneCount.Text+=" Stored camera curves only; "+$"{sorted.Count(e=>e.CameraTracks is {Complete:false}):N0} partial camera censuses. Camera playback is not verified.";
        }
        catch(ArchiveException ex)when(ex.Code=="AssetMemoryLimit"){ClearCutsceneResults(true);CutsceneCount.Text="Cutscene search exceeds spare memory. Existing animation library is unchanged.";}
        UpdateCutscenePaging();UpdateButtons();
    }
    private void RefreshCutsceneActions(bool resetPage)
    {
        if(!IsCutsceneFirst||updating)return;ClearCutsceneActions(resetPage);UpdateLinkedSceneContext();
        if(!CurrentCutsceneSources()||CutsceneList.SelectedItem is not CutsceneChoice choice||!cutscenePage.Any(p=>ReferenceEquals(p,choice))||budget is not {} memory){UpdateButtons();return;}
        var e=choice.Entry;
        try
        {
            string term=AnimationSearch.Text.Trim();
            using var scratch=memory.Reserve(checked(4096L+128L*e.ExactIndexedAnimations.Count),"cutscene stored animation search scratch");
            var matched=e.ExactIndexedAnimations.Select((a,i)=>new CutsceneActionChoice(a,i+1)).Where(a=>term.Length==0||a.Action.StoredActionName?.Contains(term,StringComparison.OrdinalIgnoreCase)==true||a.Action.RoleName.Contains(term,StringComparison.OrdinalIgnoreCase)).ToArray();
            cutsceneActionCount=matched.Length;cutsceneActionPageIndex=Math.Clamp(cutsceneActionPageIndex,0,Math.Max(0,(matched.Length-1)/CutscenePageSize));
            cutsceneActionPage=matched.Skip(cutsceneActionPageIndex*CutscenePageSize).Take(CutscenePageSize).ToArray();
            cutsceneActionLease=memory.Reserve(checked(4096L+cutsceneActionPage.Length*512L),"cutscene stored animation page");
            bool old=updating;updating=true;try{Animations.ItemsSource=cutsceneActionPage;}finally{updating=old;}
            AnimationCount.Text=(choice.MixedGroup is {OmittedRoles.Count:>0} partial?partial.CoverageLabel+" in the mixed preview. ":"")+
                $"{e.QualifiedActions}/{e.DeclaredActions} stored actions ({(e.Complete?"complete":"partial; remaining actions unknown")}). {e.ExactIndexedAnimations.Count:N0}/{e.QualifiedAnimationActions:N0} animations linked."+
                (e.UnmatchedAnimationActions>0?$" {e.UnmatchedAnimationActions:N0} animation references unavailable.":"")+(matched.Length==0?" No matching animations.":$" {matched.Length:N0} {(matched.Length==1?"match":"matches")}. ");
        }
        catch(ArchiveException ex)when(ex.Code=="AssetMemoryLimit"){ClearCutsceneActions(true);AnimationCount.Text="Cutscene action search exceeds spare memory.";}
        UpdateCutscenePaging();UpdateButtons();
    }
    private void RefreshCutsceneCandidates()
    {
        if(!IsCutsceneFirst||updating)return;ClearCutsceneCandidates();
        if(!CurrentCutsceneSources()||Animations.SelectedItem is not CutsceneActionChoice row||!cutsceneActionPage.Any(a=>ReferenceEquals(a,row))||projectedRegistry is not {} registry||projectedCompatibility is not {} compatibility||budget is not {} memory){UpdateButtons();return;}
        var a=row.Action;var result=new List<CutsceneModelChoice>();
        if(research?.LibrarySnapshot is {} source&&CutsceneList.SelectedItem is CutsceneChoice list&&
           cutscenePage.Any(p=>ReferenceEquals(p,list))&&list.Entry.ExactIndexedAnimations.Any(item=>ReferenceEquals(item,a))&&
           CinematicPlacementRequest.From(list.Entry.Revision,a) is {} placement)
            CutscenePlacement.Select(source,memory,placement,a.RelativeRole?.Key==a.Keys.Secondary?a.RelativeRole.StoredName:null,
                ()=>IsCutsceneFirst&&CurrentCutsceneSources()&&ReferenceEquals(research?.LibrarySnapshot,source)&&
                    ReferenceEquals(CutsceneList.SelectedItem,list)&&ReferenceEquals(Animations.SelectedItem,row));
        if(a.ClipFrame.Qualified&&a.Clip is not null&&!string.IsNullOrWhiteSpace(a.StoredActionName))
        {
            if(registry.ForAction(a) is {} role&&compatibility.ForAction(a,registry) is {} pair&&AuthoredCinematicClipRequest.CanAttempt(role,pair)&&role.Model!.Catalog==pair.Pair.Catalog&&role.Model.Container==pair.Pair.Container&&pair.Pair.Clip==a.Clip)
            {
                var variants=models.Where(m=>!m.IsRigid&&m.Catalog==pair.Pair.Catalog&&m.Container==pair.Pair.Container&&m.RigId==pair.Pair.RigId).Take(2).ToArray();
                if(variants.Length==1)result.Add(new(variants[0],new(a.StoredActionName!,a,a.RoleName)));
            }
            foreach(var model in models.Where(m=>m.IsRigid))
            {
                var items=a.StoredItems.Where(i=>i.Model.Catalog==model.Catalog&&i.Model.Container==model.Container).Take(2).ToArray();
                if(items.Length==1&&NativeRigidItemAnimationSession.CanAttempt(items[0]))result.Add(new(model,new(a.StoredActionName!,a,a.RoleName,Item:items[0])));
            }
        }
        try
        {
            cutsceneCandidateLease=memory.Reserve(checked(4096L+result.Count*512L),"cutscene exact model choices");cutsceneCandidates=result.ToArray();
            bool old=updating;updating=true;try{CutsceneModels.ItemsSource=cutsceneCandidates;CutsceneModels.SelectedItem=null;}finally{updating=old;}
            bool sceneObject=EnvironmentRolePreview.CanInspect(a,registry);
            SceneObjectPreview.Visibility=sceneObject?Visibility.Visible:Visibility.Collapsed;
            CutsceneModels.Visibility=sceneObject&&result.Count==0?Visibility.Collapsed:Visibility.Visible;
            CutsceneCandidateStatus.Text=result.Count>0?$"{result.Count:N0} {(result.Count==1?"model":"models")} available. Choose one to preview or export.":
                sceneObject?"This role points into a scene. Check the object and its motion for isolated playback.":
                compatibility.ForAction(a,registry)?.ExternalReferenceBlockedReason(a)??"No matching model was found. The animation preview is unavailable.";
        }
        catch(ArchiveException ex)when(ex.Code=="AssetMemoryLimit"){ClearCutsceneCandidates();CutsceneCandidateStatus.Text="Associated choices exceed spare memory.";}
        UpdateButtons();
    }
    private async void SceneObjectPreview_Click(object sender,RoutedEventArgs args)
    {
        if(operation!=null||!IsCutsceneFirst||!CurrentCutsceneSources()||research?.LibrarySnapshot is not {} source||
            projectedCinematic is not {} index||projectedRegistry is not {} registry||budget is not {} memory||
            CutsceneList.SelectedItem is not CutsceneChoice list||Animations.SelectedItem is not CutsceneActionChoice row||
            !cutscenePage.Any(e=>ReferenceEquals(e,list))||!cutsceneActionPage.Any(e=>ReferenceEquals(e,row))||
            !list.Entry.ExactIndexedAnimations.Any(a=>ReferenceEquals(a,row.Action))||!EnvironmentRolePreview.CanInspect(row.Action,registry))return;
        var current=generation;
        bool Active()=>current==generation&&IsLoaded&&CurrentCutsceneSources()&&ReferenceEquals(research?.LibrarySnapshot,source)&&
            ReferenceEquals(CutsceneList.SelectedItem,list)&&ReferenceEquals(Animations.SelectedItem,row);
        using var own=new CancellationTokenSource();
        operation=own;UpdateButtons();LibraryStatus.Text="Checking the scene object and its animation tracks…";
        try
        {
            using var preview=await Task.Run(()=>EnvironmentRolePreview.OpenAsync(source,index,registry,row.Action,memory,own.Token),own.Token);
            own.Token.ThrowIfCancellationRequested();
            if(!Active())return;
            index.EnsureCurrent(source);registry.EnsureCurrent(source);
            using var window=new RigidItemPreviewWindow(preview){Owner=Window.GetWindow(this)};
            window.ShowDialog();
            if(Active())LibraryStatus.Text="Scene object preview closed.";
        }
        catch(OperationCanceledException){if(current==generation)LibraryStatus.Text="Scene object preview cancelled or timed out.";}
        catch(Exception error)
        {
            if(!Active())return;
            LibraryStatus.Text="Scene object preview unavailable.";
            CutsceneCandidateStatus.Text=error switch
            {
                ArchiveException {Code:"AssetMemoryLimit"}=>"Insufficient free memory for this scene object.",
                ArchiveException {Code:"SourceChanged"}=>"The archive changed. Reopen it to check this scene object.",
                System.IO.InvalidDataException=>error.Message,
                _=>"The scene object or its animation could not be verified."
            };
        }
        finally{if(ReferenceEquals(operation,own))operation=null;UpdateButtons();}
    }
    private ModelChoice? SelectedLibraryModel()=>IsCutsceneFirst?(CutsceneModels.SelectedItem as CutsceneModelChoice)?.Model:Models.SelectedItem as ModelChoice;
    private ClipChoice? SelectedCutsceneClip(ModelChoice model)
    {
        if(!CurrentCutsceneSources()||CutsceneList.SelectedItem is not CutsceneChoice list||!cutscenePage.Any(p=>ReferenceEquals(p,list))||Animations.SelectedItem is not CutsceneActionChoice row||!cutsceneActionPage.Any(r=>ReferenceEquals(r,row))||CutsceneModels.SelectedItem is not CutsceneModelChoice choice||!cutsceneCandidates.Any(c=>ReferenceEquals(c,choice))||!ReferenceEquals(choice.Model,model)||!ReferenceEquals(choice.ExactClip.Action,row.Action)||!list.Entry.ExactIndexedAnimations.Any(a=>ReferenceEquals(a,row.Action)))return null;
        return choice.ExactClip;
    }
    private void UpdateCutscenePaging()
    {
        if(PreviousCutscenePage is null||PreviousCutsceneActionPage is null)return;
        CutscenePaging.Visibility=cutsceneResultCount>CutscenePageSize?Visibility.Visible:Visibility.Collapsed;
        CutsceneActionPaging.Visibility=IsCutsceneFirst&&cutsceneActionCount>CutscenePageSize?Visibility.Visible:Visibility.Collapsed;
        PreviousCutscenePage.IsEnabled=cutscenePageIndex>0&&cutsceneResultCount>0;NextCutscenePage.IsEnabled=(cutscenePageIndex+1)*CutscenePageSize<cutsceneResultCount;
        CutscenePageStatus.Text=cutsceneResultCount==0?"":$"Page {cutscenePageIndex+1:N0} of {(cutsceneResultCount+CutscenePageSize-1)/CutscenePageSize:N0}";
        PreviousCutsceneActionPage.IsEnabled=cutsceneActionPageIndex>0&&cutsceneActionCount>0;NextCutsceneActionPage.IsEnabled=(cutsceneActionPageIndex+1)*CutscenePageSize<cutsceneActionCount;
        CutsceneActionPageStatus.Text=cutsceneActionCount==0?"":$"Page {cutsceneActionPageIndex+1:N0} of {(cutsceneActionCount+CutscenePageSize-1)/CutscenePageSize:N0}";
    }
    private void ActorPreviewCandidates_Changed(object sender,RoutedEventArgs e)
    {
        if(!IsCutsceneFirst||updating||cutsceneSearchDebounce is null)return;
        bool old=updating;updating=true;
        try
        {
            if(sender is CheckBox {IsChecked:true})
                foreach(var filter in new[]{ActorPreviewCandidates,PotentialCombinedAnimations,SequentialActorCandidates,MixedActorItemCandidates,ActorSceneCandidates})
                    if(!ReferenceEquals(sender,filter))filter.IsChecked=false;
        }
        finally{updating=old;}
        ClearCutsceneResults(true);CutsceneCount.Text="Searching cutscenes.";cutsceneSearchPending=true;cutsceneSearchDebounce.Start();UpdateButtons();
    }
    private void StoredCameraTracks_Changed(object sender,RoutedEventArgs e)
    {if(!IsCutsceneFirst||updating||cutsceneSearchDebounce is null)return;ClearCutsceneResults(true);CutsceneCount.Text="Searching cutscenes.";cutsceneSearchPending=true;cutsceneSearchDebounce.Start();UpdateButtons();}
    private void CutsceneSearch_Changed(object sender,TextChangedEventArgs e)
    {if(!IsCutsceneFirst||updating||cutsceneSearchDebounce is null)return;ClearCutsceneResults(true);CutsceneCount.Text="Searching cutscenes.";cutsceneSearchPending=true;cutsceneSearchDebounce.Start();UpdateButtons();}
    private void CutsceneChanged(object sender,SelectionChangedEventArgs e){if(!updating&&IsCutsceneFirst){ClearLinkedSceneContext();RefreshCutsceneActions(true);}}
    private void CutsceneModel_Changed(object sender,SelectionChangedEventArgs e){if(!updating&&IsCutsceneFirst)UpdateButtons();}
    private void PreviousCutscenePage_Click(object sender,RoutedEventArgs e){if(IsCutsceneFirst&&cutscenePageIndex>0){cutscenePageIndex--;RefreshCutsceneList();}}
    private void NextCutscenePage_Click(object sender,RoutedEventArgs e){if(IsCutsceneFirst&&(cutscenePageIndex+1)*CutscenePageSize<cutsceneResultCount){cutscenePageIndex++;RefreshCutsceneList();}}
    private void PreviousCutsceneActionPage_Click(object sender,RoutedEventArgs e){if(IsCutsceneFirst&&cutsceneActionPageIndex>0){cutsceneActionPageIndex--;RefreshCutsceneActions(false);}}
    private void NextCutsceneActionPage_Click(object sender,RoutedEventArgs e){if(IsCutsceneFirst&&(cutsceneActionPageIndex+1)*CutscenePageSize<cutsceneActionCount){cutsceneActionPageIndex++;RefreshCutsceneActions(false);}}
}

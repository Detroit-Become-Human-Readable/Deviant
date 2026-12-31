using System.IO;
using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;

namespace Deviant.Desktop;

public partial class SceneView
{
    private const int LinkedPageSize=50;
    private SceneGameObjectRegistryIndex? linkedIndex;
    private SceneScriptLinkCensus? linkedCensus;
    private CancellationTokenSource? linkedCancel;
    private Task linkedTask=Task.CompletedTask;
    private bool linkedScriptsActive;
    private CancellationTokenSource? storedTargetCensusCancel;
    private Task storedTargetCensusTask=Task.CompletedTask;
    private long storedTargetCensusGeneration;
    private SceneGameObjectRegistryProgress? linkedProgress;
    private IReadOnlyList<SceneScriptGameObjectLink> linkedRows=[];
    private LinkedScriptRow[] linkedFiltered=[];
    private int linkedPage;
    private const int TimelineActionPageSize=100;
    private SceneLinkedTimelineResult? timelineResult;
    private CancellationTokenSource? timelineCancel;
    private Task timelineTask=Task.CompletedTask;
    private int timelinePage;
    public IReadOnlyList<SceneLinkedTimelineEntry> LinkedTimelineRows=>timelineResult?.Timelines??[];
    private sealed record LinkedTimelineRow(SceneLinkedTimelineEntry Timeline,string Label);
    public Func<AssetMemoryBudget?>? LinkedScriptBudgetProvider {get;set;}
    public Func<SceneScriptGameObjectLink,CancellationToken,Task>? OpenLinkedScriptProvider {get;set;}
    public Func<CinematicCutsceneLocator,CancellationToken,Task<string?>>? OpenLinkedCutsceneProvider {get;set;}
    private bool linkedCutsceneOpening;
    public IReadOnlyList<SceneScriptGameObjectLink> LinkedScriptRows=>linkedRows;
    public bool HasLinkedScriptIndex=>linkedIndex is not null;
    private sealed record LinkedScriptRow(SceneScriptGameObjectLink Link)
    {
        public string Label=>$"{Link.Alias.StoredName} ({(Link.IsChildPath?"child object":"scene root")})";
    }
    public async Task IndexSceneLinkedScriptsAsync(CancellationToken token=default)
    {
        if(session is not {} current||section?.Result.Value is not {} document||token.IsCancellationRequested||linkedScriptsActive)return;
        if(!linkedTask.IsCompleted){await linkedTask;return;}
        if(linkedIndex is not null){RefreshLinkedScriptsScene();return;}
        using var own=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token);
        linkedCancel=own;
        linkedTask=IndexLinkedScriptsCoreAsync(current,document,own);
        try{await linkedTask;}finally{if(ReferenceEquals(linkedCancel,own))linkedCancel=null;linkedTask=Task.CompletedTask;}
    }
    private async Task IndexLinkedScriptsCoreAsync(ISceneCatalogSession current,Deviant.Assets.SceneSectionDocument document,CancellationTokenSource cancellation)
    {
        SceneGameObjectRegistryIndex? candidate=null;
        linkedScriptsActive=true;linkedProgress=new("Indexing GameObjects",0,0);activityTerminalStage=null;
        UpdateLinkedButtons();UpdateLoadingProgress();
        try
        {
            using var foreground=ForegroundWorkProvider?.Invoke();
            if(BackgroundDrainProvider is {} drain)await drain(cancellation.Token);
            var budget=LinkedScriptBudgetProvider?.Invoke()??new AssetMemoryBudget();
            var progress=new Progress<SceneGameObjectRegistryProgress>(p=>{
                if(!linkedScriptsActive||!ReferenceEquals(linkedCancel,cancellation)||cancellation.IsCancellationRequested)return;
                linkedProgress=p;LinkedScriptStatus.Text=p.Total>0?$"{p.Stage}: {p.Completed:N0}/{p.Total:N0}":p.Stage;
                UpdateLoadingProgress();
            });
            var result=await Task.Run(async()=>{
                var built=await SceneGameObjectRegistryIndex.ReadAsync(current.Snapshot,budget,cancellation.Token,progress);
                try{return (Index:built,Census:await built.ReadAllLinkedScriptsAsync(cancellation.Token,progress));}
                catch{built.Dispose();throw;}
            },cancellation.Token);
            candidate=result.Index;cancellation.Token.ThrowIfCancellationRequested();
            if(!ReferenceEquals(current,session)||!ReferenceEquals(document,section?.Result.Value))throw new OperationCanceledException();
            linkedIndex=candidate;candidate=null;linkedCensus=result.Census;RefreshLinkedScriptsScene();
        }
        catch(OperationCanceledException){LinkedScriptStatus.Text="Index cancelled; no partial results retained.";}
        catch(Exception error){LinkedScriptStatus.Text=$"Linked script index unavailable: {error.Message}";}
        finally{candidate?.Dispose();linkedScriptsActive=false;linkedProgress=null;UpdateLinkedButtons();UpdateLoadingProgress();}
    }
    private async Task CancelLinkedScriptsAsync(bool releaseIndex=false)
    {
        await RetireLinkedConditionsAsync();
        timelineCancel?.Cancel();try{await timelineTask;}catch(OperationCanceledException){}
        linkedCancel?.Cancel();try{await linkedTask;}catch(OperationCanceledException){}
        await CancelStoredTargetCensusAsync();
        if(releaseIndex){linkedIndex?.Dispose();linkedIndex=null;linkedCensus=null;ClearLinkedScriptsScene();}
    }
    private void ClearLinkedScriptsScene()
    {
        if(LinkedScriptRowsList is null)return;
        CancelStoredTargetCensus();
        ClearLinkedTimelines();
        linkedRows=[];linkedFiltered=[];linkedPage=0;LinkedScriptRowsList.ItemsSource=null;LinkedScriptDetails.Text="";
        LinkedScriptStatus.Text="Load a scene to inspect its stored script aliases.";UpdateLinkedButtons();
    }
    private void RefreshLinkedScriptsScene()
    {
        ClearLinkedScriptsScene();if(section?.Result.Value is not {} document)return;
        if(linkedIndex is null){LinkedScriptStatus.Text="Index stored script aliases on demand. Links are scene-level, not runtime activation.";UpdateLinkedButtons();return;}
        try
        {
            linkedRows=linkedIndex.LinksForDecodedScene(document);
            LinkedScriptStatus.Text=$"{linkedRows.Count:N0} stored script references. Select one to find its cutscenes. These are scene references, not proof of playback.";
            FilterLinkedScripts(); QueueStoredTargetCensus();
        }
        catch(Exception error){linkedIndex.Dispose();linkedIndex=null;linkedCensus=null;LinkedScriptStatus.Text=$"Stored link index invalidated: {error.Message}";}
        UpdateLinkedButtons();
    }
    private async Task<SceneAuthoredCaptureManifest?> BuildAuthoredCaptureManifestAsync(SceneLoadedSection currentSection,
        CancellationToken token)
    {
        if(linkedIndex is not {} index||session is not {} currentSession||currentSection.Result.Value is not {} document||
            !ReferenceEquals(section,currentSection))return null;
        try
        {
            index.EnsureCurrent(currentSession.Snapshot);
            var links=linkedRows;
            if(links.Count==0)return null;
            var budget=LinkedScriptBudgetProvider?.Invoke()??CurrentRenderSnapshot?.MemoryBudget??new AssetMemoryBudget();
            using var scratch=budget.Reserve(256L*1024,"authored capture manifest scratch");
            var manifest=await Task.Run(()=>SceneAuthoredCaptureManifest.Create(links,document.SourceContainer,document.Revision,token),token);
            token.ThrowIfCancellationRequested();
            if(!ReferenceEquals(index,linkedIndex)||!ReferenceEquals(currentSession,session)||!ReferenceEquals(section,currentSection)||
                !ReferenceEquals(links,linkedRows))return null;
            index.EnsureCurrent(currentSession.Snapshot);
            return manifest;
        }
        catch(OperationCanceledException){throw;}
        catch(Exception){return null;} // Optional metadata preference must never prevent the normal scene load.
    }
    private void CancelStoredTargetCensus()
    {
        storedTargetCensusGeneration++;
        storedTargetCensusCancel?.Cancel();
        storedTargetCensusCancel=null;UpdateLinkedButtons();
    }
    private async Task CancelStoredTargetCensusAsync()
    {
        CancelStoredTargetCensus();
        try{await storedTargetCensusTask;}catch(OperationCanceledException){}
    }
    private void QueueStoredTargetCensus()
    {
        CancelStoredTargetCensus();
        if(LinkedScriptStatus is null||linkedIndex is not {} index||section is not {} currentSection||
            currentSection.Result.Value is not {} document||session is not {} currentSession)return;
        var rows=linkedRows;var previous=storedTargetCensusTask;
        var resident=!renderLoadingActive&&CurrentRenderSnapshot is {} source&&CanRetainScene(source,requireIdle:false)?source:null;
        LinkedScriptStatus.Text=$"{rows.Count:N0} stored script references. Checking distinct authored targets...";
        var own=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        storedTargetCensusCancel=own;var generation=storedTargetCensusGeneration;UpdateLinkedButtons();
        storedTargetCensusTask=RunStoredTargetCensusAsync(previous,index,currentSection,document,currentSession,rows,resident,own,generation);
    }
    private async Task RunStoredTargetCensusAsync(Task previous,SceneGameObjectRegistryIndex index,SceneLoadedSection currentSection,
        SceneSectionDocument document,ISceneCatalogSession currentSession,IReadOnlyList<SceneScriptGameObjectLink> rows,
        RenderAssetSnapshot? resident,CancellationTokenSource cancellation,long generation)
    {
        bool Current()=>generation==storedTargetCensusGeneration&&ReferenceEquals(storedTargetCensusCancel,cancellation)&&
            ReferenceEquals(index,linkedIndex)&&ReferenceEquals(currentSection,section)&&ReferenceEquals(document,section?.Result.Value)&&
            ReferenceEquals(currentSession,session)&&ReferenceEquals(rows,linkedRows)&&
            (resident is null?CurrentRenderSnapshot is null||renderLoadingActive||!CanRetainScene(CurrentRenderSnapshot,requireIdle:false):
                !renderLoadingActive&&ReferenceEquals(resident,CurrentRenderSnapshot)&&CanRetainScene(resident,requireIdle:false));
        try
        {
            await previous;cancellation.Token.ThrowIfCancellationRequested();
            if(!Current())return;
            index.EnsureCurrent(currentSession.Snapshot);
            using var lease=resident?.AcquireLease();
            var budget=resident?.MemoryBudget??LinkedScriptBudgetProvider?.Invoke()??new AssetMemoryBudget();
            var result=await Task.Run(()=>SceneStoredTargetCensusReader.ReadCurrent(rows,currentSection,
                currentSession.Snapshot,resident,budget,cancellation.Token),cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if(!Current())return;
            index.EnsureCurrent(currentSession.Snapshot);
            LinkedScriptStatus.Text=result.DisplayText;
        }
        catch(OperationCanceledException)
        {
            if(Current())LinkedScriptStatus.Text=$"{rows.Count:N0} stored script references. Stored target check cancelled; no placement totals retained.";
        }
        catch(Exception)
        {
            if(Current())LinkedScriptStatus.Text=$"{rows.Count:N0} stored script references. Stored target verification unavailable.";
        }
        finally
        {
            if(ReferenceEquals(storedTargetCensusCancel,cancellation)){storedTargetCensusCancel=null;UpdateLinkedButtons();}
            cancellation.Dispose();
        }
    }
    private void FilterLinkedScripts()
    {
        if(LinkedScriptSearch is null||LinkedScriptRowsList is null||LinkedScriptRange is null)return;var term=LinkedScriptSearch.Text.Trim();
        linkedFiltered=linkedRows.Select(l=>new LinkedScriptRow(l)).Where(r=>term.Length==0||r.Label.Contains(term,StringComparison.OrdinalIgnoreCase)||r.Link.Script.Ordinal.ToString(System.Globalization.CultureInfo.InvariantCulture).Contains(term,StringComparison.Ordinal)||
            r.Link.Declaration?.ChildPath?.StoredPath.Contains(term,StringComparison.OrdinalIgnoreCase)==true||r.Link.Alias.Key.ToString("X16").Contains(term,StringComparison.OrdinalIgnoreCase)).OrderBy(r=>r.Link.Script.Ordinal).ThenBy(r=>r.Link.Alias.StoredName).ToArray();
        linkedPage=0;ShowLinkedPage();
    }
    private void ShowLinkedPage(){LinkedScriptRowsList.ItemsSource=linkedFiltered.Skip(linkedPage*LinkedPageSize).Take(LinkedPageSize).ToArray();LinkedScriptRange.Text=$"{(linkedFiltered.Length==0?0:linkedPage*LinkedPageSize+1)}–{Math.Min((linkedPage+1)*LinkedPageSize,linkedFiltered.Length)} / {linkedFiltered.Length}";UpdateLinkedButtons();}
    private void UpdateLinkedButtons()
    {
        if(IndexLinkedScriptsButton is null||OpenLinkedScriptButton is null||LinkedScriptRowsList is null||LinkedScriptNext is null)return;
        if(linkedScroll!=null)UpdateLinkedPagers();
        IndexLinkedScriptsButton.IsEnabled=section?.Result.Value is not null&&!linkedScriptsActive&&linkedIndex is null;
        CancelLinkedScriptsButton.IsEnabled=linkedScriptsActive||storedTargetCensusCancel is not null;LinkedScriptPrevious.IsEnabled=linkedPage>0;LinkedScriptNext.IsEnabled=(linkedPage+1)*LinkedPageSize<linkedFiltered.Length;
        OpenLinkedScriptButton.IsEnabled=!linkedScriptsActive&&OpenLinkedScriptProvider is not null&&LinkedScriptRowsList.SelectedItem is LinkedScriptRow;
        if(FindLinkedTimelinesButton is not null)FindLinkedTimelinesButton.IsEnabled=!linkedScriptsActive&&timelineCancel is null&&LinkedScriptRowsList.SelectedItem is LinkedScriptRow;
        if(FindLinkedAnimationsButton is not null)FindLinkedAnimationsButton.IsEnabled=!linkedScriptsActive&&!linkedCutsceneOpening&&timelineCancel is null&&OpenLinkedCutsceneProvider is not null&&
            timelineResult is {} result&&LinkedScriptRowsList.SelectedItem is LinkedScriptRow script&&ReferenceEquals(result.Link,script.Link)&&LinkedTimelineList.SelectedItem is LinkedTimelineRow timeline&&result.Timelines.Any(t=>ReferenceEquals(t,timeline.Timeline));
    }
    private async void IndexLinkedScripts_Click(object sender,RoutedEventArgs e)=>await IndexSceneLinkedScriptsAsync();
    private void CancelLinkedScripts_Click(object sender,RoutedEventArgs e){CloseLinkedConditions();linkedCancel?.Cancel();timelineCancel?.Cancel();storedTargetCensusCancel?.Cancel();}
    private void LinkedScriptSearch_Changed(object sender,TextChangedEventArgs e)=>FilterLinkedScripts();
    private void LinkedScriptPrevious_Click(object sender,RoutedEventArgs e){if(linkedPage>0){linkedPage--;ShowLinkedPage();}}
    private void LinkedScriptNext_Click(object sender,RoutedEventArgs e){if((linkedPage+1)*LinkedPageSize<linkedFiltered.Length){linkedPage++;ShowLinkedPage();}}
    private void LinkedScriptSelection_Changed(object sender,SelectionChangedEventArgs e)
    {
        if(LinkedScriptDetails is null)return;
        ClearLinkedTimelines();
        if(LinkedScriptRowsList.SelectedItem is not LinkedScriptRow row){LinkedScriptDetails.Text="";UpdateLinkedButtons();return;}
        RefreshLinkedTargetDetails(selectTree:true);
        UpdateLinkedButtons();
        RevealLinked(FindLinkedTimelinesButton);
    }
    private void RefreshLinkedTargetDetails(bool selectTree=false)
    {
        if(LinkedScriptDetails is null||LinkedScriptRowsList?.SelectedItem is not LinkedScriptRow row)return;
        var l=row.Link;var a=l.Alias;var c=a.NestedKey.Context;
        var presentation=SceneStoredTargetPresentation.Unknown;
        if(!renderLoadingActive&&section is {} currentSection&&currentSection.Result.Value is {} document&&session is {} currentSession&&
            linkedIndex is {} index&&CurrentRenderSnapshot is {} resident&&CanRetainScene(resident,requireIdle:false))
        {
            try
            {
                if(index.LinksForDecodedScene(document).Contains(l))
                    presentation=SceneStoredTargetPresentation.Create(l,currentSection,currentSession.Snapshot,resident);
            }
            catch(Exception error) when(error is IOException or InvalidDataException or ArchiveException or UnauthorizedAccessException){}
        }
        RenderLinkedTargetDetails(l,presentation,selectTree);
    }
    private void RenderLinkedTargetDetails(SceneScriptGameObjectLink l,SceneStoredTargetPresentation presentation,bool selectTree)
    {
        var a=l.Alias;var c=a.NestedKey.Context;
        var nodeStatus=presentation==SceneStoredTargetPresentation.Unknown?"NODE unresolved.":"Stored NODE verified in the loaded view.";
        LinkedScriptDetails.Text=presentation.Text+"\n\n"+$"Script ordinal {l.Script.Ordinal} · alias {a.StoredName}\nAlias key {a.Key:X16} @ {a.ValueOffset}; ObjectId {a.NestedKey.Key:X16} @ {a.NestedKey.ValueOffset}; Context {c.Status}: {c.Identifier:X16} {c.StoredText} @ {c.ValueOffset}\nRegistry group {l.Group?.Identity.Ordinal}, collection {l.Collection?.Identity.Ordinal}; declaration GUID {l.Declaration?.Guid:X16} @ {l.Declaration?.GuidExtent.Offset}\n{(l.IsChildPath?"Child path: "+l.Declaration?.ChildPath?.StoredPath:"Root GameObject")}; {nodeStatus}\nScene section {l.Root?.Scene.Ordinal}, catalog {l.Root?.Catalog.Ordinal}; root GUID {l.RootDeclaration?.Guid:X16}\nScript SHA-256 {l.ScriptSha256}; trailer offset {l.TrailerStart}; group SHA-256 {l.Group?.Source.PayloadSha256}\n{(l.UsedNegativeMarkerCoverage?"Full-width GUID negative marker coverage used for unqualified group(s).":"Qualified registry declarations and collection.")}";
        // Selecting a stored script can select only its exact existing rendered tree item;
        // do not synthesize a mesh, a node row, a highlight, or an arrow for a transform.
        if(selectTree&&presentation.RenderTreeKey is {} treeKey&&renderRows.TryGetValue(treeKey,out var item))
            SelectRenderTreeItem(item);
    }
    private async void OpenLinkedScript_Click(object sender,RoutedEventArgs e)
    {
        if(LinkedScriptRowsList.SelectedItem is not LinkedScriptRow row||OpenLinkedScriptProvider is not {} open||section?.Result.Value is not {} doc)return;
        try{if(linkedIndex?.LinksForDecodedScene(doc).Contains(row.Link)!=true)return;await open(row.Link,lifetime.Token);}
        catch(OperationCanceledException){}catch(Exception error){LinkedScriptStatus.Text=error.Message;}
    }
    private void ClearLinkedTimelines()
    {
        CloseLinkedConditions(clearSelection:true);
        timelineCancel?.Cancel();
        timelineResult?.Dispose();timelineResult=null;timelinePage=0;
        if(LinkedTimelineList is null)return;
        LinkedTimelineList.ItemsSource=null;
        LinkedTimelineActions.Text="";LinkedTimelineRange.Text="";
        LinkedTimelinePrevious.IsEnabled=LinkedTimelineNext.IsEnabled=false;
        UpdateLinkedButtons();
        LinkedTimelineStatus.Text=LinkedScriptRowsList?.SelectedItem is LinkedScriptRow?
            "Find named cutscenes stored in this script. It references this scene; placement and runtime activation are not proven.":
            "Choose a linked script to find its named cutscenes.";
    }
    public async Task FindSceneLinkedTimelinesAsync(CancellationToken token=default)
    {
        if(token.IsCancellationRequested||linkedScriptsActive||timelineCancel is not null||linkedIndex is not {} index||
            session is not {} current||section?.Result.Value is not {} document||
            LinkedScriptRowsList.SelectedItem is not LinkedScriptRow selected)return;
        ClearLinkedTimelines();
        using var own=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token);timelineCancel=own;
        timelineTask=FindLinkedTimelinesCoreAsync(current,document,index,selected,own);
        try{await timelineTask;}finally{if(ReferenceEquals(timelineCancel,own))timelineCancel=null;timelineTask=Task.CompletedTask;UpdateLinkedButtons();}
    }
    private async Task FindLinkedTimelinesCoreAsync(ISceneCatalogSession current,SceneSectionDocument document,
        SceneGameObjectRegistryIndex index,LinkedScriptRow selected,CancellationTokenSource cancellation)
    {
        SceneLinkedTimelineResult? candidate=null;
        linkedScriptsActive=true;linkedProgress=new("Finding cutscenes",0,0);activityTerminalStage=null;
        LinkedTimelineStatus.Text="Finding named cutscenes…";UpdateLinkedButtons();UpdateLoadingProgress();
        try
        {
            using var foreground=ForegroundWorkProvider?.Invoke();
            if(BackgroundDrainProvider is {} drain)await drain(cancellation.Token);
            var budget=LinkedScriptBudgetProvider?.Invoke()??new AssetMemoryBudget();
            candidate=await Task.Run(()=>SceneLinkedTimelineReader.ReadAsync(current.Snapshot,index,document,selected.Link,budget,cancellation.Token),cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if(!ReferenceEquals(current,session)||!ReferenceEquals(document,section?.Result.Value)||
                !ReferenceEquals(index,linkedIndex)||!ReferenceEquals(selected,LinkedScriptRowsList.SelectedItem))
                throw new OperationCanceledException();
            timelineResult=candidate;candidate=null;
            var rows=new List<LinkedTimelineRow>();
            foreach(var group in timelineResult.Timelines.GroupBy(t=>t.DisplayName,StringComparer.Ordinal))
            {
                var entries=group.ToArray();
                for(int i=0;i<entries.Length;i++)
                {
                    var t=entries[i];var name=entries.Length>1?$"{t.DisplayName} (entry {i+1}/{entries.Length})":t.DisplayName;
                    rows.Add(new(t,$"{name} · {t.Actions.Count}/{t.DeclaredCount} actions{(t.Complete?"":" (partial)")}"));
                }
            }
            LinkedTimelineList.ItemsSource=rows.OrderBy(r=>r.Timeline.Offset).ToArray();
            int complete=timelineResult.Timelines.Count(t=>t.Complete),partial=timelineResult.Timelines.Count-complete;
            LinkedTimelineStatus.Text=$"{timelineResult.Timelines.Count:N0} stored cutscene lists ({complete:N0} complete, {partial:N0} partial). "+
                (timelineResult.RejectedHeaders>0?$"{timelineResult.RejectedHeaders:N0} malformed list headers skipped. ":"")+
                "Script references this scene; placement, camera path and runtime playback are not proven.";
            RevealLinked(LinkedTimelineList);
        }
        catch(OperationCanceledException){if(ReferenceEquals(selected,LinkedScriptRowsList.SelectedItem))LinkedTimelineStatus.Text="Cutscene search cancelled.";}
        catch(Exception error){if(ReferenceEquals(selected,LinkedScriptRowsList.SelectedItem))LinkedTimelineStatus.Text=$"Cutscene search unavailable: {error.Message}";}
        finally{candidate?.Dispose();linkedScriptsActive=false;linkedProgress=null;UpdateLinkedButtons();UpdateLoadingProgress();}
    }
    private async void FindLinkedTimelines_Click(object sender,RoutedEventArgs e)=>await FindSceneLinkedTimelinesAsync();
    private void LinkedTimelineSelection_Changed(object sender,SelectionChangedEventArgs e)
    {
        timelinePage=0;
        RenderTimelineActions();
        UpdateLinkedButtons();
        SelectLinkedConditions();
        if(LinkedTimelineList.SelectedItem is LinkedTimelineRow)
        {
            RevealTimelineRow();
            RevealLinked(conditionButton is {Visibility:Visibility.Visible}?conditionButton:LinkedTimelineActions);
        }
    }
    private async void FindLinkedAnimations_Click(object sender,RoutedEventArgs e)=>await OpenSelectedLinkedCutsceneAsync();
    public async Task OpenSelectedLinkedCutsceneAsync(CancellationToken token=default)
    {
        if(token.IsCancellationRequested||linkedScriptsActive||linkedCutsceneOpening||timelineCancel is not null||timelineResult is not {} result||
           LinkedTimelineList.SelectedItem is not LinkedTimelineRow row||LinkedScriptRowsList.SelectedItem is not LinkedScriptRow script||
           !ReferenceEquals(result.Link,script.Link)||section is not {} currentSection||currentSection.Result.Value is not {} document||session is not {} currentSession||OpenLinkedCutsceneProvider is not {} open)return;
        using var own=CancellationTokenSource.CreateLinkedTokenSource(token,lifetime.Token);
        linkedCutsceneOpening=true;UpdateLinkedButtons();
        try
        {
            own.Token.ThrowIfCancellationRequested();
            if(linkedIndex?.LinksForDecodedScene(document).Contains(script.Link)!=true||!result.Timelines.Any(t=>ReferenceEquals(t,row.Timeline)))return;
            var resident=CurrentRenderSnapshot is {} source&&CanRetainScene(source,requireIdle:false)?source:null;
            var context=SceneLinkedCutsceneContext.Create(script.Link,currentSection,currentSession.Snapshot,resident);
            var locator=CinematicCutsceneLocator.Create(result,row.Timeline,context);
            var refusal=await open(locator,own.Token);
            if(refusal is not null&&!own.IsCancellationRequested&&ReferenceEquals(timelineResult,result)&&ReferenceEquals(LinkedTimelineList.SelectedItem,row))LinkedTimelineStatus.Text=refusal;
        }
        catch(OperationCanceledException){}
        catch(Exception error){if(ReferenceEquals(timelineResult,result)&&ReferenceEquals(LinkedTimelineList.SelectedItem,row))LinkedTimelineStatus.Text=error.Message;}
        finally{linkedCutsceneOpening=false;UpdateLinkedButtons();}
    }
    internal bool IsCurrentLinkedCutscene(CinematicCutsceneLocator locator)
    {
        if(locator.SceneContext is not {} context||timelineResult is not {} result||section is not {} currentSection||currentSection.Result.Value is not {} document||session is not {} currentSession||
            document.SourceContainer!=context.SceneOwner||document.Revision!=context.Revision||session?.Revision!=locator.Revision||
            LinkedScriptRowsList.SelectedItem is not LinkedScriptRow script||LinkedTimelineList.SelectedItem is not LinkedTimelineRow row||
            !ReferenceEquals(result.Link,script.Link)||!result.Timelines.Any(t=>ReferenceEquals(t,row.Timeline))||
            linkedIndex?.LinksForDecodedScene(document).Contains(script.Link)!=true)return false;
        var resident=CurrentRenderSnapshot is {} source&&CanRetainScene(source,requireIdle:false)?source:null;
        var currentContext=SceneLinkedCutsceneContext.Create(script.Link,currentSection,currentSession.Snapshot,resident);
        return CinematicCutsceneLocator.Create(result,row.Timeline,currentContext)==locator;
    }
    private void LinkedTimelinePrevious_Click(object sender,RoutedEventArgs e){if(timelinePage>0){timelinePage--;RenderTimelineActions();}}
    private void LinkedTimelineNext_Click(object sender,RoutedEventArgs e)
    {if(LinkedTimelineList.SelectedItem is LinkedTimelineRow row&&(timelinePage+1)*TimelineActionPageSize<row.Timeline.Actions.Count){timelinePage++;RenderTimelineActions();}}
    private void RenderTimelineActions(int? highlight=null)
    {
        if(LinkedTimelineActions is null)return;
        if(LinkedTimelineList.SelectedItem is not LinkedTimelineRow row)
        {LinkedTimelineActions.Text="";LinkedTimelineRange.Text="";LinkedTimelinePrevious.IsEnabled=LinkedTimelineNext.IsEnabled=false;return;}
        var timeline=row.Timeline;int start=timelinePage*TimelineActionPageSize,end=Math.Min(start+TimelineActionPageSize,timeline.Actions.Count);
        static string Seconds(double? value)=>value is {} v?$"{v:0.###} s":"unspecified";
        var lines=timeline.Actions.Skip(start).Take(TimelineActionPageSize).Select(a=>
        {
            var t=a.PhysicalTiming;
            var range=$"{Seconds(t.StartSeconds)} – {Seconds(t.EndSeconds)}";
            if(t.DurationSeconds is {} duration)range+=$" ({Seconds(duration)})";
            if(t.LocalOffsetSeconds is {} offset&&offset!=0)range+=$"; local clock offset {Seconds(offset)}";
            var trim=a.AnimationTiming is {Qualified:true} p?$"; speed {p.Speed:G7}×, trim frames {p.StartFrame:G7}–{(p.EndFrame==-1?"clip end":p.EndFrame.ToString("G7"))}, loops {p.Loops}":"";
            return $"{range}  {a.Kind}{(string.IsNullOrWhiteSpace(a.Name)?"":": "+a.Name)}{trim}";
        }).ToArray();
        const string heading="Stored timeline intervals (seconds; native 30 Hz grid). Local clock offset is separate from timeline start; no synchronized playback.\n";
        LinkedTimelineActions.Text=heading+string.Join("\n",lines)+
            (timeline.Complete?"":"\nRemaining actions unavailable: stopped at first unqualified record.");
        LinkedTimelineRange.Text=$"{(end==0?0:start+1)}–{end} / {timeline.Actions.Count}";
        LinkedTimelinePrevious.IsEnabled=timelinePage>0;LinkedTimelineNext.IsEnabled=end<timeline.Actions.Count;
        if(highlight is int index&&index>=start&&index<end)
        {
            int position=heading.Length+lines.Take(index-start).Sum(line=>line.Length+1);
            RevealLinked(LinkedTimelineActions);
            if(LinkedTimelineActions.IsVisible)LinkedTimelineActions.Focus();
            LinkedTimelineActions.Select(position,lines[index-start].Length);
            LinkedTimelineActions.UpdateLayout();
            int lineIndex=LinkedTimelineActions.GetLineIndexFromCharacterIndex(position);
            if(lineIndex>=0)LinkedTimelineActions.ScrollToLine(lineIndex);
        }
    }
}

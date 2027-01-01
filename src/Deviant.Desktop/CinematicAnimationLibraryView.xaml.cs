using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;

namespace Deviant.Desktop;

/// <summary>Task-focused projection of the existing exact cinematic indexes. No
/// guessed model assignment or geometry loading is done here; optional native head contexts retain exact identity.</summary>
public partial class CinematicAnimationLibraryView : UserControl
{
    public sealed record ClipChoice(string Name,CinematicActionReference Action,string Role,string? VersionLabel=null,CinematicStoredItemLink? Item=null)
    {public string DisplayName=>VersionLabel is null?Name:$"{Name} · {VersionLabel}";}
    public sealed record ModelChoice(string Label,string SearchNames,string RoleAliases,ResourceIdentity Catalog,ResourceIdentity Container,uint RigId,IReadOnlyList<ClipChoice> Clips,bool IsRigid=false)
    {
        public QualifiedHeadContext? HeadContext {get;init;}
        public string DisplayLabel=>$"{Label}{(IsRigid?" · object":"")}  ({Clips.Count:N0})";
        public string AssociatedDisplayLabel=>$"{Label}{(IsRigid?" · object":"")}";
    }
    private MovieActorRoleView? research;
    private AssetMemoryBudget? budget;
    private AssetMemoryBudget.Reservation? retained;
    private AssetMemoryBudget.Reservation? retainedNames;
    private string nameStatus="";
    private string? readySummary;
    private MovieCinematicBulkIndex? projectedCinematic;
    private CinematicRegistryRoleIndex? projectedRegistry;
    private CinematicRigCompatibilityIndex? projectedCompatibility;
    private ModelChoice[] models=[];
    private CancellationTokenSource? operation;
    private long generation;
    private bool updating;
    public CinematicAnimationLibraryView()
    {
        InitializeComponent();
        InitializeReverseBrowse();
        InitializeCutsceneBrowse();
        UpdateButtons();
    }
    public IReadOnlyList<ModelChoice> ModelChoices=>models;
    public bool IsProcessing=>operation is not null;
    // Keep the source qualification available to diagnostics without crowding the result summary.
    public string ActivityStatus => LibraryStatus.Text + (LibraryStatus.Text == readySummary ? nameStatus : "");
    public long ModelNameReadBytes {get;private set;}
    public void Bind(MovieActorRoleView? source,AssetMemoryBudget? memory)
    {
        Cancel();generation++;research=source;budget=source is null?null:memory??source.LibraryBudget;
        ResetBrowseMode();
        ClearProjection();FindAnimations.Content="Find animations";LibraryStatus.Text=source is null?"Open the game archive first.":"Find animations in this archive to start browsing.";
        UpdateButtons();
    }
    private void ClearProjection()
    {
        ClearGlobalResults(resetPage:true);ClearCutsceneResults(resetPage:true);
        retained?.Dispose();retained=null;retainedNames?.Dispose();retainedNames=null;nameStatus="";ModelNameReadBytes=0;projectedCinematic=null;projectedRegistry=null;projectedCompatibility=null;models=[];
        updating=true;
        try{ModelSearch.Text="";IncludeAliases.IsChecked=false;AnimationSearch.Text="";Models.ItemsSource=null;Animations.ItemsSource=null;AnimationCount.Text=IsAnimationFirst?"Find animations for this open archive first.":"Select a model to see its animations.";AssociatedModelCount.Text="Select an animation to see its associated models.";SelectedAnimationStatus.Text="Choose a model and an animation.";}
        finally{updating=false;}
        UpdateAnimationPaging();
    }
    public void Cancel(){StopGlobalDebounce();StopCutsceneSearch();if(IsCutsceneFirst)ClearCutsceneSelection();operation?.Cancel();}
    public void RefreshIfIndexed()
    {
        if(operation is not null||research is not {} r)return;
        if(r.CurrentCinematicIndex is not {} c||r.CurrentRegistryRoleIndex is not {} g||r.CurrentRigCompatibilityIndex is not {} k)
        {if(models.Length!=0){ClearProjection();FindAnimations.Content="Find animations";LibraryStatus.Text="Find animations for this open archive.";}UpdateButtons();return;}
        if(ReferenceEquals(c,projectedCinematic)&&ReferenceEquals(g,projectedRegistry)&&ReferenceEquals(k,projectedCompatibility)){RefreshPendingGlobalSearch();RefreshPendingCutsceneSearch();return;}
        try{BuildProjection(c,g,k,CancellationToken.None);LibraryStatus.Text=ReadyStatus();}
        catch(Exception ex){ClearProjection();LibraryStatus.Text="Animation library unavailable: "+ex.Message;}
        UpdateButtons();
    }
    public async Task FindAsync(CancellationToken token=default)
    {
        if(operation is not null||research is not {} r||budget is null)return;
        var current=++generation;using var own=CancellationTokenSource.CreateLinkedTokenSource(token);operation=own;ClearProjection();UpdateButtons();
        try
        {
            ShowPhase(1,"Finding cinematic animations");
            await r.LoadBulkAsync(own.Token);own.Token.ThrowIfCancellationRequested();
            if(current!=generation||!ReferenceEquals(research,r))return;
            if(r.CurrentCinematicIndex is not {} c)throw new InvalidOperationException("Could not read cinematic names. "+r.StatusText);
            ShowPhase(2,$"Matching characters and models · {c.Cutscenes.Count:N0} cutscenes");
            await r.LoadRegistryRolesAsync(own.Token);own.Token.ThrowIfCancellationRequested();
            if(current!=generation||!ReferenceEquals(research,r))return;
            if(r.CurrentRegistryRoleIndex is not {} g)throw new InvalidOperationException("Could not resolve the models. "+r.StatusText);
            ShowPhase(3,$"Checking model compatibility · {c.Cutscenes.Count:N0} cutscenes");
            await r.LoadRigCompatibilityAsync(own.Token);own.Token.ThrowIfCancellationRequested();
            if(current!=generation||!ReferenceEquals(research,r))return;
            if(r.CurrentRigCompatibilityIndex is not {} k)throw new InvalidOperationException("Could not check compatibility. "+r.StatusText);
            BuildProjection(c,g,k,own.Token);
            ShowPhase(4,$"Reading model names · {models.Length:N0} models and objects");
            await QualifyModelNamesAsync(r,current,own.Token);
            if(current!=generation||!ReferenceEquals(research,r))return;
            LibraryStatus.Text=ReadyStatus();FindAnimations.Content="Refresh animations";
        }
        catch(OperationCanceledException){if(current==generation)LibraryStatus.Text=models.Length>0?"Model name scan cancelled. Stored role labels retained.":"Finding animations cancelled. Try again when ready.";}
        catch(Exception ex){if(current==generation){ClearProjection();LibraryStatus.Text="Could not find animations. "+ex.Message;}}
        finally{if(ReferenceEquals(operation,own))operation=null;UpdateButtons();}
    }
    private void ShowPhase(int phase,string label)
    {
        LibraryProgress.IsIndeterminate = false;
        LibraryProgress.Value = phase;
        LibraryStatus.Text = $"Step {phase} of 4   ·   {label}";
    }
    private string ReadyStatus()
    {
        readySummary=models.Length==0?"No matching animations. Other records are available in Advanced / Research.":
            $"{models.Count(m=>!m.IsRigid):N0} models   ·   {models.Count(m=>m.IsRigid):N0} objects   ·   {models.Sum(m=>m.Clips.Count):N0} animation choices"
            +(projectedCinematic?.CompleteCandidateScope==false||projectedCompatibility?.Complete==false?"   ·   Partial results":"");
        return readySummary;
    }
    private void BuildProjection(MovieCinematicBulkIndex cinematic,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility,CancellationToken token)
    {
        if(budget is not {} memory||cinematic.Revision!=registry.Revision||cinematic.Revision!=compatibility.Revision)throw new InvalidOperationException("Animation sources changed.");
        using var scratch=memory.Reserve(checked(4096L+cinematic.Rows.Count*128L),"animation library grouping");
        var grouped=new Dictionary<(ResourceIdentity Catalog,ResourceIdentity Container,uint Rig),List<(CinematicActionReference Action,CinematicRegistryRoleEvidence Role)>>();
        var objects=new Dictionary<(ResourceIdentity Catalog,ResourceIdentity Container),List<(CinematicActionReference Action,CinematicStoredItemLink Item)>>();
        foreach(var a in cinematic.Rows)
        {
            token.ThrowIfCancellationRequested();
            if(string.IsNullOrWhiteSpace(a.StoredActionName))continue;
            if(a.ClipFrame.Qualified&&a.Clip is not null)
                foreach(var item in a.StoredItems.Where(NativeRigidItemAnimationSession.CanAttempt))
                {
                    if(item.Model.Container is not {} container)continue;
                    var objectKey=(item.Model.Catalog,container);
                    if(!objects.TryGetValue(objectKey,out var itemRows))objects[objectKey]=itemRows=[];
                    itemRows.Add((a,item));
                }
            if(registry.ForAction(a) is not {} role||compatibility.ForAction(a,registry) is not {} pair||
               !AuthoredCinematicClipRequest.CanAttempt(role,pair))continue;
            var key=(pair.Pair.Catalog,pair.Pair.Container,pair.Pair.RigId);
            if(!grouped.TryGetValue(key,out var list))grouped[key]=list=[];
            list.Add((a,role));
        }
        var result=grouped.Select(g=>{
            var names=g.Value.Select(x=>x.Role.DeclarationLabel).Where(n=>!string.IsNullOrWhiteSpace(n)).Cast<string>().Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n=>n,StringComparer.OrdinalIgnoreCase).ToArray();
            var label=g.Value.Where(x=>!string.IsNullOrWhiteSpace(x.Role.DeclarationLabel)).GroupBy(x=>x.Role.DeclarationLabel!,StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(x=>x.Count()).ThenBy(x=>x.Key,StringComparer.OrdinalIgnoreCase).Select(x=>x.Key).FirstOrDefault()??"Unnamed model";
            var clips=g.Value.GroupBy(x=>(x.Action.Clip,x.Action.StoredActionName)).Select(x=>x.OrderBy(v=>v.Action.Script.Ordinal).ThenBy(v=>v.Action.ActionStart).First())
                .Select(x=>new ClipChoice(x.Action.StoredActionName!,x.Action,x.Action.RoleName)).OrderBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ThenBy(x=>x.Action.Clip!.Ordinal)
                .GroupBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).SelectMany(x=>x.Count()==1?x:x.Select((clip,i)=>clip with{VersionLabel=$"version {i+1}"})).ToArray();
            return new ModelChoice(label,string.Join(" ",names),string.Join(" ",g.Value.Select(x=>x.Action.RoleName).Distinct(StringComparer.OrdinalIgnoreCase)),g.Key.Catalog,g.Key.Container,g.Key.Rig,clips);
        }).Concat(objects.Select(g=>{
            var names=g.Value.Select(x=>x.Item.Target.StoredObjectLabel).Where(n=>!string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n=>n,StringComparer.OrdinalIgnoreCase).ToArray();
            var label=g.Value.Where(x=>!string.IsNullOrWhiteSpace(x.Item.Target.StoredObjectLabel)).GroupBy(x=>x.Item.Target.StoredObjectLabel,StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(x=>x.Count()).ThenBy(x=>x.Key,StringComparer.OrdinalIgnoreCase).Select(x=>x.Key).FirstOrDefault()??"Unnamed object";
            var clips=g.Value.GroupBy(x=>(x.Action.Clip,x.Action.StoredActionName))
                .Select(x=>x.OrderBy(v=>v.Action.Script.Ordinal).ThenBy(v=>v.Action.ActionStart).ThenBy(v=>v.Item.Target.ObjectGuid).First())
                .Select(x=>new ClipChoice(x.Action.StoredActionName!,x.Action,x.Action.RoleName,Item:x.Item)).OrderBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ThenBy(x=>x.Action.Clip!.Ordinal)
                .GroupBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).SelectMany(x=>x.Count()==1?x:x.Select((clip,i)=>clip with{VersionLabel=$"version {i+1}"})).ToArray();
            return new ModelChoice(label,string.Join(" ",names),string.Join(" ",g.Value.Select(x=>x.Action.RoleName).Distinct(StringComparer.OrdinalIgnoreCase)),g.Key.Catalog,g.Key.Container,0,clips,true);
        })).OrderBy(x=>x.Label,StringComparer.OrdinalIgnoreCase).ThenBy(x=>x.Catalog.Ordinal).ThenBy(x=>x.Container.Ordinal).ToArray();
        // Two distinct model variants may share a stored label. Give them distinct plain
        // display labels, without merging or guessing a character identity.
        result=result.GroupBy(x=>x.Label,StringComparer.OrdinalIgnoreCase).SelectMany(g=>g.Count()==1?g:g.Select((m,i)=>m with{Label=$"{m.Label} · variant {i+1}"})).ToArray();
        token.ThrowIfCancellationRequested();
        var reserve=memory.Reserve(checked(4096L+result.Sum(m=>256L+2L*(m.Label.Length+m.SearchNames.Length+m.RoleAliases.Length)+m.Clips.Count*96L)),"animation library choices");
        retained?.Dispose();retained=reserve;retainedNames?.Dispose();retainedNames=null;nameStatus="";ModelNameReadBytes=0;models=result;projectedCinematic=cinematic;projectedRegistry=registry;projectedCompatibility=compatibility;
        RefreshBrowseProjection();
    }
    private async Task QualifyModelNamesAsync(MovieActorRoleView r,long current,CancellationToken token)
    {
        if(r.LibrarySnapshot is not {} source||budget is not {} memory||projectedRegistry?.Revision is not {} revision||
            revision.IndexContentId!=source.IndexContentId||revision.PhysicalSourceStamp!=source.PhysicalSourceStamp)return;
        var original=models;var candidates=original.Where(m=>!m.IsRigid).OrderByDescending(m=>m.Clips.Count).ThenBy(m=>m.Catalog.Ordinal).ToArray();
        AssetMemoryBudget.Reservation? reservation=null;
        try
        {
            reservation=memory.Reserve(checked(4096L+candidates.Length*8192L),"optional stored model labels");
            var (qualified,visited,limit,readBytes)=await Task.Run(async()=>
            {
                const long cap=256L*1024*1024;long bytes=0;int visited=0;bool limit=false;
                var names=new Dictionary<(ResourceIdentity,ResourceIdentity,uint),(QualifiedHeadContext Evidence,string Label)>();
                using var softLimit=CancellationTokenSource.CreateLinkedTokenSource(token);softLimit.CancelAfter(TimeSpan.FromMinutes(2));
                foreach(var model in candidates)
                {
                    token.ThrowIfCancellationRequested();
                    if(bytes>cap-16||softLimit.IsCancellationRequested){limit=true;break;}
                    CinematicModelNameReader.Result result;
                    try{result=await CinematicModelNameReader.ReadAsync(source,model.Catalog,model.Container,model.RigId,memory,
                        Math.Min(CinematicModelNameReader.MaximumReadBytes,cap-bytes),softLimit.Token,length=>bytes+=length).ConfigureAwait(false);}
                    catch(OperationCanceledException)when(!token.IsCancellationRequested){limit=true;break;}
                    visited++;
                    if(result.Evidence is {} evidence&&CinematicModelNameReader.DisplayName(evidence) is {} label)
                        names.Add((model.Catalog,model.Container,model.RigId),(evidence,label));
                }
                return(names,visited,limit,bytes);
            },token);
            token.ThrowIfCancellationRequested();
            if(current!=generation||!ReferenceEquals(research,r)||!ReferenceEquals(r.LibrarySnapshot,source)||
                !ReferenceEquals(models,original)||r.CurrentRegistryRoleIndex!=projectedRegistry)return;
            projectedRegistry!.EnsureCurrent(source);
            // Native names annotate an exact variant; never use a string to merge identities or choose a clip.
            var renamed=original.Select(m=>qualified.TryGetValue((m.Catalog,m.Container,m.RigId),out var n)
                ?m with{Label=n.Label,SearchNames=m.SearchNames+" "+n.Evidence.StoredPrefix,HeadContext=n.Evidence}:m).ToArray();
            models=renamed.GroupBy(m=>m.Label,StringComparer.OrdinalIgnoreCase)
                .SelectMany(g=>g.Count()==1?g:g.OrderBy(m=>m.Catalog.Ordinal).Select((m,i)=>m with{Label=$"{m.Label} · model {i+1}"}))
                .OrderBy(m=>m.Label,StringComparer.OrdinalIgnoreCase).ThenBy(m=>m.Catalog.Ordinal).ToArray();
            retainedNames?.Dispose();retainedNames=reservation;reservation=null;ModelNameReadBytes=readBytes;
            nameStatus=$" {qualified.Count:N0} models have a verified stored head-context name; other models retain their stored role labels."
                +(limit||visited<candidates.Length?" Model name scan reached its optional limit.":"");
            RefreshBrowseProjection();
        }
        catch(ArchiveException e) when(e.Code=="SourceChanged"){throw;}
        catch(Exception e)when(e is System.IO.IOException or System.Text.RegularExpressions.RegexMatchTimeoutException){nameStatus=" Some optional model names were unavailable; stored role labels retained.";}
        finally{reservation?.Dispose();}
    }
    private void RefreshModels()
    {
        if(updating)return;
        if(IsCutsceneFirst)return;
        if(IsAnimationFirst){RefreshAssociatedModels();return;}
        var prior=Models.SelectedItem as ModelChoice;
        var filtered=FilterModels(models);
        updating=true;try{Models.ItemsSource=filtered;Models.SelectedItem=prior is not null&&filtered.Contains(prior)?prior:null;}
        finally{updating=false;}
        AssociatedModelCount.Text=filtered.Length==models.Length?$"{models.Length:N0} results":$"{filtered.Length:N0} of {models.Length:N0} results";
        RefreshAnimations();
    }
    private void RefreshAnimations()
    {
        if(updating)return;
        if(IsCutsceneFirst||IsAnimationFirst){UpdateButtons();return;}
        var model=Models.SelectedItem as ModelChoice;var term=AnimationSearch.Text.Trim();var prior=Animations.SelectedItem as ClipChoice;
        var filtered=model?.Clips.Where(c=>term.Length==0||c.Name.Contains(term,StringComparison.OrdinalIgnoreCase)).ToArray()??[];
        updating=true;try{Animations.ItemsSource=filtered;Animations.SelectedItem=prior is not null&&filtered.Contains(prior)?prior:null;}
        finally{updating=false;}
        AnimationCount.Text=model is null?"":filtered.Length==1?"1 animation":$"{filtered.Length:N0} animations";
        UpdateButtons();
    }
    private void UpdateButtons()
    {
        if (FindAnimations is null) return;
        bool busy = operation is not null;
        bool available = projectedCinematic is not null;
        FindAnimations.IsEnabled = BrowseModes.IsEnabled = !busy && research is not null;
        FindAnimations.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        CancelOperation.IsEnabled = busy;
        CancelOperation.Visibility = LibraryProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (!busy) LibraryProgress.IsIndeterminate = true;
        LibraryStatus.ToolTip = LibraryStatus.Text == readySummary && nameStatus.Length > 0 ? nameStatus.Trim() : null;
        LibraryPlaceholder.Visibility = available ? Visibility.Collapsed : Visibility.Visible;
        LibraryPickers.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        LibraryPickers.IsEnabled = !busy;
        PlaceholderTitle.Text = busy ? "Building the animation library" : "Explore cinematic animations";
        PlaceholderText.Text = busy ? "You can cancel the search at any time. Your game files stay unchanged." :
            "Browse by model, animation or cutscene. Select a motion and its model to preview it or export an animated FBX.";
        Models.Tag = IsAnimationFirst && Animations.SelectedItem is null ? "Select an animation to see its models" : "No matching models";
        Animations.Tag = IsCutsceneFirst && CutsceneList.SelectedItem is null ? "Select a cutscene to see its actions" :
            !IsAnimationFirst && !IsCutsceneFirst && Models.SelectedItem is null ? "Select a model to see its animations" : "No matching animations";
        var selectedModel = SelectedLibraryModel();
        var selectedClip = selectedModel is null ? null : SelectedModelClip(selectedModel);
        bool ready=!busy&&research is not null&&selectedModel is {} model&&models.Contains(model)&&selectedClip is {} clip&&(IsCutsceneFirst||model.Clips.Contains(clip))&&
            (model.IsRigid?clip.Item is not null&&NativeRigidItemAnimationSession.CanAttempt(clip.Item):clip.Item is null&&research.AuthoredClipProvider is not null);
        PreviewAnimation.IsEnabled=ExportAnimation.IsEnabled=ready;
        UpdateCombinedCheckButton();
        if(PreviewCutscene is not null)
        {
            PreviewCutscene.IsEnabled=!busy&&IsCutsceneFirst&&CurrentCutsceneSources()&&research?.SequenceProvider is not null&&CutsceneList.SelectedItem is CutsceneChoice selectedCutscene&&projectedRegistry is {} registry&&projectedCompatibility is {} compatibility&&CinematicSequenceRequest.CanAttempt(selectedCutscene.Entry,registry,compatibility);
            PreviewCutscene.ToolTip="Preview one to three independently qualified isolated actor models. Optional overlapping motion is validated when enabled.";
        }
        if(PreviewActorScene is not null)
        {
            bool pair=IsCutsceneFirst&&ActorSceneCandidates.IsChecked==true&&CurrentCutsceneSources()&&
                research?.ActorSceneProvider!=null&&CutsceneList.SelectedItem is CutsceneChoice {ActorScene:{} plan} selected&&
                ReferenceEquals(plan.Entry,selected.Entry)&&cutscenePage.Any(x=>ReferenceEquals(x,selected));
            PreviewActorScene.Visibility=pair?Visibility.Visible:Visibility.Collapsed;
            PreviewActorScene.IsEnabled=pair&&!busy;
        }
        if(PreviewMixedCutscene is not null)
        {
            bool candidate=false;
            if(IsCutsceneFirst&&CurrentCutsceneSources()&&research?.MixedSequenceProvider is not null&&CutsceneList.SelectedItem is CutsceneChoice mixed&&projectedRegistry is {} mixedRegistry&&projectedCompatibility is {} mixedCompatibility)
                candidate=HasMixedPreview(mixed.Entry,mixedRegistry,mixedCompatibility);
            else mixedCandidate=null;
            PreviewMixedCutscene.Visibility=candidate?Visibility.Visible:Visibility.Collapsed;
            PreviewMixedCutscene.IsEnabled=candidate&&!busy;
        }
        SelectionBar.Visibility = !available ? Visibility.Collapsed :
            selectedModel is not null || Animations.SelectedItem is not null ? Visibility.Visible : Visibility.Hidden;
        SelectionHeading.Text = selectedClip?.Name ?? (Animations.SelectedItem as GlobalClipChoice)?.Name
            ?? (Animations.SelectedItem as CutsceneActionChoice)?.DisplayName ?? selectedModel?.Label ?? "Animation preview";
        SelectedAnimationStatus.Text = selectedClip is not null ? selectedModel!.AssociatedDisplayLabel :
            IsCutsceneFirst && SceneObjectPreview.Visibility==Visibility.Visible ? "Check the scene object for isolated playback." :
            IsCutsceneFirst || IsAnimationFirst ? "Choose an associated model." : "Choose an animation to preview or export.";
    }
    private (CinematicCutsceneEntry Entry,CinematicRegistryRoleIndex Registry,CinematicRigCompatibilityIndex Compatibility,bool Candidate)? mixedCandidate;
    private bool HasMixedPreview(CinematicCutsceneEntry entry,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility)
    {
        if(mixedCandidate is {} cached&&ReferenceEquals(cached.Entry,entry)&&ReferenceEquals(cached.Registry,registry)&&ReferenceEquals(cached.Compatibility,compatibility))return cached.Candidate;
        bool result=CinematicMixedPreviewPlanner.TryPlanGroup(entry,registry,compatibility) is not null;
        mixedCandidate=(entry,registry,compatibility,result);return result;
    }
    private async void PreviewActorScene_Click(object sender,RoutedEventArgs e)
    {
        if(operation!=null||!PreviewActorScene.IsEnabled||!IsCutsceneFirst||ActorSceneCandidates.IsChecked!=true||
            !CurrentCutsceneSources()||research is not {} r||CutsceneList.SelectedItem is not CutsceneChoice {ActorScene:{} pair} row||
            !ReferenceEquals(pair.Entry,row.Entry)||!cutscenePage.Any(x=>ReferenceEquals(x,row)))return;
        long current=generation;using var own=new CancellationTokenSource();operation=own;UpdateButtons();
        LibraryStatus.Text="Checking the actor and scene object…";
        try
        {
            await r.RunLibraryActorSceneAsync(row.Entry,own.Token);
            own.Token.ThrowIfCancellationRequested();
            if(current==generation&&ReferenceEquals(CutsceneList.SelectedItem,row))LibraryStatus.Text=r.StatusText;
        }
        catch(OperationCanceledException){if(current==generation)LibraryStatus.Text="Pair preview cancelled.";}
        catch(Exception error){if(current==generation)LibraryStatus.Text="Pair preview unavailable. "+error.Message;}
        finally{if(ReferenceEquals(operation,own))operation=null;UpdateButtons();}
    }
    private async void PreviewMixedCutscene_Click(object sender,RoutedEventArgs e)
    {
        if(operation is not null||!PreviewMixedCutscene.IsEnabled||!CurrentCutsceneSources()||research is not {} r||CutsceneList.SelectedItem is not CutsceneChoice row)return;
        long current=generation;using var own=new CancellationTokenSource();operation=own;UpdateButtons();LibraryStatus.Text="Preparing exact actor and item poses.";
        try{await r.RunLibraryMixedSequenceAsync(row.Entry,own.Token);own.Token.ThrowIfCancellationRequested();if(current==generation)LibraryStatus.Text=r.StatusText;}
        catch(OperationCanceledException){if(current==generation)LibraryStatus.Text="Actor + item preview cancelled.";}
        catch(Exception error){if(current==generation)LibraryStatus.Text="Actor + item preview unavailable: "+error.Message;}
        finally{if(ReferenceEquals(operation,own))operation=null;UpdateButtons();}
    }
    private async void PreviewCutscene_Click(object sender,RoutedEventArgs e)
    {
        if(operation is not null||!PreviewCutscene.IsEnabled||research is not {} r||CutsceneList.SelectedItem is not CutsceneChoice row)return;
        long current=generation;using var own=new CancellationTokenSource();operation=own;UpdateButtons();LibraryStatus.Text="Preparing the cutscene preview…";
        try{await r.RunLibrarySequenceAsync(row.Entry,own.Token);own.Token.ThrowIfCancellationRequested();if(current==generation)LibraryStatus.Text=r.StatusText;}
        catch(OperationCanceledException){if(current==generation)LibraryStatus.Text="Cutscene preview cancelled.";}
        catch(Exception error){if(current==generation)LibraryStatus.Text="Cutscene preview unavailable: "+error.Message;}
        finally{if(ReferenceEquals(operation,own))operation=null;UpdateButtons();}
    }
    private async Task RunAsync(bool export)
    {
        if(operation is not null||research is not {} r||SelectedLibraryModel() is not {} model||!models.Contains(model)||SelectedModelClip(model) is not {} clip||(!IsCutsceneFirst&&!model.Clips.Contains(clip)))return;
        if(!ReferenceEquals(r.CurrentCinematicIndex,projectedCinematic)||!ReferenceEquals(r.CurrentRegistryRoleIndex,projectedRegistry)||!ReferenceEquals(r.CurrentRigCompatibilityIndex,projectedCompatibility)){RefreshIfIndexed();return;}
        var current=++generation;using var own=new CancellationTokenSource();operation=own;UpdateButtons();
        LibraryStatus.Text=export?"Preparing animated FBX…":"Preparing animation preview…";
        try{
            if(model.IsRigid&&clip.Item is {} item)await r.RunLibraryRigidItemAsync(clip.Action,item,export,own.Token,Window.GetWindow(this),previewStoredSegment:IsCutsceneFirst&&!export,cutscene:!export&&IsCutsceneFirst?(CutsceneList.SelectedItem as CutsceneChoice)?.Entry:null);
            else await r.RunLibraryAuthoredAsync(clip.Action,export,own.Token,previewStoredSegment:IsCutsceneFirst&&!export,cutscene:!export&&IsCutsceneFirst?(CutsceneList.SelectedItem as CutsceneChoice)?.Entry:null);
            own.Token.ThrowIfCancellationRequested();if(current==generation)LibraryStatus.Text=r.StatusText;
        }
        catch(OperationCanceledException){if(current==generation)LibraryStatus.Text="Animation operation cancelled.";}
        catch(Exception ex){if(current==generation)LibraryStatus.Text="Animation unavailable: "+ex.Message;}
        finally{if(ReferenceEquals(operation,own))operation=null;UpdateButtons();}
    }
    private async void FindAnimations_Click(object sender,RoutedEventArgs e)=>await FindAsync();
    private void CancelOperation_Click(object sender,RoutedEventArgs e)=>Cancel();
    private void ModelSearch_Changed(object sender,TextChangedEventArgs e){if(Models is not null)RefreshModels();}
    private void Aliases_Changed(object sender,RoutedEventArgs e){if(Models is not null)RefreshModels();}
    private void AnimationSearch_Changed(object sender,TextChangedEventArgs e){if(Animations is null||updating)return;if(IsCutsceneFirst)RefreshCutsceneActions(true);else if(IsAnimationFirst)QueueGlobalSearch();else RefreshAnimations();}
    private void ModelChanged(object sender,SelectionChangedEventArgs e){if(!updating)RefreshAnimations();}
    private void AnimationChanged(object sender,SelectionChangedEventArgs e){if(updating)return;if(IsCutsceneFirst)RefreshCutsceneCandidates();else if(IsAnimationFirst)RefreshAssociatedModels();else UpdateButtons();}
    private async void PreviewAnimation_Click(object sender,RoutedEventArgs e)=>await RunAsync(false);
    private async void ExportAnimation_Click(object sender,RoutedEventArgs e)=>await RunAsync(true);
}

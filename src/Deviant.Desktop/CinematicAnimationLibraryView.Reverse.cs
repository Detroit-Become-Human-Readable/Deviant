using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;

namespace Deviant.Desktop;

public partial class CinematicAnimationLibraryView
{
    public const int GlobalAnimationPageSize=128;
    private const int MaximumGlobalSearchMatches=200_000;
    private readonly record struct GlobalClipKey(ResourceIdentity Clip,string Name);
    public sealed record GlobalClipChoice(ResourceIdentity Clip,string Name,int ModelCount,string? VersionLabel)
    {
        public string DisplayName=>$"{Name}{(VersionLabel is null?"":" · "+VersionLabel)}  ({ModelCount:N0} {(ModelCount==1?"model/object":"models/objects")})";
    }
    private DispatcherTimer? globalSearchDebounce;
    private bool globalSearchPending;
    private GlobalClipChoice[] globalPage=[];
    private AssetMemoryBudget.Reservation? globalPageMemory;
    private int globalPageIndex,globalResultCount;
    public bool IsAnimationFirst=>BrowseByAnimation?.IsChecked==true;

    private void InitializeReverseBrowse()
    {
        globalSearchDebounce=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(200)};
        globalSearchDebounce.Tick+=(_,_)=>{globalSearchDebounce.Stop();RefreshPendingGlobalSearch();};
        UpdateBrowseHeadings();
    }
    private void ResetBrowseMode()
    {
        bool old=updating;updating=true;
        try{BrowseByModel.IsChecked=true;StoredCameraTracks.IsChecked=false;MixedActorItemCandidates.IsChecked=false;ActorSceneCandidates.IsChecked=false;ClearGlobalResults(resetPage:true);ClearCutsceneResults(resetPage:true);cutsceneModeActive=false;}
        finally{updating=old;}
        UpdateBrowseHeadings();
    }
    private void StopGlobalDebounce()=>globalSearchDebounce?.Stop();
    private void ClearGlobalResults(bool resetPage)
    {
        StopGlobalDebounce();globalSearchPending=false;
        globalPageMemory?.Dispose();globalPageMemory=null;globalPage=[];
        globalResultCount=0;if(resetPage)globalPageIndex=0;
        if(IsAnimationFirst&&Animations is not null)
        {
            bool old=updating;updating=true;
            try{Animations.ItemsSource=null;Animations.SelectedItem=null;}
            finally{updating=old;}
        }
    }
    private void RefreshBrowseProjection()
    {
        if(IsCutsceneFirst)RefreshCutsceneList();else if(IsAnimationFirst)RefreshGlobalAnimations();else RefreshModels();
    }
    private void UpdateBrowseHeadings()
    {
        if(ModelHeading is null||AnimationHeading is null||GlobalAnimationPaging is null)return;
        ModelHeading.Text=IsAnimationFirst?"Associated models":"Models and objects";
        Grid.SetColumn(ModelCard,IsAnimationFirst?2:0);
        Grid.SetColumn(AnimationCard,IsAnimationFirst?0:2);
        AnimationHeading.Text="Animations";
        AnimationSearchHeading.Text=IsAnimationFirst?"Search all animation names":"Search animation name";
        AnimationSearch.ToolTip=IsAnimationFirst?"Search all named preview-candidate clips in this library":"Filter animations for the selected model";
        Models.DisplayMemberPath=IsAnimationFirst?nameof(ModelChoice.AssociatedDisplayLabel):nameof(ModelChoice.DisplayLabel);
        UpdateAnimationPaging();UpdateCutsceneHeadings();
    }
    private void BrowseMode_Changed(object sender,RoutedEventArgs e)
    {
        // Checked fires while WPF constructs the view, before child controls exist.
        if(updating||globalSearchDebounce is null||Models is null||Animations is null)return;
        if(IsCutsceneFirst||cutsceneModeActive)
        {
            bool priorUpdating=updating;updating=true;
            try
            {
                ClearGlobalResults(resetPage:true);ClearCutsceneResults(resetPage:true);
                Models.ItemsSource=null;Animations.ItemsSource=null;ModelSearch.Text="";AnimationSearch.Text="";
                IncludeAliases.IsChecked=false;cutsceneModeActive=IsCutsceneFirst;
            }
            finally{updating=priorUpdating;}
            UpdateBrowseHeadings();RefreshBrowseProjection();UpdateButtons();return;
        }
        var previousModel=Models.SelectedItem as ModelChoice;
        var previousClip=previousModel is null?null:
            Animations.SelectedItem as ClipChoice??ResolveGlobalClip(previousModel,Animations.SelectedItem as GlobalClipChoice);
        bool old=updating;updating=true;
        try
        {
            ClearGlobalResults(resetPage:true);
            if(IsAnimationFirst)
            {
                // Clear the old model-only filter: it must not hide other exact associations.
                ModelSearch.Text="";IncludeAliases.IsChecked=false;
                if(previousClip is not null)AnimationSearch.Text=previousClip.Name;
            }
            Models.SelectedItem=null;Animations.SelectedItem=null;
        }
        finally{updating=old;}
        UpdateBrowseHeadings();
        if(IsAnimationFirst)
        {
            RefreshGlobalAnimations(previousClip?.Action.Clip is {} id?new(id,previousClip.Name):null);
            if(previousModel is not null&&Models.Items.Contains(previousModel))Models.SelectedItem=previousModel;
        }
        else
        {
            RefreshModels();
            if(previousModel is not null&&Models.Items.Contains(previousModel))
            {
                Models.SelectedItem=previousModel;
                if(previousClip is not null&&Animations.Items.Contains(previousClip))Animations.SelectedItem=previousClip;
            }
        }
        UpdateButtons();
    }
    private void QueueGlobalSearch()
    {
        if(!IsAnimationFirst)return;
        ClearGlobalResults(resetPage:true);
        AnimationCount.Text="Searching named animations…";
        RefreshAssociatedModels();UpdateAnimationPaging();
        globalSearchPending=true;
        globalSearchDebounce?.Start();
    }
    private void RefreshPendingGlobalSearch()
    {
        if(globalSearchPending&&IsAnimationFirst){globalSearchPending=false;RefreshGlobalAnimations();}
    }
    private void RefreshGlobalAnimations(GlobalClipKey? preferred=null)
    {
        if(!IsAnimationFirst||Animations is null)return;
        var prior=Animations.SelectedItem as GlobalClipChoice;
        var wanted=preferred??(prior is null?null:new GlobalClipKey(prior.Clip,prior.Name));
        ClearGlobalResults(resetPage:false);
        if(models.Length==0||budget is not {} memory)
        {
            globalPageIndex=0;AnimationCount.Text="Find animations for this open archive first.";
            RefreshAssociatedModels();UpdateAnimationPaging();return;
        }
        string term=AnimationSearch.Text.Trim();
        bool Match(ClipChoice c)=>c.Action.Clip is not null&&(term.Length==0||c.Name.Contains(term,StringComparison.OrdinalIgnoreCase));
        int uses=models.Sum(m=>m.Clips.Count(Match));
        if(uses>MaximumGlobalSearchMatches)
        {
            globalPageIndex=0;AnimationCount.Text="Too many animation matches. Narrow your search.";
            RefreshAssociatedModels();UpdateAnimationPaging();return;
        }
        try
        {
            // Transient counts and sort keys only. The existing ModelChoice / ClipChoice
            // collection owns all source evidence; this query never rereads the archive.
            using var scratch=memory.Reserve(checked(4096L+uses*192L),"global animation search scratch");
            var counts=new Dictionary<GlobalClipKey,int>();
            foreach(var model in models)
            foreach(var clip in model.Clips.Where(Match))
            {
                var key=new GlobalClipKey(clip.Action.Clip!,clip.Name);
                // Each model projection contains at most one exact (clip, literal name) choice.
                counts[key]=counts.GetValueOrDefault(key)+1;
            }
            var sorted=counts.Keys.OrderBy(k=>k.Name,StringComparer.OrdinalIgnoreCase).ThenBy(k=>k.Clip.Ordinal)
                .ThenBy(k=>k.Clip.MemberPath,StringComparer.Ordinal).ThenBy(k=>k.Name,StringComparer.Ordinal).ToArray();
            globalResultCount=sorted.Length;
            if(preferred is {} exact)
            {
                int index=Array.IndexOf(sorted,exact);if(index>=0)globalPageIndex=index/GlobalAnimationPageSize;
            }
            globalPageIndex=Math.Clamp(globalPageIndex,0,Math.Max(0,(globalResultCount-1)/GlobalAnimationPageSize));
            int start=globalPageIndex*GlobalAnimationPageSize,end=Math.Min(start+GlobalAnimationPageSize,globalResultCount);
            var page=new List<GlobalClipChoice>(end-start);
            // Version labels are stable across pages, including case-insensitive duplicate display names.
            for(int i=0;i<sorted.Length;)
            {
                int j=i+1;while(j<sorted.Length&&StringComparer.OrdinalIgnoreCase.Equals(sorted[i].Name,sorted[j].Name))j++;
                for(int at=Math.Max(i,start);at<Math.Min(j,end);at++)
                {
                    var key=sorted[at];page.Add(new(key.Clip,key.Name,counts[key],j-i>1?$"version {at-i+1}":null));
                }
                if(j>=end)break;i=j;
            }
            var reserve=memory.Reserve(checked(4096L+page.Count*512L),"global animation search page");
            globalPageMemory=reserve;globalPage=page.ToArray();
            bool old=updating;updating=true;
            try
            {
                Animations.ItemsSource=globalPage;
                Animations.SelectedItem=wanted is {} target?globalPage.FirstOrDefault(p=>p.Clip==target.Clip&&p.Name==target.Name):null;
            }
            finally{updating=old;}
            // Count these exact candidate variants, not all stored uses or demonstrated compatibility.
            AnimationCount.Text=globalResultCount==0?"No animations match your search.":
                $"{globalResultCount:N0} named {(globalResultCount==1?"animation":"animations")} available.";
        }
        catch(ArchiveException e)when(e.Code=="AssetMemoryLimit")
        {
            ClearGlobalResults(resetPage:true);
            AnimationCount.Text="Animation search exceeded the available memory. Narrow your search.";
        }
        RefreshAssociatedModels();UpdateAnimationPaging();
    }
    private void UpdateAnimationPaging()
    {
        if(PreviousAnimationPage is null||NextAnimationPage is null||AnimationPageStatus is null)return;
        PreviousAnimationPage.IsEnabled=IsAnimationFirst&&globalPageIndex>0&&globalResultCount>0;
        NextAnimationPage.IsEnabled=IsAnimationFirst&&(globalPageIndex+1)*GlobalAnimationPageSize<globalResultCount;
        GlobalAnimationPaging.Visibility=IsAnimationFirst&&globalResultCount>GlobalAnimationPageSize?Visibility.Visible:Visibility.Collapsed;
        AnimationPageStatus.Text=globalResultCount==0?"":$"Page {globalPageIndex+1:N0} of {(globalResultCount+GlobalAnimationPageSize-1)/GlobalAnimationPageSize:N0}";
    }
    private void PreviousAnimationPage_Click(object sender,RoutedEventArgs e){if(IsAnimationFirst&&globalPageIndex>0){globalPageIndex--;RefreshGlobalAnimations();}}
    private void NextAnimationPage_Click(object sender,RoutedEventArgs e){if(IsAnimationFirst&&(globalPageIndex+1)*GlobalAnimationPageSize<globalResultCount){globalPageIndex++;RefreshGlobalAnimations();}}
    private ModelChoice[] FilterModels(IEnumerable<ModelChoice> candidates)
    {
        var term=ModelSearch.Text.Trim();
        int Rank(ModelChoice m)=>term.Length==0?0:
            m.Label.Equals(term,StringComparison.OrdinalIgnoreCase)?0:
            m.Label.StartsWith(term,StringComparison.OrdinalIgnoreCase)?1:
            m.Label.Contains(term,StringComparison.OrdinalIgnoreCase)?2:
            m.SearchNames.Contains(term,StringComparison.OrdinalIgnoreCase)?3:
            IncludeAliases?.IsChecked==true&&m.RoleAliases.Contains(term,StringComparison.OrdinalIgnoreCase)?4:5;
        return candidates.Select(m=>(Model:m,Rank:Rank(m))).Where(x=>x.Rank<5)
            .OrderBy(x=>x.Rank).ThenBy(x=>x.Model.Label,StringComparer.OrdinalIgnoreCase).Select(x=>x.Model).ToArray();
    }
    private static ClipChoice? ResolveGlobalClip(ModelChoice model,GlobalClipChoice? selected)
    {
        if(selected is null)return null;
        var matches=model.Clips.Where(c=>c.Action.Clip==selected.Clip&&c.Name==selected.Name).Take(2).ToArray();
        return matches.Length==1?matches[0]:null;
    }
    private ClipChoice? SelectedModelClip(ModelChoice model)
    {
        if(IsCutsceneFirst)return SelectedCutsceneClip(model);
        if(!IsAnimationFirst)return Animations.SelectedItem as ClipChoice;
        return Animations.SelectedItem is GlobalClipChoice selected&&globalPage.Contains(selected)?ResolveGlobalClip(model,selected):null;
    }
    private void RefreshAssociatedModels()
    {
        if(updating||!IsAnimationFirst)return;
        var selected=Animations.SelectedItem as GlobalClipChoice;
        var prior=Models.SelectedItem as ModelChoice;
        var associated=selected is not null&&globalPage.Contains(selected)?
            models.Where(m=>ResolveGlobalClip(m,selected) is not null).ToArray():[];
        var filtered=FilterModels(associated);
        bool old=updating;updating=true;
        try
        {
            Models.ItemsSource=filtered;
            // Never automatically choose a performer when multiple model variants are stored.
            Models.SelectedItem=prior is not null&&filtered.Contains(prior)?prior:null;
        }
        finally{updating=old;}
        AssociatedModelCount.Text=selected is null?"":
            $"{associated.Length:N0} stored {(associated.Length==1?"model":"models")}"
            +(filtered.Length!=associated.Length?$" Showing {filtered.Length:N0}.":"");
        UpdateButtons();
    }
}

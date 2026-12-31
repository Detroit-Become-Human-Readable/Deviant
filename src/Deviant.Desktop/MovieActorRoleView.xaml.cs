using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;

namespace Deviant.Desktop;

public partial class MovieActorRoleView : UserControl
{
    public sealed record Row(string RoleName,uint ClipId,long ClipOrdinal,long ScriptOrdinal,int ActionOffset,string RelativeTo,string Character,MovieActorRoleUse Evidence);
    private ArchiveSnapshot? snapshot;private AssetMemoryBudget? budget;private ResourceIdentity? selectedRawClip,scopeClip;
    private CancellationTokenSource? cancellation;private readonly HashSet<Task> active=[];private long generation;private AssetMemoryBudget.Reservation? retained;
    private ICollectionView? view;private Row[] rows=[];private bool updating;private MovieActorRoleIndexReadResult? result;private string scopeStatus="";
    public MovieActorRoleView()=>InitializeComponent();
    public Func<ResourceIdentity,Task>? OpenClipProvider{get;set;}
    public IReadOnlyList<Row> VisibleRows=>bulkMode?[]:view?.Cast<Row>().ToArray()??[];
    public string Filter{get=>RoleFilter.Text;set=>RoleFilter.Text=value;}
    public string StatusText=>RoleStatus.Text;
    internal AssetMemoryBudget? LibraryBudget=>budget;
    internal ArchiveSnapshot? LibrarySnapshot=>snapshot;
    public ResourceIdentity? SelectedClipIdentity=>RoleRows.SelectedItem switch {Row r=>r.Evidence.Clip,BulkRow b=>b.Evidence.Clip,_=>null};
    public bool IsProcessing=>authoredActionActive||itemWindowProcessing||cancellation is not null||active.Any(t=>!t.IsCompleted);
    public void Bind(ArchiveSnapshot? source,AssetMemoryBudget? memory=null)
    {
        Cancel();ClearRows();bulkIndex?.Dispose();bulkIndex=null;ReleaseRegistryRoles();snapshot=source;budget=source is null?null:memory??new AssetMemoryBudget();selectedRawClip=null;scopeClip=null;updating=true;
        try{ScriptOrdinals.Text=Filter="";OtherUses.IsChecked=false;OtherUses.IsEnabled=false;}
        finally{updating=false;}UpdateButtons();RoleStatus.Text=source is null?"Open an archive first.":"Index all cinematic action candidates, select a top-level archive clip, or enter explicit script ordinals. No lookup runs at startup.";
    }
    public void SetSelectedClip(ResourceIdentity? clip){selectedRawClip=clip;UpdateButtons();}
    private void UpdateButtons(){if(IndexAll is not null)IndexAll.IsEnabled=snapshot is not null&&cancellation is null;FindSelected.IsEnabled=snapshot is not null&&selectedRawClip is not null&&cancellation is null;ReadScripts.IsEnabled=snapshot is not null&&cancellation is null;OpenClip.IsEnabled=SelectedClipIdentity is not null&&OpenClipProvider is not null;UpdateStoredItemButton();UpdateRegistryRoleButton();UpdateAuthoredClipButtons();}
    public Task LoadScriptsAsync(IReadOnlyList<long> ordinals,CancellationToken token=default)=>LoadAsync(ordinals,null,token);
    public Task LoadSelectedClipAsync(CancellationToken token=default)=>selectedRawClip is {} clip?LoadAsync(null,clip,token):Task.CompletedTask;
    private async Task LoadAsync(IReadOnlyList<long>? ordinals,ResourceIdentity? clip,CancellationToken token)
    {
        Cancel();ClearRows();var source=snapshot;var memory=budget;if(source is null||memory is null)return;scopeClip=clip;updating=true;
        try{Filter="";OtherUses.IsChecked=false;OtherUses.IsEnabled=clip is not null;if(ordinals is not null)ScriptOrdinals.Text=string.Join(", ",ordinals);}
        finally{updating=false;}
        var own=cancellation=CancellationTokenSource.CreateLinkedTokenSource(token);var current=generation;UpdateButtons();RoleStatus.Text="Reading bounded script-role evidence.";
        var work=Task.Run(async()=>{
            var reader=new MovieActorRoleIndexReader();MovieActorRoleCandidateScope? candidates=null;var scope=ordinals;
            if(clip is not null){candidates=await reader.FindCandidateScriptsAsync(source,[clip],memory,own.Token).ConfigureAwait(false);scope=candidates.EligibleOrdinals;}
            var loaded=await reader.ReadAsync(source,scope??[],memory,own.Token).ConfigureAwait(false);return(loaded,candidates);
        },own.Token);active.Add(work);
        try
        {
            var (loaded,candidates)=await work;own.Token.ThrowIfCancellationRequested();if(current!=generation||!ReferenceEquals(snapshot,source))return;
            var reservation=memory.Reserve(checked(4096+loaded.Index.Uses.Sum(x=>1664L+x.StoredRoleName.Length*2L+(x.StoredRelativeTo?.Length??0)*2L)),"movie script-role rows");
            try
            {
                result=loaded;rows=loaded.Index.Uses.Select(x=>new Row(x.StoredRoleName,x.ClipNativeId,x.Clip.Ordinal,x.Role.Script.Ordinal,x.ActionStart,x.StoredRelativeTo??(x.RelativeToKey==0?"None":"Unresolved"),"Unresolved",x)).ToArray();
                scopeStatus=candidates is null?$"Explicit bounded scope: {loaded.RequestedScripts} scripts.":$"Bounded candidate scope for clip archive {clip!.Ordinal}: {candidates.EligibleOrdinals.Count} of {candidates.TotalCandidates} scripts; {candidates.OversizeCandidates+candidates.LimitExcluded} excluded by availability/limits.";
                if(candidates is not null)ScriptOrdinals.Text=string.Join(", ",candidates.EligibleOrdinals);
                retained=reservation;view=CollectionViewSource.GetDefaultView(rows);RoleRows.ItemsSource=view;Refresh();
            }
            catch{reservation.Dispose();throw;}
        }
        catch(OperationCanceledException){if(current==generation)RoleStatus.Text="Cancelled. No association inferred.";}
        catch(Exception error){if(current==generation)RoleStatus.Text=$"Unknown: {error.Message}";}
        finally{active.Remove(work);if(current==generation){cancellation=null;UpdateButtons();}own.Dispose();}
    }
    private void Refresh()
    {
        if(bulkMode){RefreshBulk();return;}
        if(view is null||result is null)return;var term=Filter.Trim();var selected=RoleRows.SelectedItem as Row;
        bool Match(Row row)=>(scopeClip is null||OtherUses.IsChecked==true||row.Evidence.Clip==scopeClip)&&
            (term.Length==0||row.RoleName.Contains(term,StringComparison.OrdinalIgnoreCase)||row.ClipId.ToString(CultureInfo.InvariantCulture).Contains(term,StringComparison.OrdinalIgnoreCase)||row.ClipOrdinal.ToString(CultureInfo.InvariantCulture).Contains(term,StringComparison.OrdinalIgnoreCase));
        view.Filter=item=>item is Row row&&Match(row);RoleRows.SelectedItem=selected is not null&&Match(selected)?selected:null;
        var n=VisibleRows.Count;RoleStatus.Text=$"{scopeStatus} {n:N0} matching verified script-role actions ({rows.Length:N0} in scope), {result.Diagnostics.Count:N0} unqualified findings. Character model ownership is unresolved."+
            (n==0?" No matching qualified evidence in this bounded scope; usage is unknown, not disproven.":"");UpdateButtons();
    }
    private void ClearRows(){RolePlacement.Clear();ClearBulkPage();rows=[];result=null;view=null;RoleRows.ItemsSource=null;RoleProvenance.Text="";retained?.Dispose();retained=null;}
    public void Cancel(){RolePlacement.Cancel();++generation;if(cancellation is not null){cancellation.Cancel();RoleStatus.Text="Cancelled. No association inferred.";}cancellation=null;UpdateButtons();}
    public async Task WaitForIdleAsync(){foreach(var task in active.ToArray())try{await task;}catch(Exception){}}
    public async Task OpenSelectedClipAsync(){if(bulkMode&&bulkIndex is {} index&&snapshot is {} source)index.EnsureCurrent(source);var clip=SelectedClipIdentity;if(clip is not null&&OpenClipProvider is not null)await OpenClipProvider(clip);}
    private async void FindSelected_Click(object sender,RoutedEventArgs e)=>await LoadSelectedClipAsync();
    private async void ReadScripts_Click(object sender,RoutedEventArgs e)
    {var parts=ScriptOrdinals.Text.Split(',',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries);if(parts.Length==0||parts.Any(s=>!long.TryParse(s,NumberStyles.None,CultureInfo.InvariantCulture,out _))){RoleStatus.Text="Enter comma-separated nonnegative decimal archive ordinals.";return;}await LoadScriptsAsync(parts.Select(s=>long.Parse(s,CultureInfo.InvariantCulture)).ToArray());}
    private void Cancel_Click(object sender,RoutedEventArgs e){CancelAuthoredAction();Cancel();}
    private async void OpenClip_Click(object sender,RoutedEventArgs e){try{await OpenSelectedClipAsync();}catch(Exception error){RoleStatus.Text=error.Message;}}
    private void OtherUses_Changed(object sender,RoutedEventArgs e){if(!updating&&RoleRows is not null)Refresh();}
    private void FilterChanged(object sender,TextChangedEventArgs e){if(!updating&&RoleRows is not null)Refresh();}
    private void RowChanged(object sender,SelectionChangedEventArgs e)
    {
        if(RoleProvenance is null||OpenClip is null)return;
        RolePlacement.Clear();
        if(snapshot is {} source&&budget is {} memory)
        {
            if(RoleRows.SelectedItem is BulkRow bulk&&bulkMode&&bulkIndex is {} index&&pageRows.Any(r=>ReferenceEquals(r,bulk))&&
                CinematicPlacementRequest.From(index.Revision,bulk.Evidence) is {} placement)
                RolePlacement.Select(source,memory,placement,
                    bulk.Evidence.RelativeRole?.Key==placement.Keys.Secondary?bulk.Evidence.RelativeRole.StoredName:null,
                    ()=>ReferenceEquals(snapshot,source)&&ReferenceEquals(bulkIndex,index)&&ReferenceEquals(RoleRows.SelectedItem,bulk));
            else if(RoleRows.SelectedItem is Row scoped&&scoped.Evidence.Placement is {} receipt&&
                result is {} owner&&owner.Index.Revision==receipt.Revision&&rows.Any(r=>ReferenceEquals(r,scoped)))
                RolePlacement.Select(source,memory,receipt,scoped.Evidence.StoredRelativeTo,
                    ()=>ReferenceEquals(snapshot,source)&&ReferenceEquals(result,owner)&&ReferenceEquals(RoleRows.SelectedItem,scoped));
        }
        UpdateStoredItemChoices();if(RoleRows.SelectedItem is BulkRow b){ShowBulkProvenance(b);UpdateButtons();return;}
        if(RoleRows.SelectedItem is not Row r){RoleProvenance.Text="";UpdateButtons();return;}
        var x=r.Evidence;var context=x.NestedTarget.Context;RoleProvenance.Text=$"Script archive {x.Role.Script.Ordinal}, Entity alias key 0x{x.Role.AliasKey:X16}\nAction [{x.ActionStart}, {x.ActionEnd}), SHA-256 {x.ActionSha256}\nExact clip archive {x.Clip.Ordinal}, native type2033:{x.ClipNativeId}\nRelativeTo alias key 0x{x.RelativeToKey:X16}\n"+
            (x.NestedTarget.Key is {} id?$"Alias target ObjectId 0x{id:X16}; Context {context.Status} / {(context.Identifier is {} value?$"0x{value:X16}":"unknown")}\n":"Alias target unresolved.\n")+
            (x.MotionGraphSource is {} graph?$"Auxiliary MotionGraphSource archive {graph.Ordinal} (does not assign every graph clip).\n":"")+"Stored script-role reference only; character model and runtime playback not verified.";UpdateButtons();
    }
}

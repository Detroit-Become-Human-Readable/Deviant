using Deviant.Assets;

namespace Deviant.Browser;

/// <summary>Bounded browse-only projection over already-retained exact list metadata.</summary>
public static class CinematicMixedPreviewCensus
{
    public const int MaximumLists=8192;
    public const long MaximumWork=8_000_000;
    public sealed record Result(IReadOnlyList<CinematicCutsceneEntry> Candidates,int Visited,int Matches)
    {
        public bool Complete=>Visited==Matches;
        public IReadOnlyList<CinematicMixedPreviewGroupPlan> GroupPlans {get;init;}=[];
    }

    public static Result Scan(IReadOnlyList<CinematicCutsceneEntry> entries,CinematicRegistryRoleIndex registry,
        CinematicRigCompatibilityIndex compatibility,AssetMemoryBudget memory,CancellationToken token=default,bool includeGroups=false)=>
        Scan(entries,row=>includeGroups?CinematicMixedPreviewPlanner.BindMixed(row,registry,compatibility):CinematicOverlapCensus.FromRetained(row,registry,compatibility),memory,token,
            eligible:e=>e.Revision==registry.Revision&&e.Revision==compatibility.Revision,includeGroups:includeGroups);

    public static Result Scan(IReadOnlyList<CinematicCutsceneEntry> entries,
        Func<CinematicActionReference,CinematicOverlapCensus.Binding?> bind,AssetMemoryBudget memory,CancellationToken token=default,
        int maximumLists=MaximumLists,long maximumWork=MaximumWork,Func<CinematicCutsceneEntry,bool>? eligible=null,bool includeGroups=false)
    {
        ArgumentNullException.ThrowIfNull(entries);ArgumentNullException.ThrowIfNull(bind);ArgumentNullException.ThrowIfNull(memory);
        if(maximumLists is <1 or >MaximumLists||maximumWork is <1 or >MaximumWork)throw new ArgumentOutOfRangeException(nameof(maximumLists));
        token.ThrowIfCancellationRequested();
        using var scratch=memory.Reserve(8L*1024*1024,"bounded retained mixed actor/item census");
        var hits=new List<CinematicCutsceneEntry>();var groups=new List<CinematicMixedPreviewGroupPlan>();long work=0;int visited=0;
        foreach(var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if(visited==maximumLists||work==maximumWork)break;
            ++work;
            // The real planner categorically refuses these; do not inspect an unbounded
            // malformed list. Other conditions remain entirely in the same planner.
            int n=entry.ExactIndexedAnimations.Count;
            if(!entry.Complete||entry.Activity is null||entry.QualifiedActions is <2 or >CinematicIntervalSweep.MaximumActions||
                n is <2 or >CinematicIntervalSweep.MaximumActions||n!=entry.QualifiedAnimationActions||eligible?.Invoke(entry)==false)
            {visited++;continue;}
            if(n>maximumWork-work)break;
            work+=n;bool hasItem=false;long cost=(long)n*n;
            foreach(var row in entry.ExactIndexedAnimations)
            {
                token.ThrowIfCancellationRequested();
                if(row.StoredItems.Count!=1)continue;
                hasItem=true;var link=row.StoredItems[0];
                // Charge all potential node/track digest comparisons, not only positive rows.
                cost=checked(cost+64L*((long)link.Model.Nodes.Count+link.Tracks.Keys.Count+link.MatchingTrackNodes.Count));
            }
            if(!hasItem){visited++;continue;}
            if(cost>maximumWork-work)break;
            work+=cost;
            if(includeGroups)
            {
                if(CinematicMixedPreviewPlanner.TryPlanGroup(entry,bind,token) is {} group){hits.Add(entry);groups.Add(group);}
            }
            else if(CinematicMixedPreviewPlanner.TryPlan(entry,bind,token) is not null)hits.Add(entry);
            visited++;
        }
        return new(hits.ToArray(),visited,entries.Count){GroupPlans=groups.ToArray()};
    }
}

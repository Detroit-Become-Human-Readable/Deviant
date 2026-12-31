using Deviant.Assets;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>One exact retained character occurrence and one uniquely declared stored object occurrence
/// on a common half-open clock. Not an opened model, pose, attachment or runtime placement.</summary>
public sealed record CinematicMixedPreviewPlan(CinematicCutsceneEntry Entry,CinematicCutsceneActionClock Actor,
    CinematicOverlapCensus.Binding ActorBinding,CinematicCutsceneActionClock Item,CinematicStoredItemLink ItemLink,
    double Start,double End)
{
    public bool Contains(double timelineSeconds)=>double.IsFinite(timelineSeconds)&&Start<=timelineSeconds&&timelineSeconds<End;
}

/// <summary>Pure bounded conservative candidate discovery. Payload and actual direct animation/rig
/// profile must be independently revalidated before admitting either isolated preview tile.</summary>
public static class CinematicMixedPreviewPlanner
{
    public const int MaximumItemCandidateNodes=65536;
    public static CinematicMixedPreviewPlan? TryPlan(CinematicCutsceneEntry entry,CinematicRegistryRoleIndex registry,
        CinematicRigCompatibilityIndex compatibility,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(entry.Revision!=registry.Revision||entry.Revision!=compatibility.Revision)return null;
        return TryPlan(entry,row=>CinematicOverlapCensus.FromRetained(row,registry,compatibility),token);
    }

    public static CinematicMixedPreviewPlan? TryPlan(CinematicCutsceneEntry entry,
        Func<CinematicActionReference,CinematicOverlapCensus.Binding?> bind,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(entry);ArgumentNullException.ThrowIfNull(bind);token.ThrowIfCancellationRequested();
        if(!entry.Complete||entry.DeclaredActions!=entry.QualifiedActions||
            entry.QualifiedActions is <2 or >CinematicIntervalSweep.MaximumActions||
            entry.QualifiedAnimationActions is <2||entry.QualifiedAnimationActions>entry.QualifiedActions||
            entry.ExactIndexedAnimations.Count!=entry.QualifiedAnimationActions||
            entry.Activity is not {} activity||entry.SingleRoleOverlapActivity is not null||
            activity.Actions.Count!=entry.QualifiedAnimationActions||
            !Top(entry.Script,entry.Revision)||!Digest(entry.ScriptSha256)||!Digest(entry.TrailerSha256)||!Digest(entry.ListSha256)||
            entry.ListStart<0||entry.ListEnd<=entry.ListStart||entry.ListEnd>entry.TrailerStart||
            !double.IsFinite(activity.Start)||!double.IsFinite(activity.End)||activity.Start<0||activity.End<=activity.Start)return null;

        var indices=new HashSet<int>();var offsets=new HashSet<int>();
        var actorCandidates=new Dictionary<int,(CinematicCutsceneActionClock Clock,CinematicOverlapCensus.Binding Binding)>();
        var itemCandidates=new Dictionary<int,(CinematicCutsceneActionClock Clock,CinematicStoredItemLink Link)>();
        var all=new List<CinematicIntervalSweep.Action>();int inspectedItemNodes=0;
        foreach(var clock in activity.Actions)
        {
            token.ThrowIfCancellationRequested();
            // A complete retained action census cannot silently drop unclear or malformed clocks.
            if(clock.ActionIndex<0||clock.ActionIndex>=entry.QualifiedActions||!indices.Add(clock.ActionIndex)||
                clock.RoleKey==0||clock.Start is not double start||clock.End is not double end||
                !double.IsFinite(start)||!double.IsFinite(end)||start<activity.Start||end<start||end>activity.End||
                clock.ExactRow is not {} row||!offsets.Add(row.ActionStart)||
                row.Script!=entry.Script||row.ScriptSha256!=entry.ScriptSha256||row.TrailerStart!=entry.TrailerStart||
                row.TrailerSha256!=entry.TrailerSha256||!Digest(row.ActionSha256)||row.ActionStart<entry.ListStart||
                row.ActionEnd<=row.ActionStart||row.ActionEnd>entry.ListEnd||row.Keys.Primary!=clock.RoleKey||
                !entry.ExactIndexedAnimations.Any(r=>ReferenceEquals(r,row)))return null;
            all.Add(new(clock.ActionIndex,clock.RoleKey,start,end));

            if(end<=start||!clock.DirectSegmentCandidate||clock.OverlapProfile!=CinematicOverlapCensus.Profile.Candidate||
                row.Keys.ParentEntity!=0||row.AuxiliaryGraph is not null||row.RawClip.Type!=2033||row.RawClip.Id==0||
                row.Clip is not {} clip||!Top(clip,entry.Revision)||row.ClipFrame is not{Qualified:true,AnimationVersion:14}||
                row.PrimaryRoleStatus!=MovieAliasResolutionStatus.Unique||row.PrimaryRole?.Key!=clock.RoleKey)continue;

            var binding=bind(row);
            bool actor=binding is {StrictAnchor:true,ObjectGuid:not 0}&&ValidActorBinding(binding,entry.Revision);
            bool item=false;
            if(row.StoredItems.Count==1)
            {
                var link=row.StoredItems[0];
                if(link.Model.Nodes.Count>MaximumItemCandidateNodes-inspectedItemNodes)return null;
                inspectedItemNodes+=link.Model.Nodes.Count;
                item=ValidItem(link,row,entry.Revision,token);
            }
            // Do not guess which model/source profile a role should use.
            if(actor&&item)return null;
            if(actor)actorCandidates.Add(clock.ActionIndex,(clock,binding!));
            if(item)itemCandidates.Add(clock.ActionIndex,(clock,row.StoredItems[0]));
        }
        int previousEnd=entry.ListStart;
        foreach(var row in entry.ExactIndexedAnimations.OrderBy(r=>r.ActionStart))
        {
            token.ThrowIfCancellationRequested();
            if(row.ActionStart<previousEnd)return null;
            previousEnd=row.ActionEnd;
        }
        // Unique selected role identities, even if each role has multiple exact occurrences.
        // Other stored roles remain outside this two-source preview.
        if(actorCandidates.Count==0||itemCandidates.Count==0||
            actorCandidates.Values.Select(a=>(a.Clock.RoleKey,a.Binding)).Distinct().Count()!=1||
            itemCandidates.Values.Select(a=>(a.Clock.RoleKey,a.Link.Target,a.Link.Model.Catalog,a.Link.Model.Container,a.Link.Model.CatalogSha256)).Distinct().Count()!=1)
            return null;
        var uniqueActor=actorCandidates.Values.First();var uniqueItem=itemCandidates.Values.First();
        if(uniqueActor.Clock.RoleKey==uniqueItem.Clock.RoleKey||uniqueActor.Binding.ObjectGuid==uniqueItem.Link.Target.ObjectGuid||
            uniqueActor.Binding.Catalog==uniqueItem.Link.Model.Catalog||uniqueActor.Binding.Container==uniqueItem.Link.Model.Container)
            return null;

        try
        {
            var intervals=CinematicIntervalSweep.Plan(all,activity.Start,activity.End,token);
            CinematicMixedPreviewPlan? result=null;
            foreach(var interval in intervals)
            {
                token.ThrowIfCancellationRequested();
                if(interval.UnknownRoleActive||
                    !interval.UniqueActions.TryGetValue(uniqueActor.Clock.RoleKey,out int actorIndex)||
                    !interval.UniqueActions.TryGetValue(uniqueItem.Clock.RoleKey,out int itemIndex)||
                    !actorCandidates.TryGetValue(actorIndex,out var actorCandidate)||!itemCandidates.TryGetValue(itemIndex,out var itemCandidate))
                {if(result is not null)break;continue;}
                // First contiguous exact occurrence pair only. Unrelated role boundaries
                // may split the same take but never bridge a gap/occurrence change.
                if(result is not null)
                {
                    if(result.End!=interval.Start||result.Actor.ActionIndex!=actorIndex||result.Item.ActionIndex!=itemIndex)break;
                    result=result with{End=interval.End};
                }
                else result=new(entry,actorCandidate.Clock,actorCandidate.Binding,itemCandidate.Clock,itemCandidate.Link,interval.Start,interval.End);
            }
            return result;
        }
        catch(InvalidDataException){return null;}
    }

    private static bool Top(ResourceIdentity identity,SourceRevision revision)=>
        identity.IndexContentId==revision.IndexContentId&&identity.Ordinal>=0&&identity.MemberPath is null;
    private static bool Member(ResourceIdentity identity,ResourceIdentity container)=>
        identity.IndexContentId==container.IndexContentId&&identity.Ordinal==container.Ordinal&&!string.IsNullOrWhiteSpace(identity.MemberPath);
    private static bool Digest(string? value)=>value is {Length:64}&&value.All(Uri.IsHexDigit);
    private static bool ValidActorBinding(CinematicOverlapCensus.Binding binding,SourceRevision revision)=>
        Top(binding.Catalog,revision)&&Top(binding.Container,revision)&&binding.Catalog!=binding.Container&&
        Member(binding.Skeleton,binding.Container)&&Member(binding.NodeArray,binding.Container)&&binding.Skeleton!=binding.NodeArray;

    private static bool ValidItem(CinematicStoredItemLink link,CinematicActionReference row,SourceRevision revision,CancellationToken token)
    {
        var target=link.Target;var model=link.Model;var tracks=link.Tracks;
        if(target.Kind is not (MovieStoredObjectTargetKind.Direct or MovieStoredObjectTargetKind.Fallback)||target.AliasKey!=row.Keys.Primary||target.ObjectGuid==0||
            target.CatalogId==0||target.ObjectGuidOffset<0||target.AliasTargetOffset<0||target.CatalogTypeOffset<0||target.CatalogIdOffset<0||
            target.Context.ValueOffset is not >=0||
            !(target.Context is {Status:MovieAliasTargetContextStatus.Numeric,Identifier:0}||
              target.Context is {Status:MovieAliasTargetContextStatus.Text,Identifier:0,StoredText:""})||
            !NativeRigidItemAnimationSession.CanAttempt(link)||!Digest(model.CatalogSha256)||!Digest(tracks.ClipSha256)||
            !Top(model.Catalog,revision)||model.Container is not {} container||!Top(container,revision)||model.Catalog==container||
            model.CatalogEntry is not >=0||model.NodeCount!=model.Nodes.Count||model.Nodes.Count is <2 or >4096||
            tracks.TrackCount!=tracks.Keys.Count||tracks.Keys.Count is <2 or >4096||
            tracks.Keys.Distinct().Count()!=tracks.Keys.Count||model.Nodes.Select(n=>n.Identity).Distinct().Count()!=model.Nodes.Count)
            return false;
        var nodesByKey=new Dictionary<uint,CinematicStoredNode?>();
        foreach(var node in model.Nodes)
        {
            token.ThrowIfCancellationRequested();
            if(!Member(node.Identity,container)||!Digest(node.Sha256))return false;
            if(node.Word172!=0&&node.Word172==node.Word176&&!nodesByKey.TryAdd(node.Word172,node))nodesByKey[node.Word172]=null;
        }
        var matched=new HashSet<CinematicStoredNode>(link.MatchingTrackNodes,ReferenceEqualityComparer.Instance);
        if(matched.Count!=link.MatchingTrackNodes.Count)return false;
        foreach(uint key in tracks.Keys.Where(k=>k!=0))
        {
            token.ThrowIfCancellationRequested();
            if(!nodesByKey.TryGetValue(key,out var node)||node is null||!matched.Remove(node))return false;
        }
        if(matched.Count!=0)return false;
        return true;
    }
}
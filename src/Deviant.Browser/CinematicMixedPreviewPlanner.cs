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


public sealed record CinematicMixedItemPlan(CinematicCutsceneActionClock Item,CinematicStoredItemLink ItemLink);
public sealed record CinematicMixedActorPlan(CinematicCutsceneActionClock Clock,CinematicOverlapCensus.Binding Binding)
{
    // Empty for ordinary characters. These intervals are always half-open.
    public IReadOnlyList<CinematicCutsceneActionClock> MaskActions {get;init;}=[];
    public CinematicCutsceneActionClock? ActiveMask(double at)
    {
        CinematicCutsceneActionClock? active=null;
        foreach(var mask in MaskActions)
        {
            if(!(mask.Start<=at&&at<mask.End))continue;
            if(active!=null)throw new InvalidDataException("Competing mask actions.");
            active=mask;
        }
        return active;
    }
}
/// <summary>One or two retained characters and the exact selected set of independently declared rigid items.
/// Common half-open clock only; no placement or runtime attachment claim.</summary>
public sealed record CinematicMixedPreviewGroupPlan(CinematicCutsceneEntry Entry,CinematicCutsceneActionClock Actor,
    CinematicOverlapCensus.Binding ActorBinding,IReadOnlyList<CinematicMixedItemPlan> Items,double Start,double End)
{
    public CinematicMixedActorPlan? SecondActor {get;init;}
    // Whether the optional view may verify both raw roots. A shared clock alone
    // never grants spatial admission and entity-relative pairs remain separate.
    public bool AbsoluteCandidate=>(SecondActor==null||SecondActor.MaskActions.Count>0)&&Items is [{ItemLink.Tracks.OwnerOnly:true} item]&&
        Actor.ExactRow is {OwnerTiming:{Absolute:true} timing,Keys:{Secondary:0,ParentEntity:0}} actor&&
        item.Item.ExactRow is {Keys:{Secondary:0,ParentEntity:0}} prop&&prop.OwnerTiming==timing&&
        CinematicMixedPreviewPlanner.CompatibleReferences(actor,prop,true);
    public bool TimingOnly=>!AbsoluteCandidate&&Items.Any(i=>i.ItemLink.Tracks?.OwnerOnly==true);
    public int ActorCount=>SecondActor==null?1:2;
    public IReadOnlyList<string> OmittedRoles {get;init;}=[];
    public string CoverageLabel=>OmittedRoles.Count==0?"":$"Partial roles · {ActorCount+Items.Count} of {ActorCount+Items.Count+OmittedRoles.Count}";
    public bool Contains(double timelineSeconds)=>double.IsFinite(timelineSeconds)&&Start<=timelineSeconds&&timelineSeconds<End;
}
/// <summary>Pure bounded conservative candidate discovery. Payload and actual direct animation/rig
/// profile must be independently revalidated before admitting either isolated preview tile.</summary>
public static partial class CinematicMixedPreviewPlanner
{
    public const int MaximumItemCandidateNodes=65536;

    public const int MaximumGroupItems=3;

    public static CinematicMixedPreviewGroupPlan? TryPlanGroup(CinematicCutsceneEntry entry,CinematicRegistryRoleIndex registry,
        CinematicRigCompatibilityIndex compatibility,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(entry.Revision!=registry.Revision||entry.Revision!=compatibility.Revision)return null;
        return TryPlanGroup(entry,row=>BindMixed(row,registry,compatibility),token);
    }

    internal static CinematicOverlapCensus.Binding? BindMixed(CinematicActionReference row,
        CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility)
    {
        if(row.LocalCharacter==null)return CinematicOverlapCensus.FromRetained(row,registry,compatibility);
        var role=registry.ForMixedAction(row);var match=compatibility.ForMixedAction(row,registry);
        if(role?.LocalCharacter is not {} actor||match==null||!AuthoredCinematicClipRequest.CanAttempt(role,match)||
            role.Model!.Catalog!=match.Pair.Catalog||role.Model.Container!=match.Pair.Container||row.Clip!=match.Pair.Clip)
            return null;
        return new(actor.ObjectGuid,match.Pair.Catalog,match.Pair.Container,match.SkeletonIdentity!,match.NodeArrayIdentity!,true);
    }

    public static CinematicMixedPreviewGroupPlan? TryPlanGroup(CinematicCutsceneEntry entry,
        Func<CinematicActionReference,CinematicOverlapCensus.Binding?> bind,CancellationToken token=default)=>
        PlanGroup(entry,bind,MaximumGroupItems,token);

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
        var group=PlanGroup(entry,bind,1,token);
        return group is null?null:new(group.Entry,group.Actor,group.ActorBinding,group.Items[0].Item,
            group.Items[0].ItemLink,group.Start,group.End);
    }

    private static CinematicMixedPreviewGroupPlan? PlanGroup(CinematicCutsceneEntry entry,
        Func<CinematicActionReference,CinematicOverlapCensus.Binding?> bind,int maximumItems,CancellationToken token)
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

        CinematicMixedActorPlan? secondActor=null;
        if(maximumItems==MaximumGroupItems&&entry.ExactIndexedAnimations.Any(r=>r.StoredItems.Any(i=>i.Tracks.OwnerOnly)))
            return OwnerGroup(entry,bind,token);
        var omitted=new List<string>();
        if(entry.ExactIndexedAnimations.Any(r=>r.LocalCharacter!=null))
        {
            // A second actor is only eligible within a fully checked local take.
            // Action order is for display and never assigns props to a character.
            if(maximumItems!=MaximumGroupItems||actorCandidates.Count is <1 or >2||activity.Actions.Count>MovieAddressEvidenceReader.MaximumLocalRoles||
                activity.Actions.Select(a=>a.RoleKey).Distinct().Count()!=activity.Actions.Count)return null;
            var first=actorCandidates.Values.MinBy(v=>v.Clock.ActionIndex);
            if(first.Clock.ExactRow?.LocalCharacter is not {} anchor||anchor.AddressAlias==0||
                first.Clock.ExactRow.RelativeRole is not {} addressAlias)return null;
            if(anchor.Address is not {ObjectGuid:>0,LiteralTransformOnly:true,Position.W.Value:1,Scale:{X:null,Y:null,Z:null,W:null}}||
                addressAlias.Key!=anchor.AddressAlias)return null;
            var ids=new HashSet<ulong>{anchor.Address.ObjectGuid};
            var catalogSources=new Dictionary<ResourceIdentity,CinematicStoredCatalogSource>();
            foreach(var clock in activity.Actions.OrderBy(c=>c.ActionIndex))
            {
                token.ThrowIfCancellationRequested();
                var row=clock.ExactRow!;
                if(clock.Start!=first.Clock.Start||clock.End!=first.Clock.End||row.Keys.ParentEntity!=0||
                    row.RawClip.Type!=2033||row.RawClip.Id==0||row.Clip is not {} exactClip||!Top(exactClip,entry.Revision)||
                    row.ClipFrame is not {Qualified:true,AnimationVersion:14}||
                    row.PrimaryRoleStatus!=MovieAliasResolutionStatus.Unique||row.PrimaryRole?.Key!=clock.RoleKey||
                    row.Keys.Secondary!=anchor.AddressAlias||row.RelativeRole!=addressAlias||
                    !clock.DirectSegmentCandidate||clock.OverlapProfile!=CinematicOverlapCensus.Profile.Candidate||
                    row.AuxiliaryGraph!=null||!row.PlainStoredOffset)return null;
                if(row.LocalCharacter is {} actor)
                {
                    if(actor.Address!=anchor.Address||actor.AddressAlias!=anchor.AddressAlias||actor.AliasKey!=clock.RoleKey||
                        actor.GuidExtent.Container!=entry.Script||!ids.Add(actor.ObjectGuid)||row.StoredItems.Count!=0||
                        !actorCandidates.TryGetValue(clock.ActionIndex,out var candidate)||candidate.Binding.ObjectGuid!=actor.ObjectGuid)
                        return null;
                    if(clock.ActionIndex!=first.Clock.ActionIndex)
                        secondActor=new(clock,candidate.Binding);
                    continue;
                }
                if(row.StoredItems.Count!=1||row.StoredItems[0] is not {Target.Kind:MovieStoredObjectTargetKind.Fallback} item||
                    !ids.Add(item.Target.ObjectGuid))return null;
                if(!catalogSources.TryAdd(item.Model.Catalog,item.Model)&&
                    !ReferenceEquals(catalogSources[item.Model.Catalog],item.Model))return null;
                if(itemCandidates.ContainsKey(clock.ActionIndex))continue;
                // Omit only an independently diagnosed missing node key. Never fall back
                // around an ambiguous binding, foreign source, invalid timing or uncertain scope.
                if(!ValidItemMetadata(item,row,entry.Revision)||item.MatchingTrackNodes.Count!=0||
                    item.Model.Nodes.Any(n=>!Member(n.Identity,item.Model.Container!)||!Digest(n.Sha256)))return null;
                var catalogKeys=item.Model.Nodes.GroupBy(n=>n.Word172).ToDictionary(g=>g.Key,g=>g.ToArray());
                var otherWords=item.Model.Nodes.Select(n=>n.Word176).ToHashSet();
                uint missing=0;
                foreach(uint key in item.Tracks.Keys.Where(k=>k!=0))
                {
                    if(!catalogKeys.TryGetValue(key,out var matches))
                    {
                        if(missing!=0||otherWords.Contains(key))return null;
                        missing=key;
                    }
                    else if(matches.Length!=1||matches[0].Word176!=key)return null;
                }
                if(missing==0)return null;
                string name=item.Target.StoredObjectLabel;
                if(name.Length>64||name.Any(char.IsControl))name=$"Item at action {clock.ActionIndex+1}";
                omitted.Add($"{name} (unmatched key 0x{missing:X8})");
            }
            if(omitted.Count>3)return null; // Bound retained omission text per browse hit.
            if(secondActor!=null)actorCandidates.Remove(secondActor.Clock.ActionIndex);
        }
        // The opt-in group path retains every distinct qualified item role.
        // A shared mesh/catalog is not a shared performer: each declaration
        // must have a separate object GUID and a consistent source proof.
        if(actorCandidates.Count==0||itemCandidates.Count==0||
            actorCandidates.Values.Select(a=>(a.Clock.RoleKey,a.Binding)).Distinct().Count()!=1)return null;
        var byRole=itemCandidates.Values.GroupBy(a=>a.Clock.RoleKey).ToArray();
        if(byRole.Length<1||byRole.Length>maximumItems||
            byRole.Any(g=>g.Select(a=>(a.Link.Target,a.Link.Model.Catalog,a.Link.Model.Container,a.Link.Model.CatalogSha256)).Distinct().Count()!=1))
            return null;
        var uniqueActor=actorCandidates.Values.First();
        var uniqueItems=byRole.Select(g=>g.OrderBy(a=>a.Clock.ActionIndex).First()).OrderBy(a=>a.Clock.ActionIndex).ToArray();
        if(uniqueItems.Select(a=>a.Link.Target.ObjectGuid).Distinct().Count()!=uniqueItems.Length||
            uniqueItems.Any(a=>a.Clock.RoleKey==uniqueActor.Clock.RoleKey||
                a.Link.Target.ObjectGuid==uniqueActor.Binding.ObjectGuid||a.Link.Model.Catalog==uniqueActor.Binding.Catalog||
                a.Link.Model.Container==uniqueActor.Binding.Container||
                secondActor!=null&&(a.Link.Model.Container==secondActor.Binding.Container||
                    a.Link.Model.Catalog==secondActor.Binding.Catalog)))return null;
        foreach(var sameCatalog in uniqueItems.GroupBy(a=>a.Link.Model.Catalog))
            if(sameCatalog.Select(a=>(a.Link.Model.Container,a.Link.Model.CatalogSha256)).Distinct().Count()!=1)return null;
        foreach(var sameContainer in uniqueItems.GroupBy(a=>a.Link.Model.Container))
        {
            token.ThrowIfCancellationRequested();
            var retained=sameContainer.First().Link.Model.Nodes.OrderBy(n=>n.Identity.Key,StringComparer.Ordinal);
            foreach(var item in sameContainer.Skip(1))
                if(!retained.SequenceEqual(item.Link.Model.Nodes.OrderBy(n=>n.Identity.Key,StringComparer.Ordinal)))return null;
        }

        try
        {
            var intervals=CinematicIntervalSweep.Plan(all,activity.Start,activity.End,token);
            CinematicMixedPreviewGroupPlan? result=null;
            foreach(var interval in intervals)
            {
                token.ThrowIfCancellationRequested();
                if(interval.UnknownRoleActive||
                    !interval.UniqueActions.TryGetValue(uniqueActor.Clock.RoleKey,out int actorIndex)||
                    !actorCandidates.TryGetValue(actorIndex,out var actorCandidate))
                {if(result is not null)break;continue;}
                if(secondActor!=null&&interval.UniqueActions.GetValueOrDefault(secondActor.Clock.RoleKey,-1)!=secondActor.Clock.ActionIndex)
                    return null;
                var selected=new List<CinematicMixedItemPlan>(uniqueItems.Length);
                foreach(var item in uniqueItems)
                {
                    if(!interval.UniqueActions.TryGetValue(item.Clock.RoleKey,out int itemIndex)||
                        !itemCandidates.TryGetValue(itemIndex,out var candidate))break;
                    selected.Add(new(candidate.Clock,candidate.Link));
                }
                // Admit the whole role set or nothing. No first-role fallback;
                // unrelated boundaries may split but never bridge a gap/change.
                if(selected.Count!=uniqueItems.Length){if(result is not null)break;continue;}
                selected.Sort((a,b)=>a.Item.ActionIndex.CompareTo(b.Item.ActionIndex));
                if(result is not null)
                {
                    if(result.End!=interval.Start||result.Actor.ActionIndex!=actorIndex||
                        !result.Items.Select(i=>i.Item.ActionIndex).SequenceEqual(selected.Select(i=>i.Item.ActionIndex)))break;
                    result=result with{End=interval.End};
                }
                else result=new(entry,actorCandidate.Clock,actorCandidate.Binding,selected.AsReadOnly(),interval.Start,interval.End){SecondActor=secondActor};
            }
            return result==null||omitted.Count==0?result:result with{OmittedRoles=omitted.AsReadOnly()};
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

    private static bool ValidItemMetadata(CinematicStoredItemLink link,CinematicActionReference row,SourceRevision revision,bool allowOwner=false)
    {
        var target=link.Target;var model=link.Model;var tracks=link.Tracks;
        if(target.Kind is not (MovieStoredObjectTargetKind.Direct or MovieStoredObjectTargetKind.Fallback)||target.AliasKey!=row.Keys.Primary||target.ObjectGuid==0||
            target.CatalogId==0||target.ObjectGuidOffset<0||target.AliasTargetOffset<0||target.CatalogTypeOffset<0||target.CatalogIdOffset<0||
            target.Context.ValueOffset is not >=0||
            !(target.Context is {Status:MovieAliasTargetContextStatus.Numeric,Identifier:0}||
              target.Context is {Status:MovieAliasTargetContextStatus.Text,Identifier:0,StoredText:""})||
            model is not {MetadataQualified:true,SkeletonCount:0,NodeArrayCount:0,MeshDataCount:>0}||
            !tracks.Keys.Contains(0u)||!Digest(model.CatalogSha256)||!Digest(tracks.ClipSha256)||
            !Top(model.Catalog,revision)||model.Container is not {} container||!Top(container,revision)||model.Catalog==container||
            model.CatalogEntry is not >=0||model.NodeCount!=model.Nodes.Count||model.Nodes.Count is <2 or >4096||
            tracks.TrackCount!=tracks.Keys.Count||tracks.Keys.Count<(allowOwner?1:2)||tracks.Keys.Count>4096||
            tracks.Keys.Distinct().Count()!=tracks.Keys.Count||model.Nodes.Select(n=>n.Identity).Distinct().Count()!=model.Nodes.Count)
            return false;
        return true;
    }

    private static bool ValidItem(CinematicStoredItemLink link,CinematicActionReference row,SourceRevision revision,CancellationToken token)
    {
        if(!ValidItemMetadata(link,row,revision)||!NativeRigidItemAnimationSession.CanAttempt(link))return false;
        var model=link.Model;var tracks=link.Tracks;var container=model.Container!;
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

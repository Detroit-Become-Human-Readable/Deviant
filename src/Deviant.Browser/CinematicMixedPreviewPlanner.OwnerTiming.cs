using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>Equal authored clocks are evidence for separate playback only.
/// They never establish item ownership, attachment or a common transform.</summary>
public sealed record CinematicOwnerTiming(bool Absolute,AuthoredCinematicSegmentSpec Segment)
{
    public static CinematicOwnerTiming? From(MovieTimelineAction action)
    {
        if(action.StoredAliasKeys is not {Primary:>0,ParentEntity:0} keys||
            action.AnimationPlaybackProfile is not {MetadataQualified:true,BodyRetarget:1,Mirror:0,AnimMask:0,SecondaryMaskRaw:0,
                HasStoredTransition:false,HasGraphReference:false,HasAdditiveReference:false,EnableBlendMask:0,
                BlendToMotionGraph:0,ResetToStartAtEnd:0,DisableEyes:0,AttachAtStart:0,DetachAtStart:0,AttachAtEnd:0,DetachAtEnd:0,
                LayerName.ByteLength:0,LayerPriority:-1,BlendMaskName.ByteLength:0,UnknownScalarBits:0x3f800000,
                RefPoseFractionBits:0,RawMpaaFlag1:1,RawMpaaFlag2:1} profile||
            AuthoredCinematicSegmentSpec.FromAction(action) is not
                {Clock.LocalOffsetSeconds:0,Animation:{Speed:1,Loops:1}} spec)return null;
        // The pinned executor returns absolute roots before composing a reference.
        // An optional absolute projection still needs a new script, rig, frame and mesh proof.
        if(profile.Absolute==1)return keys.Secondary==0&&profile.UseAnimOffset==1?new(true,spec):null;
        return keys.Secondary!=0?new(false,spec):null;
    }
}

public static partial class CinematicMixedPreviewPlanner
{
    // The outer planner already checked the complete list/action membership,
    // finite bounds, role keys and source digests. Never promote this to a legacy
    // pair: only the group consumer validates each spatial profile separately.
    private static CinematicMixedPreviewGroupPlan? OwnerGroup(CinematicCutsceneEntry entry,
        Func<CinematicActionReference,CinematicOverlapCensus.Binding?> bind,CancellationToken token)
    {
        var clocks=entry.Activity!.Actions;
        var owners=clocks.Where(c=>c.ExactRow!.StoredItems.Count!=0).Take(2).ToArray();
        if(owners.Length!=1||!Qualified(owners[0])||owners[0].ExactRow is not
            {StoredItems:[{Tracks.OwnerOnly:true} item],OwnerTiming:{} timing} prop||
            !ValidItemMetadata(item,prop,entry.Revision,allowOwner:true)||!NativeRigidItemAnimationSession.CanAttempt(item)||
            item.Model.Nodes.Any(n=>!Member(n.Identity,item.Model.Container!)||!Digest(n.Sha256))||
            bind(prop)!=null)return null;
        var owner=owners[0];
        var active=clocks.Where(c=>c.Start<owner.End&&owner.Start<c.End).ToLookup(c=>c.RoleKey);
        if(active[owner.RoleKey].Count()!=1)return null;
        CinematicMixedActorPlan? actor=null;
        foreach(var clock in clocks)
        {
            token.ThrowIfCancellationRequested();
            if(clock.RoleKey==owner.RoleKey||!Qualified(clock)||clock.ExactRow is not {} row||
                row.OwnerTiming!=timing||row.Clip==prop.Clip||active[clock.RoleKey].Count()!=1||
                !CompatibleReferences(row,prop,timing.Absolute)||
                bind(row) is not {StrictAnchor:true,ObjectGuid:>0} binding||!ValidActorBinding(binding,entry.Revision)||
                binding.ObjectGuid==item.Target.ObjectGuid||binding.Catalog==item.Model.Catalog||
                binding.Container==item.Model.Container||row.PrimaryRole!.NestedKey.Key!=binding.ObjectGuid)continue;
            if(actor!=null)return null;
            actor=new(clock,binding);
        }
        if(actor==null)return null;
        var omitted=new List<string>();
        foreach(var role in active)
        {
            if(role.Key==actor.Clock.RoleKey||role.Key==owner.RoleKey)continue;
            if(omitted.Count==3)return null;
            var label=role.First().ExactRow!.RoleName;
            if(label.Length>64||label.Any(char.IsControl))label="Additional role";
            omitted.Add(label+(role.Count()>1?" (overlapping actions)":" (outside the verified pair)"));
        }
        return new(entry,actor.Clock,actor.Binding,Array.AsReadOnly(new[]{new CinematicMixedItemPlan(owner,item)}),
            owner.Start!.Value,owner.End!.Value){OmittedRoles=omitted.AsReadOnly()};

        bool Qualified(CinematicCutsceneActionClock c)=>c is {DirectSegmentCandidate:true,ExactRow:
            {OwnerTiming:{} t,Keys.ParentEntity:0,AuxiliaryGraph:null,RawClip:{Type:2033,Id:>0},
            Clip:{} clip,ClipFrame:{Qualified:true,AnimationVersion:14},PrimaryRoleStatus:MovieAliasResolutionStatus.Unique,
            PrimaryRole:{} role}}&&role.Key==c.RoleKey&&Top(clip,entry.Revision)&&c.End>c.Start&&
            c.Start==t.Segment.Clock.StartSeconds&&c.End==t.Segment.Clock.EndSeconds&&
            c.OverlapProfile==(t.Absolute?CinematicOverlapCensus.Profile.Unsupported:CinematicOverlapCensus.Profile.Candidate);
    }

    internal static bool CompatibleReferences(CinematicActionReference actor,CinematicActionReference prop,bool absolute)
    {
        if(actor.PrimaryRole?.NestedKey is not {Status:MovieAliasNestedKeyStatus.Unique,Key:>0,ValueOffset:not null,
            Context:{Identifier:0,ValueOffset:not null} context}||
            context is not ({Status:MovieAliasTargetContextStatus.Numeric} or {Status:MovieAliasTargetContextStatus.Text,StoredText:""}))
            return false;
        return absolute?actor.Keys.Secondary==0&&prop.Keys.Secondary==0&&actor.RelativeRole==null&&prop.RelativeRole==null:
            prop.Keys.Secondary==actor.Keys.Primary&&prop.RelativeRole==actor.PrimaryRole&&
            actor.Keys.Secondary!=0&&actor.RelativeRole?.Key==actor.Keys.Secondary&&
            actor.Keys.Secondary!=actor.Keys.Primary&&actor.Keys.Secondary!=prop.Keys.Primary;
    }
}

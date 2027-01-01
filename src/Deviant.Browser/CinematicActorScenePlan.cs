using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>One exact actor and one scene occurrence. No standalone item, substitutes or combined layers.</summary>
public sealed class CinematicActorScenePlan
{
    public CinematicCutsceneEntry Entry {get;}
    public CinematicCutsceneActionClock Actor {get;}
    public CinematicCutsceneActionClock SceneObject {get;}
    public double Start=>Actor.Start!.Value;
    public double End=>Actor.End!.Value;
    public bool Contains(double timestamp)=>double.IsFinite(timestamp)&&timestamp>=Start&&timestamp<End;

    private CinematicActorScenePlan(CinematicCutsceneEntry entry,CinematicCutsceneActionClock actor,CinematicCutsceneActionClock scene)
    {Entry=entry;Actor=actor;SceneObject=scene;}

    /// <summary>Metadata candidate only. Does not authorize loading foreign records or imply scene playback.</summary>
    public static CinematicActorScenePlan? TryPlan(CinematicCutsceneEntry entry,CinematicRegistryRoleIndex registry,
        CinematicRigCompatibilityIndex compatibility)
    {
        if(entry.Revision!=registry.Revision||entry.Revision!=compatibility.Revision||!entry.Complete||
           entry.QualifiedActions!=entry.DeclaredActions||entry.QualifiedAnimationActions!=2||
           entry.ExactIndexedAnimations.Count!=2||entry.Activity?.Actions is not [var first,var second]||
           first.ActionIndex==second.ActionIndex||first.RoleKey==second.RoleKey||
           first.Start!=second.Start||first.End!=second.End||!Exact(first)||!Exact(second))return null;

        CinematicCutsceneActionClock? actor=null,scene=null;
        foreach(var clock in entry.Activity.Actions)
        {
            var r=clock.ExactRow!;
            var role=registry.ForAction(r);
            if(role is not {Status:GameObjectRegistryStatus.Unique,ObjectGuid:>0}||role.ObjectGuid!=r.PrimaryRole!.NestedKey.Key)return null;
            bool candidate=AuthoredCinematicClipRequest.CanAttempt(role,compatibility.ForAction(r,registry));
            bool environment=EnvironmentRolePreview.CanInspect(r,registry);
            if(candidate==environment)return null;
            if(candidate)actor=clock;
            else scene=clock;
        }
        if(actor?.ExactRow is not {} a||scene?.ExactRow is not {} b||a.Clip==b.Clip||
           a.PrimaryRole!.NestedKey.Key==b.PrimaryRole!.NestedKey.Key||b.Keys.Secondary!=0||
           a.Keys.Secondary==0||a.Keys.Secondary==a.Keys.Primary)return null;
        return new(entry,actor.Value,scene.Value);

        bool Exact(CinematicCutsceneActionClock c)=>
            c is {RoleKey:>0,DirectSegmentCandidate:true,ExactRow:{StoredItems.Count:0,
                PrimaryRoleStatus:MovieAliasResolutionStatus.Unique,PrimaryRole:{NestedKey:{Status:MovieAliasNestedKeyStatus.Unique,Key:>0}},
                ClipFrame:{Qualified:true,AnimationVersion:14},Clip:{MemberPath:null},RawClip:{Type:2033,Id:>0},AuxiliaryGraph:null} row}&&
            c.Start is {} start&&c.End is {} end&&double.IsFinite(start)&&double.IsFinite(end)&&start>=0&&end>start&&
            row.Keys.Primary==c.RoleKey&&row.PrimaryRole.Key==c.RoleKey&&row.Keys.ParentEntity==0&&
            row.Script==entry.Script&&row.ScriptSha256==entry.ScriptSha256&&row.TrailerStart==entry.TrailerStart&&
            row.TrailerSha256==entry.TrailerSha256&&row.Clip.IndexContentId==entry.Revision.IndexContentId&&
            row.ActionStart>=entry.ListStart&&row.ActionEnd>row.ActionStart&&row.ActionEnd<=entry.ListEnd&&
            entry.ExactIndexedAnimations.Count(e=>ReferenceEquals(e,row))==1;
    }

    internal async Task<bool> VerifyAsync(ArchiveSnapshot source,AssetMemoryBudget budget,CancellationToken token)
    {
        var script=source.RequireRecord(Entry.Script.Ordinal);
        if(script.Type!=4288||script.StoredSize is <29 or >MovieTimelineReader.MaximumBulkInputBytes||
            Entry.ListStart<0||Entry.ListEnd<=Entry.ListStart||Entry.ListEnd>Entry.TrailerStart||Entry.TrailerStart>script.StoredSize)
            throw new InvalidDataException("Unexpected actor and scene script.");
        using var memory=budget.Reserve(checked(script.StoredSize*4+MovieAddressEvidenceReader.MaximumPropertyBytes+(16L<<20)),
            "actor and scene list proof");
        var bytes=await new ArchiveResourceResolver(source).ReadAsync(Entry.Script,0,(int)script.StoredSize,token).ConfigureAwait(false);
        var extent=new SourceExtent(script.VolumeName,script.Offset,script.StoredSize,Entry.ScriptSha256);
        var actor=Actor.ExactRow!;var scene=SceneObject.ExactRow!;
        var evidence=MovieAddressEvidenceReader.Read(bytes,script,Entry.Script,Entry.Revision,extent,[actor.ActionStart,scene.ActionStart],token);
        var doc=new MovieTimelineReader().DecodePrefix(4288,bytes,Entry.ListStart,Entry.ListEnd,token);
        if(evidence.TrailerOffset!=Entry.TrailerStart||evidence.TrailerSha256!=Entry.TrailerSha256||
            !doc.Complete||doc.ListEnd!=Entry.ListEnd||doc.ListSha256!=Entry.ListSha256||
            doc.DeclaredActionCount!=Entry.DeclaredActions||doc.Actions.Count!=Entry.QualifiedActions||
            doc.Actions.Count(a=>a.AnimationReference!=null)!=2)
            throw new InvalidDataException("Actor and scene list no longer matches its indexed receipt.");
        MovieAddressEvidenceReader.VerifyExternalAliases(bytes,script,Entry.Script,Entry.Revision,extent,
            [actor.PrimaryRole!,scene.PrimaryRole!],token);

        var (actorProfile,reference)=Check(Actor);
        var (objectProfile,objectReference)=Check(SceneObject);
        if(actorProfile.Absolute!=1||objectProfile.UseAnimOffset!=1||objectReference.Kind!=MovieRelativeTargetKind.Null)
            throw new InvalidDataException("Unsupported actor or object placement.");
        // Absolute returns the owner at PC 0x140ACD515 before any address composition.
        // Check provenance even though the associated reference is NOT an extra transform.
        if(reference is {Kind:MovieRelativeTargetKind.DirectObject,SelectedSlot:MovieAddressSlot.Primary,Primary:{ObjectId:>0} direct}&&
            actorProfile.UseAnimOffset==1&&actor.Keys.Secondary==scene.Keys.Primary&&
            direct.ObjectId==scene.PrimaryRole!.NestedKey.Key&&actor.RelativeRole==scene.PrimaryRole)
            return objectProfile.Absolute==1;
        if(reference is {Kind:MovieRelativeTargetKind.AddressCandidate,SelectedSlot:MovieAddressSlot.Fallback,
            Primary:{ObjectId:null or 0},Fallback:{ObjectId:>0} fallback,Address:{LiteralTransformOnly:true,Position.W.Value:1} local}&&
            actorProfile.UseAnimOffset==0&&actor.Keys.Secondary!=scene.Keys.Primary&&fallback.ObjectId==local.ObjectGuid&&
            local.ObjectGuid!=scene.PrimaryRole!.NestedKey.Key&&local.ObjectGuid!=actor.PrimaryRole!.NestedKey.Key)
        {
            _=CinematicRigLayout.StandaloneAddress(local);
            return objectProfile.Absolute==1;
        }
        throw new InvalidDataException("Unverified actor reference.");

        (MovieAnimationPlaybackProfile Profile,MovieRelativeTarget Target) Check(CinematicCutsceneActionClock clock)
        {
            var row=clock.ExactRow!;
            var action=doc.Actions.Single(a=>a.Index==clock.ActionIndex);
            var address=evidence.Actions.Single(a=>a.StartOffset==row.ActionStart);
            if(action.StartOffset!=row.ActionStart||action.EndOffset!=row.ActionEnd||address.EndOffset!=row.ActionEnd||
                address.ActionSha256!=row.ActionSha256||address.Keys!=row.Keys||action.StoredAliasKeys!=row.Keys||
                address.Clip!=row.RawClip||action.AnimationReference!=row.RawClip||
                action.AnimationPlaybackProfile is not {MetadataQualified:true,HasStoredTransition:false,HasGraphReference:false,
                    HasAdditiveReference:false,Mirror:0,BodyRetarget:1,AnimMask:0,SecondaryMaskRaw:0,EnableBlendMask:0,
                    BlendToMotionGraph:0,LayerName.ByteLength:0,BlendMaskName.ByteLength:0,LayerPriority:-1,
                    RawMpaaFlag1:1,RawMpaaFlag2:1,AttachAtStart:0,DetachAtStart:0,AttachAtEnd:0,DetachAtEnd:0,
                    ResetToStartAtEnd:0,DisableEyes:0,RefPoseFractionBits:0,UnknownScalarBits:0x3f800000} profile||
                AuthoredCinematicSegmentSpec.FromAction(action) is not {Clock.LocalOffsetSeconds:0,Animation:{Loops:1,Speed:1}} spec||
                spec.Clock.StartSeconds!=Start||spec.Clock.EndSeconds!=End)
                throw new InvalidDataException("Unsupported action identity, timing, layer or attachment.");
            return (profile,address.RelativeTo);
        }
    }
}

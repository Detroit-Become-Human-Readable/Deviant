using System.Numerics;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>Estimated common coordinates for exactly one isolated frame. Never a runtime
/// scene occurrence. Actor vertices are in place, rigid primitives already contain their owner.</summary>
public sealed class CinematicMixedStoredLayout
{
    public ulong AddressId {get;}
    public Matrix4x4 Address {get;}
    public Matrix4x4 ActorFromInPlace {get;}
    public IReadOnlyList<Matrix4x4> ItemOwners {get;}
    public double TimelineSeconds {get;}
    public ResourceIdentity AddressSource {get;}
    public ResourceIdentity? Group=>Collection==null?null:AddressSource;
    public ResourceIdentity? Collection {get;}

    internal CinematicMixedStoredLayout(CinematicRegistryRoleIndex.AddressPin pin,Matrix4x4 address,
        Matrix4x4 actor,Matrix4x4[] itemOwners,double timeline)
    {
        AddressId=pin.Guid;AddressSource=pin.Declaration.Container;Collection=pin.Collection;Address=address;
        ActorFromInPlace=actor;ItemOwners=Array.AsReadOnly(itemOwners);TimelineSeconds=timeline;
    }

    // PC ecf52321: SCRIPT_OBJECT and CHARACTER dispatch +3A0 to 0x14089E310.
    // 0x140ACD986 uses row-vector owner * reference, after the typed ADDRESS branch.
    // Do not multiply ItemOwners again. WorldPose has already traversed the root.
    public Matrix4x4 FromRigidHierarchy(Matrix4x4 primitive)=>Place(primitive,Address);

    internal static bool Supported(MovieAnimationPlaybackProfile? p)=>
        CinematicOverlapCensus.ClassifyProfile(p)==CinematicOverlapCensus.Profile.Candidate&&
        p is {Absolute:0,UseAnimOffset:1,BodyRetarget:1,AnimMask:0,SecondaryMaskRaw:0,
            RawMpaaFlag1:1,RawMpaaFlag2:1,LayerName.ByteLength:0,BlendMaskName.ByteLength:0,
            LayerPriority:-1,UnknownScalarBits:0x3f800000,RefPoseFractionBits:0};

    internal static Matrix4x4 Place(Matrix4x4 local,Matrix4x4 address)
    {
        var result=local*address;
        if(!Rigid(local)||!Rigid(address)||!Rigid(result))
            throw new InvalidDataException("Shared view requires finite rigid transforms without scale or shear.");
        return result;
    }

    private static bool Rigid(Matrix4x4 m)
    {
        if(!MixedPreviewFrameSampler.ValidItemMatrix(m)||!float.IsFinite(m.Translation.LengthSquared()))return false;
        Vector3 x=new(m.M11,m.M12,m.M13),y=new(m.M21,m.M22,m.M23),z=new(m.M31,m.M32,m.M33);
        const float tolerance=.0001f;
        return MathF.Abs(x.LengthSquared()-1)<tolerance&&MathF.Abs(y.LengthSquared()-1)<tolerance&&
            MathF.Abs(z.LengthSquared()-1)<tolerance&&MathF.Abs(Vector3.Dot(x,y))<tolerance&&
            MathF.Abs(Vector3.Dot(x,z))<tolerance&&MathF.Abs(Vector3.Dot(y,z))<tolerance&&
            MathF.Abs(m.GetDeterminant()-1)<tolerance;
    }
}

public sealed partial class CinematicMixedPreviewGroupSession
{
    private sealed record PlacementSource(ArchiveSnapshot Source,CinematicRegistryRoleIndex.AddressPin? Pin,
        CinematicSequenceSession.Actor Actor,NativeRigidItemAnimationSession[] Items,AssetMemoryBudget Budget);
    private readonly PlacementSource placement;
    private readonly SemaphoreSlim loadingAddress=new(1,1);
    private Matrix4x4? admittedAddress;

    /// <summary>Optional metadata read on first request. The original isolated frame remains
    /// usable when the address, actor skin or item transforms cannot be qualified.</summary>
    public async Task<CinematicMixedStoredLayout> GetStoredLayoutAsync(CinematicMixedPreviewGroupFrame frame,
        CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(frame);
        token.ThrowIfCancellationRequested();
        if(!ReferenceEquals(frame.Plan,Plan)||!Plan.Contains(frame.TimelineSeconds)||frame.Items.Count!=Plan.Items.Count)
            throw new InvalidDataException("The frame does not belong to this mixed preview.");
        var actorRow=Plan.Actor.ExactRow!;
        if(actorRow.Keys.Secondary==0||Plan.Items.Any(i=>i.Item.ExactRow!.Keys.Secondary!=actorRow.Keys.Secondary))
            throw new InvalidDataException("These roles use different or moving references. Use the separate views.");
        if(placement.Pin is not {} pin)
            throw new InvalidDataException("No unique registry address is available for these roles.");
        await loadingAddress.WaitAsync(token).ConfigureAwait(false);
        try
        {
            sampler.EnsureCurrent();
            var anchor=admittedAddress??await ReadAddressAsync(pin,token).ConfigureAwait(false);
            var result=sampler.Project(()=>Project(frame,pin,anchor,token),token);
            admittedAddress=anchor;
            return result;
        }
        finally{loadingAddress.Release();}
    }

    private async Task<Matrix4x4> ReadAddressAsync(CinematicRegistryRoleIndex.AddressPin pin,CancellationToken token)
    {
        var entry=Plan.Entry;var source=placement.Source;var budget=placement.Budget;
        var role=Plan.Actor.ExactRow!;
        var local=role.LocalCharacter;
        if(role.PrimaryRole is not {} actor||role.RelativeRole is not {} relative||relative.Key!=role.Keys.Secondary||
            (local==null?(actor.NestedKey.Key!=Plan.ActorBinding.ObjectGuid||relative.NestedKey.Key!=pin.Guid||pin.Collection==null):
                local.ObjectGuid!=Plan.ActorBinding.ObjectGuid||local.Address.ObjectGuid!=pin.Guid||pin.Collection!=null||
                pin.Declaration.Container!=entry.Script||pin.Declaration.Offset!=local.Address.GuidOffset)||
            pin.Guid==Plan.ActorBinding.ObjectGuid||Plan.Items.Any(i=>i.Item.ExactRow!.RelativeRole!=relative||
                i.ItemLink.Target.ObjectGuid==pin.Guid))
            throw new InvalidDataException("The common registry reference is missing or conflicting.");
        var script=source.RequireRecord(entry.Script.Ordinal);
        var group=source.RequireRecord(pin.Declaration.Container.Ordinal);
        if(script.Type!=4288||script.StoredSize is <29 or >MovieTimelineReader.MaximumBulkInputBytes||
            local==null&&(group.Type!=19000||group.StoredSize is <27 or >GameObjectRegistryReader.MaximumGroupBytes)||
            group.VolumeName!=pin.Source.RelativeSource||group.Offset!=pin.Source.Offset||group.StoredSize!=pin.Source.Length||
            pin.Declaration.Container.IndexContentId!=entry.Revision.IndexContentId||pin.Collection is {} collection&&collection.IndexContentId!=entry.Revision.IndexContentId)
            throw new InvalidDataException("The registry address source is unavailable.");
        using var lease=ArchiveSourceSession.Acquire(source,budget.Reserve);
        var resolver=new ArchiveResourceResolver(source);
        using(var memory=budget.Reserve(checked(4*script.StoredSize+MovieAddressEvidenceReader.MaximumPropertyBytes+(16L<<20)),
            "mixed stored address action proof"))
        {
            var bytes=await resolver.ReadAsync(entry.Script,0,(int)script.StoredSize,token).ConfigureAwait(false);
            var items=Plan.Items.Select(i=>i.ItemLink.Target).ToArray();
            var extent=new SourceExtent(script.VolumeName,script.Offset,script.StoredSize,entry.ScriptSha256);
            if(local==null)MovieAddressEvidenceReader.VerifyExternalReferences(bytes,script,entry.Script,entry.Revision,
                extent,[actor,relative],items,token);
            else
            {
                var key=(role.Keys.Primary,role.Keys.Secondary);
                var confirmed=MovieAddressEvidenceReader.ReadLocalCharacters(bytes,script,entry.Script,entry.Revision,
                    extent,[key],items,token);
                if(!confirmed.TryGetValue(key,out var current)||current!=local)
                    throw new ArchiveException("SourceChanged","Stored local character or address changed.");
            }
            var doc=new MovieTimelineReader().DecodePrefix(4288,bytes,entry.ListStart,entry.ListEnd,token);
            if(!doc.Complete||doc.ListEnd!=entry.ListEnd||doc.ListSha256!=entry.ListSha256)
                throw new InvalidDataException("The stored list changed.");
            foreach(var clock in Plan.Items.Select(i=>i.Item).Prepend(Plan.Actor))
            {
                token.ThrowIfCancellationRequested();
                var action=doc.Actions[clock.ActionIndex];
                if(action.StartOffset!=clock.ExactRow!.ActionStart||action.EndOffset!=clock.ExactRow.ActionEnd||
                    action.StoredAliasKeys!=clock.ExactRow.Keys||action.StoredAliasKeys?.ParentEntity!=0||
                    action.AnimationReference!=clock.ExactRow.RawClip||
                    AuthoredCinematicSegmentSpec.FromAction(action) is not
                        {Animation:{StartFrame:0,Speed:1,Loops:1},Clock.LocalOffsetSeconds:0}||
                    !CinematicMixedStoredLayout.Supported(action.AnimationPlaybackProfile))
                    throw new InvalidDataException("Shared view requires plain relative offsets without blends, masks, parents or timing edits.");
            }
        }
        if(local!=null)
        {
            lease.Session.EnsureCurrent();
            return CinematicRigLayout.StandaloneAddress(local.Address);
        }
        using var scratch=budget.Reserve(checked(group.StoredSize*2+GameObjectRegistryReader.MaximumGroupDecodeBytes),
            "mixed stored registry address");
        var raw=await resolver.ReadAsync(pin.Declaration.Container,0,(int)group.StoredSize,token).ConfigureAwait(false);
        var address=GameObjectRegistryReader.ReadLiteralAddress(raw,entry.Revision,pin.Source,pin.Guid,pin.Declaration,token);
        lease.Session.EnsureCurrent();
        return CinematicRigLayout.StandaloneAddress(address);
    }

    private CinematicMixedStoredLayout Project(CinematicMixedPreviewGroupFrame frame,CinematicRegistryRoleIndex.AddressPin pin,
        Matrix4x4 anchor,CancellationToken token)
    {
        var actor=placement.Actor;var binding=actor.Clip.Binding;var seconds=frame.ActorSourceSeconds;
        if(frame.ActorPose.Revision!=Plan.Entry.Revision||frame.ActorPose.StoredRootMotionSource!=null||
            frame.ActorPose.StoredRootMotionRefusal!=null||binding.ClipIdentity!=frame.ActorClip||
            binding.Revision!=frame.ActorPose.Revision||actor.Clip.Skin.Skeleton.Skins.Count!=frame.ActorPose.Primitives.Count||
            actor.Segment.SourceSeconds(frame.TimelineSeconds-actor.Segment.TimelineStart)!=seconds||
            !binding.HasRigidOwnerSample(0)||!binding.HasRigidOwnerSample(seconds)||
            !float.IsFinite(binding.TranslationScale)||binding.TranslationScale<=0)
            throw new InvalidDataException("Shared view needs a fully skinned actor and a qualified rigid owner.");
        var actorOwner=CinematicRigLayout.RelativeOwner(binding,binding.RootLocalAt(seconds));
        var placed=CinematicMixedStoredLayout.Place(actorOwner,anchor);
        var owners=new Matrix4x4[Plan.Items.Count];
        for(int i=0;i<owners.Length;i++)
        {
            token.ThrowIfCancellationRequested();
            var item=frame.Items[i];var session=placement.Items[i];
            if(!ReferenceEquals(item.Plan,Plan.Items[i])||session.Clip!=item.Clip||session.Revision!=Plan.Entry.Revision||
                session.PreviewSegment is not {} segment||
                segment.SourceSeconds(frame.TimelineSeconds-segment.TimelineStart)!=item.SourceSeconds)
                throw new InvalidDataException("The rigid item source or clock changed.");
            _=CinematicMixedStoredLayout.Place(session.StoredOwner(0),anchor);
            owners[i]=CinematicMixedStoredLayout.Place(session.StoredOwner(item.SourceSeconds),anchor);
            foreach(var matrix in item.PrimitiveTransforms.Values)
            {
                token.ThrowIfCancellationRequested();
                _=CinematicMixedStoredLayout.Place(matrix,anchor);
            }
        }
        return new(pin,anchor,placed,owners,frame.TimelineSeconds);
    }
}

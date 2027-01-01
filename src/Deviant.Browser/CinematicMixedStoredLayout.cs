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
    public bool UsesAbsoluteOwners {get;}
    public ulong AddressId {get;}
    public Matrix4x4 Address {get;}
    public Matrix4x4 ActorFromInPlace {get;}
    public Matrix4x4? SecondActorFromInPlace {get;internal init;}
    public IReadOnlyList<Matrix4x4> ItemOwners {get;}
    // Extra camera padding only, never a pose, a placement or an authored camera.
    public (Vector3 Minimum,Vector3 Maximum)? CameraLeadBounds {get;internal init;}
    public double TimelineSeconds {get;}
    public ResourceIdentity AddressSource {get;}
    public ResourceIdentity? Group=>Collection==null?null:AddressSource;
    public ResourceIdentity? Collection {get;}

    internal CinematicMixedStoredLayout(CinematicRegistryRoleIndex.AddressPin? pin,Matrix4x4 address,
        Matrix4x4 actor,Matrix4x4[] itemOwners,double timeline,ResourceIdentity? absoluteScript=null)
    {
        UsesAbsoluteOwners=absoluteScript!=null;
        if(UsesAbsoluteOwners)
        {
            if(pin!=null||!address.IsIdentity||itemOwners.Length!=1||!Rigid(actor)||!Rigid(itemOwners[0]))
                throw new InvalidDataException("An absolute pair cannot carry a reference or extra transform.");
            AddressSource=absoluteScript!;Address=Matrix4x4.Identity;
        }
        else
        {
            if(pin==null||pin.Guid==0)throw new InvalidDataException("Missing stored reference.");
            AddressId=pin.Guid;AddressSource=pin.Declaration.Container;Collection=pin.Collection;Address=address;
        }
        ActorFromInPlace=actor;ItemOwners=Array.AsReadOnly(itemOwners);TimelineSeconds=timeline;
    }

    // PC ecf52321: SCRIPT_OBJECT and CHARACTER dispatch +3A0 to 0x14089E310.
    // 0x140ACD986 uses row-vector owner * reference, after the typed ADDRESS branch.
    // Do not multiply ItemOwners again. WorldPose has already traversed the root.
    public Matrix4x4 FromRigidHierarchy(Matrix4x4 primitive)
    {
        if(!UsesAbsoluteOwners)return Place(primitive,Address);
        if(!Rigid(primitive))throw new InvalidDataException("Invalid absolute item transform.");
        return primitive;
    }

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
        CinematicSequenceSession.Actor Actor,CinematicSequenceSession.Actor? Second,NativeRigidItemAnimationSession[] Items,AssetMemoryBudget Budget);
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
        if(Plan.TimingOnly)throw new InvalidDataException("These clips share timing only. Their positions are independent.");
        if(!ReferenceEquals(frame.SecondActor?.Plan,Plan.SecondActor))throw new InvalidDataException("Second character source changed.");
        var pin=placement.Pin;
        if(!Plan.AbsoluteCandidate)
        {
            if(actorRow.Keys.Secondary==0||Plan.Items.Any(i=>i.Item.ExactRow!.Keys.Secondary!=actorRow.Keys.Secondary))
                throw new InvalidDataException("These roles use different or moving references. Use the separate views.");
            if(pin==null)throw new InvalidDataException("No unique registry address is available for these roles.");
        }
        else if(pin!=null||placement.Items is not [{OwnerOnly:true}]||
            (placement.Second!=null)!=(frame.SecondActor?.Mask!=null))
            throw new InvalidDataException("Unexpected reference on an absolute pair.");
        await loadingAddress.WaitAsync(token).ConfigureAwait(false);
        try
        {
            sampler.EnsureCurrent();
            var anchor=admittedAddress??(pin==null?await ReadAbsoluteAsync(token).ConfigureAwait(false):
                await ReadAddressAsync(pin,token).ConfigureAwait(false));
            var result=sampler.Project(()=>Project(frame,pin,anchor,token),token);
            admittedAddress=anchor;
            return result;
        }
        finally{loadingAddress.Release();}
    }

    // PC ecf52321: Absolute (+58) returns the sampled root before the relative
    // branch (140ACD46E/515). Seek tests bit 0 at 1403E06EA before any relative
    // owner delta or translation adjustment. The +59 flag never adds a second
    // offset in that branch. This proof deliberately excludes nonzero references.
    private async Task<Matrix4x4> ReadAbsoluteAsync(CancellationToken token)
    {
        var entry=Plan.Entry;var source=placement.Source;var budget=placement.Budget;
        var row=source.RequireRecord(entry.Script.Ordinal);
        if(row.Type!=4288||row.StoredSize is <29 or >MovieTimelineReader.MaximumBulkInputBytes||
            Plan.Actor.ExactRow is not {PrimaryRole:{} alias,LocalCharacter:null} actor||
            Plan.Items[0].Item.ExactRow is not {} item||!placement.Actor.Clip.Binding.HasAbsoluteOwner)
            throw new InvalidDataException("No qualified absolute owner pair.");
        using var lease=ArchiveSourceSession.Acquire(source,budget.Reserve);
        using var memory=budget.Reserve(checked(4*row.StoredSize+MovieAddressEvidenceReader.MaximumPropertyBytes+(16L<<20)),
            "absolute mixed owner proof");
        var bytes=await new ArchiveResourceResolver(source).ReadAsync(entry.Script,0,(int)row.StoredSize,token).ConfigureAwait(false);
        var extent=new SourceExtent(row.VolumeName,row.Offset,row.StoredSize,entry.ScriptSha256);
        var aliases=new List<MovieAliasEntry>{alias};
        if(Plan.SecondActor is {} second)
        {
            if(second.Clock.ExactRow?.PrimaryRole is not {} extra||extra.NestedKey.Key!=second.Binding.ObjectGuid||
                second.Binding.ObjectGuid==Plan.ActorBinding.ObjectGuid||placement.Second?.Clip.Binding.HasAbsoluteOwner!=true)
                throw new InvalidDataException("Missing separate absolute actor identity.");
            _=CinematicMixedMaskSource.Read(Plan,bytes,token);
            aliases.Add(extra);
        }
        MovieAddressEvidenceReader.VerifyExternalReferences(bytes,row,entry.Script,entry.Revision,extent,
            aliases,[Plan.Items[0].ItemLink.Target],token);
        var pair=new CinematicMixedPreviewPlan(entry,Plan.Actor,Plan.ActorBinding,Plan.Items[0].Item,
            Plan.Items[0].ItemLink,Plan.Start,Plan.End);
        var proof=CinematicMixedPreviewSession.RevalidateStoredList(pair,bytes,token);
        if(proof.Actor!=proof.Item||actor.OwnerTiming is not {Absolute:true} timing||timing.Segment!=proof.Actor||
            item.OwnerTiming!=timing||actor.Keys.Secondary!=0||item.Keys.Secondary!=0||
            actor.PrimaryRole.NestedKey.Key!=Plan.ActorBinding.ObjectGuid)
            throw new InvalidDataException("Unverified absolute actor or item.");
        lease.Session.EnsureCurrent();
        return Matrix4x4.Identity;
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
                var roles=Plan.SecondActor is {} second?new[]{role,second.Clock.ExactRow!}:[role];
                var keys=roles.Select(a=>(a.Keys.Primary,a.Keys.Secondary)).ToArray();
                var confirmed=MovieAddressEvidenceReader.ReadLocalCharacters(bytes,script,entry.Script,entry.Revision,
                    extent,keys,items,token);
                for(int i=0;i<roles.Length;i++)
                    if(!confirmed.TryGetValue(keys[i],out var current)||current!=roles[i].LocalCharacter||
                        current.Address!=local.Address||roles[i].RelativeRole!=relative)
                        throw new ArchiveException("SourceChanged","Stored local character or address changed.");
            }
            var doc=new MovieTimelineReader().DecodePrefix(4288,bytes,entry.ListStart,entry.ListEnd,token);
            if(!doc.Complete||doc.ListEnd!=entry.ListEnd||doc.ListSha256!=entry.ListSha256)
                throw new InvalidDataException("The stored list changed.");
            var clocks=Plan.Items.Select(i=>i.Item).Prepend(Plan.Actor);
            if(Plan.SecondActor!=null)clocks=clocks.Prepend(Plan.SecondActor.Clock);
            foreach(var clock in clocks)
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

    private CinematicMixedStoredLayout Project(CinematicMixedPreviewGroupFrame frame,CinematicRegistryRoleIndex.AddressPin? pin,
        Matrix4x4 anchor,CancellationToken token)
    {
        Matrix4x4 ProjectActor(CinematicSequenceSession.Actor actor,ModelAnimationFrame pose,ResourceIdentity clip,float seconds)
        {
            var binding=actor.Clip.Binding;
            if(pose.Revision!=Plan.Entry.Revision||pose.StoredRootMotionSource!=null||pose.StoredRootMotionRefusal!=null||
                binding.ClipIdentity!=clip||binding.Revision!=pose.Revision||actor.Clip.Skin.Skeleton.Skins.Count!=pose.Primitives.Count||
                actor.Segment.SourceSeconds(frame.TimelineSeconds-actor.Segment.TimelineStart)!=seconds||
                !binding.HasRigidOwnerSample(0)||!binding.HasRigidOwnerSample(seconds)||
                !float.IsFinite(binding.TranslationScale)||binding.TranslationScale<=0)
                throw new InvalidDataException("Every shared character needs complete skinning and a qualified rigid owner.");
            if(pin==null)
            {
                if(!Plan.AbsoluteCandidate||!binding.HasAbsoluteOwner||!binding.HasRigidOwnerSample(actor.Segment.SourceSeconds(0)))
                    throw new InvalidDataException("Unqualified absolute character owner.");
                return binding.RootLocalAt(seconds);
            }
            var owner=CinematicRigLayout.RelativeOwner(binding,binding.RootLocalAt(seconds));
            return CinematicMixedStoredLayout.Place(owner,anchor);
        }
        var placed=ProjectActor(placement.Actor,frame.ActorPose,frame.ActorClip,frame.ActorSourceSeconds);
        Matrix4x4? secondPlaced=frame.SecondActor is {} second?
            ProjectActor(placement.Second!,second.Pose,second.Clip,second.SourceSeconds):null;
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
        return new(pin,anchor,placed,owners,frame.TimelineSeconds,pin==null?Plan.Entry.Script:null)
        {
            SecondActorFromInPlace=secondPlaced,
            CameraLeadBounds=secondPlaced==null?null:CameraLead(frame.TimelineSeconds,owners,anchor,token)
        };
    }

    // Anticipate a departing prop over one second, using only decoded owner samples.
    // Fading the padding to zero at the horizon keeps a future jump from moving the
    // camera abruptly. No history is kept, so a reverse seek gives the same padding.
    private (Vector3 Minimum,Vector3 Maximum)? CameraLead(double timeline,Matrix4x4[] owners,
        Matrix4x4 address,CancellationToken token)
    {
        var min=new Vector3(float.PositiveInfinity);var max=new Vector3(float.NegativeInfinity);
        double end=Math.BitDecrement(Plan.End);
        for(int i=0;i<owners.Length;i++)
        {
            var item=placement.Items[i];var segment=item.PreviewSegment!;
            var current=owners[i].Translation;
            for(int step=1;step<10;step++)
            {
                token.ThrowIfCancellationRequested();
                double at=Math.Min(end,timeline+step*.1);
                if(at<=timeline)break;
                float seconds=segment.SourceSeconds(at-segment.TimelineStart);
                Vector3 future;
                try{future=CinematicMixedStoredLayout.Place(item.StoredOwner(seconds),address).Translation;}
                catch(InvalidDataException){break;} // No padding from unsupported future samples.
                if(future!=current)
                {
                    float t=(float)(at-timeline);
                    var hint=Vector3.Lerp(current,future,1-t*t);
                    min=Vector3.Min(min,hint);max=Vector3.Max(max,hint);
                }
                if(at==end)break;
            }
        }
        return min.X<=max.X?(min,max):null;
    }
}

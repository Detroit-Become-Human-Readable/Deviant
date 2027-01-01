using System.Numerics;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

// The preview clock serializes these calls with frame sampling. Returned positions are
// script-space estimates, never model placement, a scene occurrence, or an export input.
public interface ICinematicRigLayoutSource
{
    Task<CinematicRigLayout> GetRigLayoutAsync(ICutscenePreviewFrame frame,CancellationToken token);
    void ReleaseRigLayout();
}

public sealed record CinematicRigPose(Matrix4x4 Owner,IReadOnlyList<Vector3> Joints,
    IReadOnlyList<NativeAnimationJointBinding> Hierarchy)
{
    public CinematicMeshPlacement? Placement {get;init;}
    // Provenance only. Absolute tracks already carry the owner's script-space transform.
    public MovieStoredAddress? AbsoluteFallback {get;internal init;}
}

/// <summary>Remaining transform for a frame whose skinned vertices already include the sampled owner.</summary>
public sealed record CinematicMeshPlacement(SourceRevision Revision,ResourceIdentity Clip,int ActionIndex,
    float SourceSeconds,Matrix4x4 FromOwnerSpace);

public sealed record CinematicRigLayout(ulong AddressId,Matrix4x4 Address,IReadOnlyList<CinematicRigPose> Poses)
{
    // Zero is never a shared address. Only Project can issue an absolute layout.
    public bool UsesAbsoluteOwners {get;private init;}
    public sealed record Input(MovieActionAddress Action,MovieAnimationPlaybackProfile Profile,
        AuthoredCinematicSegmentSpec Segment,NativeAnimationRigBinding Binding,float Seconds,int ActionIndex=-1);

    // Pinned PC build ecf52321: GC_ADDRESS 0x140795b60, vector defaults 0x1404a6e80,
    // degrees 0x1404a6bf0, HPR 0x1405f9200, standalone address 0x140745d8c.
    // Native node attachment takes another branch. The preview models only the literal address.
    public static Matrix4x4 StandaloneAddress(MovieStoredAddress source)
    {
        if(!source.LiteralTransformOnly||source.Position is not {X:{} x,Y:{} y,Z:{} z}||
            source.Scale is not {X:null,Y:null,Z:null,W:null})
            throw new InvalidDataException("The address has extra components, variable fields or explicit scale.");
        var rotation=source.Rotation;
        float degrees=BitConverter.UInt32BitsToSingle(0x3c8efa34);
        float Angle(MovieAddressNumber n)=>double.IsFinite(n.Value)&&Math.Abs(n.Value)<=360
            ?(float)n.Value*degrees:throw new InvalidDataException("Unsupported address angle.");
        var position=new Vector3((float)x.Value,(float)y.Value,(float)z.Value);
        if(!float.IsFinite(position.LengthSquared()))throw new InvalidDataException("Invalid address position.");
        var q=Quaternion.CreateFromYawPitchRoll(Angle(rotation.Head),Angle(rotation.Pitch),Angle(rotation.Roll));
        return Matrix4x4.CreateFromQuaternion(q)*Matrix4x4.CreateTranslation(position);
    }

    // Shared with the mixed view. Retarget the displacement, never the initial offset.
    internal static Matrix4x4 RelativeOwner(NativeAnimationRigBinding binding,Matrix4x4 local)
    {
        if(binding.TranslationScale!=1)
        {
            var origin=binding.RootLocalAt(0).Translation;
            local.Translation=origin+(local.Translation-origin)*binding.TranslationScale;
        }
        return local;
    }

    private static MovieStoredAddress AbsoluteFallback(MovieActionAddress action)
    {
        if(action.Keys.Secondary==0||action.RelativeTo is not {Kind:MovieRelativeTargetKind.AddressCandidate,
            SelectedSlot:MovieAddressSlot.Fallback,Address:{ObjectGuid:>0,Position.W.Value:1} address,
            Primary:{ObjectId:null or 0},Fallback:{ObjectId:{} id,Context:{Identifier:0,ValueOffset:not null} context}}||
            id!=address.ObjectGuid||context is not ({Status:MovieAliasTargetContextStatus.Numeric} or
                {Status:MovieAliasTargetContextStatus.Text,StoredText:""}))
            throw new InvalidDataException("Each actor needs a resolved local literal fallback address. Moving references are unsupported.");
        _=StandaloneAddress(address);
        return address;
    }

    // Single, unblended actions only. Absolute remains unsupported in the overlap census.
    private static bool PlainAbsolute(Input input)=>input.Profile is
        {MetadataQualified:true,Absolute:1,UseAnimOffset:0,HasStoredTransition:false,HasGraphReference:false,
         HasAdditiveReference:false,SecondaryMaskRaw:0,EnableBlendMask:0,BlendToMotionGraph:0,Mirror:0,
         ResetToStartAtEnd:0,DisableEyes:0,AttachAtStart:0,DetachAtStart:0,AttachAtEnd:0,DetachAtEnd:0,
         LayerName.ByteLength:0,LayerPriority:-1,BlendMaskName.ByteLength:0,UnknownScalarBits:0x3f800000,
         RefPoseFractionBits:0}&&input.Segment.Clock.LocalOffsetSeconds==0;

    public static CinematicRigLayout Project(IReadOnlyList<Input> actors,double time,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(actors.Count is not (2 or 3)||!double.IsFinite(time)||actors.Select(a=>a.Action.Keys.Primary).Distinct().Count()!=actors.Count)
            throw new InvalidDataException("Two or three distinct actors are required.");
        var first=actors[0];
        bool absolute=first.Profile.Absolute==1;
        ulong addressId=0;
        var anchor=Matrix4x4.Identity;
        if(!absolute)
        {
            if(first.Action.RelativeTo is not {Kind:MovieRelativeTargetKind.AddressCandidate,
                SelectedSlot:MovieAddressSlot.Fallback,Address:{ObjectGuid:>0} address}||first.Action.Keys.Secondary==0)
                throw new InvalidDataException("No common literal fallback address. Moving object references cannot be placed here.");
            addressId=address.ObjectGuid;anchor=StandaloneAddress(address);
        }
        var poses=new List<CinematicRigPose>(actors.Count);
        foreach(var input in actors)
        {
            token.ThrowIfCancellationRequested();
            var action=input.Action;var binding=input.Binding;
            if(action.Keys is not {Primary:>0,ParentEntity:0}||binding.Revision!=first.Binding.Revision||
                action.Clip.Type!=2033||binding.Joints.Count is <1 or >2048)
                throw new InvalidDataException("Unsupported actor attachment, rig or source.");
            MovieStoredAddress? fallback=null;
            if(absolute)
            {
                if(!PlainAbsolute(input))throw new InvalidDataException("Absolute roots require unmodified absolute actions without animation offsets.");
                fallback=AbsoluteFallback(action);
                // Only nominal, same-height owners (allow one binary32 rounding step).
                if(!(binding.TranslationScale>=MathF.BitDecrement(1)&&binding.TranslationScale<=MathF.BitIncrement(1)))
                    throw new InvalidDataException("Absolute owner height retargeting is unsupported.");
            }
            else if(action.Keys.Secondary!=first.Action.Keys.Secondary||action.RelativeTo!=first.Action.RelativeTo||
                input.Profile.UseAnimOffset!=1||CinematicOverlapCensus.ClassifyProfile(input.Profile)!=CinematicOverlapCensus.Profile.Candidate)
                throw new InvalidDataException("Relative actors require a shared literal address and an unmodified animation offset.");
            if(input.Profile is not {BodyRetarget:1,AnimMask:0,RawMpaaFlag1:1,RawMpaaFlag2:1}||
                input.Segment.Animation is not {StartFrame:0,Speed:1,Loops:1}||
                input.Segment.Bind(binding.Timing) is not {} segment||time<segment.TimelineStart||time>=segment.TimelineEnd||
                segment.SourceSeconds(time-segment.TimelineStart)!=input.Seconds||
                !binding.HasRigidOwnerSample(0)||!binding.HasRigidOwnerSample(input.Seconds))
                throw new InvalidDataException("This interval needs unsupported timing, masking, blending or retargeting.");

            // PC ecf52321: Absolute (+58) returns the sampled owner at 0x140acd515..589
            // before address composition. Keep the raw track and already-skinned mesh.
            // Relative: 0x140acd986 initializes owner(start) * address. 0x1403e0b98..0x1403e0efd
            // applies current * inverse(previous) to that placement. 0x1403e0d91..0x1403e0dab
            // scales only the translation delta by target height / source height. For rigid
            // roots with no wrap, these deltas telescope from trim start, never from the
            // first visible action sample (which can have a nonzero local timing offset).
            var local=binding.RootLocalAt(input.Seconds);
            var unadjusted=local.Translation;
            if(!absolute)local=RelativeOwner(binding,local);
            var owner=absolute?local:local*anchor;
            var joints=binding.GlobalPose(input.Seconds,true,token);
            var points=new Vector3[joints.Length];
            for(int i=0;i<points.Length;i++)
            {
                points[i]=Vector3.Transform(joints[i].Translation,owner);
                if(!float.IsFinite(points[i].LengthSquared()))throw new InvalidDataException("Invalid shared joint position.");
            }
            poses.Add(new(owner,Array.AsReadOnly(points),binding.Joints)
            {
                AbsoluteFallback=fallback,
                Placement=input.ActionIndex<0?null:new(binding.Revision,binding.ClipIdentity,input.ActionIndex,
                    input.Seconds,absolute?Matrix4x4.Identity:Matrix4x4.CreateTranslation(local.Translation-unadjusted)*anchor)
            });
        }
        return new(addressId,anchor,poses.AsReadOnly()){UsesAbsoluteOwners=absolute};
    }
}

public sealed partial class CinematicSequenceSession : ICinematicRigLayoutSource
{
    private sealed record RigAction(MovieActionAddress Receipt,MovieAnimationPlaybackProfile Profile,
        AuthoredCinematicSegmentSpec Segment,ResourceIdentity Clip);
    private Dictionary<int,RigAction>? rigActions;
    private AssetMemoryBudget.Reservation? rigRetention;
    private string? rigRefusal;

    public void ReleaseRigLayout()
    {
        rigActions=null;rigRefusal=null;rigRetention?.Dispose();rigRetention=null;
    }

    private async Task ReadRigActionsAsync(CancellationToken token)
    {
        var entry=Actors[0].Request.Cutscene;
        if(entry is not {Complete:true,Activity:{} activity}||entry.QualifiedActions>CinematicIntervalSweep.MaximumActions||
            activity.Actions.Count!=entry.QualifiedAnimationActions||Actors.Any(a=>!ReferenceEquals(a.Request.Cutscene,entry)))
            throw new InvalidDataException("Complete stored action timing is required.");
        var row=sessionSource.RequireRecord(entry.Script.Ordinal);
        if(row.StoredSize is <29 or >MovieTimelineReader.MaximumBulkInputBytes)throw new InvalidDataException("Script exceeds preview bounds.");
        using var scratch=sessionBudget.Reserve(checked((80L<<20)+4*row.StoredSize),"shared rig script proof");
        await using var pin=ArchiveSourceSession.Acquire(sessionSource,sessionBudget.Reserve);
        var bytes=await pin.Session.ReadAsync(entry.Script,0,(int)row.StoredSize,token).ConfigureAwait(false);
        if(Hash(bytes)!=entry.ScriptSha256)throw new ArchiveException("SourceChanged","Cutscene script changed.");
        var doc=new MovieTimelineReader().DecodePrefix(row.Type,bytes,entry.ListStart,entry.ListEnd,token);
        if(!doc.Complete||doc.ListSha256!=entry.ListSha256||doc.ListEnd!=entry.ListEnd||doc.Actions.Count!=entry.QualifiedActions)
            throw new InvalidDataException("Cutscene list no longer matches.");
        var selected=activity.Actions.Where(c=>c.DirectSegmentCandidate&&c.ExactRow!=null&&
            Actors.Any(a=>a.Request.Action.Keys.Primary==c.RoleKey)).ToArray();
        var report=MovieAddressEvidenceReader.Read(bytes,row,entry.Script,entry.Revision,
            new(row.VolumeName,row.Offset,row.StoredSize,entry.ScriptSha256),selected.Select(c=>c.ExactRow!.ActionStart).ToArray(),token);
        if(report.TrailerOffset!=entry.TrailerStart||report.TrailerSha256!=entry.TrailerSha256)
            throw new InvalidDataException("Stored address provenance changed.");
        var map=new Dictionary<int,RigAction>();
        foreach(var clock in selected)
        {
            token.ThrowIfCancellationRequested();
            var raw=doc.Actions[clock.ActionIndex];var indexed=clock.ExactRow!;
            var receipt=report.Actions.Single(a=>a.StartOffset==indexed.ActionStart);
            if(raw.StartOffset!=receipt.StartOffset||indexed.ActionEnd!=receipt.EndOffset||
                indexed.ActionSha256!=receipt.ActionSha256||indexed.RawClip!=receipt.Clip||indexed.Keys!=receipt.Keys||
                indexed.Script!=entry.Script||indexed.ScriptSha256!=entry.ScriptSha256||indexed.Clip is not {} clip||
                raw.AnimationPlaybackProfile is not {} profile||AuthoredCinematicSegmentSpec.FromAction(raw) is not {} segment)
                throw new InvalidDataException("Stored actor occurrence changed.");
            map.Add(clock.ActionIndex,new(receipt,profile,segment,clip));
        }
        pin.Session.EnsureCurrent();token.ThrowIfCancellationRequested();
        rigRetention=sessionBudget.Reserve(checked((2L<<20)+map.Count*8192L),"shared rig action and projection metadata");
        rigActions=map;
    }

    public async Task<CinematicRigLayout> GetRigLayoutAsync(ICutscenePreviewFrame frame,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();ObjectDisposedException.ThrowIf(retention is null,this);
        if(Actors.Count is not (2 or 3)||frame.Slots.Count!=Actors.Count||
            frame.Slots.Any(s=>s is null||s.ExperimentalSources is not null||s.Pose.StoredRootMotionSource!=s.Clip))
            throw new InvalidDataException("Each actor needs one verified pose and a stored root track at this time.");
        if(rigRefusal!=null)throw new InvalidDataException(rigRefusal);
        if(rigActions==null)
        {
            try{await ReadRigActionsAsync(token).ConfigureAwait(false);}
            catch(InvalidDataException ex){rigRefusal=ex.Message;throw;}
        }
        var inputs=new List<CinematicRigLayout.Input>(Actors.Count);
        for(int i=0;i<Actors.Count;i++)
        {
            var slot=frame.Slots[i]!;var actor=Actors[i];
            var motion=actor.Request.Clip==slot.Clip?actor.Clip:actor.FindAdmittedAlternate(slot.ActionIndex,slot.Clip);
            if(motion is null||motion.Binding.SkeletonIdentity!=actor.Request.SourceRig||
                motion.Binding.ClipIdentity!=slot.Clip||!rigActions!.TryGetValue(slot.ActionIndex,out var action)||
                action.Clip!=slot.Clip||action.Receipt.Keys.Primary!=actor.Request.Action.Keys.Primary||
                action.Receipt.Clip.Id!=motion.Selector.NativeId||motion.Binding.Revision!=actor.Request.Revision)
                throw new InvalidDataException("Exact action, rig or clip binding unavailable.");
            motion.EnsureUnchanged();
            inputs.Add(new(action.Receipt,action.Profile,action.Segment,motion.Binding,slot.SourceSeconds,slot.ActionIndex));
        }
        using var scratch=sessionBudget.Reserve(checked(65536L+inputs.Sum(a=>a.Binding.Joints.Count*512L)),"shared rig projection");
        var result=CinematicRigLayout.Project(inputs,frame.TimelineSeconds,token);
        token.ThrowIfCancellationRequested();EnsureCoverageSourceCurrent();
        return result;
    }
}

using System.Numerics;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

public enum SceneObjectAnchor { FixedClipRoot, LocalAddress, RegistryAddress }

public sealed partial class EnvironmentRolePreview
{
    // Called only after OpenAsync has proved the entire typed path, direct child tracks,
    // visible mesh groups, fixed owner and segment. The isolated hierarchy includes owner once.
    internal async Task<CinematicSceneObjectAction> PlaceAsync(ArchiveSnapshot source,CinematicRegistryRoleIndex registry,
        CinematicActionReference row,MovieTimelineAction action,MovieActionAddress address,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(action.StartOffset!=row.ActionStart||action.EndOffset!=row.ActionEnd||address.StartOffset!=row.ActionStart||
            address.EndOffset!=row.ActionEnd||address.ActionSha256!=row.ActionSha256||address.Clip!=row.RawClip||
            address.Keys!=row.Keys||address.Keys.ParentEntity!=0||
            row.PrimaryRole?.NestedKey.Key!=Occurrence.ChildGuid||clip.Identity!=row.Clip||clip.Revision!=Occurrence.Revision||
            Occurrence.RegistryBinding is not {Root:{} root} proof||root.Scene.Scene!=Occurrence.Scene||
            registry.ForAction(row)?.AuthoredPath.Evidence is not {} retained||proof.Child!=retained.Child||
            proof.Root!=retained.Root||!proof.Path.Entries.SequenceEqual(retained.Path.Entries)||
            clip.Samples.Tracks[0] is not {Key:0,Flags:0x14}||
            action.AnimationPlaybackProfile is not {MetadataQualified:true,Absolute:0,BodyRetarget:1,
                LayerPriority:-1,ResetToStartAtEnd:0,DisableEyes:0,UnknownScalarBits:0x3f800000,RefPoseFractionBits:0,RawMpaaFlag2:1} p||
            AuthoredCinematicSegmentSpec.FromAction(action) is not {Clock.LocalOffsetSeconds:0,Animation:{Speed:1,Loops:1}} spec||
            spec.Clock.StartSeconds!=PreviewSegment.TimelineStart||spec.Clock.EndSeconds!=PreviewSegment.TimelineEnd)
            throw new InvalidDataException("Unsupported scene object action or timing.");
        var owner=WorldPose(PreviewSegment.SourceSeconds(0),token)[0];
        for(int i=1;i<clip.Samples.Timing.Count;i++)
        {
            token.ThrowIfCancellationRequested();
            if(clip.Samples.RawSample(i,0)!=clip.Samples.RawSample(0,0))
                throw new InvalidDataException("The object needs moving root placement.");
        }
        var target=address.RelativeTo;
        SceneObjectAnchor kind;
        Matrix4x4 correction;
        if(row.Keys.Secondary==0&&target.Kind==MovieRelativeTargetKind.Null&&p is {UseAnimOffset:1,RawMpaaFlag1:1})
        {
            // Only accept a clip whose constant root already coincides with the stored occurrence.
            // Runtime caches and catalog substitutions are not assumed.
            kind=SceneObjectAnchor.FixedClipRoot;
            correction=Matrix4x4.Identity;
        }
        else if(row.Keys.Secondary!=0&&row.Keys.Secondary!=row.Keys.Primary&&p is {UseAnimOffset:0,RawMpaaFlag1:0}&&
            target is {Kind:MovieRelativeTargetKind.AddressCandidate,SelectedSlot:MovieAddressSlot.Fallback,
                Primary:{ObjectId:null or 0},Fallback:{ObjectId:>0} fallback,
                Address:{LiteralTransformOnly:true,Position.W.Value:0 or 1} local}&&
            fallback.ObjectId==local.ObjectGuid&&local.ObjectGuid!=Occurrence.ChildGuid&&
            Matrix4x4.Invert(owner,out var inverse))
        {
            // PC ecf52321, 0x140745D98..DC0: standalone GC_ADDRESS copies XYZ and writes
            // homogeneous 1. Restrict that W=0 case to this explicitly local fallback arm.
            // +59 clear at 0x140ACD6C4: replace the isolated owner, do not stack it.
            kind=SceneObjectAnchor.LocalAddress;
            correction=inverse*CinematicRigLayout.StandaloneAddress(local);
        }
        else if(row.Keys.Secondary!=0&&row.Keys.Secondary!=row.Keys.Primary&&p is {UseAnimOffset:1,RawMpaaFlag1:1}&&
            target is {Kind:MovieRelativeTargetKind.DirectObject,SelectedSlot:MovieAddressSlot.Primary,
                Primary:{ObjectId:>0} primary,Address:null}&&
            row.RelativeRole is {NestedKey:{Status:MovieAliasNestedKeyStatus.Unique,Key:{} guid}} alias&&
            alias.Key==row.Keys.Secondary&&primary.ObjectId==guid&&guid!=Occurrence.ChildGuid&&
            registry.SceneAddress(guid) is {} pin)
        {
            // PC 0x140ACD986: owner * reference. The sampled mesh already contains owner.
            kind=SceneObjectAnchor.RegistryAddress;
            correction=await ReadExternalAsync(source,pin,token).ConfigureAwait(false);
        }
        else throw new InvalidDataException("No qualified standalone scene reference.");

        float error=CheckPlacement(owner,correction,Occurrence.StoredWorld);
        clip.EnsureUnchanged();
        return new(this,row,kind,owner,correction,error);
    }

    internal static float CheckPlacement(Matrix4x4 owner,Matrix4x4 correction,Matrix4x4 occurrence)
    {
        var placed=owner*correction;
        if(!Rigid(owner)||!Rigid(correction)||!Rigid(placed)||!Rigid(occurrence))
            throw new InvalidDataException("Scene placement requires finite rigid matrices.");
        float error=SceneTransformMath.ToSource(placed).Elements.Zip(SceneTransformMath.ToSource(occurrence).Elements,
            (a,b)=>Math.Abs(a-b)).Max();
        if(!(error<=.00001f))throw new InvalidDataException("Clip placement differs from the stored scene occurrence.");
        return error;
    }

    internal void CheckSceneClip()=>clip.EnsureUnchanged();

    private async Task<Matrix4x4> ReadExternalAsync(ArchiveSnapshot source,CinematicAuthoredDeclaration pin,CancellationToken token)
    {
        if(pin.CollectionSource.Length is <=0 or >1048576||pin.GroupSource.Length is <=0 or >GameObjectRegistryReader.MaximumGroupBytes)
            throw new InvalidDataException("Scene address source exceeds its limit.");
        using var scratch=MemoryBudget.Reserve(GameObjectRegistryReader.MaximumGroupDecodeBytes+pin.GroupSource.Length*2+
            pin.CollectionSource.Length*4+1048576,"external scene address validation");
        var resolver=new ArchiveResourceResolver(source);
        async Task<byte[]> Read(ResourceIdentity id,uint type,uint nativeId,SourceExtent extent)
        {
            var record=source.RequireRecord(id.Ordinal);
            if(record.Type!=type||record.Id!=nativeId||record.Offset!=extent.Offset||record.VolumeName!=extent.RelativeSource||
                record.StoredSize!=extent.Length||id.IndexContentId!=Occurrence.Revision.IndexContentId||id.MemberPath!=null)
                throw new InvalidDataException("Foreign scene address source.");
            var data=await resolver.ReadAsync(id,0,(int)extent.Length,token).ConfigureAwait(false);
            if(Hash(data)!=extent.PayloadSha256)throw new ArchiveException("SourceChanged","The external scene address changed.");
            return data;
        }
        var raw=await Read(pin.Collection,19001,pin.CollectionNativeId,pin.CollectionSource).ConfigureAwait(false);
        var collection=GameObjectRegistryReader.ReadCollection(raw,pin.Collection,Occurrence.Revision,pin.CollectionNativeId,pin.CollectionSource,token);
        if(collection.Members.Where(m=>m.Type==19000&&m.Id==pin.GroupNativeId).Take(2).ToArray() is not [var member]||
            member.Extent!=pin.MembershipExtent)throw new InvalidDataException("Scene address membership is ambiguous.");
        var bytes=await Read(pin.Group,19000,pin.GroupNativeId,pin.GroupSource).ConfigureAwait(false);
        var address=GameObjectRegistryReader.ReadLiteralAddress(bytes,Occurrence.Revision,pin.GroupSource,pin.Guid,pin.GuidExtent,token);
        return CinematicRigLayout.StandaloneAddress(address);
    }
}

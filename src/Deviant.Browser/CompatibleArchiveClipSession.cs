using Deviant.Core;
using System.Numerics;
using Deviant.Assets;
using Deviant.Formats.Animation;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

/// <summary>Scoped user-chosen clip, not an actor-owned animation association.</summary>
public sealed record CompatibleArchiveClipSelector(long ContainerOrdinal, uint NativeId, string? ExactMemberPath = null, bool TopLevelInline = false, string? InlineSha256 = null);

public sealed record CompatibleArchiveClipChoice(CompatibleArchiveClipSelector Selector, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Checks one native container and one selected rig. No archive-wide guessing or actor attribution.</summary>
public sealed partial class CompatibleArchiveClipSession : IDisposable
{
    private List<IDisposable>? owned;
    private readonly NativeContainerLease rigContainer;
    private readonly Action validateClipSource;
    private readonly NativeSkeletonBindingSession.NativeSkeletonBindingLease rigLease;
    private readonly AssetMemoryBudget budget;
    private readonly NativeAnimationReferencePose reference;
    private readonly IReadOnlyDictionary<int, string> jointKeys;
    private bool HasOwnerTrack { get; init; }
    public CompatibleArchiveClipSelector Selector { get; }
    public AssetDescriptor Descriptor { get; }
    public NativeAnimationRigBinding Binding { get; }
    public float? OwnerOnlyMotionWitnessSeconds { get; private set; }
    public NativeModelFbxSkeletonInputs Skin { get; }
    public NativeContainerLease ModelContainer => rigContainer;
    internal NativeInlineAnimationClipSession? ExactInlineSource=>owned?.OfType<NativeInlineAnimationClipSession>().SingleOrDefault();
    private CompatibleArchiveClipSession(List<IDisposable> owned, NativeContainerLease rigContainer,
        Action validateClipSource, NativeSkeletonBindingSession.NativeSkeletonBindingLease rigLease,
        NativeAnimationRigBinding binding, NativeModelFbxSkeletonInputs skin, AssetDescriptor descriptor,
        IReadOnlyDictionary<int,string> jointKeys, CompatibleArchiveClipSelector selector, AssetMemoryBudget budget, float? ownerOnlyMotionWitnessSeconds,NativeAnimationReferencePose reference)
    {
        this.owned=owned; this.rigContainer=rigContainer; this.validateClipSource=validateClipSource; this.rigLease=rigLease;
        Binding=binding; Skin=skin; Descriptor=descriptor; this.jointKeys=jointKeys; Selector=selector; this.budget=budget; this.reference=reference; OwnerOnlyMotionWitnessSeconds=ownerOnlyMotionWitnessSeconds;
    }
    public static async Task<IReadOnlyList<CompatibleArchiveClipChoice>> ListAsync(ArchiveSnapshot snapshot,
        long ordinal, AssetMemoryBudget budget, CancellationToken token=default)
    {
        ValidateOrdinal(snapshot, ordinal);
        using var container=await NativeContainerLease.OpenMetadataAsync(snapshot,new(snapshot.IndexContentId,ordinal),budget,token).ConfigureAwait(false);
        var candidates=container.Directory.Objects.Where(f=>f.NativeType==NativeAnimationDataReader.NativeType).Take(2049).ToArray();
        if(candidates.Length>2048)throw new InvalidDataException("CompatibleClipContainerLimit");
        container.EnsureUnchanged();
        return Array.AsReadOnly(candidates.Select(f=>new CompatibleArchiveClipChoice(new(ordinal,f.NativeId,f.Identity.MemberPath),
            $"Clip {f.NativeId} · {f.Identity.MemberPath}")).ToArray());
    }

    public static async Task<CompatibleArchiveClipSession> OpenAsync(ArchiveSnapshot snapshot,
        CharacterModelBindingResult selectedBinding, RenderMesh mesh, CompatibleArchiveClipSelector selector,
        AssetMemoryBudget budget, CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(selectedBinding); ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(selector); ArgumentNullException.ThrowIfNull(budget); token.ThrowIfCancellationRequested();
        ValidateOrdinal(snapshot,selector.ContainerOrdinal);
        var owned=new List<IDisposable>();
        T Own<T>(T value) where T:IDisposable { owned.Add(value);return value; }
        try
        {
            var revision=new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp);
            if(selectedBinding.Revision!=revision||mesh.Pose is not null||mesh.SkinAttributes is null||
                mesh.Identity.IndexContentId!=revision.IndexContentId)
                throw new InvalidDataException("CompatibleClipModelSourceMismatch");
            var rigContainer=Own(await NativeContainerLease.OpenMetadataAsync(snapshot,selectedBinding.ContainerIdentity,budget,token).ConfigureAwait(false));
            var rigSession=Own(await NativeSkeletonBindingSession.FromContainerAsync(rigContainer,selectedBinding,revision,token).ConfigureAwait(false));
            var rigLease=Own(rigSession.AcquireLease());
            var doc=rigLease.Binding??throw new InvalidDataException("CompatibleClipRigUnavailable");
            var body=rigLease.NodeArray??throw new InvalidDataException("CompatibleClipReferenceUnavailable");
            AnimationWideSamples samples;
            ResourceIdentity clipIdentity;SourceRevision clipRevision;IReadOnlyList<SourceExtent> clipExtents;Action validateClip;
            CompatibleArchiveClipSelector actualSelector;
            if(selector.TopLevelInline)
            {
                if(selector.ExactMemberPath is not null)throw new InvalidDataException("Inline clip cannot name a container member.");
                var inline=Own(await NativeInlineAnimationClipSession.OpenAsync(snapshot,new(snapshot.IndexContentId,selector.ContainerOrdinal),selector.NativeId,budget,selector.InlineSha256,token).ConfigureAwait(false));
                samples=inline.Samples;clipIdentity=inline.Identity;clipRevision=inline.Revision;clipExtents=[inline.Extent];validateClip=inline.EnsureUnchanged;
                actualSelector=selector with{InlineSha256=inline.Extent.PayloadSha256};
            }
            else
            {
                if(selector.InlineSha256 is not null)throw new InvalidDataException("A container clip cannot name an inline digest.");
                var clipContainer=Own(await NativeContainerLease.OpenAsync(snapshot,new(snapshot.IndexContentId,selector.ContainerOrdinal),budget,token).ConfigureAwait(false));
                var frames=clipContainer.Directory.Objects.Where(f=>f.NativeType==NativeAnimationDataReader.NativeType&&f.NativeId==selector.NativeId&&(selector.ExactMemberPath is null||f.Identity.MemberPath==selector.ExactMemberPath)).Take(2).ToArray();
                if(frames.Length!=1)throw new InvalidDataException(frames.Length==0?"CompatibleClipNotFound":"CompatibleClipAmbiguous");
                var frame=frames[0];
                Own(budget.Reserve(checked(frame.RawPayload.Length*48L+65536),"clip decode metadata"));
                var decoded=new NativeAnimationDataReader().Decode(frame,clipContainer.Revision,clipContainer.SourceExtents,token:token).Value??throw new InvalidDataException("CompatibleClipMetadataUnavailable");
                var descriptor=AnimationVersion14Streams.ReadDescriptor(decoded,token);
                var stream=Own(NativeAnimationStreamReader.Read(clipContainer,frame.Identity,descriptor,token));
                samples=Own(AnimationWideSamples.Read(decoded,stream.Bytes,budget.Reserve,token));
                clipIdentity=frame.Identity;clipRevision=clipContainer.Revision;clipExtents=clipContainer.SourceExtents;validateClip=clipContainer.EnsureUnchanged;
                actualSelector=selector with{ExactMemberPath=frame.Identity.MemberPath};
            }
            using var scratch=budget.Reserve(checked(body.Nodes.Count*256L+4096),"source NODEAR reference globals");
            var globals=BuildReferenceGlobals(body,token);
            Own(budget.Reserve(checked(body.Nodes.Count*100L+4096),"animation reference pose"));
            var reference=NativeAnimationReferencePose.Create(body,globals,token:token);
            var motion=new NativeAnimationRigBinding(doc,samples,clipIdentity,clipRevision,reference);
            var skin=Own(NativeModelBindFbxInputs.Create(rigContainer,mesh,rigLease,budget,token));
            var keys=motion.Joints.ToDictionary(j=>j.NodeOrdinal,j=>string.Concat(doc.SkeletonIdentity.Key,"/joint/",j.NodeOrdinal.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            var geometry=skin.Geometry.Value??throw new InvalidDataException("CompatibleClipGeometryUnavailable");
            if(geometry.Primitives.Count!=mesh.Geometry.Primitives.Count || geometry.Primitives.Zip(mesh.Geometry.Primitives)
                .Any(pair=>pair.First.Key!=pair.Second.Key||pair.First.Positions.Count!=pair.Second.Positions.Count))
                throw new InvalidDataException("CompatibleClipPreviewGeometryMismatch");
            var label=$"Compatible archive clip {selector.ContainerOrdinal}:{selector.NativeId} (actor unverified)";
            var asset=new AssetDescriptor(clipIdentity,revision,"compatible-native-animation",label,null,AssetAvailability.Available,
                AssetCompleteness.Partial,AssetCapabilities.Preview|AssetCapabilities.Fbx,[],clipExtents,
                DurationSeconds:motion.Timing.Duration,Reason:"Key-compatible with selected model; original actor assignment not established.");
            var ownerWitness=motion.FindOwnerOnlyMotionWitness(token);
            // RootLocalAt returns identity both for an absent track and an authored identity.
            // AnimationWideSamples has already verified that the track keys are sorted and unique.
            var session=new CompatibleArchiveClipSession(owned,rigContainer,validateClip,rigLease,motion,skin,asset,keys,actualSelector,budget,ownerWitness,reference)
                {HasOwnerTrack=samples.Tracks[0].Key==0};
            session.EnsureUnchanged();
            // The owner-only default is optional. Validate its actual frame path
            // at the proven witness; an unsupported owner transform must not
            // stop an otherwise valid ordinary in-place preview.
            try
            {
                using(var first=session.CreateFrame(0,ownerWitness is null,token)){}
                using(var later=session.CreateFrame(ownerWitness??motion.Timing.Duration/2,ownerWitness is null,token)){}
            }
            catch(InvalidDataException) when(ownerWitness is not null)
            {
                session.OwnerOnlyMotionWitnessSeconds=null;
                using(var first=session.CreateFrame(0,true,token)){}
                using(var middle=session.CreateFrame(motion.Timing.Duration/2,true,token)){}
            }
            return session;
        }
        catch { for(int i=owned.Count-1;i>=0;i--)owned[i].Dispose();throw; }
    }
    public void EnsureUnchanged()
    {
        ObjectDisposedException.ThrowIf(owned is null,this);
        rigContainer.EnsureUnchanged();rigLease.EnsureUnchanged();validateClipSource();
    }
    public ModelAnimationFrame CreateFrame(float seconds,bool inPlace,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();EnsureUnchanged();
        var frame=ModelAnimationFrame.Create(Skin.Geometry.Value??throw new InvalidDataException("CompatibleClipGeometryUnavailable"),
            Skin.Skeleton,Binding,jointKeys,seconds,inPlace,budget,token);
        try { EnsureUnchanged();return frame; }catch {frame.Dispose();throw;}
    }
    internal ModelAnimationFrame CreateIsolatedFrame(float seconds,CancellationToken token,bool inPlace=true)
    {
        token.ThrowIfCancellationRequested();EnsureUnchanged();
        var frame=ModelAnimationFrame.CreateIsolated(Skin.Geometry.Value??throw new InvalidDataException("CompatibleClipGeometryUnavailable"),
            Skin.Skeleton,Binding,jointKeys,seconds,HasOwnerTrack,budget,token,inPlace);
        try { EnsureUnchanged();return frame; }catch {frame.Dispose();throw;}
    }
    internal NativeAnimationRigBinding.ExperimentalReferenceOverlay? ReconstructExperimental(IReadOnlyList<(NativeInlineAnimationClipSession Clip,Deviant.Formats.Narrative.MovieTimelineAction Action)> sources,double timeline,CancellationToken token)
    {
        EnsureUnchanged();var rig=rigLease.Binding??throw new InvalidDataException("Experimental rig unavailable.");var body=rigLease.NodeArray??throw new InvalidDataException("Experimental reference unavailable.");
        using var scratch=budget.Reserve(checked(65536+body.Nodes.Count*2048L),"experimental joint projection scratch");
        var audit=NativeAnimationRigBinding.AuditBoundCompactSelectors(rig,body,Binding.Revision,token);if(audit is null)return null;
        var inputs=new List<NativeAnimationRigBinding.ExperimentalTimedSource>();
        foreach(var (clip,action) in sources){var projection=NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,clip,action.AnimationPlaybackProfile,Binding.Revision,token);if(projection is null)return null;inputs.Add(new(projection,clip,action));}
        return NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,timeline,Binding.Revision,token);
    }
    internal ModelAnimationFrame CreateExperimentalFrame(NativeAnimationRigBinding.ExperimentalReferenceOverlay overlay,CancellationToken token,bool inPlace=true)
    {
        token.ThrowIfCancellationRequested();EnsureUnchanged();var frame=ModelAnimationFrame.CreateExperimental(Skin.Geometry.Value??throw new InvalidDataException("Experimental geometry unavailable."),Skin.Skeleton,Binding,jointKeys,overlay,budget,token,inPlace);
        try{EnsureUnchanged();return frame;}catch{frame.Dispose();throw;}
    }
    public Task<NativeModelAnimationFbxInputs> CreateFbxInputsAsync(CancellationToken token=default)=>
        CreateFbxInputsAsync(Descriptor.Label,token);

    public async Task<NativeModelAnimationFbxInputs> CreateFbxInputsAsync(string clipName,CancellationToken token=default)
    {
        EnsureUnchanged();
        return await NativeModelAnimationFbxInputs.CreateAsync(Binding,Skin.Skeleton,jointKeys,clipName,budget,
            ct=>{ct.ThrowIfCancellationRequested();EnsureUnchanged();return Task.CompletedTask;},token:token).ConfigureAwait(false);
    }
    public void Dispose()
    {
        var resources=Interlocked.Exchange(ref owned,null);if(resources is null)return;
        for(int i=resources.Count-1;i>=0;i--)resources[i].Dispose();
    }
    private static void ValidateOrdinal(ArchiveSnapshot snapshot,long ordinal)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if(ordinal<0||ordinal>=snapshot.Records.Count)throw new ArgumentOutOfRangeException(nameof(ordinal),"Choose an existing archive container ordinal.");
    }
    private static Matrix4x4[] BuildReferenceGlobals(NativeNodeArrayBodyDocument body,CancellationToken token)
    {
        // NODEAR v14 source component layout and hierarchy, matching existing native rig composition.
        var nodes=body.Nodes;var locals=new Matrix4x4[nodes.Count];var globals=new Matrix4x4[nodes.Count];var state=new byte[nodes.Count];
        var path=new Stack<int>();
        for(int i=0;i<nodes.Count;i++)
        {
            token.ThrowIfCancellationRequested();var node=nodes[i];
            if(node.Ordinal!=i||node.StoredParent!=uint.MaxValue&&node.StoredParent>=nodes.Count)
                throw new InvalidDataException("CompatibleClipReferenceHierarchyInvalid");
            locals[i]=Matrix4x4.CreateScale(node.Components.BasisScale())*Matrix4x4.CreateFromQuaternion(node.Components.QuaternionXyzw())*Matrix4x4.CreateTranslation(node.Components.Translation());
        }
        for(int i=0;i<nodes.Count;i++)
        {
            token.ThrowIfCancellationRequested();int current=i;
            while(current>=0&&state[current]!=2)
            {
                if(state[current]==1)throw new InvalidDataException("CompatibleClipReferenceHierarchyCycle");
                state[current]=1;path.Push(current);var parent=nodes[current].StoredParent;current=parent==uint.MaxValue?-1:checked((int)parent);
            }
            while(path.TryPop(out current))
            {
                var parent=nodes[current].StoredParent;
                globals[current]=locals[current]*(parent==uint.MaxValue?Matrix4x4.Identity:globals[(int)parent]);state[current]=2;
            }
        }
        return globals;
    }
}

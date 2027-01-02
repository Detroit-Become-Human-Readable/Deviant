using System.Numerics;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Animation;

namespace Deviant.Browser;

/// <summary>One complete frame. Actor vertices and object matrices both already include their own stored root.</summary>
public sealed class CinematicActorSceneFrame:IDisposable
{
    private ModelAnimationFrame? actor;
    private IReadOnlyDictionary<string,Matrix4x4>? matrices;
    private IDisposable? memory;
    public CinematicActorScenePlan Plan {get;}
    public double TimelineSeconds {get;}
    public float ActorSeconds {get;}
    public float ObjectSeconds {get;}
    // Already baked into ActorPose. Exposed only for scene coordinate comparisons.
    public Matrix4x4 ActorRoot {get;}
    public ModelAnimationFrame ActorPose=>actor??throw new ObjectDisposedException(nameof(CinematicActorSceneFrame));
    public IReadOnlyDictionary<string,Matrix4x4> ObjectTransforms=>matrices??throw new ObjectDisposedException(nameof(CinematicActorSceneFrame));

    internal CinematicActorSceneFrame(CinematicActorScenePlan plan,double timeline,float actorSeconds,float objectSeconds,
        ModelAnimationFrame pose,IReadOnlyDictionary<string,Matrix4x4> transforms,Matrix4x4 actorRoot,IDisposable lease)
    {
        Plan=plan;TimelineSeconds=timeline;ActorSeconds=actorSeconds;ObjectSeconds=objectSeconds;
        actor=pose;matrices=transforms;ActorRoot=actorRoot;memory=lease;
    }

    public void Dispose()
    {
        matrices=null;
        Interlocked.Exchange(ref actor,null)?.Dispose();
        Interlocked.Exchange(ref memory,null)?.Dispose();
    }
}

/// <summary>Read-only estimate from the exact list, scene occurrence and absolute actor.
/// Does not claim runtime substitution, attachment, collision or visibility.</summary>
public sealed class CinematicActorSceneSession:IDisposable
{
    private readonly object gate=new();
    private readonly CinematicSequenceSession.Actor actor;
    private readonly EnvironmentRolePreview scene;
    private readonly Matrix4x4 owner;
    private readonly Action checkSource;
    private bool disposed;
    public CinematicActorScenePlan Plan {get;}
    public RenderAssetSnapshot ActorModel=>actor.Model;
    public GeometryAsset SceneGeometry=>scene.Geometry;
    public SceneAuthoredPathReceipt Occurrence=>scene.Occurrence;
    public bool UsesAbsoluteObject {get;}
    public CinematicSceneReference? SceneReference {get;}
    public string? ReferenceRefusal=>SceneReference==null?scene.ReferenceRefusal:null;

    public CinematicMaterialBindings BorrowActorMaterials(CancellationToken token=default)
        =>CinematicMaterialBindings.BorrowActor(ActorModel,EnsureCurrent,token);

    public Task<CinematicMaterialBindings> OpenObjectMaterialsAsync(NativeModelSession models,CancellationToken token=default)
        =>CinematicMaterialBindings.OpenObjectAsync(models,scene,EnsureCurrent,token);

    private CinematicActorSceneSession(CinematicActorScenePlan plan,CinematicSequenceSession.Actor actor,
        EnvironmentRolePreview scene,bool absolute,Matrix4x4 owner,Action current)
    {
        Plan=plan;this.actor=actor;this.scene=scene;UsesAbsoluteObject=absolute;this.owner=owner;checkSource=current;
        SceneReference=scene.ReferenceFor(owner);
    }

    public static async Task<CinematicActorSceneSession> OpenAsync(ArchiveSnapshot source,MovieCinematicBulkIndex index,
        CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility,CinematicCutsceneEntry entry,
        ICatalogReferenceProvider references,NativeModelSession models,AssetMemoryBudget budget,CancellationToken cancellation=default)
    {
        cancellation.ThrowIfCancellationRequested();
        index.EnsureCurrent(source);registry.EnsureCurrent(source);
        if(entry.Revision!=index.Revision||references.Revision!=entry.Revision||models.Revision!=entry.Revision||
            !ReferenceEquals(budget,models.MemoryBudget)||!ReferenceEquals(budget,references.SharedMemoryBudget)||
            !index.Cutscenes.Any(e=>ReferenceEquals(e,entry))||
            CinematicActorScenePlan.TryPlan(entry,registry,compatibility) is not {} plan||
            !index.Rows.Any(a=>ReferenceEquals(plan.Actor.ExactRow,a))||
            !index.Rows.Any(a=>ReferenceEquals(plan.SceneObject.ExactRow,a)))
            throw new InvalidDataException("No complete actor and scene object pair on the selected source.");

        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token=timeout.Token;
        long charged=0;
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,count)=>
        {
            token.ThrowIfCancellationRequested();
            if(count<=0||Interlocked.Add(ref charged,count)>(256L<<20))
                throw new ArchiveException("ActorSceneLimit","Actor and scene preview exceeds its read limit.");
        });
        await using var loading=ArchiveSourceSession.Acquire(source,budget.Reserve);
        bool absolute=await plan.VerifyAsync(source,budget,token).ConfigureAwait(false);
        var request=AuthoredCinematicClipRequest.Create(source,index,registry,compatibility,plan.Actor.ExactRow!,true,entry);
        EnvironmentRolePreview? scene=null;
        CinematicSequenceSession.Actor? actor=null;
        try
        {
            // Resolve the large transient registry proof before retaining actor geometry.
            scene=await EnvironmentRolePreview.OpenCoreAsync(source,index,registry,plan.SceneObject.ExactRow!,budget,token,
                allowDirectRotation:absolute).ConfigureAwait(false);
            var owner=scene.VerifyActorSceneRoot(absolute,token);
            actor=await CinematicSequenceSession.OpenActorAsync(source,request,references,models,budget,token).ConfigureAwait(false);
            if(actor.Request.Action!=plan.Actor.ExactRow||actor.Clip.Descriptor.Identity!=request.Clip||
                actor.Clip.Binding.SkeletonIdentity!=request.SourceRig||actor.Clip.Binding.Revision!=entry.Revision||
                !actor.Clip.Binding.HasAbsoluteOwner||actor.Segment.TimelineStart!=plan.Start||actor.Segment.TimelineEnd!=plan.End||
                scene.PreviewSegment.TimelineStart!=plan.Start||scene.PreviewSegment.TimelineEnd!=plan.End||
                scene.Occurrence.ChildGuid==request.Role.ObjectGuid||scene.Occurrence.Revision!=entry.Revision||
                !ReferenceEquals(scene.MemoryBudget,budget)||!ReferenceEquals(actor.Model.MemoryBudget,budget))
                throw new InvalidDataException("The actor rig, source, clock or scene reference changed.");

            var packages=scene.Occurrence.CatalogOccurrences.SelectMany(c=>new[]
                {source.RequireRecord(c.Catalog.Ordinal).Package,source.RequireRecord(c.Companion.Ordinal).Package}).ToHashSet();
            var volumes=source.Volumes.Where(v=>packages.Contains(v.Package)).ToArray();
            var stamps=new FileRevisionProvider();
            void Check()
            {
                request.EnsureCurrent(source);
                foreach(var v in volumes)if(stamps.Capture(v.FilePath)!=v.Stamp)
                    throw new ArchiveException("SourceChanged","A scene catalog or instance changed.");
            }

            var session=new CinematicActorSceneSession(plan,actor,scene,absolute,owner,Check);
            using(session.SampleAt(plan.Start,token)){}
            using(session.SampleAt(plan.Start+(plan.End-plan.Start)*.5,token)){}
            using(session.SampleAt(Math.BitDecrement(plan.End),token)){}
            loading.Session.EnsureCurrent();index.EnsureCurrent(source);registry.EnsureCurrent(source);
            token.ThrowIfCancellationRequested();
            actor=null;scene=null;
            return session;
        }
        finally{try{actor?.Dispose();}finally{scene?.Dispose();}}
    }

    public void EnsureCurrent()
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            checkSource();actor.Clip.EnsureUnchanged();scene.CheckSceneClip();
        }
    }

    public CinematicActorSceneFrame SampleAt(double time,CancellationToken token=default)
    {
        lock(gate)
        {
            token.ThrowIfCancellationRequested();EnsureCurrent();
            if(!Plan.Contains(time))throw new ArgumentOutOfRangeException(nameof(time));
            float a=actor.Segment.SourceSeconds(time-actor.Segment.TimelineStart);
            float b=scene.PreviewSegment.SourceSeconds(time-scene.PreviewSegment.TimelineStart);
            if(!actor.Clip.Binding.HasRigidOwnerSample(a))throw new InvalidDataException("Nonrigid actor root.");
            var lease=scene.MemoryBudget.Reserve(checked(65536+scene.Geometry.Primitives.Count*512L),"actor and scene frame");
            ModelAnimationFrame? pose=null;
            try
            {
                pose=actor.Clip.CreateFrame(a,false,token);
                var world=scene.WorldPose(b,token);
                if(world[0]!=owner||pose.Revision!=Plan.Entry.Revision||pose.Primitives.Count==0||
                    actor.Clip.Skin.Skeleton.Skins.Count!=pose.Primitives.Count)
                    throw new InvalidDataException("Actor or object no longer matches the verified source.");
                var matrices=new Dictionary<string,Matrix4x4>(StringComparer.Ordinal);
                foreach(var part in SceneGeometry.Primitives)
                {
                    token.ThrowIfCancellationRequested();
                    var value=scene.PrimitiveWorld(part.Key,world);
                    if(!MixedPreviewFrameSampler.ValidItemMatrix(value)||!matrices.TryAdd(part.Key,value))
                        throw new InvalidDataException("Missing or duplicated scene object primitive.");
                }
                EnsureCurrent();token.ThrowIfCancellationRequested();
                return new(Plan,time,a,b,pose,matrices.AsReadOnly(),actor.Clip.Binding.RootLocalAt(a),lease);
            }
            catch{pose?.Dispose();lease.Dispose();throw;}
        }
    }

    public void Dispose()
    {
        lock(gate)
        {
            if(disposed)return;
            disposed=true;
            try{actor.Dispose();}finally{scene.Dispose();}
        }
    }
}

public sealed partial class EnvironmentRolePreview
{
    // PC ecf52321 1403F3430..346B checks the exact key and selector. 1403F3518,
    // 1403F369C and 1403F37F4 write rotation, translation and scale, including
    // stored constants. At 1403F386B a clear 0x40 bypasses reference composition.
    // Only the paired, absolute, fixed-owner profile can differ from rest.
    private static bool QualifiedDirectRotation(AnimationWideSamples samples,int track,SceneHierarchyNode node,CancellationToken token)
    {
        if((node.Record.Flags&1)!=0||node.Record.ParentAttachmentIndex>=0||node.Record.Word172==0||
            node.Record.Word172!=node.Record.Word176||samples.Tracks[track].Key!=node.Record.Word172||
            samples.Tracks[track].Flags!=0x16||samples.Tracks.Count(t=>t.Flags==0x16)!=1||
            samples.Tracks.Any(t=>t.Flags is not (0x14 or 0x16)))return false;
        // The independent native proof covers only the normalized, near-linear arm.
        var first=samples.RawSample(0,track);
        var previous=first.Rotation;
        for(int i=1;i<samples.Timing.Count;i++)
        {
            token.ThrowIfCancellationRequested();
            var next=samples.RawSample(i,track);
            if(next.Translation!=first.Translation||next.Scale!=first.Scale||
                !(Math.Abs(Vector4.Dot(next.Rotation,previous))>=.999f))return false;
            previous=next.Rotation;
        }
        return true;
    }

    internal Matrix4x4 VerifyActorSceneRoot(bool absolute,CancellationToken token)
    {
        var samples=clip.Samples;
        if(samples.Tracks[0] is not {Key:0,Flags:0x14}||samples.Tracks.Skip(1).Any(t=>t.Flags is not (0x14 or 0x16))||
            samples.Tracks.Count(t=>t.Flags==0x16)>1||Occurrence.RegistryBinding?.Root==null||!Rigid(Occurrence.StoredWorld))
            throw new InvalidDataException("Unsupported scene object root or child profile.");
        var root=WorldPose(PreviewSegment.SourceSeconds(0),token)[0];
        for(int i=1;i<samples.Timing.Count;i++)
        {
            token.ThrowIfCancellationRequested();
            if(samples.RawSample(i,0)!=samples.RawSample(0,0))throw new InvalidDataException("Changing object owner.");
        }
        if(!absolute)CheckPlacement(root,Matrix4x4.Identity,Occurrence.StoredWorld);
        return root;
    }
}

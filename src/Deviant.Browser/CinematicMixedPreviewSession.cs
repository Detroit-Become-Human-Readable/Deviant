using System.Collections.ObjectModel;
using System.Numerics;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>One isolated character plus one isolated rigid item. No actor-relative, scene-world,
/// attachment, material or runtime scene execution is inferred.</summary>
public sealed class CinematicMixedPreviewSession : IDisposable
{
    private readonly MixedPreviewFrameSampler sampler;
    public CinematicMixedPreviewPlan Plan{get;}
    public RenderAssetSnapshot ActorModel{get;}
    public GeometryAsset ItemGeometry{get;}
    private CinematicMixedPreviewSession(CinematicMixedPreviewPlan plan,RenderAssetSnapshot actorModel,GeometryAsset itemGeometry,MixedPreviewFrameSampler sampler)
    {Plan=plan;ActorModel=actorModel;ItemGeometry=itemGeometry;this.sampler=sampler;}

    public static async Task<CinematicMixedPreviewSession> OpenAsync(ArchiveSnapshot source,MovieCinematicBulkIndex index,
        CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility,CinematicCutsceneEntry entry,
        ICatalogReferenceProvider provider,NativeModelSession models,AssetMemoryBudget budget,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        if(entry.Revision!=revision||index.Revision!=revision||!index.Cutscenes.Any(e=>ReferenceEquals(e,entry))||
            !ReferenceEquals(provider.SharedMemoryBudget,budget)||!ReferenceEquals(models.MemoryBudget,budget)||
            provider.Revision!=revision||models.Revision!=revision||
            CinematicMixedPreviewPlanner.TryPlan(entry,registry,compatibility,token) is not {} plan)
            throw new InvalidDataException("No exact mixed character and uniquely declared stored item interval is retained.");
        index.EnsureCurrent(source);registry.EnsureCurrent(source);
        var actorRow=plan.Actor.ExactRow!;var itemRow=plan.Item.ExactRow!;var item=plan.ItemLink;
        if(!index.Rows.Any(r=>ReferenceEquals(r,actorRow))||!index.Rows.Any(r=>ReferenceEquals(r,itemRow))||
            !itemRow.StoredItems.Any(i=>ReferenceEquals(i,item)))
            throw new InvalidDataException("Mixed source membership changed.");
        using var loading=ArchiveSourceSession.Acquire(source,budget.Reserve);
        var script=Row(entry.Script,4288,MovieTimelineReader.MaximumBulkInputBytes);
        var catalog=Row(item.Model.Catalog,3,9260,item.Target.CatalogId);
        var clip=Row(itemRow.Clip!,2033,8*1024*1024,itemRow.RawClip.Id);
        _=Row(item.Model.Container!,29,long.MaxValue);
        var extents=new[]{Extent(script,entry.ScriptSha256),Extent(catalog,item.Model.CatalogSha256!),Extent(clip,item.Tracks.ClipSha256!)};
        MixedFreshProof proof;
        using(var scratch=budget.Reserve(checked(script.StoredSize*4L+16L*1024*1024),"mixed exact list clock proof"))
        {
            var raw=await new ArchiveResourceResolver(source).ReadAsync(entry.Script,0,(int)script.StoredSize,token).ConfigureAwait(false);
            proof=RevalidateStoredList(plan,raw,token);
        }
        var actorRequest=AuthoredCinematicClipRequest.Create(source,index,registry,compatibility,actorRow,true,entry);
        var owned=new List<IDisposable>();T Own<T>(T value) where T:IDisposable{owned.Add(value);return value;}
        try
        {
            Own(budget.Reserve(64*1024,"mixed preview session metadata"));
            var verifier=Own(await new SourceExtentVerifier().AcquireAsync(source,extents,token,32L*1024*1024).ConfigureAwait(false));
            var actor=Own(await CinematicSequenceSession.OpenActorAsync(source,actorRequest,provider,models,budget,token).ConfigureAwait(false));
            var rigid=Own(await NativeRigidItemAnimationSession.OpenAsync(source,index,itemRow,item,budget,token,previewStoredSegment:true).ConfigureAwait(false));
            if(!ReferenceEquals(actor.Request.Action,actorRow)||actor.Clip.Descriptor.Identity!=actorRow.Clip||rigid.Clip!=itemRow.Clip||
                rigid.Catalog!=item.Model.Catalog||rigid.Revision!=revision||rigid.PreviewSegment is not {} itemSegment||
                actor.Segment.TimelineStart!=proof.Actor.Clock.StartSeconds||actor.Segment.TimelineEnd!=proof.Actor.Clock.EndSeconds||
                itemSegment.TimelineStart!=proof.Item.Clock.StartSeconds||itemSegment.TimelineEnd!=proof.Item.Clock.EndSeconds)
                throw new InvalidDataException("Mixed exact source or bound occurrence clock changed.");
            var keys=rigid.Geometry.Primitives.Select(p=>p.Key).ToArray();
            void EnsureCurrent()
            {
                verifier.EnsureUnchanged();actor.Request.EnsureCurrent(source);
                actor.Clip.EnsureUnchanged();rigid.EnsureUnchanged();
            }
            IReadOnlyDictionary<string,Matrix4x4> RigidPose(float seconds,CancellationToken ct)
            {
                var hierarchy=rigid.WorldPose(seconds,ct);
                var transforms=new Dictionary<string,Matrix4x4>(StringComparer.Ordinal);
                foreach(string key in keys){ct.ThrowIfCancellationRequested();transforms.Add(key,rigid.PrimitiveWorld(key,hierarchy));}
                return transforms;
            }
            var sampled=new MixedPreviewFrameSampler(plan,actor.Segment,itemSegment,keys,rigid.NodeIdentities.Count,budget,
                EnsureCurrent,(seconds,ct)=>actor.Clip.CreateIsolatedFrame(seconds,ct,inPlace:true),RigidPose,owned.ToArray());
            owned.Clear();
            try
            {
                // Both tiles must actually coexist at the exact shared interval before returning a session.
                using(var first=sampled.SampleAt(plan.Start,token)){}
                using(var mid=sampled.SampleAt(plan.Start+(plan.End-plan.Start)*.5,token)){}
                using(var last=sampled.SampleAt(Math.BitDecrement(plan.End),token)){}
                token.ThrowIfCancellationRequested();
                return new(plan,actor.Model,rigid.Geometry,sampled);
            }
            catch{sampled.Dispose();throw;}
        }
        finally{for(int i=owned.Count-1;i>=0;i--)owned[i].Dispose();}

        ResourceRecord Row(ResourceIdentity id,uint type,long maximum,uint? nativeId=null)
        {
            if(id.IndexContentId!=revision.IndexContentId||id.MemberPath is not null||source.FindRecord(id.Ordinal) is not {Validity:ResourceValidity.Valid} row||
                row.Type!=type||row.StoredSize<=0||row.StoredSize>maximum||nativeId is uint wanted&&wanted!=row.Id||
                source.Records.Count(r=>r.Type==type&&r.Id==row.Id)!=1)throw new InvalidDataException("Mixed source row unavailable or ambiguous.");
            return row;
        }
        static SourceExtent Extent(ResourceRecord row,string hash)=>new(row.VolumeName,row.Offset,row.StoredSize,hash);
    }

    public CinematicMixedPreviewFrame SampleAt(double timelineSeconds,CancellationToken token=default)=>sampler.SampleAt(timelineSeconds,token);
    public void EnsureCurrent()=>sampler.EnsureCurrent();
    public void Dispose()=>sampler.Dispose();

    internal sealed record MixedFreshProof(AuthoredCinematicSegmentSpec Actor,AuthoredCinematicSegmentSpec Item);
    internal static MixedFreshProof RevalidateStoredList(CinematicMixedPreviewPlan plan,byte[] bytes,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();var entry=plan.Entry;
        if(bytes.Length>MovieTimelineReader.MaximumBulkInputBytes||entry.ListStart<0||entry.ListEnd<=entry.ListStart||
            entry.ListEnd>entry.TrailerStart||entry.TrailerStart>bytes.Length||Hash(bytes)!=entry.ScriptSha256||
            Hash(bytes.AsSpan(entry.TrailerStart))!=entry.TrailerSha256)
            throw new ArchiveException("SourceChanged","Mixed source script or trailer digest changed.");
        var doc=new MovieTimelineReader().DecodePrefix(4288,bytes,entry.ListStart,entry.ListEnd,token);
        if(!doc.Complete||doc.ListEnd!=entry.ListEnd||doc.ListSha256!=entry.ListSha256||doc.DeclaredActionCount!=entry.DeclaredActions||
            doc.Actions.Count!=entry.QualifiedActions||entry.Activity is not {} activity||activity.Actions.Count!=entry.QualifiedAnimationActions)
            throw new InvalidDataException("Mixed complete stored list proof changed.");
        var exactClocks=activity.Actions.ToDictionary(c=>c.ActionIndex);
        var actual=doc.Actions.Where(a=>a.AnimationReference is not null).ToArray();
        if(actual.Length!=activity.Actions.Count)throw new InvalidDataException("Mixed animation action count changed.");
        foreach(var action in actual)
        {
            token.ThrowIfCancellationRequested();
            if(!exactClocks.TryGetValue(action.Index,out var clock)||clock.ExactRow is not {} row||
                !entry.ExactIndexedAnimations.Any(r=>ReferenceEquals(r,row))||
                row.ActionStart!=action.StartOffset||row.ActionEnd!=action.EndOffset||row.ActionSha256!=Hash(action.EncodedAction.Span)||
                action.StoredAliasKeys!=row.Keys||clock.RoleKey!=row.Keys.Primary||action.AnimationReference!=row.RawClip||
                action.PhysicalTiming.StartSeconds!=clock.Start||action.PhysicalTiming.EndSeconds!=clock.End||
                clock.DirectSegmentCandidate!=(AuthoredCinematicSegmentSpec.FromAction(action) is not null)||
                clock.OverlapProfile!=CinematicOverlapCensus.ClassifyProfile(action.AnimationPlaybackProfile))
                throw new InvalidDataException("Mixed stored action or clock proof changed.");
        }
        var finite=doc.Actions.Select(a=>a.PhysicalTiming).Where(c=>c.StartSeconds is not null&&c.EndSeconds is not null&&c.EndSeconds>=c.StartSeconds).ToArray();
        if(finite.Length==0||finite.Min(c=>c.StartSeconds!.Value)!=activity.Start||finite.Max(c=>c.EndSeconds!.Value)!=activity.End)
            throw new InvalidDataException("Mixed list clock bounds changed.");
        if(!exactClocks.TryGetValue(plan.Actor.ActionIndex,out var actorClock)||!exactClocks.TryGetValue(plan.Item.ActionIndex,out var itemClock)||
            actorClock!=plan.Actor||itemClock!=plan.Item||!ReferenceEquals(actorClock.ExactRow,plan.Actor.ExactRow)||
            !ReferenceEquals(itemClock.ExactRow,plan.Item.ExactRow)||!itemClock.ExactRow!.StoredItems.Any(i=>ReferenceEquals(i,plan.ItemLink)))
            throw new InvalidDataException("Mixed selected occurrence membership changed.");
        var actor=doc.Actions.Single(a=>a.Index==plan.Actor.ActionIndex);
        var item=doc.Actions.Single(a=>a.Index==plan.Item.ActionIndex);
        if(AuthoredCinematicSegmentSpec.FromAction(actor) is not {} actorSpec||AuthoredCinematicSegmentSpec.FromAction(item) is not {} itemSpec||
            actor.StoredAliasKeys?.ParentEntity!=0||item.StoredAliasKeys?.ParentEntity!=0)
            throw new InvalidDataException("Mixed source-only animation profile unavailable.");
        if(plan.ItemLink.Tracks.OwnerOnly)
        {
            if(CinematicOwnerTiming.From(actor) is not {} timing||CinematicOwnerTiming.From(item)!=timing||
                actorClock.ExactRow!.OwnerTiming!=timing||itemClock.ExactRow!.OwnerTiming!=timing||
                timing.Segment.Clock.StartSeconds!=plan.Start||timing.Segment.Clock.EndSeconds!=plan.End||
                !CinematicMixedPreviewPlanner.CompatibleReferences(actorClock.ExactRow,itemClock.ExactRow,timing.Absolute))
                throw new InvalidDataException("Independent owner and character clocks no longer agree.");
        }
        else if(CinematicOverlapCensus.ClassifyProfile(actor.AnimationPlaybackProfile)!=CinematicOverlapCensus.Profile.Candidate||
            !StrictRigidProfile(item.AnimationPlaybackProfile))
            throw new InvalidDataException("Mixed source-only animation profile unavailable.");
        var intervals=CinematicIntervalSweep.Plan(actual.Select(a=>new CinematicIntervalSweep.Action(a.Index,a.StoredAliasKeys?.Primary??0,
            a.PhysicalTiming.StartSeconds,a.PhysicalTiming.EndSeconds){Playback=a.AnimationPlaybackProfile}).ToArray(),activity.Start,activity.End,token);
        var shared=intervals.Where(i=>i.Start<plan.End&&i.End>plan.Start).ToArray();
        if(!double.IsFinite(plan.Start)||!double.IsFinite(plan.End)||plan.End<=plan.Start||shared.Length==0||
            shared[0].Start!=plan.Start||shared[^1].End!=plan.End||shared.Any(i=>i.UnknownRoleActive||
            i.UniqueActions.GetValueOrDefault(plan.Actor.RoleKey,-1)!=plan.Actor.ActionIndex||
            i.UniqueActions.GetValueOrDefault(plan.Item.RoleKey,-1)!=plan.Item.ActionIndex))
            throw new InvalidDataException("Mixed selected interval is no longer uniquely active.");
        return new(actorSpec,itemSpec);
    }
    internal static bool StrictRigidProfile(MovieAnimationPlaybackProfile? profile)=>
        CinematicOverlapCensus.ClassifyProfile(profile)==CinematicOverlapCensus.Profile.Candidate&&
        // Source-local tiles use raw independently validated tracks; no runtime retarget or animation offset is applied.
        profile is {AnimMask:0,SecondaryMaskRaw:0,BodyRetarget:0 or 1,UseAnimOffset:0 or 1};
    private static string Hash(ReadOnlySpan<byte> value)=>Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
}

/// <summary>One atomically admitted pair of exact isolated poses; caller owns the frame.
/// Rigid matrices are within the item's own source hierarchy, never the character or scene.</summary>
public sealed class CinematicMixedPreviewFrame : IDisposable
{
    private ModelAnimationFrame? actor;
    private IReadOnlyDictionary<string,Matrix4x4>? item;
    private IDisposable? reservation;
    public CinematicMixedPreviewPlan Plan{get;}
    public double TimelineSeconds{get;}
    public float ActorSourceSeconds{get;}
    public float ItemSourceSeconds{get;}
    public ResourceIdentity ActorClip=>Plan.Actor.ExactRow!.Clip!;
    public ResourceIdentity ItemClip=>Plan.Item.ExactRow!.Clip!;
    public ModelAnimationFrame ActorPose=>actor??throw new ObjectDisposedException(nameof(CinematicMixedPreviewFrame));
    public IReadOnlyDictionary<string,Matrix4x4> ItemPrimitiveTransforms=>item??throw new ObjectDisposedException(nameof(CinematicMixedPreviewFrame));
    internal CinematicMixedPreviewFrame(CinematicMixedPreviewPlan plan,double timeline,float actorSeconds,float itemSeconds,
        ModelAnimationFrame actor,IReadOnlyDictionary<string,Matrix4x4> item,IDisposable reservation)
    {Plan=plan;TimelineSeconds=timeline;ActorSourceSeconds=actorSeconds;ItemSourceSeconds=itemSeconds;this.actor=actor;this.item=item;this.reservation=reservation;}
    public void Dispose(){item=null;try{Interlocked.Exchange(ref actor,null)?.Dispose();}finally{Interlocked.Exchange(ref reservation,null)?.Dispose();}}
}

// This is the same atomic transaction used by the real session and detached fixtures.
internal sealed class MixedPreviewFrameSampler : IDisposable
{
    private readonly CinematicMixedPreviewPlan plan;
    private readonly AuthoredCinematicSegment actorSegment,itemSegment;
    private readonly string[] keys;
    private readonly int nodes;
    private readonly AssetMemoryBudget budget;
    private readonly Action ensureCurrent;
    private readonly Func<float,CancellationToken,ModelAnimationFrame> actor;
    private readonly Func<float,CancellationToken,IReadOnlyDictionary<string,Matrix4x4>> item;
    private IDisposable[]? owned;
    private readonly object sync=new();
    internal MixedPreviewFrameSampler(CinematicMixedPreviewPlan plan,AuthoredCinematicSegment actorSegment,AuthoredCinematicSegment itemSegment,
        string[] keys,int nodes,AssetMemoryBudget budget,Action ensureCurrent,Func<float,CancellationToken,ModelAnimationFrame> actor,
        Func<float,CancellationToken,IReadOnlyDictionary<string,Matrix4x4>> item,IDisposable[] owned)
    {
        if(!double.IsFinite(plan.Start)||!double.IsFinite(plan.End)||plan.End<=plan.Start||
            actorSegment.TimelineStart!=plan.Actor.Start||actorSegment.TimelineEnd!=plan.Actor.End||
            itemSegment.TimelineStart!=plan.Item.Start||itemSegment.TimelineEnd!=plan.Item.End||
            plan.Start<Math.Max(actorSegment.TimelineStart,itemSegment.TimelineStart)||plan.End>Math.Min(actorSegment.TimelineEnd,itemSegment.TimelineEnd)||
            keys.Length is <1 or >8192||keys.Any(string.IsNullOrWhiteSpace)||keys.Distinct(StringComparer.Ordinal).Count()!=keys.Length||nodes is <2 or >4096)
            throw new InvalidDataException("Mixed source frame admission has invalid clocks or rigid geometry scope.");
        this.plan=plan;this.actorSegment=actorSegment;this.itemSegment=itemSegment;this.keys=keys.ToArray();this.nodes=nodes;
        this.budget=budget;this.ensureCurrent=ensureCurrent;this.actor=actor;this.item=item;this.owned=owned;
    }
    internal CinematicMixedPreviewFrame SampleAt(double timeline,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock(sync)
        {
            ObjectDisposedException.ThrowIf(owned is null,this);token.ThrowIfCancellationRequested();
            if(!plan.Contains(timeline))throw new ArgumentOutOfRangeException(nameof(timeline));
            ensureCurrent();
            float actorSeconds=actorSegment.SourceSeconds(timeline-actorSegment.TimelineStart);
            float itemSeconds=itemSegment.SourceSeconds(timeline-itemSegment.TimelineStart);
            ModelAnimationFrame? pose=null;IDisposable? reservation=budget.Reserve(checked(4096L+keys.Length*256L+nodes*64L),"mixed rigid frame transforms");
            try
            {
                pose=actor(actorSeconds,token);token.ThrowIfCancellationRequested();
                if(pose.Revision!=plan.Entry.Revision||pose.Primitives.Count==0)throw new InvalidDataException("Mixed actor pose unavailable or foreign.");
                var transforms=item(itemSeconds,token);token.ThrowIfCancellationRequested();
                if(transforms.Count!=keys.Length)throw new InvalidDataException("Mixed rigid primitive transform count changed.");
                var exact=new Dictionary<string,Matrix4x4>(StringComparer.Ordinal);
                foreach(string key in keys)
                {
                    token.ThrowIfCancellationRequested();
                    if(!transforms.TryGetValue(key,out var matrix)||!ValidItemMatrix(matrix))throw new InvalidDataException("Mixed rigid primitive transform unavailable, nonfinite or non-affine.");
                    exact.Add(key,matrix);
                }
                ensureCurrent();token.ThrowIfCancellationRequested();
                var result=new CinematicMixedPreviewFrame(plan,timeline,actorSeconds,itemSeconds,pose,new ReadOnlyDictionary<string,Matrix4x4>(exact),reservation);
                pose=null;reservation=null;return result;
            }
            finally{try{pose?.Dispose();}finally{reservation?.Dispose();}}
        }
    }
    internal void EnsureCurrent(){lock(sync){ObjectDisposedException.ThrowIf(owned is null,this);ensureCurrent();}}
    public void Dispose()
    {
        lock(sync)
        {
            var prior=owned;if(prior is null)return;owned=null;
            List<Exception>? faults=null;
            for(int i=prior.Length-1;i>=0;i--)try{prior[i].Dispose();}catch(Exception error){(faults??=[]).Add(error);}
            if(faults is not null)throw new AggregateException(faults);
        }
    }
    internal static bool ValidItemMatrix(Matrix4x4 m)=>Finite(m)&&m.M14==0&&m.M24==0&&m.M34==0&&m.M44==1;
    private static bool Finite(Matrix4x4 m)=>
        float.IsFinite(m.M11)&&float.IsFinite(m.M12)&&float.IsFinite(m.M13)&&float.IsFinite(m.M14)&&
        float.IsFinite(m.M21)&&float.IsFinite(m.M22)&&float.IsFinite(m.M23)&&float.IsFinite(m.M24)&&
        float.IsFinite(m.M31)&&float.IsFinite(m.M32)&&float.IsFinite(m.M33)&&float.IsFinite(m.M34)&&
        float.IsFinite(m.M41)&&float.IsFinite(m.M42)&&float.IsFinite(m.M43)&&float.IsFinite(m.M44);
}

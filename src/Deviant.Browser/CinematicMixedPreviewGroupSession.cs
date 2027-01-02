using System.Collections.ObjectModel;
using System.Numerics;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>One or two isolated characters with one to three independently declared rigid items.
/// All selected sources must qualify together. No attachment or shared world placement is inferred.</summary>
public sealed partial class CinematicMixedPreviewGroupSession : IDisposable
{
    private readonly MixedGroupFrameSampler sampler;
    public CinematicMixedPreviewGroupPlan Plan=>sampler.Plan;
    public RenderAssetSnapshot ActorModel{get;}
    public RenderAssetSnapshot? SecondActorModel=>placement.Second?.Model;
    public IReadOnlyList<GeometryAsset> ItemGeometries{get;}
    private readonly MovieCinematicBulkIndex index;
    private readonly CinematicRegistryRoleIndex registry;
    private CinematicMixedPreviewGroupSession(RenderAssetSnapshot actorModel,IReadOnlyList<GeometryAsset> geometries,MixedGroupFrameSampler sampler,
        PlacementSource placement,MovieCinematicBulkIndex index,CinematicRegistryRoleIndex registry)
    {ActorModel=actorModel;ItemGeometries=geometries;this.sampler=sampler;this.placement=placement;this.index=index;this.registry=registry;}

    public static async Task<CinematicMixedPreviewGroupSession> OpenAsync(ArchiveSnapshot source,MovieCinematicBulkIndex index,
        CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility,CinematicCutsceneEntry entry,
        ICatalogReferenceProvider provider,NativeModelSession models,AssetMemoryBudget budget,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        if(entry.Revision!=revision||index.Revision!=revision||!index.Cutscenes.Any(e=>ReferenceEquals(e,entry))||
            !ReferenceEquals(provider.SharedMemoryBudget,budget)||!ReferenceEquals(models.MemoryBudget,budget)||
            provider.Revision!=revision||models.Revision!=revision||
            CinematicMixedPreviewPlanner.TryPlanGroup(entry,registry,compatibility,token) is not {} plan)
            throw new InvalidDataException("No exact mixed character and complete stored item group interval is retained.");
        index.EnsureCurrent(source);registry.EnsureCurrent(source);
        var actorRow=plan.Actor.ExactRow!;
        var secondRow=plan.SecondActor?.Clock.ExactRow;
        if(!index.Rows.Any(r=>ReferenceEquals(r,actorRow))||
            plan.SecondActor!=null&&(secondRow==null||!index.Rows.Any(r=>ReferenceEquals(r,secondRow)))||
            plan.Items.Any(i=>!index.Rows.Any(r=>ReferenceEquals(r,i.Item.ExactRow))||
                !i.Item.ExactRow!.StoredItems.Any(link=>ReferenceEquals(link,i.ItemLink))))
            throw new InvalidDataException("Mixed group source membership changed.");
        using var loading=ArchiveSourceSession.Acquire(source,budget.Reserve);
        var script=Row(entry.Script,4288,MovieTimelineReader.MaximumBulkInputBytes);
        var extents=new List<SourceExtent>{Extent(script,entry.ScriptSha256)};
        foreach(var selected in plan.Items)
        {
            token.ThrowIfCancellationRequested();
            var item=selected.ItemLink;var itemRow=selected.Item.ExactRow!;
            var catalog=Row(item.Model.Catalog,3,9260,item.Target.CatalogId);
            var clip=Row(itemRow.Clip!,2033,8*1024*1024,itemRow.RawClip.Id);
            _=Row(item.Model.Container!,29,long.MaxValue);
            extents.Add(Extent(catalog,item.Model.CatalogSha256!));extents.Add(Extent(clip,item.Tracks.ClipSha256!));
        }
        // One exact stored script buffer. The existing pair proof verifies
        // every retained list action, and each selected role on the common
        // group interval; no additional archive read or inferred clock.
        CinematicMixedPreviewSession.MixedFreshProof? secondProof=null;
        CinematicMixedMaskSource? maskSource=null;
        var proofs=new List<CinematicMixedPreviewSession.MixedFreshProof>(plan.Items.Count);
        using(var scratch=budget.Reserve(checked(script.StoredSize*4L+16L*1024*1024),"mixed group exact list clock proof"))
        {
            var raw=await new ArchiveResourceResolver(source).ReadAsync(entry.Script,0,(int)script.StoredSize,token).ConfigureAwait(false);
            foreach(var selected in plan.Items)
            {
                token.ThrowIfCancellationRequested();
                var pair=new CinematicMixedPreviewPlan(entry,plan.Actor,plan.ActorBinding,selected.Item,selected.ItemLink,plan.Start,plan.End);
                proofs.Add(CinematicMixedPreviewSession.RevalidateStoredList(pair,raw,token));
                if(secondProof==null&&plan.SecondActor is {} other)
                {
                    if(other.MaskActions.Count>0)
                    {
                        maskSource=CinematicMixedMaskSource.Read(plan,raw,token);
                        secondProof=new(AuthoredCinematicSegmentSpec.FromAction(maskSource.Body)!,proofs[0].Item);
                    }
                    else secondProof=CinematicMixedPreviewSession.RevalidateStoredList(
                        pair with{Actor=other.Clock,ActorBinding=other.Binding},raw,token);
                }
            }
        }
        var actorRequest=AuthoredCinematicClipRequest.CreateMixed(source,index,registry,compatibility,actorRow,entry);
        var owned=new List<IDisposable>();T Own<T>(T value) where T:IDisposable{owned.Add(value);return value;}
        try
        {
            Own(budget.Reserve(checked(64L*1024*(plan.ActorCount+plan.Items.Count)),"mixed group preview metadata"));
            var verifier=Own(await new SourceExtentVerifier().AcquireAsync(source,extents.Distinct().ToArray(),token,32L*1024*1024).ConfigureAwait(false));
            var actor=Own(await CinematicSequenceSession.OpenActorAsync(source,actorRequest,provider,models,budget,token).ConfigureAwait(false));
            if(!ReferenceEquals(actor.Request.Action,actorRow)||actor.Clip.Descriptor.Identity!=actorRow.Clip||
                proofs.Any(p=>actor.Segment.TimelineStart!=p.Actor.Clock.StartSeconds||actor.Segment.TimelineEnd!=p.Actor.Clock.EndSeconds))
                throw new InvalidDataException("Mixed group exact actor source or bound clock changed.");
            CinematicSequenceSession.Actor? second=null;
            NativeInlineAnimationClipSession? maskClip=null;
            Func<double,float,CancellationToken,CinematicMixedActorFrame>? maskedSampler=null;
            if(secondRow!=null)
            {
                var request=AuthoredCinematicClipRequest.CreateMixed(source,index,registry,compatibility,secondRow,entry);
                var secondBinding=plan.SecondActor!.Binding;
                if(secondProof==null||request.SourceRig!=secondBinding.Skeleton||request.Evidence.NodeArrayIdentity!=secondBinding.NodeArray||
                    request.Catalog!=secondBinding.Catalog||request.Evidence.Pair.Container!=secondBinding.Container||
                    request.Role.ObjectGuid!=secondBinding.ObjectGuid||secondRow.Keys.Secondary!=actorRow.Keys.Secondary||
                    (maskSource==null?(secondRow.LocalCharacter==null||secondRow.LocalCharacter.Address!=actorRow.LocalCharacter?.Address):
                        secondRow.LocalCharacter!=null||secondRow.OwnerTiming!=actorRow.OwnerTiming))
                    throw new InvalidDataException("The second character's stored role or rig differs.");
                second=Own(await CinematicSequenceSession.OpenActorAsync(source,request,provider,models,budget,token).ConfigureAwait(false));
                if(!ReferenceEquals(second.Request.Action,secondRow)||second.Clip.Descriptor.Identity!=secondRow.Clip||
                    second.Segment.TimelineStart!=secondProof.Actor.Clock.StartSeconds||second.Segment.TimelineEnd!=secondProof.Actor.Clock.EndSeconds||
                    !ReferenceEquals(second.Model.MemoryBudget,budget))
                    throw new InvalidDataException("The second character's exact clip, clock or memory scope changed.");
                if(maskSource!=null)
                {
                    Own(budget.Reserve((2L+maskSource.Masks.Count)<<20,"verified masked body and timed source metadata"));
                    var layer=plan.SecondActor.MaskActions[0].ExactRow!;
                    foreach(var clock in plan.SecondActor.MaskActions)
                        if(!index.Rows.Any(r=>ReferenceEquals(r,clock.ExactRow))||
                            CinematicMixedPreviewPlanner.BindMixed(clock.ExactRow!,registry,compatibility)!=secondBinding)
                            throw new InvalidDataException("Masked layer is not bound to this exact character.");
                    var layerRequest=AuthoredCinematicClipRequest.Create(source,index,registry,compatibility,layer,true,entry);
                    if(await layerRequest.RevalidateAsync(source,budget,token).ConfigureAwait(false)!=layer.MaskTiming)
                        throw new InvalidDataException("Masked source clock changed.");
                    maskClip=Own(await NativeInlineAnimationClipSession.OpenAsync(source,layer.Clip!,layer.RawClip.Id,budget,
                        token:token).ConfigureAwait(false));
                    maskedSampler=second.Clip.PrepareMaskedActor(plan.SecondActor,maskSource,maskClip,token);
                }
            }
            int count=plan.Items.Count;
            var rigidSources=new NativeRigidItemAnimationSession[count];
            var itemSegments=new AuthoredCinematicSegment[count];var keys=new string[count][];var nodes=new int[count];
            var itemSamplers=new Func<float,CancellationToken,IReadOnlyDictionary<string,Matrix4x4>>[count];
            for(int i=0;i<count;i++)
            {
                token.ThrowIfCancellationRequested();var selected=plan.Items[i];var itemRow=selected.Item.ExactRow!;
                var rigid=Own(await NativeRigidItemAnimationSession.OpenAsync(source,index,itemRow,selected.ItemLink,budget,token,previewStoredSegment:true).ConfigureAwait(false));
                if(rigid.Clip!=itemRow.Clip||rigid.Catalog!=selected.ItemLink.Model.Catalog||rigid.Revision!=revision||
                    rigid.PreviewSegment is not {} segment||segment.TimelineStart!=proofs[i].Item.Clock.StartSeconds||
                    segment.TimelineEnd!=proofs[i].Item.Clock.EndSeconds)
                    throw new InvalidDataException("Mixed group exact rigid source or bound clock changed.");
                rigidSources[i]=rigid;itemSegments[i]=segment;
                var primitiveKeys=rigid.Geometry.Primitives.Select(p=>p.Key).ToArray();
                keys[i]=primitiveKeys;nodes[i]=rigid.NodeIdentities.Count;
                itemSamplers[i]=(seconds,ct)=>{
                    var hierarchy=rigid.WorldPose(seconds,ct);
                    var transforms=new Dictionary<string,Matrix4x4>(StringComparer.Ordinal);
                    foreach(string key in primitiveKeys){ct.ThrowIfCancellationRequested();transforms.Add(key,rigid.PrimitiveWorld(key,hierarchy));}
                    return transforms;
                };
            }
            void EnsureCurrent()
            {
                verifier.EnsureUnchanged();actor.Request.EnsureCurrent(source,parallelVolumes:true);actor.Clip.EnsureUnchanged();
                if(second!=null){second.Request.EnsureCurrent(source,parallelVolumes:true);second.Clip.EnsureUnchanged();}
                maskClip?.EnsureUnchanged();
                foreach(var rigid in rigidSources)rigid.EnsureUnchanged();
            }
            var sampled=new MixedGroupFrameSampler(plan,actor.Segment,itemSegments,keys,nodes,budget,
                EnsureCurrent,(seconds,ct)=>actor.Clip.CreateIsolatedFrame(seconds,ct,inPlace:true),itemSamplers,owned.ToArray(),
                second?.Segment,second==null?null:(seconds,ct)=>second.Clip.CreateIsolatedFrame(seconds,ct,inPlace:true))
                {MaskedSecond=maskedSampler};
            owned.Clear();
            try
            {
                // All selected actors/items must really coexist at all three
                // proof samples before any renderer is allowed to open them.
                using(var first=sampled.SampleAt(plan.Start,token)){}
                using(var mid=sampled.SampleAt(plan.Start+(plan.End-plan.Start)*.5,token)){}
                using(var last=sampled.SampleAt(Math.BitDecrement(plan.End),token)){}
                if(maskSource!=null)
                    foreach(var action in plan.SecondActor!.MaskActions.Skip(1))
                    {
                        using var boundary=sampled.SampleAt(action.Start!.Value,token);
                        if(boundary.SecondActor?.Mask?.ActionIndex!=action.ActionIndex)
                            throw new InvalidDataException("The boundary did not select its authored mask.");
                    }
                token.ThrowIfCancellationRequested();
                var pin=actorRow.LocalCharacter is {} local?
                    new CinematicRegistryRoleIndex.AddressPin(local.Address.ObjectGuid,new(entry.Script,local.Address.GuidOffset,8),null,extents[0]):
                    actorRow.RelativeRole?.NestedKey.Key is ulong guid?registry.FindMixedAddress(guid):null;
                return new(actor.Model,Array.AsReadOnly(rigidSources.Select(r=>r.Geometry).ToArray()),sampled,
                    new(source,pin,actor,second,rigidSources,budget),index,registry);
            }
            catch{sampled.Dispose();throw;}
        }
        finally{for(int i=owned.Count-1;i>=0;i--)owned[i].Dispose();}

        ResourceRecord Row(ResourceIdentity id,uint type,long maximum,uint? nativeId=null)
        {
            if(id.IndexContentId!=revision.IndexContentId||id.MemberPath is not null||source.FindRecord(id.Ordinal) is not {Validity:ResourceValidity.Valid} row||
                row.Type!=type||row.StoredSize<=0||row.StoredSize>maximum||nativeId is uint wanted&&wanted!=row.Id||
                source.Records.Count(r=>r.Type==type&&r.Id==row.Id)!=1)throw new InvalidDataException("Mixed group source row unavailable or ambiguous.");
            return row;
        }
        static SourceExtent Extent(ResourceRecord row,string hash)=>new(row.VolumeName,row.Offset,row.StoredSize,hash);
    }

    public CinematicMixedPreviewGroupFrame SampleAt(double timelineSeconds,CancellationToken token=default)=>sampler.SampleAt(timelineSeconds,token);
    public void EnsureCurrent()=>sampler.EnsureCurrent();
    public void Dispose()=>sampler.Dispose();
}

/// <summary>One independently sampled stored rigid item's root-local geometry transforms.</summary>
public sealed record CinematicMixedItemFrame(CinematicMixedItemPlan Plan,float SourceSeconds,
    IReadOnlyDictionary<string,Matrix4x4> PrimitiveTransforms)
{
    public ResourceIdentity Clip=>Plan.Item.ExactRow!.Clip!;
}

public sealed record CinematicMixedActorFrame(CinematicMixedActorPlan Plan,float SourceSeconds,ModelAnimationFrame Pose)
{
    public ResourceIdentity Clip=>Plan.Clock.ExactRow!.Clip!;
    public CinematicMixedMaskFrame? Mask {get;init;}
}

/// <summary>All displayed characters and the ordered item set share one frame owner.</summary>
public sealed class CinematicMixedPreviewGroupFrame : IDisposable
{
    private ModelAnimationFrame? actor;
    private CinematicMixedActorFrame? second;
    public CinematicMixedActorFrame? SecondActor=>actor==null?throw new ObjectDisposedException(nameof(CinematicMixedPreviewGroupFrame)):second;
    private IReadOnlyList<CinematicMixedItemFrame>? items;
    private IDisposable? reservation;
    public CinematicMixedPreviewGroupPlan Plan{get;}
    public double TimelineSeconds{get;}
    public float ActorSourceSeconds{get;}
    public ResourceIdentity ActorClip=>Plan.Actor.ExactRow!.Clip!;
    public ModelAnimationFrame ActorPose=>actor??throw new ObjectDisposedException(nameof(CinematicMixedPreviewGroupFrame));
    public IReadOnlyList<CinematicMixedItemFrame> Items=>items??throw new ObjectDisposedException(nameof(CinematicMixedPreviewGroupFrame));
    internal CinematicMixedPreviewGroupFrame(CinematicMixedPreviewGroupPlan plan,double timeline,float actorSeconds,
        ModelAnimationFrame actor,IReadOnlyList<CinematicMixedItemFrame> items,IDisposable reservation,CinematicMixedActorFrame? second)
    {Plan=plan;TimelineSeconds=timeline;ActorSourceSeconds=actorSeconds;this.actor=actor;this.items=items;this.reservation=reservation;this.second=second;}
    public void Dispose()
    {
        items=null;
        try{Interlocked.Exchange(ref actor,null)?.Dispose();}
        finally
        {
            try{Interlocked.Exchange(ref second,null)?.Pose.Dispose();}
            finally{Interlocked.Exchange(ref reservation,null)?.Dispose();}
        }
    }
}

internal sealed class MixedGroupFrameSampler : IDisposable
{
    private readonly CinematicMixedPreviewGroupPlan plan;
    internal CinematicMixedPreviewGroupPlan Plan=>plan;
    internal Func<double,float,CancellationToken,CinematicMixedActorFrame>? MaskedSecond {get;init;}
    private readonly AuthoredCinematicSegment actorSegment;
    private readonly AuthoredCinematicSegment? secondSegment;
    private readonly Func<float,CancellationToken,ModelAnimationFrame>? secondSampler;
    private readonly AuthoredCinematicSegment[] itemSegments;
    private readonly string[][] keys;
    private readonly AssetMemoryBudget budget;
    private readonly long frameBytes;
    private readonly Action ensureCurrent;
    private readonly Func<float,CancellationToken,ModelAnimationFrame> actor;
    private readonly Func<float,CancellationToken,IReadOnlyDictionary<string,Matrix4x4>>[] items;
    private IDisposable[]? owned;
    private readonly object sync=new();

    internal MixedGroupFrameSampler(CinematicMixedPreviewGroupPlan plan,AuthoredCinematicSegment actorSegment,
        AuthoredCinematicSegment[] itemSegments,string[][] keys,int[] nodes,AssetMemoryBudget budget,Action ensureCurrent,
        Func<float,CancellationToken,ModelAnimationFrame> actor,
        Func<float,CancellationToken,IReadOnlyDictionary<string,Matrix4x4>>[] items,IDisposable[] owned,
        AuthoredCinematicSegment? secondSegment,Func<float,CancellationToken,ModelAnimationFrame>? secondSampler)
    {
        int count=plan.Items.Count;
        if(count is <1 or >CinematicMixedPreviewPlanner.MaximumGroupItems||itemSegments.Length!=count||keys.Length!=count||
            nodes.Length!=count||items.Length!=count||!double.IsFinite(plan.Start)||!double.IsFinite(plan.End)||plan.End<=plan.Start||
            actorSegment.TimelineStart!=plan.Actor.Start||actorSegment.TimelineEnd!=plan.Actor.End||
            plan.Start<actorSegment.TimelineStart||plan.End>actorSegment.TimelineEnd||
            plan.Items.Select(i=>i.Item.RoleKey).Append(plan.Actor.RoleKey).Distinct().Count()!=count+1||
            plan.Items.Select(i=>i.Item.ActionIndex).Append(plan.Actor.ActionIndex).Distinct().Count()!=count+1||
            plan.Items.Select(i=>i.ItemLink.Target.ObjectGuid).Append(plan.ActorBinding.ObjectGuid).Distinct().Count()!=count+1)
            throw new InvalidDataException("Mixed group source frame admission has invalid clocks or role scope.");
        if((plan.SecondActor==null)!=(secondSegment==null)||(plan.SecondActor==null)!=(secondSampler==null))
            throw new InvalidDataException("Incomplete second character source.");
        if(plan.SecondActor is {} second&&
            (secondSegment!.TimelineStart!=second.Clock.Start||secondSegment.TimelineEnd!=second.Clock.End||
             plan.Start<secondSegment.TimelineStart||plan.End>secondSegment.TimelineEnd||
             second.Clock.RoleKey==plan.Actor.RoleKey||second.Clock.ActionIndex==plan.Actor.ActionIndex||
             !second.Binding.StrictAnchor||second.Binding.ObjectGuid==plan.ActorBinding.ObjectGuid||
             plan.Items.Any(i=>i.Item.RoleKey==second.Clock.RoleKey||i.Item.ActionIndex==second.Clock.ActionIndex||
                 i.ItemLink.Target.ObjectGuid==second.Binding.ObjectGuid)))
            throw new InvalidDataException("The second character has an invalid clock or duplicate role.");
        this.secondSegment=secondSegment;this.secondSampler=secondSampler;
        long bytes=4096;
        for(int i=0;i<count;i++)
        {
            if(itemSegments[i].TimelineStart!=plan.Items[i].Item.Start||itemSegments[i].TimelineEnd!=plan.Items[i].Item.End||
                plan.Start<itemSegments[i].TimelineStart||plan.End>itemSegments[i].TimelineEnd||nodes[i] is <2 or >4096||
                keys[i].Length is <1 or >8192||keys[i].Any(string.IsNullOrWhiteSpace)||
                keys[i].Distinct(StringComparer.Ordinal).Count()!=keys[i].Length)
                throw new InvalidDataException("Mixed group item has invalid clock or rigid geometry scope.");
            bytes=checked(bytes+4096L+keys[i].Length*256L+nodes[i]*64L);
        }
        this.plan=plan with{Items=Array.AsReadOnly(plan.Items.ToArray())};this.actorSegment=actorSegment;
        this.itemSegments=itemSegments.ToArray();this.keys=keys.Select(k=>k.ToArray()).ToArray();
        this.budget=budget;frameBytes=bytes;this.ensureCurrent=ensureCurrent;this.actor=actor;
        this.items=items.ToArray();this.owned=owned.ToArray();
    }

    internal CinematicMixedPreviewGroupFrame SampleAt(double timeline,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock(sync)
        {
            ObjectDisposedException.ThrowIf(owned is null,this);token.ThrowIfCancellationRequested();
            if(!plan.Contains(timeline))throw new ArgumentOutOfRangeException(nameof(timeline));
            ensureCurrent();
            float actorSeconds=actorSegment.SourceSeconds(timeline-actorSegment.TimelineStart);
            ModelAnimationFrame? pose=null,secondPose=null;
            IDisposable? reservation=budget.Reserve(frameBytes,"mixed group rigid frame transforms");
            try
            {
                pose=actor(actorSeconds,token);token.ThrowIfCancellationRequested();
                if(pose.Revision!=plan.Entry.Revision||pose.Primitives.Count==0)
                    throw new InvalidDataException("Mixed group actor pose unavailable or foreign.");
                CinematicMixedActorFrame? companion=null;
                if(plan.SecondActor is {} second)
                {
                    float seconds=secondSegment!.SourceSeconds(timeline-secondSegment.TimelineStart);
                    if(second.MaskActions.Count!=0)
                    {
                        if(MaskedSecond==null)throw new InvalidDataException("Missing verified mask sampler.");
                        companion=MaskedSecond(timeline,seconds,token);
                        secondPose=companion.Pose;
                        if(companion.SourceSeconds!=seconds||!ReferenceEquals(companion.Plan,second)||
                            companion.Mask is not {} receipt||second.ActiveMask(timeline) is not {} active||
                            receipt.ActionIndex!=active.ActionIndex||receipt.Clip!=active.ExactRow!.Clip)
                            throw new InvalidDataException("Wrong masked character frame.");
                    }
                    else secondPose=secondSampler!(seconds,token);
                    token.ThrowIfCancellationRequested();
                    if(ReferenceEquals(pose,secondPose)||secondPose.Revision!=plan.Entry.Revision||secondPose.Primitives.Count==0)
                        throw new InvalidDataException("Second character pose unavailable or foreign.");
                    companion??=new(second,seconds,secondPose);
                }
                var results=new CinematicMixedItemFrame[items.Length];
                for(int i=0;i<items.Length;i++)
                {
                    token.ThrowIfCancellationRequested();
                    float seconds=itemSegments[i].SourceSeconds(timeline-itemSegments[i].TimelineStart);
                    var transforms=items[i](seconds,token);token.ThrowIfCancellationRequested();
                    if(transforms.Count!=keys[i].Length)throw new InvalidDataException("Mixed group item primitive count changed.");
                    var exact=new Dictionary<string,Matrix4x4>(StringComparer.Ordinal);
                    foreach(string key in keys[i])
                    {
                        token.ThrowIfCancellationRequested();
                        if(!transforms.TryGetValue(key,out var matrix)||!MixedPreviewFrameSampler.ValidItemMatrix(matrix))
                            throw new InvalidDataException("Mixed group item primitive unavailable, nonfinite or non-affine.");
                        exact.Add(key,matrix);
                    }
                    results[i]=new(plan.Items[i],seconds,new ReadOnlyDictionary<string,Matrix4x4>(exact));
                }
                ensureCurrent();token.ThrowIfCancellationRequested();
                var frame=new CinematicMixedPreviewGroupFrame(plan,timeline,actorSeconds,pose,Array.AsReadOnly(results),reservation,companion);
                pose=secondPose=null;reservation=null;return frame;
            }
            finally{try{pose?.Dispose();}finally{try{secondPose?.Dispose();}finally{reservation?.Dispose();}}}
        }
    }

    internal CinematicMixedStoredLayout Project(Func<CinematicMixedStoredLayout> project,CancellationToken token)
    {
        lock(sync)
        {
            token.ThrowIfCancellationRequested();EnsureCurrent();
            var result=project();
            EnsureCurrent();token.ThrowIfCancellationRequested();return result;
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
}

using System.Numerics;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Export.Models;
using Deviant.Formats.Animation;
using Deviant.Formats.Containers;
using Deviant.Formats.Models;
using Deviant.Formats.Narrative;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

/// <summary>Isolated source-space rigid object animation. No scene RelativeTo transform, live performer or synthetic skeleton.</summary>
public sealed partial class NativeRigidItemAnimationSession : IRigidPreviewSource
{
    private readonly ArchiveSnapshot source;
    private readonly CinematicActionReference action;
    private readonly CinematicStoredItemLink item;
    private readonly NativeContainerLease container;
    private readonly AnimationWideSamples samples;
    private readonly IReadOnlyList<NodeBinding> nodes;
    private readonly IReadOnlyDictionary<string,int> primitiveNodes;
    private readonly List<IDisposable> owned;
    private bool disposed;
    private sealed record NodeBinding(ResourceIdentity Identity,string Key,int? Parent,Matrix4x4 RestLocal,int? Track);
    private NativeRigidItemAnimationSession(ArchiveSnapshot source,CinematicActionReference action,CinematicStoredItemLink item,
        NativeContainerLease container,AnimationWideSamples samples,IReadOnlyList<NodeBinding> nodes,
        GeometryAsset geometry,IReadOnlyDictionary<string,int> primitiveNodes,List<IDisposable> owned,AssetMemoryBudget budget,bool previewSegmentRequested,AuthoredCinematicSegment? segment)
    {
        this.source=source;this.action=action;this.item=item;this.container=container;this.samples=samples;this.nodes=nodes;
        Geometry=geometry;this.primitiveNodes=primitiveNodes;this.owned=owned;MemoryBudget=budget;PreviewSegmentRequested=previewSegmentRequested;PreviewSegment=segment;
    }
    public GeometryAsset Geometry{get;}
    internal IReadOnlyList<EnvironmentMeshBinding> MeshBindings {get;private init;}=[];
    internal NativeContainerLease MaterialContainer=>container;
    public SourceRevision Revision=>container.Revision;
    public ResourceIdentity Catalog=>item.Model.Catalog;
    public ResourceIdentity Clip=>action.Clip!;
    public double Duration=>samples.Timing.Duration;
    public bool PreviewSegmentRequested{get;}
    public AuthoredCinematicSegment? PreviewSegment{get;}
    public AssetMemoryBudget MemoryBudget{get;}
    public string StoredLabel=>item.Target.StoredObjectLabel;
    public string ClipName=>action.StoredActionName??$"Archive clip {action.RawClip.Id}";
    public IReadOnlyList<ResourceIdentity> NodeIdentities=>nodes.Select(n=>n.Identity).ToArray();

    public bool OwnerOnly=>item.Tracks.OwnerOnly;
    public GeometryBounds? OwnerMotionBounds {get;private init;}
    /// <summary>Display-only root positions for the requested source interval. Include
    /// both endpoints and stride native frame indices if the display budget is smaller.</summary>
    public int CopyOwnerPath(double start,double end,Span<Vector3> destination,CancellationToken token=default)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        token.ThrowIfCancellationRequested();
        if(!OwnerOnly||!double.IsFinite(start)||!double.IsFinite(end)||start<0||end<start||
            end>Duration||destination.Length is <3 or >2048)throw new ArgumentOutOfRangeException(nameof(start));
        Vector3 At(float t)
        {
            var p=samples.Sample(t,0).Translation;
            return new(p.X,p.Y,p.Z);
        }
        int used=0;
        destination[used++]=At((float)start);
        int step=(samples.Timing.Count+destination.Length-3)/(destination.Length-2);
        for(int i=1;i<samples.Timing.Count;i+=step)
        {
            token.ThrowIfCancellationRequested();
            float t=i*samples.Timing.Period;
            if(t>start&&t<end)destination[used++]=At(t);
        }
        destination[used++]=At((float)end);
        return used;
    }

    public static bool CanAttempt(CinematicStoredItemLink link)
    {
        var tracks=link.Tracks;
        if(link.Model is not {MetadataQualified:true,SkeletonCount:0,NodeArrayCount:0,MeshDataCount:>0}||
            tracks.TrackCount!=tracks.Keys.Count||tracks.Keys.Count is <1 or >4096||tracks.Keys[0]!=0)return false;
        if(tracks.Keys.Count>1)
        {
            for(int i=1;i<tracks.Keys.Count;i++)if(tracks.Keys[i]<=tracks.Keys[i-1])return false;
            return tracks.SingleOwnerFlags==null&&link.MatchingTrackNodes.Count==tracks.Keys.Count-1;
        }
        return tracks.OwnerOnly&&link.MatchingTrackNodes.Count==0&&
            link.Model is {NodeCount:>=2 and <=4096,CatalogEntry:>=0,CatalogSha256.Length:64}&&
            tracks.ClipSha256 is {Length:64}&&link.Model.NodeCount==link.Model.Nodes.Count&&
            link.Target is {Kind:MovieStoredObjectTargetKind.Fallback,AliasKey:>0,ObjectGuid:>0,CatalogId:>0,
                Context:{Identifier:0,ValueOffset:>=0} context}&&context is
                {Status:MovieAliasTargetContextStatus.Numeric} or {Status:MovieAliasTargetContextStatus.Text,StoredText:""};
    }

    public static async Task<NativeRigidItemAnimationSession> OpenAsync(ArchiveSnapshot source,MovieCinematicBulkIndex index,
        CinematicActionReference action,CinematicStoredItemLink item,AssetMemoryBudget budget,CancellationToken token=default,bool previewStoredSegment=false)
    {
        token.ThrowIfCancellationRequested();index.EnsureCurrent(source);
        if(!index.Rows.Any(r=>ReferenceEquals(r,action))||!action.StoredItems.Any(i=>ReferenceEquals(i,item))||
            !action.ClipFrame.Qualified||action.Clip is null||!CanAttempt(item)||item.Model.Container is null)
            throw new InvalidDataException("No exact supported stored item and inline clip candidate selected.");
        // Share one pinned index across script, catalog, clip and mesh reads. Each extent still
        // requires its own digest. The container retains its verification lease on success.
        await using var loading=ArchiveSourceSession.Acquire(source,(bytes,reason)=>budget.Reserve(bytes,reason));
        var resolver=new ArchiveResourceResolver(source);var owned=new List<IDisposable>();
        T Own<T>(T x) where T:IDisposable{owned.Add(x);return x;}
        try
        {
            AuthoredCinematicSegmentSpec? spec=null;
            bool ownerOnly=item.Tracks.OwnerOnly;
            await ValidateRowAsync(source,resolver,action.Script,action.ScriptSha256,MovieTimelineReader.MaximumBulkInputBytes,budget,token,
                previewStoredSegment||ownerOnly?bytes=>
                {
                    var checkedSegment=ReadVerifiedSegmentSpec(action,bytes,token);
                    if(previewStoredSegment)spec=checkedSegment;
                    if(!ownerOnly)return;
                    if(action.StoredItems.Count!=1||action.Keys.Primary!=item.Target.AliasKey||
                        action.PrimaryRoleStatus!=MovieAliasResolutionStatus.Unique||action.PrimaryRole?.Key!=item.Target.AliasKey)
                        throw new InvalidDataException("Expected one exact owner-only item declaration.");
                    using var proof=budget.Reserve(MovieAddressEvidenceReader.MaximumPropertyBytes+bytes.Length,"owner-only item alias proof");
                    var script=source.RequireRecord(action.Script.Ordinal);
                    MovieAddressEvidenceReader.VerifyFallbackItem(bytes,script,action.Script,index.Revision,
                        new(script.VolumeName,script.Offset,script.StoredSize,action.ScriptSha256),item.Target,action.RawClip,token);
                }:null).ConfigureAwait(false);
            await ValidateRowAsync(source,resolver,item.Model.Catalog,item.Model.CatalogSha256!,9260,budget,token).ConfigureAwait(false);
            var model=Own(await NativeContainerLease.OpenMetadataAsync(source,item.Model.Container,budget,token).ConfigureAwait(false));
            var directory=model.Directory;
            if(directory.Objects.Any(f=>f.NativeType is 2013 or 2138))throw new InvalidDataException("Rigid catalog contains a skeleton/node array.");
            var parsed=new List<SceneNodeRecord>();
            foreach(var frame in directory.Objects.Where(f=>f.NativeType==2002))
            {
                var prior=item.Model.Nodes.SingleOrDefault(n=>n.Identity==frame.Identity);
                if(prior is null||prior.Sha256!=Hash(frame.RawPayload.Span))throw new InvalidDataException("Stored item NODE provenance changed.");
                var node=new NodeRecordReader().Read(frame,model.Revision,model.SourceExtents,token:token).Value??throw new InvalidDataException("Standalone NODE frame unavailable.");
                parsed.Add(node);
            }
            if(parsed.Count!=item.Model.Nodes.Count||parsed.Count is <2 or >4096)throw new InvalidDataException("Stored item node scope changed.");
            var hierarchy=new SceneHierarchyBuilder().Build(directory,parsed,new(4096,256),token);
            if(hierarchy.Roots.Count!=1||hierarchy.Diagnostics.Count!=0||hierarchy.Nodes.Any(n=>n.TransformStatus!=SceneTransformStatus.Available))
                throw new InvalidDataException("Rigid source hierarchy must be a single complete finite root and exact child/sibling tree.");
            var root=hierarchy.Roots.Single();
            var byNode=hierarchy.Nodes.ToDictionary(n=>n.Identity);
            var native=new NativeReferenceResolver(directory);
            var entities=new List<(NativeObjectFrame Frame,SceneEntityRecord Entity,ResourceIdentity Node)>();
            foreach(var frame in directory.Objects.Where(f=>f.NativeType is 2009 or 2048 or 2049 or 2050 or 2064 or 2178))
            {
                token.ThrowIfCancellationRequested();
                if(!new SceneEntityReader().TryRead(frame,out var entity,out var diagnostic,token)||entity?.Node is null)
                    throw new InvalidDataException(diagnostic??"Rigid source entity node unavailable.");
                var resolved=native.Resolve(entity.Node);
                if(resolved.Status!=ReferenceStatus.Unique||resolved.Candidates.Count!=1||!byNode.ContainsKey(resolved.Candidates[0]))
                    throw new InvalidDataException("Rigid source entity node is missing or ambiguous.");
                entities.Add((frame,entity,resolved.Candidates[0]));
            }
            // SCRIPT_OBJECT initializer 0x140897E80 requires the unique eligible entity whose NODE has no parent.
            if(entities.Count(e=>e.Node==root)!=1)throw new InvalidDataException("Rigid source root entity unavailable or ambiguous.");
            var clipRow=source.FindRecord(action.Clip.Ordinal)!;
            if(clipRow.Type!=2033||clipRow.Id!=action.RawClip.Id||clipRow.StoredSize is <48 or >8*1024*1024||item.Tracks.ClipSha256 is null)
                throw new InvalidDataException("Unsupported inline animation source.");
            AnimationWideSamples clip;
            using(var scratch=budget.Reserve(checked(clipRow.StoredSize*16+2*1024*1024),"rigid inline clip metadata"))
            {
                var bytes=await resolver.ReadAsync(action.Clip,0,(int)clipRow.StoredSize,token).ConfigureAwait(false);
                if(Hash(bytes)!=item.Tracks.ClipSha256)throw new InvalidDataException("Exact rigid clip digest changed.");
                var result=new AnimationDataReader().Decode(bytes,action.Clip,model.Revision,
                    new(clipRow.VolumeName,clipRow.Offset,clipRow.StoredSize,item.Tracks.ClipSha256),AnimationReadProfile.Version14Blocks,token);
                var document=result.Value??throw new InvalidDataException("Inline animation frame unavailable.");
                var layout=document.Version14Layout??throw new InvalidDataException("Inline v14 animation layout unavailable.");
                var descriptor=AnimationVersion14Streams.ReadDescriptor(document,token);
                if(layout.PostTableRemainderResourceOffset is not long offset||layout.PostTableRemainderLength is not long length||
                    length!=(long)descriptor.Sizing.AlignedSourceByteLength||offset<0||length<0||offset+length!=bytes.Length)
                    throw new InvalidDataException("Inline animation stream does not match exact native sizing and EOF.");
                if(ownerOnly&&CinematicItemTrackMetadata.QualifyOwner(layout,descriptor,bytes.Length)!=item.Tracks.SingleOwnerFlags)
                    throw new InvalidDataException("Single owner track framing changed.");
                clip=Own(AnimationWideSamples.Read(document,bytes.AsMemory((int)offset,(int)length),budget.Reserve,token));
            }
            if(clip.Tracks.Any(t=>(t.Flags&0x40)!=0)||!clip.Tracks.Select(t=>t.Key).SequenceEqual(item.Tracks.Keys))
                throw new InvalidDataException("Relative track composition or different track table is not qualified for this rigid profile.");
            GeometryBounds? ownerBounds=null;
            if(ownerOnly)
            {
                // No descendant animation is inferred. A single selector zero owns
                // the root and every child keeps its exact native rest transform.
                if(clip.Tracks.Count!=1||clip.Tracks[0].Flags!=item.Tracks.SingleOwnerFlags||clip.SourceHeight!=0)
                    throw new InvalidDataException("Unsupported owner-only profile.");
                var low=new Vector3(float.PositiveInfinity);var high=new Vector3(float.NegativeInfinity);
                for(int frame=0;frame<clip.Timing.Count;frame++)
                {
                    token.ThrowIfCancellationRequested();
                    CheckOwner(clip.Sample(frame*clip.Timing.Period,0));
                    var t=clip.RawSample(frame,0).Translation;
                    var position=new Vector3(t.X,t.Y,t.Z);
                    low=Vector3.Min(low,position);high=Vector3.Max(high,position);
                }
                if(!float.IsFinite((high-low).LengthSquared()))throw new InvalidDataException("Invalid owner translation range.");
                ownerBounds=new(low,high);
            }
            var keys=clip.Tracks.Select((t,i)=>(t.Key,i)).ToDictionary(t=>t.Key,t=>t.i);
            if(!keys.ContainsKey(0))throw new InvalidDataException("Rigid owner-motion track missing.");
            var bindings=new List<NodeBinding>();var ordinals=new Dictionary<ResourceIdentity,int>();
            var assigned=new HashSet<int>();
            Add(root,null);
            void Add(ResourceIdentity id,int? parent)
            {
                token.ThrowIfCancellationRequested();var n=byNode[id];
                if(!SceneTransformMath.TryRead(n.LocalTransform!,out var local)||!ordinals.TryAdd(id,bindings.Count))
                    throw new InvalidDataException("Rigid hierarchy transform unavailable.");
                if(ownerOnly&&!Affine(local))throw new InvalidDataException("Owner-only item has a non-affine rest transform.");
                int? track=null;
                if(parent is null)track=keys[0];
                else if(n.Record.Word172!=0&&keys.TryGetValue(n.Record.Word172,out int i))
                {
                    if(n.Record.Word176!=n.Record.Word172||
                        byNode.Values.Count(z=>z.Identity!=root&&z.Record.Word172==n.Record.Word172)!=1)
                        throw new InvalidDataException("Animated rigid node key is ambiguous.");
                    track=i;
                }
                if(track is int t&&!assigned.Add(t))throw new InvalidDataException("Rigid track assigned twice.");
                int ordinal=bindings.Count;bindings.Add(new(id,"node-"+n.Record.NativeId,parent,local,track));
                foreach(var child in n.Children)Add(child,ordinal);
            }
            if(bindings.Count!=parsed.Count||assigned.Count!=clip.Tracks.Count)
                throw new InvalidDataException("Not every rigid animation track resolves in the exact source hierarchy.");
            var primitives=new List<MeshPrimitive>();var nodePrimitives=new Dictionary<int,List<string>>();
            var materialUses=new List<EnvironmentMeshBinding>();
            var primitiveNodes=new Dictionary<string,int>(StringComparer.Ordinal);CoordinateProfile? coordinates=null;
            foreach(var e in entities.Where(e=>e.Frame.NativeType==2009))
            {
                token.ThrowIfCancellationRequested();
                if(!new NativeMeshEntityReader().TryRead(e.Frame,e.Entity,out var mesh,out var diag,token)||mesh is null||mesh.Lods.Count!=1)
                    throw new InvalidDataException(diag??"Rigid preview currently requires an explicitly unique mesh LOD.");
                var resolved=native.Resolve(mesh.Lods[0].MeshData);
                if(resolved.Status!=ReferenceStatus.Unique||resolved.Candidates.Count!=1)
                    throw new InvalidDataException("Rigid mesh data reference ambiguous.");
                var frame=directory.Objects.Single(f=>f.Identity==resolved.Candidates[0]);
                if(!new NativeMeshDataReader().TryRead(frame,out var metadata,out diag,token)||metadata is null||mesh.GroupIndex>=metadata.Groups.Count)
                    throw new InvalidDataException(diag??"Rigid mesh group unavailable.");
                var group=metadata.Groups[(int)mesh.GroupIndex];
                long estimate=checked(group.Parts.Sum(p=>p.VertexCount*160L+p.IndexCount*16L+4096L)+65536);
                if(group.Parts.Sum(p=>(long)p.VertexCount)>250000||primitives.Sum(p=>(long)p.Positions.Count)+group.Parts.Sum(p=>(long)p.VertexCount)>500000)
                    throw new InvalidDataException("Rigid preview vertex limit reached.");
                Own(budget.Reserve(estimate,"rigid item mesh geometry"));
                using var gpu=await NativeGpuReader.ReadAsync(model,frame.Identity,token).ConfigureAwait(false);
                var data=gpu.Decoded.Value??throw new InvalidDataException("Rigid mesh GPU buffer unavailable.");
                var geometry=new NativeMeshGeometryDecoder().Decode(metadata,data.DecodedPrefix,(int)mesh.GroupIndex,token,new(frame.Identity,0,data.ActualDecodedLength));
                if(geometry.Primitives.Any(p=>p.Skin is not null))throw new InvalidDataException("Unexpected skin on rigid item.");
                if(coordinates is not null&&coordinates!=geometry.Coordinates)throw new InvalidDataException("Rigid mesh coordinate profiles disagree.");
                coordinates=geometry.Coordinates;
                materialUses.Add(new(e.Frame.Identity,e.Node,frame.Identity,mesh.GroupIndex,gpu.PhysicalExtent));
                int node=ordinals[e.Node];if(!nodePrimitives.TryGetValue(node,out var parts))nodePrimitives.Add(node,parts=[]);
                foreach(var p in geometry.Primitives)
                {
                    string key=$"entity-{e.Frame.NativeId}/{p.Key}";
                    var projected=p with{Key=key,Submeshes=p.Submeshes.Select(s=>s with{Key=$"{key}/{s.Key}"}).ToArray()};
                    primitives.Add(projected);parts.Add(key);primitiveNodes.Add(key,node);
                }
            }
            if(coordinates is null||primitives.Count==0)throw new InvalidDataException("No supported actual rigid item meshes.");
            var geometryNodes=bindings.Select((n,i)=>new GeometryNode(n.Key,n.Parent is int p?bindings[p].Key:null,
                new(IdentifierNamespace.Native,byNode[n.Identity].Record.NativeId.ToString(System.Globalization.CultureInfo.InvariantCulture),n.Identity,2002),
                nodePrimitives.TryGetValue(i,out var keysForNode)?keysForNode:[],SceneTransformMath.ToSource(n.RestLocal))).ToArray();
            var asset=new GeometryAsset(coordinates,geometryNodes,primitives,new Dictionary<string,string>{{"RigidAnimationSpace","Isolated source-space; cinematic relative actor transform unresolved"}});
            if(!GeometryValidator.Validate(asset,token).IsValid)throw new InvalidDataException("Rigid source geometry invalid.");
            model.EnsureUnchanged();index.EnsureCurrent(source);token.ThrowIfCancellationRequested();
            return new(source,action,item,model,clip,bindings,asset,primitiveNodes,owned,budget,previewStoredSegment,spec?.Bind(clip.Timing))
                {OwnerMotionBounds=ownerBounds,MeshBindings=materialUses.AsReadOnly()};
        }
        catch{for(int i=owned.Count-1;i>=0;i--)owned[i].Dispose();throw;}
    }

    internal Matrix4x4 StoredOwner(float seconds)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(samples.SourceHeight!=0||nodes[0].Parent!=null||nodes[0].Track!=0||samples.Tracks[0].Key!=0)
            throw new InvalidDataException("A rigid owner needs a first, unscaled root track.");
        var value=samples.Sample(seconds,0);
        var q=new Quaternion(value.Rotation.X,value.Rotation.Y,value.Rotation.Z,value.Rotation.W);
        if(value.Scale is not {X:1,Y:1,Z:1}||!(MathF.Abs(q.LengthSquared()-1)<.00001f))
            throw new InvalidDataException("The item owner is not a rigid transform.");
        return Matrix4x4.CreateFromQuaternion(q)*Matrix4x4.CreateTranslation(value.Translation.X,value.Translation.Y,value.Translation.Z);
    }

    public Matrix4x4[] LocalPose(double seconds,CancellationToken token=default)
    {
        ObjectDisposedException.ThrowIf(disposed,this);token.ThrowIfCancellationRequested();
        if(!double.IsFinite(seconds)||seconds<0||seconds>Duration)throw new ArgumentOutOfRangeException(nameof(seconds));
        var result=new Matrix4x4[nodes.Count];
        for(int i=0;i<nodes.Count;i++)
        {
            var node=nodes[i];
            if(node.Track is int track)
            {
                var v=samples.Sample((float)seconds,track);var q=new Quaternion(v.Rotation.X,v.Rotation.Y,v.Rotation.Z,v.Rotation.W);
                if(OwnerOnly)CheckOwner(v);
                result[i]=Matrix4x4.CreateScale(v.Scale.X,v.Scale.Y,v.Scale.Z)*Matrix4x4.CreateFromQuaternion(q)*
                    Matrix4x4.CreateTranslation(v.Translation.X,v.Translation.Y,v.Translation.Z);
            }
            else result[i]=node.RestLocal;
            if(!Finite(result[i]))throw new InvalidDataException("Rigid animation local transform nonfinite.");
        }
        return result;
    }
    public Matrix4x4[] WorldPose(double seconds,CancellationToken token=default)
    {
        var matrices=LocalPose(seconds,token);
        for(int i=0;i<nodes.Count;i++)
        {
            token.ThrowIfCancellationRequested();
            if(nodes[i].Parent is int p)matrices[i]*=matrices[p];
            if(!Finite(matrices[i])||OwnerOnly&&!Affine(matrices[i]))throw new InvalidDataException("Invalid rigid animation world transform.");
        }
        return matrices;
    }
    public Matrix4x4 PrimitiveWorld(string key,IReadOnlyList<Matrix4x4> world)=>world[primitiveNodes[key]];
    // Mixed preview owns separate retained script/catalog/clip verification receipts.
    internal void EnsureUnchanged(){ObjectDisposedException.ThrowIf(disposed,this);container.EnsureUnchanged();}
    public async Task ValidateSourceAsync(CancellationToken token=default)
    {
        ObjectDisposedException.ThrowIf(disposed,this);container.EnsureUnchanged();
        var resolver=new ArchiveResourceResolver(source);
        await ValidateRowAsync(source,resolver,action.Script,action.ScriptSha256,MovieTimelineReader.MaximumBulkInputBytes,MemoryBudget,token).ConfigureAwait(false);
        await ValidateRowAsync(source,resolver,Catalog,item.Model.CatalogSha256!,9260,MemoryBudget,token).ConfigureAwait(false);
        await ValidateRowAsync(source,resolver,Clip,item.Tracks.ClipSha256!,8*1024*1024,MemoryBudget,token).ConfigureAwait(false);
        container.EnsureUnchanged();
    }
    // Called only against the selected already-verified script buffer. No separate read,
    // scanning, substitute action, role composition or permission to bypass index membership.
    internal static AuthoredCinematicSegmentSpec? ReadVerifiedSegmentSpec(CinematicActionReference action,byte[] bytes,CancellationToken token)
    {
        var decoded=ReadVerifiedAction(action,bytes,token);
        return action.AuxiliaryGraph is null?AuthoredCinematicSegmentSpec.FromAction(decoded):null;
    }
    internal static MovieTimelineAction ReadVerifiedAction(CinematicActionReference action,byte[] bytes,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var decoded=new MovieTimelineReader().DecodeActionFromSnapshot(MovieTimelineReader.ScriptResourceType,bytes,action.ActionStart,token);
        if(decoded.EndOffset!=action.ActionEnd||Hash(decoded.EncodedAction.Span)!=action.ActionSha256||
           decoded.AnimationReference!=action.RawClip||decoded.StoredAliasKeys!=action.Keys)
            throw new InvalidDataException("Exact rigid cinematic action proof changed.");
        return decoded;
    }
    private static async Task ValidateRowAsync(ArchiveSnapshot source,ArchiveResourceResolver resolver,ResourceIdentity identity,
        string hash,int limit,AssetMemoryBudget budget,CancellationToken token,Action<byte[]>? inspect=null)
    {
        var row=source.FindRecord(identity.Ordinal);
        if(row is null||row.Validity!=ResourceValidity.Valid||row.StoredSize<=0||row.StoredSize>limit||identity.MemberPath is not null||
            identity.IndexContentId!=source.IndexContentId)throw new InvalidDataException("Rigid source identity out of bounds.");
        using var reserve=budget.Reserve(row.StoredSize+65536,"rigid source provenance");
        var bytes=await resolver.ReadAsync(identity,0,(int)row.StoredSize,token).ConfigureAwait(false);
        if(Hash(bytes)!=hash)throw new InvalidDataException("Rigid source digest changed.");
        inspect?.Invoke(bytes);
    }
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static bool Affine(Matrix4x4 m)=>m.M14==0&&m.M24==0&&m.M34==0&&m.M44==1;
    private static void CheckOwner(AnimationTransformSample v)
    {
        if(v.Scale is not {X:1,Y:1,Z:1}||!(MathF.Abs(v.Rotation.LengthSquared()-1)<.00001f)||
            !float.IsFinite(v.Translation.LengthSquared()))
            throw new InvalidDataException("Invalid root motion on a single-track item.");
    }
    private static bool Finite(Matrix4x4 v)=>SceneTransformMath.ToSource(v).Elements.All(float.IsFinite);
    public void Dispose()
    {
        if(disposed)return;disposed=true;
        for(int i=owned.Count-1;i>=0;i--)owned[i].Dispose();owned.Clear();
    }
}

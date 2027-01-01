using System.Globalization;
using System.Numerics;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Animation;
using Deviant.Formats.Containers;
using Deviant.Formats.Models;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

public sealed partial class EnvironmentRolePreview
{
    private static async Task<EnvironmentRolePreview> TraverseAsync(ArchiveSnapshot source,CinematicActionReference row,
        SceneScriptGameObjectLink link,NativeInlineAnimationClipSession clip,AuthoredCinematicSegment segment,
        AssetMemoryBudget budget,List<IDisposable> owned,CancellationToken token,bool allowDirectRotation)
    {
        var root=link.Root!.Scene;
        var current=root;
        var visited=new HashSet<ResourceIdentity>();
        var occurrences=new List<SceneCatalogOccurrence>();
        var path=new List<ResourceIdentity>();
        var parent=Matrix4x4.Identity;
        SceneOrigin? origin=null;
        using var resolver=new NativeCatalogBindingResolver();
        foreach(var step in link.Declaration!.AuthoredPath!.Entries.Reverse())
        {
            token.ThrowIfCancellationRequested();
            if(!visited.Add(current))throw new InvalidDataException("Cyclic catalog path.");
            using var lease=await NativeContainerLease.OpenMetadataAsync(source,current,budget,token,true).ConfigureAwait(false);
            var directory=lease.Directory;
            var candidates=directory.FindNative(step.Type,step.Id).Take(2).ToArray();
            if(candidates.Length!=1||directory.Objects.Count>8192)
                throw new InvalidDataException("Scene branch missing, ambiguous or too large.");
            var selected=candidates[0];
            var native=new NativeReferenceResolver(directory);
            using var scratch=budget.Reserve((1L<<20)+directory.Objects.Count*8192L,"selected scene object hierarchy");
            var nodes=directory.Objects.Where(o=>o.NativeType==2002).Select(o=>
                new NodeRecordReader().Read(o,link.Revision,lease.PhysicalExtents,token:token).Value??
                throw new InvalidDataException("Invalid scene node.")).ToArray();
            var hierarchy=new SceneHierarchyBuilder().Build(directory,nodes,token:token);
            if(hierarchy.Diagnostics.Count!=0)throw new InvalidDataException("Incomplete scene hierarchy.");
            var map=hierarchy.Nodes.ToDictionary(n=>n.Identity);
            if(!new SceneEntityReader().TryRead(selected,out var entity,out _,token)||entity?.Node==null||
                native.Resolve(entity.Node) is not {Status:ReferenceStatus.Unique,Candidates:[var id]}||
                !map.TryGetValue(id,out var node)||node.TransformStatus!=SceneTransformStatus.Available||
                node.WorldTransform==null||!SceneTransformMath.TryRead(node.WorldTransform,out var local)||
                !SceneCatalogOccurrenceLedger.TryCompose(local,parent,out var composed))
                throw new InvalidDataException("Scene object transform is unavailable.");
            if(step.Type==2207)
            {
                if(!new SceneCatalogInstanceReader().TryRead(selected,entity,out var child,out _,token)||child==null)
                    throw new InvalidDataException("Invalid scene catalog instance.");
                var match=await resolver.ResolveAsync(source,directory,node.Identity,child,token,native).ConfigureAwait(false);
                if(!match.Relationship.Evidence.Verified||match.CompanionIdentity==null||match.CatalogExtent?.PayloadSha256==null)
                    throw new InvalidDataException("Unverified scene catalog dependency.");
                if(path.Count==0)origin=ReadOrigin(lease,child,token);
                path.Add(child.Identity);
                occurrences.Add(new(root,link.Revision,uint.Parse(child.Catalog.Id,CultureInfo.InvariantCulture),match.CatalogIdentity,
                    match.CompanionIdentity,node.Identity,path.ToArray(),composed,node.Record.PayloadExtent,
                    child.FieldExtents["Catalog"],match.CatalogExtent){ContainerWorld=local});
                lease.EnsureUnchanged();parent=composed;current=match.CompanionIdentity;
                continue;
            }
            var result=SceneAuthoredPathProjection.Project(link,new(root,link.Revision,occurrences,false,0,false),
                directory,hierarchy,lease.PhysicalExtents,token);
            if(result.Receipt is not {} receipt||receipt.Terminal!=selected.Identity||receipt.Node!=id||receipt.StoredWorld!=composed)
                throw new InvalidDataException("The scene object path could not be verified.");
            var joints=Bind(node,map,clip,token,allowDirectRotation);
            var preview=await LoadMeshesAsync(row,clip,segment,receipt,joints,lease,native,budget,owned,token).ConfigureAwait(false);
            preview.CaptureScenePose(origin,map,parent,token);
            lease.EnsureUnchanged();
            return preview;
        }
        throw new InvalidDataException("No transform endpoint.");
    }

    private static Joint[] Bind(SceneHierarchyNode root,Dictionary<ResourceIdentity,SceneHierarchyNode> nodes,
        NativeInlineAnimationClipSession clip,CancellationToken token,bool allowDirectRotation)
    {
        var samples=clip.Samples;
        if(clip.SecondaryTrackCount!=0||samples.SourceHeight!=0||samples.Tracks.Count is <2 or >128||
            samples.Tracks[0].Key!=0||samples.Tracks.Any(t=>t.Flags is <0x14 or >0x17)||
            samples.Tracks.Select(t=>t.Key).Distinct().Count()!=samples.Tracks.Count)
            throw new InvalidDataException("Only a fixed root with direct rigid child tracks is supported.");
        var keys=samples.Tracks.Select((t,i)=>(t.Key,i)).ToDictionary(t=>t.Key,t=>t.i);
        var result=new List<Joint>();
        var seen=new HashSet<ResourceIdentity>();
        var used=new HashSet<int>();
        void Visit(SceneHierarchyNode node,int parent)
        {
            token.ThrowIfCancellationRequested();
            if(!seen.Add(node.Identity)||seen.Count>128||node.TransformStatus!=SceneTransformStatus.Available||
                node.LocalTransform==null||!SceneTransformMath.TryRead(node.LocalTransform,out var local)||!Rigid(local))
                throw new InvalidDataException("Unsupported scene object hierarchy or non-rigid node.");
            int? track=null;
            if(parent<0)track=0;
            else if(node.Record.Word172!=node.Record.Word176&&
                (node.Record.Word172!=0&&keys.ContainsKey(node.Record.Word172)||node.Record.Word176!=0&&keys.ContainsKey(node.Record.Word176)))
                throw new InvalidDataException("Inconsistent child selectors.");
            else if(node.Record.Word172!=0&&keys.TryGetValue(node.Record.Word172,out int index))
            {
                track=index;
            }
            if(track is int t&&!used.Add(t))throw new InvalidDataException("Duplicate scene object track assignment.");
            var ordinal=result.Count;
            result.Add(new(node.Identity,node.Record.NativeId,parent,local,track));
            foreach(var child in node.Children)
            {
                if(!nodes.TryGetValue(child,out var next)||next.ParentIdentity!=node.Identity)
                    throw new InvalidDataException("Incomplete scene object subtree.");
                Visit(next,ordinal);
            }
        }
        Visit(root,-1);
        if(used.Count!=keys.Count)
            throw new InvalidDataException($"Scene object found. Missing exact node matches for {keys.Count-used.Count} child {(keys.Count-used.Count==1?"track":"tracks")}.");
        if(samples.Tracks[0].Flags!=0x14)throw new InvalidDataException("A moving scene object root requires independent placement evidence.");
        for(int frame=0;frame<samples.Timing.Count;frame++)
        {
            token.ThrowIfCancellationRequested();
            foreach(var joint in result)
            {
                if(joint.Track is not {} track)continue;
                // Delta-compressed rotation coefficients are not normalized quaternions.
                // Validate their range, then use the same normalized interpolation as playback.
                var raw=samples.RawSample(frame,track);
                if(!(MathF.Abs(raw.Rotation.LengthSquared()-1)<.005f)||raw.Scale is not {X:1,Y:1,Z:1}||
                    !float.IsFinite(raw.Translation.LengthSquared()))throw new InvalidDataException("Invalid rigid source coefficients.");
                var value=Transform(samples.Sample(Math.Min(frame*samples.Timing.Period,samples.Timing.Duration),track));
                if(frame==0&&joint.Parent>=0&&!Near(value,joint.Rest)&&
                    !(allowDirectRotation&&QualifiedDirectRotation(samples,track,nodes[joint.Id],token)))
                    throw new InvalidDataException("Child animation starts outside the verified rest pose.");
            }
        }
        return result.ToArray();
    }

    private static async Task<EnvironmentRolePreview> LoadMeshesAsync(CinematicActionReference row,NativeInlineAnimationClipSession clip,
        AuthoredCinematicSegment segment,SceneAuthoredPathReceipt receipt,Joint[] joints,NativeContainerLease lease,
        NativeReferenceResolver native,AssetMemoryBudget budget,List<IDisposable> owned,CancellationToken token)
    {
        var directory=lease.Directory;
        var byNode=joints.Select((n,i)=>(n.Id,i)).ToDictionary(n=>n.Id,n=>n.i);
        var meshes=new List<EnvironmentMeshBinding>();
        var primitives=new List<MeshPrimitive>();
        var primitiveNodes=new Dictionary<string,int>(StringComparer.Ordinal);
        var used=new HashSet<int>();
        CoordinateProfile? coordinates=null;
        long vertices=0,indices=0;
        foreach(var frame in directory.Objects.Where(f=>f.NativeType is 2009 or 2207))
        {
            token.ThrowIfCancellationRequested();
            if(!new SceneEntityReader().TryRead(frame,out var entity,out _,token)||entity?.Node==null||
                native.Resolve(entity.Node) is not {Status:ReferenceStatus.Unique,Candidates:[var id]})
                throw new InvalidDataException("Ambiguous scene mesh node.");
            if(!byNode.TryGetValue(id,out int ordinal))continue;
            if(frame.NativeType!=2009||meshes.Count>=32||
                !new NativeMeshEntityReader().TryRead(frame,entity,out var mesh,out _,token)||mesh is not {IsSourceVisible:true,Lods.Count:1}||
                native.Resolve(mesh.Lods[0].MeshData) is not {Status:ReferenceStatus.Unique,Candidates:[var dataId]})
                throw new InvalidDataException("Expected one visible mesh level per entity and no nested catalog.");
            var data=directory.Objects.Single(f=>f.Identity==dataId);
            if(!new NativeMeshDataReader().TryRead(data,out var metadata,out _,token)||metadata==null||mesh.GroupIndex>=metadata.Groups.Count)
                throw new InvalidDataException("Missing scene mesh group.");
            var parts=metadata.Groups[(int)mesh.GroupIndex].Parts;
            long count=parts.Sum(p=>(long)p.VertexCount),elements=parts.Sum(p=>(long)p.IndexCount);
            if(count<=0||elements<=0||(vertices+=count)>100000||(indices+=elements)>600000||parts.Count>128)
                throw new InvalidDataException("Scene object exceeds the geometry limit.");
            owned.Add(budget.Reserve(checked(count*160+elements*16+parts.Count*4096L+65536),"scene object geometry"));
            using var gpu=await NativeGpuReader.ReadAsync(lease,dataId,token).ConfigureAwait(false);
            var decoded=gpu.Decoded.Value??throw new InvalidDataException("Unavailable scene mesh data.");
            var geometry=new NativeMeshGeometryDecoder().Decode(metadata,decoded.DecodedPrefix,(int)mesh.GroupIndex,token,
                new(dataId,0,decoded.ActualDecodedLength));
            if(geometry.Primitives.Count==0||geometry.Primitives.Any(p=>p.Skin!=null)||coordinates!=null&&coordinates!=geometry.Coordinates)
                throw new InvalidDataException("Scene object is not an ordinary rigid mesh.");
            coordinates=geometry.Coordinates;
            meshes.Add(new(frame.Identity,id,dataId,mesh.GroupIndex,gpu.PhysicalExtent));
            for(int i=ordinal;i>=0;i=joints[i].Parent)used.Add(i);
            foreach(var p in geometry.Primitives)
            {
                string key=$"entity-{frame.NativeId}/{p.Key}";
                if(!primitiveNodes.TryAdd(key,ordinal))throw new InvalidDataException("Duplicate scene mesh identity.");
                primitives.Add(p with{Key=key,Submeshes=p.Submeshes.Select(s=>s with{Key=$"{key}/{s.Key}"}).ToArray()});
            }
        }
        if(coordinates==null||joints.Where((j,i)=>j.Track!=null&&!used.Contains(i)).Any())
            throw new InvalidDataException("No exact mesh for one or more scene animation tracks.");
        var geometryNodes=joints.Select((j,i)=>new GeometryNode($"node-{j.NativeId}",j.Parent<0?null:$"node-{joints[j.Parent].NativeId}",
            new(IdentifierNamespace.Native,j.NativeId.ToString(CultureInfo.InvariantCulture),j.Id,2002),
            primitiveNodes.Where(p=>p.Value==i).Select(p=>p.Key).ToArray(),SceneTransformMath.ToSource(j.Rest))).ToArray();
        var asset=new GeometryAsset(coordinates,geometryNodes,primitives,new Dictionary<string,string>{{"AnimationSpace","Isolated scene object"}});
        if(!GeometryValidator.Validate(asset,token).IsValid)throw new InvalidDataException("Invalid scene geometry.");
        return new(row,clip,segment,receipt,joints,asset,meshes,primitiveNodes,budget,owned);
    }

    private static Matrix4x4 Transform(AnimationTransformSample v)
    {
        var q=v.Rotation;var t=v.Translation;
        if(v.Scale is not {X:1,Y:1,Z:1}||!(MathF.Abs(q.LengthSquared()-1)<.00001f)||!float.IsFinite(t.LengthSquared()))
            throw new InvalidDataException("Unsupported rigid transform.");
        return Matrix4x4.CreateFromQuaternion(new(q.X,q.Y,q.Z,q.W))*Matrix4x4.CreateTranslation(t.X,t.Y,t.Z);
    }
    private static bool Rigid(Matrix4x4 m)
    {
        if(!float.IsFinite(m.Translation.LengthSquared())||m.M14!=0||m.M24!=0||m.M34!=0||m.M44!=1)return false;
        m.Translation=Vector3.Zero;
        return MathF.Abs(m.GetDeterminant()-1)<.0001f&&Near(m*Matrix4x4.Transpose(m),Matrix4x4.Identity);
    }
    private static bool Near(Matrix4x4 a,Matrix4x4 b)=>
        SceneTransformMath.ToSource(a).Elements.Zip(SceneTransformMath.ToSource(b).Elements).All(v=>MathF.Abs(v.First-v.Second)<.0001f);

    public Matrix4x4[] WorldPose(double seconds,CancellationToken token=default)
    {
        ObjectDisposedException.ThrowIf(disposed,this);token.ThrowIfCancellationRequested();
        if(!double.IsFinite(seconds)||seconds<0||seconds>Duration)throw new ArgumentOutOfRangeException(nameof(seconds));
        var world=new Matrix4x4[joints.Length];
        for(int i=0;i<world.Length;i++)
        {
            var j=joints[i];
            var local=j.Track is int t?Transform(clip.Samples.Sample((float)seconds,t)):j.Rest;
            world[i]=j.Parent<0?local:local*world[j.Parent];
        }
        return world;
    }

    public Matrix4x4 PrimitiveWorld(string key,IReadOnlyList<Matrix4x4> world)=>world[primitiveNodes[key]];
}

using System.Numerics;
using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Export.Models;
using Deviant.Formats.Containers;
using Deviant.Assets;
using Deviant.Formats.Models;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

public sealed record NativeRigidPlacementEvidence(ResourceIdentity Mesh,ResourceIdentity Entity,ResourceIdentity Node,
    SourceRevision Revision,Matrix4x4 Local,Matrix4x4 CatalogWorld,GeometryBounds WorldBounds,
    IReadOnlyList<ResourceIdentity> NodePath,uint NativeFlags);

/// <summary>Qualifies a single native mesh entity and its NODE hierarchy using the exact
/// detached archive reader or current catalog. Catalog-world coordinates are not live scene coordinates.</summary>
public static class NativeRigidPlacementProjection
{
    public static NativeRigidPlacementEvidence Inspect(NativeObjectDirectoryDocument directory,
        ResourceIdentity mesh,int group,GeometryBounds localBounds,IReadOnlyList<SourceExtent> physical,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(directory);ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(localBounds);ArgumentNullException.ThrowIfNull(physical);
        token.ThrowIfCancellationRequested();
        if(directory.Identity.MemberPath!=null||directory.Revision.IndexContentId!=directory.Identity.IndexContentId||
            directory.Objects.Count is <1 or >256||directory.Objects.Sum(x=>(long)x.RawPayload.Length)>1<<20||
            mesh.IndexContentId!=directory.Identity.IndexContentId||mesh.Ordinal!=directory.Identity.Ordinal||
            directory.Objects.Count(f=>f.NativeType==2130&&f.Identity==mesh)!=1||group<0||
            !Finite(localBounds.Minimum)||!Finite(localBounds.Maximum)||
            localBounds.Minimum.X>localBounds.Maximum.X||localBounds.Minimum.Y>localBounds.Maximum.Y||localBounds.Minimum.Z>localBounds.Maximum.Z)
            throw Bad("Invalid native placement source or mesh bounds.");
        var resolver=new NativeReferenceResolver(directory);
        var matched=new List<(SceneEntityRecord Entity,NativeMeshEntityDocument Mesh)>();
        foreach(var frame in directory.Objects.Where(f=>f.NativeType==2009))
        {
            token.ThrowIfCancellationRequested();
            if(!new SceneEntityReader().TryRead(frame,out var entity,out _,token)||entity==null||
                !new NativeMeshEntityReader().TryRead(frame,entity,out var native,out _,token)||native==null)
                throw Bad("A native mesh entity could not be qualified.");
            if(native.GroupIndex!=(uint)group)continue;
            var refs=native.Lods.Select(lod=>resolver.Resolve(lod.MeshData)).ToArray();
            if(refs.Any(r=>r.Candidates.Contains(mesh)))
            {
                if(refs is not [{Status:ReferenceStatus.Unique,Candidates.Count:1}]||refs[0].Candidates[0]!=mesh)
                    throw Bad("Selected mesh has an ambiguous or multi-LOD entity binding.");
                matched.Add((entity,native));
            }
        }
        if(matched is not [var binding]||binding.Entity.Node==null)
            throw Bad("Selected mesh does not have one exact native entity/NODE binding.");
        var target=resolver.Resolve(binding.Entity.Node);
        if(target is not {Status:ReferenceStatus.Unique,Candidates.Count:1})throw Bad("Native entity NODE is ambiguous or missing.");
        var records=new List<SceneNodeRecord>();
        foreach(var frame in directory.Objects.Where(f=>f.NativeType==2002))
        {
            token.ThrowIfCancellationRequested();
            records.Add(new NodeRecordReader().Read(frame,directory.Revision,physical,token:token).Value
                ??throw Bad("Unsupported native NODE in catalog."));
        }
        var hierarchy=new SceneHierarchyBuilder().Build(directory,records,token:token);
        if(hierarchy.Diagnostics.Count!=0)throw Bad("Native catalog NODE hierarchy is incomplete.");
        var node=hierarchy.Nodes.SingleOrDefault(n=>n.Identity==target.Candidates[0]);
        if(node==null||node.TransformStatus!=SceneTransformStatus.Available||node.LocalTransform==null||node.WorldTransform==null||
            !SceneTransformMath.TryRead(node.LocalTransform,out var local)||!SceneTransformMath.TryRead(node.WorldTransform,out var world)||
            !Affine(local)||!Affine(world))throw Bad("Native catalog placement transform is unavailable.");
        var path=new List<ResourceIdentity>();var byId=hierarchy.Nodes.ToDictionary(n=>n.Identity);
        for(var current=node;current!=null;)
        {
            token.ThrowIfCancellationRequested();if(path.Count>=256||path.Contains(current.Identity))throw Bad("Invalid native NODE path.");
            path.Add(current.Identity);current=current.ParentIdentity is {} parent?byId[parent]:null;
        }
        path.Reverse();
        return new(mesh,binding.Entity.Identity,node.Identity,directory.Revision,local,world,TransformBounds(localBounds,world),
            path.AsReadOnly(),binding.Mesh.NativeFlags);
    }
    public static NativeRigidPlacementEvidence InspectCandidate(DetachedRigidContainerCandidate candidate,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(candidate);token.ThrowIfCancellationRequested();
        var mesh=candidate.Mesh.OriginalIdentity;var revision=candidate.Mesh.Revision;
        var owner=new ResourceIdentity(mesh.IndexContentId,mesh.Ordinal);
        if(candidate.StoredBytes.Length is <32 or >1<<20||candidate.AlternativeSize is <1 or >1<<20||
            Convert.ToHexStringLower(SHA256.HashData(candidate.StoredBytes.Span))!=candidate.StoredSha256)
            throw Bad("Detached candidate digest or extent changed.");
        var physical=new SourceExtent("detached-preview.dat",0,candidate.StoredBytes.Length,candidate.StoredSha256);
        var seg=new SegsContainerReader().Parse(candidate.StoredBytes.Span,owner,revision,physical,(uint)candidate.AlternativeSize,
            new(1<<20,1<<20,16),token).Value??throw Bad("Detached placement SEGS unavailable.");
        if(seg.DecodedPrefix.Length<32)throw Bad("Detached placement directory is truncated.");
        int start=checked(32+(int)BinaryPrimitives.ReadUInt32LittleEndian(seg.DecodedPrefix.AsSpan(12)));
        if(seg.AlternativeSizeMatchesRawSuffix!=true||start<32||start>seg.DecodedPrefix.Length||
            seg.DecodedPrefix.Length+seg.RawSuffix.Length>1<<20)
            throw Bad("Detached placement byte layout unavailable.");
        var body=new byte[seg.DecodedPrefix.Length-start+seg.RawSuffix.Length];
        seg.DecodedPrefix.AsSpan(start).CopyTo(body);seg.RawSuffix.CopyTo(body,seg.DecodedPrefix.Length-start);
        var directory=new NativeObjectDirectoryReader().Parse(seg.DecodedPrefix,body,owner,revision,new(owner,start,body.Length),
            [physical],token).Value??throw Bad("Detached placement directory unavailable.");
        var part=candidate.Mesh.Geometry.Primitives.Single();
        return Inspect(directory,mesh,0,part.Bounds??throw Bad("Detached mesh bounds missing."),[physical],token);
    }
    public static RenderAssetSnapshot CreatePreview(RenderAssetSnapshot model,NativeRigidPlacementEvidence placement)
    {
        ArgumentNullException.ThrowIfNull(model);ArgumentNullException.ThrowIfNull(placement);
        if(model.Revision!=placement.Revision||model.Meshes.Values.ToArray() is not [var mesh]||mesh.Identity!=placement.Mesh||
            model.Occurrences is not [var source]||source.GeometryKey!=mesh.Key||mesh.Geometry.Primitives is not [var part]||
            part.Bounds==null||TransformBounds(part.Bounds,placement.CatalogWorld)!=placement.WorldBounds||!Affine(placement.CatalogWorld))
            throw Bad("Placement does not match the selected prepared model.");
        var occurrence=new RenderOccurrence("detached-native-placement/"+mesh.Key,placement.Entity,placement.Node,
            "Detached catalog-local placement",mesh.Key,placement.CatalogWorld,placement.WorldBounds,placement.NodePath)
        {
            // This is an isolated authoring preview, not a claim about scene visibility.
            SourceVisibilityKnown=false,SourceVisible=true,NativeFlags=placement.NativeFlags
        };
        return new(model.Revision,model.Meshes,[occurrence],model.Materials,placement.WorldBounds,model.Issues,[],
            new(0,0,0,1,1,0),model.SourceExtents,model.MemoryBudget,[model.AcquireLease()])
        {
            IncompletePreviewReason="Detached catalog-local native NODE placement. Not installed or verified in the game."
        };
    }
    /// <summary>Once a detached project contains placement, use each native mesh
    /// entity's actual catalog-local transform, including unchanged sibling nodes.
    /// No model-local occurrence is mixed with catalog-local coordinates.</summary>
    public static RenderAssetSnapshot CreateBatchPreview(RenderAssetSnapshot model,
        NativeObjectDirectoryDocument directory,IReadOnlyList<NativeRigidMeshReceipt> receipts,
        IReadOnlyList<SourceExtent> physical,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(model);ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(receipts);ArgumentNullException.ThrowIfNull(physical);
        token.ThrowIfCancellationRequested();
        if(model.Revision!=directory.Revision||receipts.Count is <2 or >16||
            receipts.Count!=model.Meshes.Count||receipts.Select(x=>x.NativeMeshId).Distinct().Count()!=receipts.Count||
            !receipts.Any(x=>x.Placement!=null))
            throw Bad("Placed project does not match the prepared models.");
        var occurrences=new List<RenderOccurrence>();
        foreach(var receipt in receipts.OrderBy(x=>x.NativeMeshId))
        {
            token.ThrowIfCancellationRequested();
            var member=directory.Objects.SingleOrDefault(x=>x.NativeType==2130&&x.NativeId==receipt.NativeMeshId)
                ??throw Bad("Project mesh unavailable.");
            var mesh=model.Meshes.Values.SingleOrDefault(x=>x.Identity==member.Identity)
                ??throw Bad("Project mesh was not prepared.");
            if(mesh.Geometry.Primitives is not [var part]||part.Bounds==null||
                model.Occurrences.Count(x=>x.GeometryKey==mesh.Key)!=1)
                throw Bad("Project mesh has an unqualified geometry binding.");
            var placement=Inspect(directory,mesh.Identity,mesh.GroupIndex,part.Bounds,physical,token);
            if(receipt.Placement is {} target&&placement.Node.MemberPath!=target.NodeMemberPath)
                throw Bad("Project placement no longer matches its native NODE.");
            occurrences.Add(new("detached-native-placement/"+mesh.Key,placement.Entity,placement.Node,
                "Detached catalog-local placement",mesh.Key,placement.CatalogWorld,placement.WorldBounds,placement.NodePath)
            {SourceVisibilityKnown=false,SourceVisible=true,NativeFlags=placement.NativeFlags});
        }
        var bounds=new GeometryBounds(occurrences.Select(x=>x.WorldBounds.Minimum).Aggregate(Vector3.Min),
            occurrences.Select(x=>x.WorldBounds.Maximum).Aggregate(Vector3.Max));
        return new(model.Revision,model.Meshes,occurrences.AsReadOnly(),model.Materials,bounds,model.Issues,[],
            new(0,0,0,occurrences.Count,1,0),model.SourceExtents,model.MemoryBudget,[model.AcquireLease()])
        {IncompletePreviewReason="Detached catalog-local native NODE placements. Not installed or verified in the game."};
    }
    private static GeometryBounds TransformBounds(GeometryBounds bounds,Matrix4x4 world)
    {
        var min=new Vector3(float.PositiveInfinity);var max=new Vector3(float.NegativeInfinity);
        for(int i=0;i<8;i++)
        {
            var p=new Vector3((i&1)==0?bounds.Minimum.X:bounds.Maximum.X,(i&2)==0?bounds.Minimum.Y:bounds.Maximum.Y,(i&4)==0?bounds.Minimum.Z:bounds.Maximum.Z);
            var value=Vector3.Transform(p,world);if(!Finite(value))throw Bad("Nonfinite placement bounds.");
            min=Vector3.Min(min,value);max=Vector3.Max(max,value);
        }
        return new(min,max);
    }
    private static bool Finite(Vector3 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y)&&float.IsFinite(v.Z);
    private static bool Affine(Matrix4x4 m)=>m.M14==0&&m.M24==0&&m.M34==0&&m.M44==1&&
        Finite(new(m.M11,m.M12,m.M13))&&Finite(new(m.M21,m.M22,m.M23))&&Finite(new(m.M31,m.M32,m.M33))&&
        Finite(m.Translation)&&float.IsFinite(m.GetDeterminant())&&m.GetDeterminant()!=0;
    private static InvalidDataException Bad(string reason)=>new(reason);
}

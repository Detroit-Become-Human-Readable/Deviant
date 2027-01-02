using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Models;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

public sealed partial class NativeModelSession
{
    // Use the scene renderer's shader and sampler path without decoding any mesh again.
    // Only the exact selected terminal container is reopened. No registry or label search.
    internal async Task<CinematicMaterialBindings> PrepareCinematicMaterialsAsync(EnvironmentRolePreview preview,
        Action current,List<IDisposable> resources,CancellationToken token)
    {
        var occurrence=preview.Occurrence;
        var leaf=occurrence.CatalogOccurrences[^1];
        if(leaf.Revision!=Revision||leaf.SceneOwner!=occurrence.Scene||
            !leaf.InstancePath.SequenceEqual(occurrence.InstancePath)||leaf.Companion.Ordinal!=occurrence.Terminal.Ordinal||
            Snapshot.RequireRecord(leaf.Catalog.Ordinal) is not {Type:3,Validity:ResourceValidity.Valid} catalog||
            catalog.Id!=leaf.CatalogId)
            throw new InvalidDataException("The scene material catalog does not own this occurrence.");

        await using var source=ArchiveSourceSession.Acquire(Snapshot,MemoryBudget.Reserve);
        using var container=await NativeContainerLease.OpenMetadataAsync(Snapshot,leaf.Companion,MemoryBudget,token,true).ConfigureAwait(false);
        if(!container.PhysicalExtents.SequenceEqual(occurrence.TerminalExtents))
            throw new ArchiveException("SourceChanged","The original scene material directory changed.");
        container.ReleaseCompressionBuffers();
        var result=await PrepareRigidMaterialsAsync(container,leaf.Catalog,preview.Geometry,preview.Meshes,occurrence,
            current,resources,token).ConfigureAwait(false);
        source.Session.EnsureCurrent();
        return result;
    }

    internal async Task<CinematicMaterialBindings> PrepareRigidMaterialsAsync(NativeContainerLease container,
        ResourceIdentity catalogId,GeometryAsset geometry,IReadOnlyList<EnvironmentMeshBinding> bindings,
        SceneAuthoredPathReceipt? occurrence,Action current,List<IDisposable> resources,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(container.MemoryBudget!=MemoryBudget||container.Revision!=Revision||catalogId.IndexContentId!=Revision.IndexContentId||
            Snapshot.RequireRecord(catalogId.Ordinal) is not {Type:3,Validity:ResourceValidity.Valid}||
            geometry.Primitives.Count is <1 or >512)
            throw new InvalidDataException("Foreign material catalog or budget.");
        using var held=container.AcquireLease();
        container.EnsureUnchanged();
        var directory=container.Directory;
        if(directory.Objects.Count>8192||bindings.Count is <1 or >32)
            throw new InvalidDataException("Unexpected scene material scope.");
        resources.Add(MemoryBudget.Reserve(checked(65536+geometry.Primitives.Count*2048L),"cinematic scene materials"));
        using var scratch=MemoryBudget.Reserve(NativeMeshDataReader.MaximumMetadataBytes+
            512L*directory.Objects.Count+(2L<<20),"scene material source verification");
        var frames=directory.Objects.ToDictionary(f=>f.Identity);
        var native=new NativeReferenceResolver(directory);
        var inputs=new List<(MeshPrimitive Part,EnvironmentMeshBinding Mesh,int Ordinal,ResourceIdentity? Shader)>();
        var parts=geometry.Primitives.ToDictionary(p=>p.Key,StringComparer.Ordinal);
        foreach(var binding in bindings)
        {
            token.ThrowIfCancellationRequested();
            if(!frames.TryGetValue(binding.Entity,out var frame)||frame.NativeType!=2009||
                !new SceneEntityReader().TryRead(frame,out var entity,out _,token)||entity?.Node==null||
                native.Resolve(entity.Node) is not {Status:ReferenceStatus.Unique,Candidates:[var node]}||node!=binding.Node||
                !new NativeMeshEntityReader().TryRead(frame,entity,out var mesh,out _,token)||mesh is not {Lods.Count:1,IsSourceVisible:true}||
                mesh.GroupIndex!=binding.Group||
                native.Resolve(mesh.Lods[0].MeshData) is not {Status:ReferenceStatus.Unique,Candidates:[var data]}||data!=binding.Data||
                !frames.TryGetValue(data,out var member)||member.NativeType!=2130||
                !new NativeMeshDataReader().TryRead(member,out var metadata,out _,token)||metadata==null||
                binding.Group>=metadata.Groups.Count)
                throw new InvalidDataException("Scene object geometry is missing or ambiguous.");
            var group=metadata.Groups[(int)binding.Group];
            for(int i=0;i<group.Parts.Count;i++)
            {
                var key=$"entity-{frame.NativeId}/{data.Key}/group/{binding.Group}/part/{i}";
                if(!parts.Remove(key,out var part)||part.Submeshes is not [{Materials:[var material]}]||
                    material!=group.Parts[i].Material)
                    throw new InvalidDataException("Original scene material assignment changed.");
                var resolution=native.Resolve(material);
                var shader=material.ResourceType==2133&&resolution is {Status:ReferenceStatus.Unique,Candidates:[var hit]}?hit:null;
                inputs.Add((part,binding,i,shader));
            }
        }
        if(parts.Count!=0)throw new InvalidDataException("Unaccounted scene primitives.");
        var shaders=inputs.Select(i=>i.Shader).OfType<ResourceIdentity>().Distinct().ToArray();
        var prepared=new Dictionary<ResourceIdentity,RenderMaterial>();
        var extents=container.SourceExtents.ToList();
        await PrepareShaderSetAsync(container,catalogId,shaders,prepared,new(),[],extents,resources,frames,null,null,128,token)
            .ConfigureAwait(false);
        var consumed=extents.Concat(container.SourceExtents).Distinct().ToArray();
        resources.Add(MemoryBudget.Reserve(4096L+consumed.Length*512L,"cinematic scene source receipts"));
        var verified=await new SourceExtentVerifier().AcquireAsync(Snapshot,consumed,token,
            maximumBytes:128L<<20,maximumExtentCount:SourceExtentVerifier.MaximumLargeExtentCount).ConfigureAwait(false);
        resources.Add(verified);
        var result=new CinematicMaterialBindings(Revision,catalogId,occurrence,()=>{current();verified.EnsureUnchanged();},resources);
        foreach(var input in inputs)
            result.Add(input.Part,input.Mesh.Data,(int)input.Mesh.Group,input.Ordinal,input.Mesh.Entity,input.Shader,
                input.Shader==null?null:prepared.GetValueOrDefault(input.Shader),token);
        container.EnsureUnchanged();
        return result;
    }
}

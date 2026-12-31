using System.IO;
using System.Numerics;
using Deviant.Assets;
using Deviant.Browser;
using Slot=Deviant.Browser.CinematicSequenceSession.SlotFrame;

namespace Deviant.Desktop;

/// <summary>Borrowed native LODs and their exact prepared materials for a single shared address.</summary>
public sealed class CinematicMaterialScene : IDisposable
{
    private readonly RenderMesh[] meshes;
    private RenderAssetSnapshot? snapshot;
    public RenderAssetSnapshot Snapshot=>snapshot??throw new ObjectDisposedException(nameof(CinematicMaterialScene));
    public ulong AddressId {get;}
    public int TotalParts {get;}
    public int PreparedParts {get;}
    public int ColorTextureParts {get;}
    public int TextureCount {get;}

    private CinematicMaterialScene(RenderAssetSnapshot snapshot,RenderMesh[] meshes,ulong addressId,
        int parts,int ready,int textured,int textures)
    {
        this.snapshot=snapshot;this.meshes=meshes;AddressId=addressId;
        TotalParts=parts;PreparedParts=ready;ColorTextureParts=textured;TextureCount=textures;
    }

    public static CinematicMaterialScene Create(IReadOnlyList<CutscenePreviewActor> actors,
        CinematicRigLayout layout,IReadOnlyList<Slot?> slots,CancellationToken token)
    {
        CinematicMeshFrame.Validate(layout,slots,token);
        if(actors.Count!=slots.Count||(!layout.UsesAbsoluteOwners&&layout.AddressId==0))
            throw new InvalidDataException("Missing shared actor placement.");
        var revision=actors[0].Model.Revision;
        var budget=actors[0].Model.MemoryBudget;
        int count=slots.Sum(s=>s!.Pose.Primitives.Count);
        if(count>512)throw new InvalidDataException("Too many parts for shared materials.");
        var leases=new List<IDisposable>();
        try
        {
            leases.Add(budget.Reserve(checked((1L<<20)+count*12288L),"shared material bindings"));
            var originals=new RenderMesh[actors.Count];
            var combined=new Dictionary<string,RenderMesh>(StringComparer.Ordinal);
            var materials=new Dictionary<ResourceIdentity,RenderMaterial>();
            var occurrences=new List<RenderOccurrence>();
            var keys=new HashSet<string>(StringComparer.Ordinal);
            var textures=new HashSet<ResourceIdentity>();
            int ready=0,textured=0;
            var minimum=layout.UsesAbsoluteOwners?new Vector3(float.PositiveInfinity):layout.Address.Translation;
            var maximum=layout.UsesAbsoluteOwners?new Vector3(float.NegativeInfinity):minimum;
            for(int i=0;i<actors.Count;i++)
            {
                token.ThrowIfCancellationRequested();
                var model=actors[i].Model;
                if(model.Revision!=revision||slots[i]!.Pose.Revision!=revision||model.MemoryBudget!=budget||
                    model.Meshes.Count!=1||model.Occurrences.Count!=1)
                    throw new InvalidDataException("Expected a single current LOD per actor.");
                leases.Add(model.AcquireLease());
                var mesh=originals[i]=model.Meshes.Values.Single();
                var row=model.Occurrences[0];
                if(mesh.Pose!=null||mesh.Identity.IndexContentId!=revision.IndexContentId||
                    mesh.CatalogIdentity?.IndexContentId!=revision.IndexContentId||row.GeometryKey!=mesh.Key||
                    row.PlacementOrigin!=RenderPlacementOrigin.ModelLocal||row.World!=Matrix4x4.Identity||
                    row.ModelPlacement!=new ModelLocalPlacement(mesh.Identity,mesh.GroupIndex)||
                    !ReferenceEquals(mesh.SkinSourceGeometry,mesh.Geometry)||combined.ContainsKey(mesh.Key))
                    throw new InvalidDataException("Shared materials require distinct exact source models.");
                var bindings=new Dictionary<string,ResourceIdentity>(StringComparer.Ordinal);
                var pose=slots[i]!.Pose.Primitives;
                if(pose.Count!=mesh.Geometry.Primitives.Count)throw new InvalidDataException("Actor part count changed.");
                var lo=new Vector3(float.PositiveInfinity);var hi=new Vector3(float.NegativeInfinity);
                foreach(var part in mesh.Geometry.Primitives)
                {
                    token.ThrowIfCancellationRequested();
                    if(!keys.Add(part.Key)||!pose.TryGetValue(part.Key,out var current)||current.Bounds is not {} bounds)
                        throw new InvalidDataException("Actor primitives are missing or ambiguous.");
                    CheckStaticData(part,current);
                    var placement=layout.Poses[i].Placement!.FromOwnerSpace;
                    for(int corner=0;corner<8;corner++)
                    {
                        var p=Vector3.Transform(new Vector3((corner&1)==0?bounds.Minimum.X:bounds.Maximum.X,
                            (corner&2)==0?bounds.Minimum.Y:bounds.Maximum.Y,(corner&4)==0?bounds.Minimum.Z:bounds.Maximum.Z),placement);
                        if(!float.IsFinite(p.LengthSquared()))throw new InvalidDataException("Invalid material preview bounds.");
                        lo=Vector3.Min(lo,p);hi=Vector3.Max(hi,p);
                    }
                    if(mesh.MaterialsByPrimitive==null||!mesh.MaterialsByPrimitive.TryGetValue(part.Key,out var id)||
                        !model.Materials.TryGetValue(id,out var material))continue;
                    if(id.IndexContentId!=revision.IndexContentId||id.Ordinal!=mesh.Identity.Ordinal||
                        material.Asset.Identity!=id||material.Asset.Revision!=revision||
                        material.TexturesBySlot.Values.Any(t=>t.NativeIdentity.Ordinal!=mesh.Identity.Ordinal||
                            t.NativeIdentity.IndexContentId!=revision.IndexContentId||t.Surface.Identity!=t.NativeIdentity||
                            t.Surface.Revision!=revision||t.CatalogIdentity!=mesh.CatalogIdentity))
                        throw new InvalidDataException("Material or texture belongs to a different source.");
                    if(!material.PreparationComplete)continue; // No guessed substitution for a missing map.
                    if(materials.TryGetValue(id,out var existing)&&!ReferenceEquals(existing,material))
                        throw new InvalidDataException("Ambiguous prepared material.");
                    materials[id]=material;bindings.Add(part.Key,id);ready++;
                    foreach(var texture in material.TexturesBySlot.Values)textures.Add(texture.NativeIdentity);
                    if(material.Asset.SurfaceGraph?.BaseColor is {} color&&MaterialExpressionGraph.GetPostOrder(color,token:token)
                        .Any(n=>n.Operation==MaterialExpressionOperation.TextureSample&&n.TextureSlot is {} slot&&material.TexturesBySlot.ContainsKey(slot)))
                        textured++;
                }
                minimum=Vector3.Min(minimum,lo);maximum=Vector3.Max(maximum,hi);
                combined.Add(mesh.Key,mesh with{MaterialsByPrimitive=bindings});
                occurrences.Add(row with{Label=actors[i].Label,WorldBounds=new(lo,hi)});
            }
            if(textured==0)throw new InvalidDataException("No complete native color textures for these actors.");
            token.ThrowIfCancellationRequested();
            var snapshot=new RenderAssetSnapshot(revision,combined,occurrences,materials,new(minimum,maximum),[],[],
                new(0,0,0,count,actors.Count,0),actors.SelectMany(a=>a.Model.SourceExtents).Distinct().ToArray(),budget,leases)
                {IncompletePreviewReason="Estimated actor positions and preview-resolution materials."};
            return new(snapshot,originals,layout.AddressId,count,ready,textured,textures.Count);
        }
        catch{foreach(var lease in leases)lease.Dispose();throw;}
    }

    private static void CheckStaticData(MeshPrimitive part,MeshPrimitive posed)
    {
        if(part.Key!=posed.Key||part.Positions.Count!=posed.Positions.Count||
            !ReferenceEquals(part.Indices,posed.Indices)||!ReferenceEquals(part.TextureCoordinates,posed.TextureCoordinates)||
            !ReferenceEquals(part.Colors,posed.Colors)||!ReferenceEquals(part.Submeshes,posed.Submeshes))
            throw new InvalidDataException("Actor topology or texture coordinates changed.");
    }

    public ViewportPoseFrame Pose(CinematicRigLayout layout,IReadOnlyList<Slot?> slots,ulong sequence,CancellationToken token)
    {
        var revision=Snapshot.Revision;
        CinematicMeshFrame.Validate(layout,slots,token);
        if(layout.AddressId!=AddressId||layout.UsesAbsoluteOwners!=(AddressId==0)||slots.Count!=meshes.Length)
            throw new InvalidDataException("Shared placement mode, address or roster changed.");
        var parts=new Dictionary<string,MeshPrimitive>(TotalParts,StringComparer.Ordinal);
        var transforms=new Dictionary<string,Matrix4x4>(TotalParts,StringComparer.Ordinal);
        for(int i=0;i<meshes.Length;i++)
        {
            var pose=slots[i]!.Pose;
            if(pose.Revision!=revision||pose.Primitives.Count!=meshes[i].Geometry.Primitives.Count)
                throw new InvalidDataException("Actor material pose is stale.");
            foreach(var part in meshes[i].Geometry.Primitives)
            {
                token.ThrowIfCancellationRequested();
                if(!pose.Primitives.TryGetValue(part.Key,out var actual))throw new InvalidDataException("Actor mesh changed.");
                CheckStaticData(part,actual);
                parts.Add(part.Key,actual);
                transforms.Add(part.Key,layout.Poses[i].Placement!.FromOwnerSpace);
            }
        }
        return new(revision,sequence,parts){FromOwnerSpace=transforms};
    }

    public void Dispose()=>Interlocked.Exchange(ref snapshot,null)?.Dispose();
}

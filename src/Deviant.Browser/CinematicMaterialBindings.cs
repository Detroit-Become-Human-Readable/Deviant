using System.Globalization;
using Deviant.Assets;
using Deviant.Core;

namespace Deviant.Browser;

/// <summary>Source preparation only. A renderer must still validate shader inputs, sampler and blend support.</summary>
public enum CinematicCoverage { Unavailable, Opaque, Cutout, Blended, BlendedCutout }

public sealed record CinematicSurface(ResourceIdentity Mesh,int Group,int Part,ResourceIdentity? Entity,
    ResourceIdentity? Shader,CinematicCoverage Coverage,bool ColorTexture,RenderMaterial? Material,string? Refusal);

/// <summary>Borrow the existing skinned actor bindings, or prepare just one verified scene object's
/// shaders. Keys stay local to this actor or occurrence. No replacement materials, copies of the
/// source geometry, or archive reads on seek. Keep this lease within the owning session.</summary>
public sealed class CinematicMaterialBindings:IDisposable
{
    private readonly Action ensureCurrent;
    private List<IDisposable>? resources;
    private readonly Dictionary<string,(MeshPrimitive Original,CinematicSurface Surface)> parts=new(StringComparer.Ordinal);
    public SourceRevision Revision {get;}
    public ResourceIdentity Catalog {get;}
    public SceneAuthoredPathReceipt? Occurrence {get;}
    public int TotalParts=>parts.Count;
    public int PreparedParts=>parts.Values.Count(v=>v.Surface.Material!=null);
    public int ColorTextureParts=>parts.Values.Count(v=>v.Surface.ColorTexture);

    internal CinematicMaterialBindings(SourceRevision revision,ResourceIdentity catalog,SceneAuthoredPathReceipt? occurrence,
        Action check,List<IDisposable> owned)
    {Revision=revision;Catalog=catalog;Occurrence=occurrence;ensureCurrent=check;resources=owned;}

    public void EnsureCurrent()
    {
        ObjectDisposedException.ThrowIf(resources==null,this);
        ensureCurrent();
    }

    // Positions/normals change every frame, while the texture inputs and exact index buffer
    // must remain those of the admitted primitive. A matching name alone is insufficient.
    public CinematicSurface ForPrimitive(MeshPrimitive part)
    {
        ObjectDisposedException.ThrowIf(resources==null,this);
        if(!parts.TryGetValue(part.Key,out var pair)||part.Positions.Count!=pair.Original.Positions.Count||
           part.Topology!=pair.Original.Topology||!ReferenceEquals(part.Indices,pair.Original.Indices)||
           !ReferenceEquals(part.Submeshes,pair.Original.Submeshes)||!ReferenceEquals(part.Colors,pair.Original.Colors)||
           !ReferenceEquals(part.TextureCoordinates,pair.Original.TextureCoordinates))
            throw new InvalidDataException("The posed primitive has different material inputs.");
        return pair.Surface;
    }

    internal static CinematicMaterialBindings BorrowActor(RenderAssetSnapshot actor,Action check,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();check();
        if(actor.Meshes.Count!=1||actor.Occurrences is not [var occurrence]||
           occurrence.PlacementOrigin!=RenderPlacementOrigin.ModelLocal||!occurrence.World.IsIdentity||
           actor.Meshes.Values.Single() is not {CatalogIdentity:{MemberPath:null} catalog,Pose:null} mesh||
           mesh.Identity.IndexContentId!=actor.Revision.IndexContentId||catalog.IndexContentId!=actor.Revision.IndexContentId||
           occurrence.ModelPlacement!=new ModelLocalPlacement(mesh.Identity,mesh.GroupIndex)||occurrence.GeometryKey!=mesh.Key||
           !ReferenceEquals(mesh.Geometry,mesh.SkinSourceGeometry)||mesh.Geometry.Primitives.Count is <1 or >512)
            throw new InvalidDataException("Expected a single exact actor skin source.");
        var owned=new List<IDisposable>{actor.AcquireLease()};
        try
        {
            owned.Add(actor.MemoryBudget.Reserve(checked(65536+mesh.Geometry.Primitives.Count*2048L),"cinematic actor materials"));
            using var scratch=actor.MemoryBudget.Reserve(2L<<20,"cinematic material graph check");
            var result=new CinematicMaterialBindings(actor.Revision,catalog,null,check,owned);
            for(int i=0;i<mesh.Geometry.Primitives.Count;i++)
            {
                token.ThrowIfCancellationRequested();
                var part=mesh.Geometry.Primitives[i];
                var id=mesh.MaterialsByPrimitive?.GetValueOrDefault(part.Key);
                if(part.Key!=$"{mesh.Key}/part/{i}")throw new InvalidDataException("Unexpected actor primitive ordinal.");
                result.Add(part,mesh.Identity,mesh.GroupIndex,i,null,id,id==null?null:actor.Materials.GetValueOrDefault(id),token);
            }
            result.EnsureCurrent();token.ThrowIfCancellationRequested();return result;
        }
        catch{Release(owned);throw;}
    }

    internal static async Task<CinematicMaterialBindings> OpenObjectAsync(NativeModelSession models,
        EnvironmentRolePreview preview,Action current,CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();current();
        if(preview.Occurrence.Revision!=models.Revision||preview.MemoryBudget!=models.MemoryBudget||
           preview.Occurrence.CatalogOccurrences.Count==0||preview.Geometry.Primitives.Count is <1 or >512)
            throw new InvalidDataException("Scene materials require the same source revision, catalog path and memory budget.");
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        var token=timeout.Token;
        long total=0;
        using var limit=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,n)=>
        {
            token.ThrowIfCancellationRequested();
            if(n<=0||Interlocked.Add(ref total,n)>(128L<<20))throw new InvalidDataException("Scene material read limit.");
        });
        var owned=new List<IDisposable>();
        try
        {
            var result=await models.PrepareCinematicMaterialsAsync(preview,current,owned,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();result.EnsureCurrent();return result;
        }
        catch{Release(owned);throw;}
    }

    internal void Add(MeshPrimitive part,ResourceIdentity mesh,int group,int ordinal,ResourceIdentity? entity,
        ResourceIdentity? shader,RenderMaterial? material,CancellationToken token)
    {
        if(!parts.TryAdd(part.Key,(part,Inspect(Revision,Catalog,part,mesh,group,ordinal,entity,shader,material,token))))
            throw new InvalidDataException("Duplicate cinematic primitive.");
    }

    internal static CinematicSurface Inspect(SourceRevision revision,ResourceIdentity catalog,MeshPrimitive part,
        ResourceIdentity mesh,int group,int ordinal,ResourceIdentity? entity,ResourceIdentity? shader,
        RenderMaterial? material,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CinematicSurface Missing(string reason)=>new(mesh,group,ordinal,entity,shader,CinematicCoverage.Unavailable,false,null,reason);
        if(part.Submeshes is not [{FirstIndex:0,Materials:[var reference]} sub]||sub.IndexCount!=part.Indices.Count||
            shader==null||material==null)return Missing("Missing or ambiguous material.");
        var asset=material.Asset;
        if(catalog.IndexContentId!=revision.IndexContentId||mesh.IndexContentId!=revision.IndexContentId||
            !Matches(reference,mesh,shader,2133)||asset.Identity!=shader||asset.Revision!=revision)
            throw new InvalidDataException("Foreign cinematic material source.");
        if(asset.NativeRenderParameters is not {BlendSelector:<8} state||state.SourceExtent.Container!=shader)
            return Missing("Unsupported native render state.");
        if(asset.SurfaceGraph is not {BaseColor:{} color} graph||graph.Diagnostics.Any(d=>
            d.StartsWith("MaterialBaseColor",StringComparison.Ordinal)||d=="MaterialShadingSourcesDisagree"))
            return Missing("Unresolved base color.");
        if(graph.IsHighlightOverlay||graph.RequiredInputs.Contains(MaterialInput.SceneViewDepth)||
            graph.Diagnostics.Contains("MaterialRefractionCoverageUnavailable"))
            return Missing("Requires scene rendering passes.");
        bool blend=state.BlendSelector!=0,cutout=graph.AlphaCutoff!=null;
        // The viewport supplies its own Phong highlight. Adding it on top of the lit actor
        // would draw the whole effect shell, even when the native base color is black.
        if(state.BlendSelector==3&&!graph.IsUnlit)
            return Missing("Additive lighting pass unavailable.");
        if(state.BlendSelector==6&&(!material.OpacityWeightedDiffuse||state.ProgramMode!=10||
            state.DrawSwitch!=0||graph.IsUnlit))
            return Missing("Unverified premultiplied lighting.");
        if(material.UsesHairDensity)
            return Missing("Hair density pass unavailable.");
        if(graph.Diagnostics.Any(d=>(d.StartsWith("MaterialOpacity",StringComparison.Ordinal)&&d!="MaterialOpacityUnsupported")||
            (d.StartsWith("MaterialAlphaCutoff",StringComparison.Ordinal)&&d!="MaterialAlphaCutoffUnsupported")))
            return Missing("Conflicting coverage evidence.");
        // Match the scene viewport's discard-absence proof. An unused alpha output is
        // immaterial only for a verified non-blending surface without an alpha test.
        if(graph.Diagnostics.Contains("MaterialAlphaCutoffUnsupported")&&
            (blend||cutout||!graph.Diagnostics.Contains("MaterialCoverageDiscardAbsent"))||
            (blend||cutout)&&(graph.Opacity==null||graph.Diagnostics.Contains("MaterialOpacityUnsupported")))
            return Missing("Unverified opacity or discard.");
        if(!material.PreparationComplete)return Missing("Missing texture or unsupported material.");
        if(graph.TextureSlots.Count>64||graph.TextureSlots.Distinct().Count()!=graph.TextureSlots.Count||
            asset.Bindings.GroupBy(b=>b.SlotOrdinal).Any(g=>g.Count()!=1)||
            asset.Bindings.Any(b=>(uint)b.SlotOrdinal>=asset.References.Count||b.Texture!=asset.References[b.SlotOrdinal]))
            return Missing("Ambiguous texture slot.");
        bool textured=false;
        foreach(var root in new[]{color,graph.Opacity,graph.AlphaCutoff})
        {
            if(root==null)continue;
            foreach(var node in MaterialExpressionGraph.GetPostOrder(root,token:token))
            {
                if(node.Operation is MaterialExpressionOperation.SceneRefraction or MaterialExpressionOperation.CubeSample)
                    return Missing("Unsupported view-dependent sampling.");
                if(node.Operation==MaterialExpressionOperation.Input&&node.Input is {} input)
                {
                    if(input==MaterialInput.SceneViewDepth)return Missing("Requires scene depth.");
                    int uv=(int)input-(int)MaterialInput.Uv0;
                    if(uv is >=0 and <4&&(part.TextureCoordinates==null||uv>=part.TextureCoordinates.Count||
                       part.TextureCoordinates[uv].Count!=part.Positions.Count))return Missing("Unavailable texture coordinates.");
                    if(input==MaterialInput.VertexColor&&part.Colors?.Count!=part.Positions.Count)
                        return Missing("Missing vertex color.");
                }
                if(node.Operation!=MaterialExpressionOperation.TextureSample)continue;
                if(node.TextureSlot is not int slot||!graph.TextureSlots.Contains(slot)||!material.TexturesBySlot.ContainsKey(slot))
                    return Missing("Missing graph texture.");
                if(ReferenceEquals(root,color))textured=true;
            }
        }
        foreach(var (slot,t) in material.TexturesBySlot)
        {
            if((uint)slot>=asset.References.Count||!Matches(asset.References[slot],shader,t.NativeIdentity,2137)||
                t.CatalogIdentity!=catalog||t.Surface.Identity!=t.NativeIdentity||t.Surface.Revision!=revision||
                t.SourceIdentity is not {MemberPath:null,Ordinal:>=0} source||source.IndexContentId!=revision.IndexContentId)
                throw new InvalidDataException("Foreign cinematic texture source.");
            if(t.Sampling is not {ComparisonEnabled:false,NormalizedCoordinates:true}||t.Surface.EncodedDds?.Info.IsCubeMap==true)
                return Missing("Unsupported texture sampling.");
        }
        if(graph.TextureSlots.Select(i=>material.TexturesBySlot[i].Sampling!.RawWord).Distinct().Count()>15)
            return Missing("Too many distinct samplers.");
        var coverage=(blend,cutout) switch
        {
            (true,true)=>CinematicCoverage.BlendedCutout,(true,false)=>CinematicCoverage.Blended,
            (false,true)=>CinematicCoverage.Cutout,_=>CinematicCoverage.Opaque
        };
        return new(mesh,group,ordinal,entity,shader,coverage,textured,material,null);
    }

    private static bool Matches(ResourceReference reference,ResourceIdentity parent,ResourceIdentity target,uint type)=>
        reference.Owner==parent&&reference.Namespace==IdentifierNamespace.Native&&reference.ResourceType==type&&
        target.Ordinal==parent.Ordinal&&target.IndexContentId==parent.IndexContentId&&
        target.MemberPath?.Split('/') is ["dc-object",var index,var native,var id]&&
        uint.TryParse(index,NumberStyles.None,CultureInfo.InvariantCulture,out _)&&
        native==type.ToString(CultureInfo.InvariantCulture)&&reference.Id==id;

    private static void Release(List<IDisposable> held)
    {
        for(int i=held.Count-1;i>=0;i--)held[i].Dispose();
    }
    public void Dispose()
    {
        if(Interlocked.Exchange(ref resources,null) is not {} held)return;
        parts.Clear();Release(held);
    }
}

using System.IO;
using System.Numerics;
using Deviant.Assets;
using Deviant.Browser;

namespace Deviant.Desktop;

/// <summary>One material roster for a verified pair or an absolute mixed group.
/// Build once per explicit request, including intervals that are initially inactive.</summary>
internal sealed class CinematicSurfaceBatch : IDisposable
{
    private sealed record Layer(GeometryAsset Geometry,CinematicMaterialBindings Bindings,int Actor=-1,ulong? SceneRole=null);
    private readonly List<Layer> layers;
    private readonly object plan;
    private readonly Dictionary<string,CinematicSurface> prepared=new(StringComparer.Ordinal);
    internal RenderAssetSnapshot Snapshot {get;}
    internal IReadOnlyDictionary<string,CinematicSurface> Prepared=>prepared;
    internal int Total {get;}
    internal string Summary {get;}
    internal string Details {get;}

    private CinematicSurfaceBatch(object plan,List<Layer> layers,AssetMemoryBudget memory,List<IDisposable> owned,CancellationToken token)
    {
        this.plan=plan;this.layers=layers;
        Total=layers.Sum(l=>l.Bindings.TotalParts);
        if(Total is <1 or >512)throw new InvalidDataException("Material preview part limit reached.");
        owned.Add(memory.Reserve(checked((1L<<20)+Total*12288L),"paired material bindings"));
        var revision=layers[0].Bindings.Revision;
        var meshes=new Dictionary<string,RenderMesh>(StringComparer.Ordinal);
        var occurrences=new List<RenderOccurrence>();
        var materials=new Dictionary<ResourceIdentity,RenderMaterial>();
        var report=new List<string>{"Preview lighting. Scene reflections, exposure and unsupported effects are not reproduced."};
        var lo=new Vector3(float.PositiveInfinity);var hi=new Vector3(float.NegativeInfinity);
        long vertices=0,indices=0;
        foreach(var layer in layers)
        {
            layer.Bindings.EnsureCurrent();
            if(layer.Bindings.Revision!=revision||layer.Geometry.Primitives.Count!=layer.Bindings.TotalParts)
                throw new InvalidDataException("Material source or extent changed.");
            var parts=layer.Geometry.Primitives.Select(p=>(Part:p,Binding:layer.Bindings.ForPrimitive(p)))
                .Where(p=>p.Binding.Material!=null).GroupBy(p=>(p.Binding.Mesh,p.Binding.Group));
            string role=layer.Actor>=0?$"Actor {layer.Actor+1}":layer.Bindings.Occurrence==null?"Item":"Scene object";
            report.Add($"{role} · {layer.Bindings.PreparedParts}/{layer.Bindings.TotalParts} parts · {layer.Bindings.ColorTextureParts} with color textures");
            int partNumber=0;
            foreach(var part in layer.Geometry.Primitives)
            {
                partNumber++;
                var binding=layer.Bindings.ForPrimitive(part);
                if(binding.Refusal!=null)report.Add($"  Part {partNumber} omitted · {binding.Refusal}");
                else if(binding.Material?.OpacityWeightedDiffuse==true)
                    report.Add($"  Part {partNumber} · Blended with stored diffuse weighting");
                else if(!binding.ColorTexture)
                    report.Add($"  Part {partNumber} · {binding.Coverage} · Color from the graph without a color map");
            }
            foreach(var group in parts)
            {
                var bindings=new Dictionary<string,ResourceIdentity>(StringComparer.Ordinal);
                var lower=new Vector3(float.PositiveInfinity);var upper=new Vector3(float.NegativeInfinity);
                foreach(var (part,surface) in group)
                {
                    token.ThrowIfCancellationRequested();
                    if(part.Bounds is not {} box||!prepared.TryAdd(part.Key,surface)||
                       surface.Shader is not {} shader||surface.Coverage==CinematicCoverage.Unavailable||
                       materials.TryGetValue(shader,out var prior)&&!ReferenceEquals(prior,surface.Material))
                        throw new InvalidDataException("Ambiguous material or mesh identity.");
                    materials[shader]=surface.Material!;
                    bindings.Add(part.Key,shader);
                    lower=Vector3.Min(lower,box.Minimum);upper=Vector3.Max(upper,box.Maximum);
                    vertices+=part.Positions.Count;indices+=part.Indices.Count;
                }
                var geometry=layer.Geometry with{Nodes=[],Primitives=group.Select(p=>p.Part).ToArray()};
                var mesh=new RenderMesh(group.Key.Mesh,group.Key.Group,geometry,bindings){CatalogIdentity=layer.Bindings.Catalog};
                if(!meshes.TryAdd(mesh.Key,mesh))throw new InvalidDataException("Repeated mesh group across roles.");
                occurrences.Add(new("preview/"+mesh.Key,mesh.Identity,mesh.Identity,"Cinematic mesh",mesh.Key,
                    Matrix4x4.Identity,new(lower,upper),[]){PlacementOrigin=RenderPlacementOrigin.ModelLocal,
                    ModelPlacement=new(mesh.Identity,mesh.GroupIndex),SourceVisibilityKnown=false});
                lo=Vector3.Min(lo,lower);hi=Vector3.Max(hi,upper);
            }
        }
        if(vertices>350000||indices>2100000||!prepared.Values.Any(p=>p.ColorTexture)||
            layers.Where(l=>l.Actor>=0).Any(l=>l.Bindings.PreparedParts==0))
            throw new InvalidDataException("Insufficient verified material coverage or excessive geometry.");
        int special=prepared.Values.Count(p=>p.Coverage!=CinematicCoverage.Opaque);
        Summary=$"Materials · {prepared.Count}/{Total} parts prepared · {special} blended or cutout · {Total-prepared.Count} omitted";
        Details=string.Join(Environment.NewLine,report);
        Snapshot=new(revision,meshes,occurrences,materials,new(lo,hi),[],[],new(0,0,0,prepared.Count,layers.Count,0),
            [],memory,owned){IncompletePreviewReason="Preview-resolution materials. Unqualified surfaces omitted."};
    }

    internal static async Task<CinematicSurfaceBatch> OpenAsync(NativeModelSession models,CinematicActorSceneSession? pair,
        CinematicMixedPreviewGroupSession? group,CinematicMixedSceneObjects? objects,CancellationToken token)
    {
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        token=timeout.Token;
        long charged=0;
        using var limit=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,n)=>
        {
            token.ThrowIfCancellationRequested();
            if(n<=0||Interlocked.Add(ref charged,n)>(192L<<20))throw new InvalidDataException("Material read limit reached.");
        });
        var layers=new List<Layer>();var owned=new List<IDisposable>();
        void Add(GeometryAsset geometry,CinematicMaterialBindings bindings,int actor=-1,ulong? role=null)
        {
            owned.Add(bindings);layers.Add(new(geometry,bindings,actor,role));
        }
        try
        {
            object plan;
            if(pair!=null)
            {
                plan=pair.Plan;
                Add(pair.ActorModel.Meshes.Values.Single().Geometry,pair.BorrowActorMaterials(token),0);
                Add(pair.SceneGeometry,await pair.OpenObjectMaterialsAsync(models,token).ConfigureAwait(false));
            }
            else if(group!=null&&group.Plan.AbsoluteCandidate&&objects!=null)
            {
                plan=group.Plan;
                Add(group.ActorModel.Meshes.Values.Single().Geometry,group.BorrowActorMaterials(0,token),0);
                if(group.SecondActorModel is {} second)
                    Add(second.Meshes.Values.Single().Geometry,group.BorrowActorMaterials(1,token),1);
                Add(group.ItemGeometries.Single(),await group.OpenItemMaterialsAsync(models,token).ConfigureAwait(false));
                foreach(var role in objects.Actions.GroupBy(a=>a.Row.Keys.Primary))
                {
                    var first=role.First();
                    // A repeated interval can reuse buffers only for the exact same authored occurrence.
                    if(role.Any(a=>a.Occurrence.Terminal!=first.Occurrence.Terminal||
                        !a.Occurrence.InstancePath.SequenceEqual(first.Occurrence.InstancePath)||
                        !a.Occurrence.TerminalExtents.SequenceEqual(first.Occurrence.TerminalExtents)||
                        !a.Geometry.Primitives.Select(p=>p.Key).SequenceEqual(first.Geometry.Primitives.Select(p=>p.Key))))
                        throw new InvalidDataException("Repeated object source changed.");
                    Add(first.Geometry,await objects.OpenObjectMaterialsAsync(models,first,token).ConfigureAwait(false),role:role.Key);
                }
            }
            else throw new InvalidDataException("No verified actor and scene sources.");
            token.ThrowIfCancellationRequested();
            return new(plan,layers,models.MemoryBudget,owned,token);
        }
        catch{for(int i=owned.Count-1;i>=0;i--)owned[i].Dispose();throw;}
    }

    internal void EnsureCurrent()
    {
        foreach(var layer in layers)layer.Bindings.EnsureCurrent();
    }

    internal sealed record Sample(object Plan,ModelAnimationFrame Actor,Matrix4x4 ActorRoot,ModelAnimationFrame? Second,
        Matrix4x4? SecondRoot,IReadOnlyDictionary<string,Matrix4x4> Object,IReadOnlyList<CinematicSceneObjectPose> Scene);

    internal (ViewportPoseFrame Actors,ViewportPoseFrame All) Pose(Sample sample,ulong sequence,CancellationToken token)
    {
        if(!ReferenceEquals(plan,sample.Plan)||sample.Actor.Revision!=Snapshot.Revision||
            sample.Second!=null&&sample.Second.Revision!=Snapshot.Revision)throw new InvalidDataException("Foreign material frame.");
        var live=new Dictionary<string,MeshPrimitive>(StringComparer.Ordinal);
        var matrices=new Dictionary<string,Matrix4x4>(StringComparer.Ordinal);
        var all=new Dictionary<string,MeshPrimitive>(StringComparer.Ordinal);
        foreach(var layer in layers)
        {
            token.ThrowIfCancellationRequested();
            var actor=layer.Actor switch{0=>sample.Actor,1=>sample.Second,_=>null};
            var transforms=sample.Object;
            if(layer.SceneRole is {} key)
            {
                var pose=sample.Scene.SingleOrDefault(s=>s.Action.Row.Keys.Primary==key);
                if(pose==null)continue;
                transforms=pose.Matrices;
            }
            if((layer.Actor>=0?actor?.Primitives.Count:transforms.Count)!=layer.Bindings.TotalParts)
                throw new InvalidDataException("Incomplete material pose.");
            foreach(var original in layer.Geometry.Primitives)
            {
                if(!prepared.ContainsKey(original.Key))continue;
                var part=original;
                Matrix4x4 matrix;
                if(actor!=null)
                {
                    if(!actor.Primitives.TryGetValue(original.Key,out part!)||part.Bounds==null)
                        throw new InvalidDataException("Missing actor mesh.");
                    matrix=layer.Actor==0?sample.ActorRoot:sample.SecondRoot??throw new InvalidDataException("Missing actor placement.");
                    live.Add(part.Key,part);
                }
                else if(!transforms.TryGetValue(original.Key,out matrix))throw new InvalidDataException("Missing rigid mesh.");
                if(!ReferenceEquals(layer.Bindings.ForPrimitive(part),prepared[part.Key]))
                    throw new InvalidDataException("Material inputs changed.");
                all.Add(part.Key,part);matrices.Add(part.Key,matrix);
            }
        }
        return(new ViewportPoseFrame(Snapshot.Revision,sequence,live){FromOwnerSpace=matrices},
            new ViewportPoseFrame(Snapshot.Revision,sequence,all){FromOwnerSpace=matrices});
    }

    public void Dispose()=>Snapshot.Dispose();
}

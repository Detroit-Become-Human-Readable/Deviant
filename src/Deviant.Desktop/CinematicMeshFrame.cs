using System.IO;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Deviant.Assets;
using Deviant.Browser;
using Vector3=System.Numerics.Vector3;
using Slot=Deviant.Browser.CinematicSequenceSession.SlotFrame;

namespace Deviant.Desktop;

/// <summary>One frozen, all-actor WPF frame. No source geometry is modified or retained.</summary>
public sealed class CinematicMeshFrame : IDisposable
{
    private IDisposable? memory,graphics;
    private Model3DGroup? models;
    public Model3DGroup Models=>models??throw new ObjectDisposedException(nameof(CinematicMeshFrame));
    public CinematicRigLayout Layout {get;}
    public int VertexCount {get;}
    private CinematicMeshFrame(CinematicRigLayout layout,Model3DGroup models,int vertices,IDisposable memory,IDisposable? graphics)
    {
        Layout=layout;this.models=models;VertexCount=vertices;this.memory=memory;this.graphics=graphics;
    }

    // Called and retired on the viewport dispatcher. Build immutable geometry off that dispatcher.
    public static async Task<CinematicMeshFrame> CreateAsync(CinematicRigLayout layout,IReadOnlyList<Slot?> slots,
        AssetMemoryBudget budget,AssetViewportService? service,CancellationToken token)
    {
        var (vertices,indices)=Validate(layout,slots,token);
        // Double precision positions and normals, index arrays and WPF composition copies.
        var memory=budget.Reserve(checked(65536+vertices*128+indices*12),"shared actor meshes");
        IDisposable? graphics=null;
        try
        {
            graphics=service?.ReserveGpu(checked(65536+vertices*64+indices*4),"shared actor meshes");
            var models=await Task.Run(()=>Build(layout,slots,token),token);
            token.ThrowIfCancellationRequested();
            return new(layout,models,(int)vertices,memory,graphics);
        }
        catch{graphics?.Dispose();memory.Dispose();throw;}
    }

    internal static (long Vertices,long Indices) Validate(CinematicRigLayout layout,IReadOnlyList<Slot?> slots,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(slots.Count is not (2 or 3)||layout.Poses.Count!=slots.Count||
            slots.Select(s=>s?.ActionIndex).Distinct().Count()!=slots.Count)
            throw new InvalidDataException("Expected a distinct stored motion for every displayed actor.");
        long vertices=0,indices=0;
        for(int i=0;i<slots.Count;i++)
        {
            if(slots[i] is not {ExperimentalSources:null} slot||layout.Poses[i].Placement is not {} placement||
                placement.Revision!=slot.Pose.Revision||placement.Revision!=layout.Poses[0].Placement?.Revision||
                placement.Clip!=slot.Clip||placement.Clip.IndexContentId!=placement.Revision.IndexContentId||
                placement.ActionIndex<0||placement.ActionIndex!=slot.ActionIndex||!float.IsFinite(slot.SourceSeconds)||
                slot.SourceSeconds<0||placement.SourceSeconds!=slot.SourceSeconds||
                slot.Pose.StoredRootMotionSource!=slot.Clip||slot.Pose.StoredRootMotionRefusal!=null||
                slot.Pose.Primitives.Count is <1 or >8192)
                throw new InvalidDataException("Every mesh needs the exact displayed action, skin and stored owner.");
            var m=placement.FromOwnerSpace;
            if(layout.UsesAbsoluteOwners&&(layout.AddressId!=0||!layout.Address.IsIdentity||
                layout.Poses[i].AbsoluteFallback==null||!m.IsIdentity))
                throw new InvalidDataException("An absolute actor cannot receive another transform after skinning.");
            // The only permitted change for relative actors is the shared rotation and a translation.
            if(!float.IsFinite(m.Translation.LengthSquared())||m.M14!=0||m.M24!=0||m.M34!=0||m.M44!=1||
                m with{Translation=layout.Address.Translation}!=layout.Address||
                !(MathF.Abs(m.GetDeterminant()-1)<.00001f))
                throw new InvalidDataException("Invalid stored mesh placement.");
            foreach(var primitive in slot.Pose.Primitives.Values)
            {
                token.ThrowIfCancellationRequested();
                if(primitive.Topology!=PrimitiveTopology.Triangles||primitive.Positions.Count==0||
                    primitive.Normals?.Count!=primitive.Positions.Count||primitive.Indices.Count==0||primitive.Indices.Count%3!=0||
                    primitive.Submeshes.Count>1||primitive.Submeshes.Count==1&&
                    (primitive.Submeshes[0].FirstIndex!=0||primitive.Submeshes[0].IndexCount!=primitive.Indices.Count))
                    throw new InvalidDataException("The shared view requires complete triangle meshes with normals.");
                vertices+=primitive.Positions.Count;indices+=primitive.Indices.Count;
            }
        }
        if(vertices>350000||indices>2100000)throw new InvalidDataException("Shared mesh size limit reached. Use the rig view.");
        return (vertices,indices);
    }

    private static Model3DGroup Build(CinematicRigLayout layout,IReadOnlyList<Slot?> slots,CancellationToken token)
    {
        var group=new Model3DGroup();
        for(int i=0;i<slots.Count;i++)
        {
            var primitives=slots[i]!.Pose.Primitives.Values;
            int count=primitives.Sum(p=>p.Positions.Count);
            var positions=new Point3DCollection(count);
            var normals=new Vector3DCollection(count);
            var triangles=new Int32Collection(primitives.Sum(p=>p.Indices.Count));
            foreach(var primitive in primitives)
            {
                int first=positions.Count;
                for(int j=0;j<primitive.Positions.Count;j++)
                {
                    if((j&1023)==0)token.ThrowIfCancellationRequested();
                    var p=primitive.Positions[j];var n=primitive.Normals![j];
                    if(!float.IsFinite(p.LengthSquared())||!float.IsFinite(n.LengthSquared())||n.LengthSquared()<1e-12f)
                        throw new InvalidDataException("Invalid shared mesh vertex or normal.");
                    n=Vector3.Normalize(n);
                    positions.Add(new(p.X,p.Y,p.Z));normals.Add(new(n.X,n.Y,n.Z));
                }
                for(int j=0;j<primitive.Indices.Count;j++)
                {
                    if((j&2047)==0)token.ThrowIfCancellationRequested();
                    uint index=primitive.Indices[j];
                    if(index>=primitive.Positions.Count)throw new InvalidDataException("Invalid shared triangle index.");
                    triangles.Add(first+(int)index);
                }
            }
            var geometry=new MeshGeometry3D{Positions=positions,Normals=normals,TriangleIndices=triangles};
            // Skinning already includes the root. Apply only the measured height correction and address.
            var m=layout.Poses[i].Placement!.FromOwnerSpace;
            var transform=new MatrixTransform3D(new Matrix3D(m.M11,m.M12,m.M13,m.M14,m.M21,m.M22,m.M23,m.M24,
                m.M31,m.M32,m.M33,m.M34,m.M41,m.M42,m.M43,m.M44));
            var material=new DiffuseMaterial(CinematicRigCanvas.ActorBrush(i));
            group.Children.Add(new GeometryModel3D(geometry,material){Transform=transform,BackMaterial=material});
        }
        token.ThrowIfCancellationRequested();
        group.Freeze();
        return group;
    }

    public void Dispose()
    {
        models=null;
        Interlocked.Exchange(ref graphics,null)?.Dispose();
        Interlocked.Exchange(ref memory,null)?.Dispose();
    }
}

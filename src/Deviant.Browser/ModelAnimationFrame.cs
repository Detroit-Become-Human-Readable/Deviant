using System.Numerics;
using Deviant.Assets;
using Deviant.Export.Models;

namespace Deviant.Browser;

/// <summary>Owns one skinned preview frame in the selected mesh's source coordinates.</summary>
public sealed class ModelAnimationFrame : IDisposable
{
    private IDisposable? memory;
    private IReadOnlyDictionary<string, MeshPrimitive>? primitives;
    private ModelAnimationFrame(SourceRevision revision, Dictionary<string, MeshPrimitive> primitives, IDisposable memory)
    { Revision = revision; this.primitives = primitives; this.memory = memory; }
    public SourceRevision Revision { get; }
    public ResourceIdentity? StoredRootMotionSource { get; private set; }
    public string? StoredRootMotionRefusal { get; private set; }
    public IReadOnlyDictionary<string, MeshPrimitive> Primitives => primitives ?? throw new ObjectDisposedException(nameof(ModelAnimationFrame));
    public void Dispose() { primitives = null; Interlocked.Exchange(ref memory, null)?.Dispose(); }

    public static ModelAnimationFrame Create(GeometryAsset geometry, FbxSkeletonExportInput skeleton,
        NativeAnimationRigBinding binding, IReadOnlyDictionary<int, string> jointKeysBySourceOrdinal,
        float seconds, bool inPlace, AssetMemoryBudget budget, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(geometry); ArgumentNullException.ThrowIfNull(skeleton);
        ArgumentNullException.ThrowIfNull(binding); ArgumentNullException.ThrowIfNull(jointKeysBySourceOrdinal);
        ArgumentNullException.ThrowIfNull(budget); token.ThrowIfCancellationRequested();
        if (!float.IsFinite(seconds) || skeleton.Identity != binding.SkeletonIdentity || skeleton.Revision != binding.Revision ||
            skeleton.Joints.Count != binding.Joints.Count || jointKeysBySourceOrdinal.Count != binding.Joints.Count)
            throw new InvalidDataException("AnimationFrameSourceMismatch");
        return CreateCore(geometry,skeleton,binding,jointKeysBySourceOrdinal,()=>binding.GlobalPose(seconds,inPlace,token),budget,token);
    }
    // An isolated actor must move as a whole. An unsupported owner must never invalidate
    // the underlying pose or turn into a remembered refusal of the overlap itself.
    private static ModelAnimationFrame WithStoredRoot(GeometryAsset geometry, FbxSkeletonExportInput skeleton,
        ResourceIdentity? source, Func<Matrix4x4> sample, Func<Matrix4x4?, ModelAnimationFrame> create, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source is null) return InPlace("No verified root track.");
        // CreateCore also checks the exact key join, influence rows and weights before publication.
        if (skeleton.Skins.Count != geometry.Primitives.Count)
            return InPlace("Some mesh parts lack skinning.");
        try
        {
            var m = sample();
            if (m.M14 == 0 && m.M24 == 0 && m.M34 == 0 && m.M44 == 1 &&
                Finite(new(m.M11,m.M12,m.M13)) && Finite(new(m.M21,m.M22,m.M23)) &&
                Finite(new(m.M31,m.M32,m.M33)) && Finite(m.Translation))
            {
                var moved = create(m);
                moved.StoredRootMotionSource = source;
                return moved;
            }
        }
        catch (InvalidDataException)
        {
            // Even finite owner components can overflow when composed. Retry the unchanged
            // pose once, letting any independent hierarchy or skin error propagate.
            return InPlace("Stored root motion could not be sampled safely.");
        }
        return InPlace("Stored root transform is invalid.");

        ModelAnimationFrame InPlace(string reason)
        {
            token.ThrowIfCancellationRequested();
            var frame = create(null);
            frame.StoredRootMotionRefusal = reason;
            return frame;
        }
    }

    internal static ModelAnimationFrame CreateIsolated(GeometryAsset geometry, FbxSkeletonExportInput skeleton,
        NativeAnimationRigBinding binding, IReadOnlyDictionary<int,string> keys, float seconds, bool hasOwnerTrack,
        AssetMemoryBudget budget, CancellationToken token, bool inPlace = true)
    {
        if (inPlace) return Create(geometry,skeleton,binding,keys,seconds,true,budget,token);
        return WithStoredRoot(geometry,skeleton,hasOwnerTrack ? binding.ClipIdentity : null,
            () => binding.RootLocalAt(seconds),
            owner => Create(geometry,skeleton,binding,keys,seconds,owner is null,budget,token),token);
    }

    internal static ModelAnimationFrame CreateExperimental(GeometryAsset geometry,FbxSkeletonExportInput skeleton,NativeAnimationRigBinding binding,
        IReadOnlyDictionary<int,string> keys,NativeAnimationRigBinding.ExperimentalReferenceOverlay overlay,AssetMemoryBudget budget,CancellationToken token,
        bool inPlace=true)
    {
        token.ThrowIfCancellationRequested();
        if(overlay.Revision!=binding.Revision||overlay.SkeletonIdentity!=binding.SkeletonIdentity||skeleton.Identity!=binding.SkeletonIdentity||skeleton.Revision!=binding.Revision||skeleton.Joints.Count!=binding.Joints.Count||keys.Count!=binding.Joints.Count||overlay.LocalMatrices.Count!=binding.Joints.Count)
            throw new InvalidDataException("ExperimentalFrameSourceMismatch");
        if(inPlace)return Compose(null);
        var source=overlay.OwnerSource;
        if(source?.IndexContentId!=binding.Revision.IndexContentId||overlay.Sources.Count(s=>s.ClipIdentity==source)!=1)source=null;
        return WithStoredRoot(geometry,skeleton,source,()=>overlay.OwnerLocal,Compose,token);

        ModelAnimationFrame Compose(Matrix4x4? owner)=>CreateCore(geometry,skeleton,binding,keys,()=>{
            var globals=new Matrix4x4[binding.Joints.Count];var state=new byte[globals.Length];var path=new Stack<int>();
            for(int i=0;i<globals.Length;i++){
                token.ThrowIfCancellationRequested();int current=i;
                while(current>=0){if((uint)current>=globals.Length||state[current]==1)throw new InvalidDataException("ExperimentalFrameHierarchyMismatch");if(state[current]==2)break;
                    var node=binding.Joints[current];if(node.NodeOrdinal!=current)throw new InvalidDataException("ExperimentalFrameOrdinalMismatch");state[current]=1;path.Push(current);current=node.ParentOrdinal??-1;}
                while(path.TryPop(out current)){var parent=binding.Joints[current].ParentOrdinal;globals[current]=overlay.LocalMatrices[current]*(parent is int ordinal?globals[ordinal]:owner??Matrix4x4.Identity);state[current]=2;}
            }
            return globals;
        },budget,token);
    }
    private static ModelAnimationFrame CreateCore(GeometryAsset geometry,FbxSkeletonExportInput skeleton,NativeAnimationRigBinding binding,
        IReadOnlyDictionary<int,string> jointKeysBySourceOrdinal,Func<Matrix4x4[]> getGlobal,AssetMemoryBudget budget,CancellationToken token)
    {
        long vertices = geometry.Primitives.Sum(primitive => (long)primitive.Positions.Count);
        if (vertices is < 1 or > 8_000_000 || geometry.Primitives.Count > 8192)
            throw new InvalidDataException("AnimationFrameVertexLimit");
        var memory = budget.Reserve(checked(vertices * 48 + skeleton.Joints.Count * 512L + geometry.Primitives.Count * 2048L + 8192), "animation preview frame");
        try
        {
            var joints = skeleton.Joints.Select((joint, ordinal) => (joint, ordinal)).ToDictionary(pair => pair.joint.Key, StringComparer.Ordinal);
            var global = getGlobal();
            var jointWorlds = new Matrix4x4[joints.Count]; var assigned = new bool[joints.Count];
            foreach (var node in binding.Joints)
            {
                token.ThrowIfCancellationRequested();
                if (!jointKeysBySourceOrdinal.TryGetValue(node.NodeOrdinal, out var key) || !joints.TryGetValue(key, out var target) || assigned[target.ordinal] ||
                    (node.ParentOrdinal is { } parent ? !jointKeysBySourceOrdinal.TryGetValue(parent, out var parentKey) || target.joint.ParentKey != parentKey : target.joint.ParentKey is not null))
                    throw new InvalidDataException("AnimationFrameHierarchyMismatch");
                jointWorlds[target.ordinal] = global[node.NodeOrdinal]; assigned[target.ordinal] = true;
            }
            var inverseBind = new Matrix4x4[joints.Count];
            foreach (var pair in joints.Values)
                if (!Matrix4x4.Invert(Matrix(pair.joint.BindWorld), out inverseBind[pair.ordinal]))
                    throw new InvalidDataException("AnimationFrameBindSingular");
            var skins = skeleton.Skins.ToDictionary(skin => skin.PrimitiveKey, StringComparer.Ordinal);
            var result = new Dictionary<string, MeshPrimitive>(StringComparer.Ordinal);
            foreach (var primitive in geometry.Primitives)
            {
                token.ThrowIfCancellationRequested();
                if (!skins.TryGetValue(primitive.Key, out var skin)) { result.Add(primitive.Key, primitive); continue; }
                if (skin.VertexInfluences.Count != primitive.Positions.Count || primitive.Normals?.Count != primitive.Positions.Count ||
                    primitive.Tangents is not null && primitive.Tangents.Count != primitive.Positions.Count)
                    throw new InvalidDataException("AnimationFrameSkinMismatch");
                var meshBind = Matrix(skin.MeshBindWorld);
                var palette = inverseBind.Select((offset, joint) => meshBind * offset * jointWorlds[joint]).ToArray();
                var positions = new Vector3[primitive.Positions.Count]; var normals = new Vector3[positions.Length];
                var tangents = primitive.Tangents is null ? null : new Vector4[positions.Length];
                var minimum = new Vector3(float.PositiveInfinity); var maximum = new Vector3(float.NegativeInfinity);
                for (int vertex = 0; vertex < positions.Length; vertex++)
                {
                    if ((vertex & 511) == 0) token.ThrowIfCancellationRequested();
                    Vector3 position = default, normal = default, tangent = default; double total = 0;
                    var influences = skin.VertexInfluences[vertex];
                    int influenceCount = influences.Count;
                    if (influenceCount is < 1 or > 8) throw new InvalidDataException("AnimationFrameInfluenceLimit");
                    var sourcePosition = primitive.Positions[vertex];
                    var sourceNormal = primitive.Normals![vertex];
                    var sourceTangent = primitive.Tangents?[vertex];
                    for (int i = 0; i < influenceCount; i++)
                    {
                        var influence = influences[i];
                        if ((uint)influence.JointOrdinal >= palette.Length || !double.IsFinite(influence.Weight) || influence.Weight < 0)
                            throw new InvalidDataException("AnimationFrameInfluenceInvalid");
                        var transform = palette[influence.JointOrdinal]; float weight = (float)influence.Weight;
                        position += Vector3.Transform(sourcePosition, transform) * weight;
                        normal += Vector3.TransformNormal(sourceNormal, transform) * weight;
                        if (sourceTangent is { } t)
                            tangent += Vector3.TransformNormal(new(t.X, t.Y, t.Z), transform) * weight;
                        total += influence.Weight;
                    }
                    if (!double.IsFinite(total) || total <= 0 || !Finite(position) || !Finite(normal) || normal.LengthSquared() < 1e-12f)
                        throw new InvalidDataException($"AnimationFrameNonfinite: primitive={primitive.Key}; vertex={vertex}; weight={total}; position={position}; normal={normal}; sourceNormal={sourceNormal}");
                    // As with FBX cluster export and the native weighted skin kernels, normalize positive finite stored weights; source quantization need not sum to exactly one.
                    position /= (float)total;
                    if (!Finite(position)) throw new InvalidDataException("AnimationFrameWeightNormalizationInvalid");
                    positions[vertex] = position; normals[vertex] = Vector3.Normalize(normal);
                    if (tangents is not null)
                    {
                        if (!Finite(tangent) || tangent.LengthSquared() < 1e-12f) throw new InvalidDataException("AnimationFrameTangentInvalid");
                        tangents[vertex] = new(Vector3.Normalize(tangent), sourceTangent!.Value.W);
                    }
                    minimum = Vector3.Min(minimum, position); maximum = Vector3.Max(maximum, position);
                }
                result.Add(primitive.Key, primitive with { Positions = positions, Normals = normals, Tangents = tangents, Bounds = new(minimum, maximum) });
            }
            if (skins.Keys.Any(key => !result.ContainsKey(key))) throw new InvalidDataException("AnimationFramePrimitiveMismatch");
            token.ThrowIfCancellationRequested(); return new(binding.Revision, result, memory);
        }
        catch { memory.Dispose(); throw; }
    }

    private static bool Finite(Vector3 value) => float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
    private static Matrix4x4 Matrix(FbxBindMatrix matrix)
    {
        if (matrix.Elements.Count != 16 || matrix.Elements.Any(value => !double.IsFinite(value) || !float.IsFinite((float)value)))
            throw new InvalidDataException("AnimationFrameBindInvalid");
        var a = matrix.Elements;
        if (Math.Abs(a[3]) > 1e-7 || Math.Abs(a[7]) > 1e-7 || Math.Abs(a[11]) > 1e-7 || Math.Abs(a[15] - 1) > 1e-7)
            throw new InvalidDataException("AnimationFrameBindInvalid");
        return new((float)a[0],(float)a[1],(float)a[2],(float)a[3],(float)a[4],(float)a[5],(float)a[6],(float)a[7],
            (float)a[8],(float)a[9],(float)a[10],(float)a[11],(float)a[12],(float)a[13],(float)a[14],(float)a[15]);
    }
}

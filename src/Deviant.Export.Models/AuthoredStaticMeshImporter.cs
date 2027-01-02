using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Assets;
using Deviant.Formats.Models;
using SharpGLTF.Schema2;
using SharpGLTF.Validation;

namespace Deviant.Export.Models;

/// <summary>Detached authored geometry, not a native catalog, allocation, collision or asset-loader receipt.</summary>
public sealed class AuthoredStaticMeshImport : IDisposable
{
    private IDisposable? reservation;
    internal AuthoredStaticMeshImport(GeometryAsset geometry,string sha,byte[] sourceJson,
        IReadOnlyList<string> warnings,IDisposable reservation)
    {Geometry=geometry;SourceSha256=sha;SourceJson=sourceJson;Warnings=warnings;this.reservation=reservation;}
    public GeometryAsset Geometry {get;}
    public string SourceSha256 {get;}
    public ReadOnlyMemory<byte> SourceJson {get;}
    public IReadOnlyList<string> Warnings {get;}
    public string NativeWrite=>"Unsupported";
    public void Dispose()=>Interlocked.Exchange(ref reservation,null)?.Dispose();
}

/// <summary>First import boundary for self-contained, static, triangle GLB geometry.
/// External buffers/images, skins, animation and extensions that alter geometry are not accepted.
/// A FBX authoring adapter may convert through a trusted local tool, not through native game files.</summary>
public static class AuthoredStaticMeshImporter
{
    public const int MaximumInputBytes=16<<20;
    private const int MaximumJsonBytes=1<<20, MaximumVertices=1_000_000, MaximumIndices=3_000_000;
    private const int MaximumNodes=2048, MaximumMeshes=1024, MaximumPrimitives=2048, MaximumAccessors=8192;
    public static AuthoredStaticMeshImport ReadGlb(ReadOnlyMemory<byte> input,FbxExportMemoryReservation reserve,
        CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(reserve);token.ThrowIfCancellationRequested();
        if(input.Length is <28 or >MaximumInputBytes)throw Invalid("Authored GLB input size.");
        var reservation=reserve(192L<<20,"authored static geometry");
        try
        {
            byte[] snapshot=input.ToArray();
            var json=Preflight(snapshot,token);
            string sha=Convert.ToHexStringLower(SHA256.HashData(snapshot));
            token.ThrowIfCancellationRequested();
            ModelRoot model;
            try{using var file=new MemoryStream(snapshot,writable:false);model=ModelRoot.ReadGLB(file,new ReadSettings{Validation=ValidationMode.Strict});}
            catch(Exception e) when(e is not OperationCanceledException and not OutOfMemoryException and not StackOverflowException)
            {throw new InvalidDataException("Malformed or unsupported authored GLB.",e);}
            token.ThrowIfCancellationRequested();
            if(model.LogicalScenes.Count!=1 || model.LogicalNodes.Count is <1 or >MaximumNodes ||
                model.LogicalMeshes.Count is <1 or >MaximumMeshes || model.LogicalSkins.Count!=0 ||
                model.LogicalAnimations.Count!=0 || model.LogicalImages.Count!=0)
                throw Invalid("Unsupported authored scene, animation, skin or image layout.");
            var source=new ResourceIdentity(sha,0);
            var keys=new Dictionary<int,string[]>();
            var primitives=new List<Deviant.Assets.MeshPrimitive>();
            var warnings=new List<string>();
            var fields=new Dictionary<string,string>(StringComparer.Ordinal)
            {
                ["ImportProfile"]="AuthoredStaticGlb1",["SourceSha256"]=sha,
                ["MaterialBinding"]="Authored references only; no native material or texture binding.",
                ["NativeAllocation"]="Unverified"
            };
            long vertices=0,indices=0;
            foreach(var mesh in model.LogicalMeshes)
            {
                token.ThrowIfCancellationRequested();
                var meshKeys=new List<string>();
                foreach(var p in mesh.Primitives)
                {
                    token.ThrowIfCancellationRequested();
                    if(p.DrawPrimitiveType!=PrimitiveType.TRIANGLES || p.MorphTargetsCount!=0 || primitives.Count>=MaximumPrimitives)
                        throw Invalid("Only non-morphed triangle lists are supported.");
                    string key=$"authored/mesh/{mesh.LogicalIndex}/primitive/{p.LogicalIndex}";
                    var attrs=p.VertexAccessors;
                    if(attrs.Count>16 || !attrs.TryGetValue("POSITION",out var position) ||
                        position.Dimensions!=DimensionType.VEC3 || position.Encoding!=EncodingType.FLOAT || position.Normalized)
                        throw Invalid("Authored positions require float VEC3.");
                    int count=position.Count;
                    if(count<1 || (vertices+=count)>MaximumVertices)throw Invalid("Authored vertex cap.");
                    var indexAccessor=p.IndexAccessor;
                    int indexCount=indexAccessor?.Count??count;
                    if(indexCount<3 || indexCount%3!=0 || (indices+=indexCount)>MaximumIndices)
                        throw Invalid("Authored index count or cap.");
                    if(indexAccessor is not null && (indexAccessor.Dimensions!=DimensionType.SCALAR || indexAccessor.Normalized ||
                        indexAccessor.Encoding is not (EncodingType.UNSIGNED_BYTE or EncodingType.UNSIGNED_SHORT or EncodingType.UNSIGNED_INT)))
                        throw Invalid("Invalid authored index encoding.");
                    var pos=Copy(position.AsVector3Array(),count,v=>Finite(v),token);
                    uint[] ix=indexAccessor is null?Enumerable.Range(0,count).Select(i=>(uint)i).ToArray():
                        Copy(indexAccessor.AsIndicesArray(),indexCount,v=>v<(uint)count,token);
                    if(ix.Any(i=>i>=count))throw Invalid("Authored index outside vertex range.");
                    Vector3 min=pos[0],max=pos[0];
                    foreach(var v in pos){min=Vector3.Min(min,v);max=Vector3.Max(max,v);}
                    Vector3[]? normals=null;Vector4[]? tangents=null,colors=null;
                    List<IReadOnlyList<Vector2>> uvs=[];
                    if(attrs.TryGetValue("NORMAL",out var normal))
                    {FloatAttribute(normal,DimensionType.VEC3,count);normals=Copy(normal.AsVector3Array(),count,Finite,token);}
                    if(attrs.TryGetValue("TANGENT",out var tangent))
                    {FloatAttribute(tangent,DimensionType.VEC4,count);tangents=Copy(tangent.AsVector4Array(),count,Finite,token);}
                    for(int i=0;i<4;i++)
                    {
                        if(!attrs.TryGetValue("TEXCOORD_"+i,out var uv))continue;
                        if(uvs.Count!=i)throw Invalid("Sparse authored UV set indices.");
                        FloatAttribute(uv,DimensionType.VEC2,count);uvs.Add(Copy(uv.AsVector2Array(),count,Finite,token));
                    }
                    if(attrs.TryGetValue("COLOR_0",out var color))
                    {
                        if(color.Count!=count || color.IsSparse ||
                            (color.Encoding!=EncodingType.FLOAT && (!color.Normalized ||
                                color.Encoding is not (EncodingType.UNSIGNED_BYTE or EncodingType.UNSIGNED_SHORT))))
                            throw Invalid("Unsupported authored vertex color encoding.");
                        colors=color.Dimensions switch
                        {
                            DimensionType.VEC3=>Copy(color.AsVector3Array(),count,Finite,token).Select(c=>new Vector4(c,1)).ToArray(),
                            DimensionType.VEC4=>Copy(color.AsVector4Array(),count,Finite,token),
                            _=>throw Invalid("Unsupported authored color dimensions.")
                        };
                    }
                    foreach(string attr in attrs.Keys)
                    {
                        if(attr is "POSITION" or "NORMAL" or "TANGENT" or "COLOR_0" or "TEXCOORD_0" or "TEXCOORD_1" or "TEXCOORD_2" or "TEXCOORD_3")continue;
                        if(attr.StartsWith('_')){warnings.Add($"Optional authored attribute {attr} remains in the original source; not projected into static geometry.");continue;}
                        throw Invalid("Unsupported required vertex attribute: "+attr);
                    }
                    IReadOnlyList<ResourceReference> materials=p.Material is { } material
                        ? [new(IdentifierNamespace.Native,$"authored-material/{material.LogicalIndex}",source)] : [];
                    if(p.Material is {} mat && mat.Name is { } label)fields[$"authored-material/{mat.LogicalIndex}"]=label;
                    primitives.Add(new(key,PrimitiveTopology.Triangles,pos,ix,indexAccessor?.Encoding==EncodingType.UNSIGNED_INT||ix.Any(i=>i>ushort.MaxValue)?IndexElementFormat.UInt32:IndexElementFormat.UInt16,
                        [new(key+"/submesh",0,ix.Length,materials)],normals,tangents,uvs.Count==0?null:uvs,
                        new(min,max),Colors:colors));
                    meshKeys.Add(key);
                }
                if(meshKeys.Count==0)throw Invalid("Empty authored mesh.");
                keys.Add(mesh.LogicalIndex,meshKeys.ToArray());
            }
            var nodes=new List<GeometryNode>();
            foreach(var node in model.LogicalNodes)
            {
                token.ThrowIfCancellationRequested();
                if(node.Skin!=null || node.IsSkinJoint || node.IsTransformAnimated)throw Invalid("Unsupported authored animated/skin node.");
                var local=node.LocalMatrix;
                if(!Affine(local))throw Invalid("Nonfinite, singular or nonaffine authored local transform.");
                var world=node.WorldMatrix;
                if(!Affine(local)||!Affine(world))throw Invalid("Nonfinite, singular or nonaffine authored node transform.");
                var transform=new SourceTransform(Matrix(local),MatrixLayout.RowMajor,VectorMultiplicationSide.Row);
                string key=$"authored/node/{node.LogicalIndex}";
                nodes.Add(new(key,node.VisualParent is {} parent?$"authored/node/{parent.LogicalIndex}":null,
                    new(IdentifierNamespace.Native,key,source),node.Mesh is {} nm?keys[nm.LogicalIndex]:[],
                    transform,node.Name is {Length:>0} name?[new(name,NameOrigin.Stored,"authored GLB node")]:[]));
            }
            if(model.LogicalMeshes.Any(m=>!model.LogicalNodes.Any(n=>n.Mesh==m)))
                warnings.Add("Uninstanced authored mesh definitions are retained without invented placement.");
            if(model.LogicalMaterials.Count>0)warnings.Add("Authored material identities are retained; native shaders and textures are not created.");
            var coordinates=new CoordinateProfile("authored-gltf","2.0",
                new(CoordinateAxis.PositiveX,CoordinateAxis.PositiveY,CoordinateAxis.PositiveZ),CoordinateHandedness.Right,
                1,MatrixLayout.RowMajor,VectorMultiplicationSide.Row,QuaternionComponentOrder.Xyzw,
                new(true,"glTF 2.0","Right-handed, metres, Y-up; numeric coordinates retained in the authored basis."));
            var geometry=new GeometryAsset(coordinates,nodes.AsReadOnly(),primitives.AsReadOnly(),fields);
            if(!GeometryValidator.Validate(geometry,token).IsValid)throw Invalid("Authored geometry validation failed.");
            token.ThrowIfCancellationRequested();
            return new(geometry,sha,json,warnings.AsReadOnly(),reservation);
        }
        catch(Exception e) when(e is ArgumentException or InvalidOperationException or OverflowException or IndexOutOfRangeException)
        {reservation.Dispose();throw new InvalidDataException("Unsupported or malformed authored geometry.",e);}
        catch{reservation.Dispose();throw;}
    }

    private static byte[] Preflight(byte[] raw,CancellationToken token)
    {
        uint U(int at)=>BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(at,4));
        if(!raw.AsSpan(0,4).SequenceEqual("glTF"u8)||U(4)!=2||U(8)!=raw.Length)throw Invalid("Invalid sealed GLB header.");
        uint jsonLength=U(12);
        if(jsonLength is <2 or >MaximumJsonBytes || (jsonLength&3)!=0 || jsonLength>raw.Length-28 ||
            !raw.AsSpan(16,4).SequenceEqual("JSON"u8))throw Invalid("Invalid sealed GLB JSON chunk.");
        int start=checked(20+(int)jsonLength);
        uint binaryLength=U(start);
        if(!raw.AsSpan(start+4,4).SequenceEqual("BIN\0"u8)||binaryLength!=raw.Length-start-8||(binaryLength&3)!=0)
            throw Invalid("Expected exactly one bounded embedded BIN chunk.");
        byte[] json=raw.AsSpan(20,(int)jsonLength).ToArray();
        try
        {
            using var doc=JsonDocument.Parse(json,new JsonDocumentOptions{MaxDepth=64});
            var root=doc.RootElement;
            CheckNames(root,token);
            if(root.ValueKind!=JsonValueKind.Object || !root.TryGetProperty("asset",out var asset) ||
                asset.GetProperty("version").GetString()!="2.0")throw Invalid("Expected glTF 2.0 asset.");
            var buffers=Array(root,"buffers",1,true);
            var buf=buffers[0];NoGeometryExtension(buf);uint stored=buf.GetProperty("byteLength").GetUInt32();
            if(buf.TryGetProperty("uri",out _)||stored>binaryLength||binaryLength-stored>3 ||
                raw.AsSpan(start+8+(int)stored,(int)(binaryLength-stored)).IndexOfAnyExcept((byte)0)>=0)
                throw Invalid("External or invalid embedded buffer.");
            if(Array(root,"images",0).Length!=0||Array(root,"textures",0).Length!=0||
                Array(root,"skins",0).Length!=0||Array(root,"animations",0).Length!=0||
                Array(root,"extensionsRequired",0).Length!=0||Array(root,"cameras",0).Length!=0)
                throw Invalid("This static import profile excludes images, required extensions, animation, skins and cameras.");
            _=Array(root,"materials",2048);_=Array(root,"extensionsUsed",64);
            var views=Array(root,"bufferViews",MaximumAccessors,true);
            foreach(var v in views)
            {
                NoGeometryExtension(v);
                if(v.GetProperty("buffer").GetInt32()!=0)throw Invalid("Foreign buffer view.");
                long offset=v.TryGetProperty("byteOffset",out var o)?o.GetInt64():0;
                long size=v.GetProperty("byteLength").GetInt64();
                if(offset<0||size<1||offset>stored-size)throw Invalid("Buffer view outside embedded payload.");
            }
            var accessors=Array(root,"accessors",MaximumAccessors,true);
            long elements=0;
            foreach(var accessor in accessors)
            {
                NoGeometryExtension(accessor);
                if(accessor.TryGetProperty("sparse",out _))throw Invalid("Sparse authored accessors unsupported.");
                int count=accessor.GetProperty("count").GetInt32();
                int view=accessor.GetProperty("bufferView").GetInt32();
                if(count<1||count>MaximumIndices||(elements+=count)>8_000_000||view<0||view>=views.Length)
                    throw Invalid("Accessor extent or count cap.");
            }
            var meshes=Array(root,"meshes",MaximumMeshes,true);
            int primitiveCount=0;
            foreach(var mesh in meshes)
            {
                NoGeometryExtension(mesh);
                if(mesh.TryGetProperty("weights",out _))throw Invalid("Authored mesh morph weights unsupported.");
                foreach(var primitive in Array(mesh,"primitives",MaximumPrimitives,true))
                {
                    NoGeometryExtension(primitive);
                    if(++primitiveCount>MaximumPrimitives || primitive.TryGetProperty("targets",out _) ||
                        (primitive.TryGetProperty("mode",out var mode)&&mode.GetInt32()!=4))
                        throw Invalid("Unsupported primitive topology or morph.");
                    var attrs=primitive.GetProperty("attributes");
                    if(attrs.ValueKind!=JsonValueKind.Object||attrs.EnumerateObject().Count()>16)
                        throw Invalid("Attribute cap.");
                    foreach(var attr in attrs.EnumerateObject())if((uint)attr.Value.GetInt32()>=accessors.Length)
                        throw Invalid("Foreign vertex accessor.");
                    if(primitive.TryGetProperty("indices",out var ix)&&(uint)ix.GetInt32()>=accessors.Length)
                        throw Invalid("Foreign index accessor.");
                }
            }
            var nodes=Array(root,"nodes",MaximumNodes,true);
            var children=new int[nodes.Length][];var parents=new int[nodes.Length];System.Array.Fill(parents,-1);
            for(int i=0;i<nodes.Length;i++)
            {
                token.ThrowIfCancellationRequested();var node=nodes[i];NoGeometryExtension(node);
                if(node.TryGetProperty("skin",out _)||node.TryGetProperty("weights",out _)||
                    node.TryGetProperty("camera",out _))throw Invalid("Unsupported authored node data.");
                if(node.TryGetProperty("mesh",out var m)&&(uint)m.GetInt32()>=meshes.Length)throw Invalid("Foreign mesh node.");
                children[i]=Array(node,"children",MaximumNodes).Select(n=>n.GetInt32()).ToArray();
                foreach(int child in children[i])
                {
                    if((uint)child>=nodes.Length||parents[child]!=-1)throw Invalid("Duplicate or foreign node parent.");
                    parents[child]=i;
                }
            }
            var scene=Array(root,"scenes",1,true)[0];
            if(root.TryGetProperty("scene",out var index)&&index.GetInt32()!=0)throw Invalid("Foreign authored scene.");
            bool[] visited=new bool[nodes.Length];
            void Walk(int i,int depth)
            {
                token.ThrowIfCancellationRequested();
                if((uint)i>=nodes.Length||visited[i]||depth>64)throw Invalid("Cyclic, duplicate or deep authored scene hierarchy.");
                visited[i]=true;foreach(int child in children[i])Walk(child,depth+1);
            }
            foreach(var r in Array(scene,"nodes",MaximumNodes,true))
            {int i=r.GetInt32();if((uint)i>=nodes.Length||parents[i]!=-1)throw Invalid("Invalid authored scene root.");Walk(i,0);}
            if(visited.Any(v=>!v))throw Invalid("Unplaced or cyclic authored scene nodes.");
            return json;
        }
        catch(Exception e) when(e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        {throw new InvalidDataException("Malformed authored GLB JSON.",e);}
    }

    private static JsonElement[] Array(JsonElement owner,string name,int cap,bool required=false)
    {
        if(!owner.TryGetProperty(name,out var a))
        {if(required)throw Invalid("Missing authored "+name+".");return [];}
        if(a.ValueKind!=JsonValueKind.Array||a.GetArrayLength()>cap||(required&&a.GetArrayLength()==0))
            throw Invalid("Authored "+name+" count or type unsupported.");
        return a.EnumerateArray().ToArray();
    }
    private static void NoGeometryExtension(JsonElement n)
    {if(n.TryGetProperty("extensions",out var e)&&(e.ValueKind!=JsonValueKind.Object||e.EnumerateObject().Any()))
        throw Invalid("Unqualified geometry-affecting extension.");}
    private static void CheckNames(JsonElement n,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if(n.ValueKind==JsonValueKind.Object)
        {
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var property in n.EnumerateObject())
            {if(!names.Add(property.Name))throw Invalid("Duplicate authored JSON field.");CheckNames(property.Value,token);}
        }
        else if(n.ValueKind==JsonValueKind.Array)foreach(var item in n.EnumerateArray())CheckNames(item,token);
    }
    private static void FloatAttribute(Accessor a,DimensionType dimension,int count)
    {if(a.Count!=count||a.Dimensions!=dimension||a.Encoding!=EncodingType.FLOAT||a.Normalized||a.IsSparse)
        throw Invalid("Unsupported authored vertex attribute format.");}
    private static T[] Copy<T>(IEnumerable<T> source,int count,Func<T,bool> valid,CancellationToken token)
    {
        var result=new T[count];int i=0;
        foreach(var v in source)
        {if((i&4095)==0)token.ThrowIfCancellationRequested();if(i>=count||!valid(v))throw Invalid("Invalid authored attribute data.");result[i++]=v;}
        if(i!=count)throw Invalid("Truncated authored attribute.");return result;
    }
    private static bool Finite(Vector2 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y);
    private static bool Finite(Vector3 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y)&&float.IsFinite(v.Z);
    private static bool Finite(Vector4 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y)&&float.IsFinite(v.Z)&&float.IsFinite(v.W);
    private static float[] Matrix(Matrix4x4 m)=>[m.M11,m.M12,m.M13,m.M14,m.M21,m.M22,m.M23,m.M24,m.M31,m.M32,m.M33,m.M34,m.M41,m.M42,m.M43,m.M44];
    private static bool Affine(Matrix4x4 m)=>Matrix(m).All(float.IsFinite)&&m.M14==0&&m.M24==0&&m.M34==0&&m.M44==1&&
        float.IsFinite(m.GetDeterminant())&&m.GetDeterminant()!=0;
    private static InvalidDataException Invalid(string message)=>new(message);
}

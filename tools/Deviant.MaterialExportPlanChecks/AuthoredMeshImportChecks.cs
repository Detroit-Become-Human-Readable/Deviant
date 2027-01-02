using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Export.Models;

internal static class AuthoredMeshImportChecks
{
    private static void Need(bool value,string label){if(!value)throw new InvalidDataException(label);}
    private static void Reject<T>(Action action) where T:Exception
    {try{action();}catch(T){return;}throw new InvalidOperationException("Expected "+typeof(T).Name);}
    internal static void RunActual(string path)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        Need(file.Length>0 && file.Length<=16L<<20,"Authored input size cap.");
        var raw=new byte[checked((int)file.Length)];file.ReadExactly(raw);
        var budget=new AssetMemoryBudget(256L<<20);
        using(var imported=AuthoredStaticMeshImporter.ReadGlb(raw,budget.Reserve))
        {
            var geometry=imported.Geometry;
            Console.WriteLine($"AUTHORED {Path.GetFileName(path)} {raw.Length} bytes sha={imported.SourceSha256}, nodes={geometry.Nodes.Count}, meshes={geometry.Primitives.Count}, vertices={geometry.Primitives.Sum(p=>p.Positions.Count)}, triangles={geometry.Primitives.Sum(p=>p.Indices.Count)/3}, native={imported.NativeWrite}");
            foreach(var node in geometry.Nodes)Console.WriteLine($"NODE {node.Names?.FirstOrDefault()?.Text} primitives={node.PrimitiveKeys.Count} parent={node.ParentKey}");
            foreach(var mesh in geometry.Primitives)Console.WriteLine($"MESH {mesh.Positions.Count} verts {mesh.Indices.Count/3} tris bounds={mesh.Bounds?.Minimum}..{mesh.Bounds?.Maximum}");
            Need(geometry.Nodes.Count>0 && geometry.Primitives.Count>0 && imported.NativeWrite=="Unsupported","Authored geometry unavailable.");
            using(var gpu=DetachedAuthoredGpuEncoder.Encode(geometry,imported.SourceSha256,budget.Reserve))
            {
                Need(gpu.NativeWrite=="Unsupported" && gpu.Layouts.Count==geometry.Primitives.Count &&
                    gpu.Reconstructed.Primitives.Sum(p=>p.Indices.Count)==geometry.Primitives.Sum(p=>p.Indices.Count),
                    "Actual authored native GPU layout proof missing.");
                Console.WriteLine($"PASS DETACHED GPU {gpu.GpuBytes.Length} bytes, {gpu.Layouts.Sum(p=>p.VertexCount)} vertices, exact positions/indices; normal err={gpu.MaximumNormalComponentError:g6}, UV err={gpu.MaximumUvComponentError:g6}; not a native asset.");
            }
            if(Path.GetFileName(path)=="original-cube.glb")
            {
                using var split=DetachedAuthoredGpuEncoder.Encode(geometry,imported.SourceSha256,budget.Reserve,AuthoredGpuStreamProfile.ObservedRigidSplit);
                var layout=split.Layouts.Single();
                Need(layout.DescriptorWords.SequenceEqual(new uint[]{0x00020001,0x010D0002,0x04050000}) &&
                    layout.StreamStrides.SequenceEqual(new int[]{4,12,4,0})&&layout.StreamOffsets.SequenceEqual(new int[]{80,176,464,560})&&
                    split.Reconstructed.Primitives.Single().Positions.SequenceEqual(geometry.Primitives.Single().Positions),
                    "Original cube did not match independently observed stock rigid split descriptor shape.");
                Console.WriteLine($"PASS STOCK-SHAPED GPU {split.GpuBytes.Length} bytes, descriptors={string.Join(',',layout.DescriptorWords.Select(x=>x.ToString("X8")))}; separate UV/position/normal streams, no native load claim.");
            }
            if(Path.GetFileName(path)=="original-wedge.glb")
                Reject<InvalidDataException>(()=>{using var unsupported=DetachedAuthoredGpuEncoder.Encode(geometry,imported.SourceSha256,budget.Reserve,AuthoredGpuStreamProfile.ObservedRigidSplit);});
            if(Path.GetFileName(path)=="original-cube.glb")
                Need(geometry.Primitives.Sum(p=>p.Indices.Count)==36 && geometry.Primitives.Any(p=>p.Bounds is {Minimum:var min,Maximum:var max} && Vector3.Distance(min,new(-.5f))<1e-5f && Vector3.Distance(max,new(.5f))<1e-5f),"Original cube topology or bounds changed.");
            if(Path.GetFileName(path)=="original-wedge.glb")
                Need(geometry.Primitives.Sum(p=>p.Indices.Count)==24 && geometry.Nodes.Count>=1,"Original wedge topology changed.");
            if(Path.GetFileName(path) is "original-cube.glb" or "original-wedge.glb")
            {
                using var proof=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path)!,"receipt.json")));
                var fixture=proof.RootElement.GetProperty("fixtures").EnumerateArray().Single(e=>e.GetProperty("fixture").GetString()==Path.GetFileNameWithoutExtension(path));
                Need(fixture.GetProperty("glb_sha256").GetString()==imported.SourceSha256,"Fixture byte identity changed.");
                var original=fixture.GetProperty("before")[0].GetProperty("worldVertices").EnumerateArray().Select(v=>
                    new Vector3(v[0].GetSingle(),v[2].GetSingle(),-v[1].GetSingle())).ToArray();
                var placed=geometry.Nodes.Where(n=>n.PrimitiveKeys.Count>0).ToArray();
                Matrix4x4 World(GeometryNode n)
                {
                    var a=n.Transform!.Elements;
                    var local=new Matrix4x4(a[0],a[1],a[2],a[3],a[4],a[5],a[6],a[7],a[8],a[9],a[10],a[11],a[12],a[13],a[14],a[15]);
                    return n.ParentKey is {} parent?local*World(geometry.Nodes.Single(x=>x.Key==parent)):local;
                }
                var actual=placed.SelectMany(n=>n.PrimitiveKeys.SelectMany(key=>geometry.Primitives.Single(p=>p.Key==key).Positions.Select(v=>Vector3.Transform(v,World(n))))).ToArray();
                Need(actual.All(v=>original.Any(w=>Vector3.Distance(v,w)<2e-4f))&&original.All(v=>actual.Any(w=>Vector3.Distance(v,w)<2e-4f)),
                    "Imported authored vertices differ from independent original world positions.");
                Console.WriteLine($"PASS {original.Length} independent authored world vertices represented in {actual.Length} imported vertices.");
            }
        }
        Need(budget.UsedBytes==0,"Authored mesh import leaked memory.");
    }

    internal static void Run()
    {
        var budget=new AssetMemoryBudget(256L<<20);
        byte[] binary = new byte[44];
        float[] xyz=[-1,0,0, 2,0,0, 0,3,0];
        for(int i=0;i<xyz.Length;i++)BinaryPrimitives.WriteSingleLittleEndian(binary.AsSpan(i*4),xyz[i]);
        BinaryPrimitives.WriteUInt16LittleEndian(binary.AsSpan(36),0);
        BinaryPrimitives.WriteUInt16LittleEndian(binary.AsSpan(38),1);
        BinaryPrimitives.WriteUInt16LittleEndian(binary.AsSpan(40),2);
        var root=JsonNode.Parse("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":42}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":36,"target":34962},{"buffer":0,"byteOffset":36,"byteLength":6,"target":34963}],"accessors":[{"bufferView":0,"componentType":5126,"count":3,"type":"VEC3","min":[-1,0,0],"max":[2,3,0]},{"bufferView":1,"componentType":5123,"count":3,"type":"SCALAR"}],"meshes":[{"primitives":[{"attributes":{"POSITION":0},"indices":1}]}],"nodes":[{"name":"fixture parent","translation":[2,3,4],"children":[1]},{"name":"triangle","mesh":0,"translation":[0,1,0]}],"scenes":[{"nodes":[0]}],"scene":0}""")!.AsObject();
        byte[] Pack(JsonObject doc,byte[] body)
        {
            var json=Encoding.UTF8.GetBytes(doc.ToJsonString());int n=(json.Length+3)&~3;
            var glb=new byte[28+n+body.Length];"glTF"u8.CopyTo(glb);BinaryPrimitives.WriteUInt32LittleEndian(glb.AsSpan(4),2);
            BinaryPrimitives.WriteInt32LittleEndian(glb.AsSpan(8),glb.Length);BinaryPrimitives.WriteInt32LittleEndian(glb.AsSpan(12),n);
            "JSON"u8.CopyTo(glb.AsSpan(16));glb.AsSpan(20,n).Fill(32);json.CopyTo(glb,20);
            BinaryPrimitives.WriteInt32LittleEndian(glb.AsSpan(20+n),body.Length);"BIN\0"u8.CopyTo(glb.AsSpan(24+n));body.CopyTo(glb,28+n);
            return glb;
        }
        byte[] valid=Pack(root,binary);
        using(var input=AuthoredStaticMeshImporter.ReadGlb(valid,budget.Reserve))
        {
            var g=input.Geometry;
            Need(g.Coordinates.HasVerifiedBasis && g.Nodes.Count==2 && g.Primitives.Count==1 &&
                g.Primitives[0].Positions.SequenceEqual([new(-1,0,0),new(2,0,0),new(0,3,0)]) &&
                g.Primitives[0].Indices.SequenceEqual(new uint[]{0,1,2}) && g.Nodes[1].ParentKey==g.Nodes[0].Key &&
                g.Nodes[0].Transform!.Elements[12]==2 && g.Nodes[1].Transform!.Elements[13]==1 &&
                input.NativeWrite=="Unsupported","Static authored triangle/parent hierarchy not preserved.");
            var authored=g.Primitives[0] with
            {
                Normals=[Vector3.UnitZ,Vector3.UnitY,Vector3.UnitX],
                Tangents=[new(1,0,0,1),new(0,0,1,-1),new(0,1,0,1)],
                TextureCoordinates=[[new(.12345f,.2f),new(.4f,.3333f),new(.5f,1)]],
                Colors=[new(.2f,.4f,.7f,1),new(1,0,0,1),new(0,1,0,.5f)]
            };
            using(var gpu=DetachedAuthoredGpuEncoder.Encode(g with{Primitives=[authored]},input.SourceSha256,budget.Reserve))
            {
                Need(gpu.NativeWrite=="Unsupported" && gpu.GpuBytes.Length%16==0 &&
                    gpu.Reconstructed.Primitives[0].Positions.SequenceEqual(authored.Positions) &&
                    gpu.Reconstructed.Primitives[0].Indices.SequenceEqual(authored.Indices) &&
                    gpu.MaximumNormalComponentError<=1f/511 && gpu.MaximumUvComponentError<.001f &&
                    gpu.Reconstructed.Primitives[0].Tangents![1].W==-1 &&
                    gpu.Reconstructed.Primitives[0].Colors![2].W==128/255f && gpu.GroupBounds.Obb[0]==.5f && gpu.GroupBounds.Obb[1]==1.5f &&
                    gpu.GroupBounds.Obb[12]==1.5f && gpu.GroupBounds.Obb[13]==1.5f && gpu.GroupBounds.Extra.W>=MathF.Sqrt(4.5f) &&
                    gpu.Layouts[0].Bounds.Extra==new Vector4(0,0,0,-float.MaxValue),"Detached GPU quantization/shape/bounds mismatch.");
                var stored=gpu.GpuBytes.Span;
                Need(BinaryPrimitives.ReadUInt16LittleEndian(stored[4..])==2 &&
                    BinaryPrimitives.ReadSingleLittleEndian(stored[16..])==-1,"Independent native GPU index/position layout differs.");
            }
            var splitSource=authored with{Colors=null};
            using(var split=DetachedAuthoredGpuEncoder.Encode(g with{Primitives=[splitSource]},input.SourceSha256,budget.Reserve,AuthoredGpuStreamProfile.ObservedRigidSplit))
            {
                var l=split.Layouts.Single();
                Need(l.DescriptorWords.SequenceEqual(new uint[]{0x00020001,0x010D0002,0x0A0D0402,0x04050000})&&
                    l.StreamStrides.SequenceEqual(new int[]{4,12,8,0})&&l.StreamOffsets.SequenceEqual(new int[]{16,28,64,88})&&
                    BinaryPrimitives.ReadSingleLittleEndian(split.GpuBytes.Span[28..])==-1 &&
                    split.Reconstructed.Primitives.Single().Tangents![1].W==-1,"Stock split stream offsets/descriptors differ.");
            }
            Reject<InvalidDataException>(()=>{using var bad=DetachedAuthoredGpuEncoder.Encode(g with{Primitives=[authored]},input.SourceSha256,budget.Reserve,AuthoredGpuStreamProfile.ObservedRigidSplit);});
            Reject<InvalidDataException>(()=>{using var bad=DetachedAuthoredGpuEncoder.Encode(g,input.SourceSha256,budget.Reserve,AuthoredGpuStreamProfile.ObservedRigidSplit);});
            var other=authored with{Key="second",TextureCoordinates=[authored.TextureCoordinates![0],
                [new(.125f,.25f),new(.5f,.75f),new(1,1)],
                [new(2,3),new(4,5),new(6,7)],
                [new(-2,-3),new(-4,-5),new(-6,-7)]]};
            using(var many=DetachedAuthoredGpuEncoder.Encode(g with{Primitives=[authored,other]},input.SourceSha256,budget.Reserve))
            {
                Need(many.Layouts[0].IndexOffset==0&&many.Layouts[1].IndexOffset==16&&many.Layouts[0].VertexOffset==32&&
                    many.Layouts[1].VertexOffset%16==0&&many.Reconstructed.Primitives[1].TextureCoordinates!.Count==4&&
                    many.Reconstructed.Primitives[1].TextureCoordinates![3].SequenceEqual(other.TextureCoordinates![3])&&
                    many.AuthoredCoordinates==g.Coordinates,"Multiple detached primitive/UV stream layout differs.");
            }
            Reject<InvalidDataException>(()=>{using var bad=DetachedAuthoredGpuEncoder.Encode(g with{Primitives=[authored,authored]},input.SourceSha256,budget.Reserve);});
            Reject<OperationCanceledException>(()=>{using var bad=DetachedAuthoredGpuEncoder.Encode(g,input.SourceSha256,budget.Reserve,new(true));});
            Reject<InvalidDataException>(()=>{using var bad=DetachedAuthoredGpuEncoder.Encode(g with{Primitives=[authored with{Indices=[0,1,3]}]},input.SourceSha256,budget.Reserve);});
            Reject<InvalidDataException>(()=>{using var bad=DetachedAuthoredGpuEncoder.Encode(g with{Primitives=[authored with{TextureCoordinates=[[new(100000,0),new(0,0),new(1,0)]]}]},input.SourceSha256,budget.Reserve);});
        }
        void Mutate(Action<JsonObject> mutate)
        {
            var clone=root.DeepClone().AsObject();mutate(clone);
            Reject<InvalidDataException>(()=>{using var bad=AuthoredStaticMeshImporter.ReadGlb(Pack(clone,binary),budget.Reserve);});
        }
        Mutate(j=>j["buffers"]![0]!["uri"]="external.bin");
        Mutate(j=>j["accessors"]![0]!["count"]=int.MaxValue);
        Mutate(j=>j["meshes"]![0]!["primitives"]![0]!["mode"]=5);
        Mutate(j=>j["nodes"]![1]!["children"]=new JsonArray(0));
        Mutate(j=>j["nodes"]![1]!["scale"]=new JsonArray(0,1,1));
        Mutate(j=>j["skins"]=new JsonArray(new JsonObject()));
        Mutate(j=>j["extensionsRequired"]=new JsonArray("EXT_unknown"));
        Mutate(j=>j["nodes"]![1]!["extensions"]=new JsonObject{["EXT_mesh_gpu_instancing"]=new JsonObject()});
        var invalid=binary.ToArray();BinaryPrimitives.WriteUInt16LittleEndian(invalid.AsSpan(40),3);
        Reject<InvalidDataException>(()=>{using var bad=AuthoredStaticMeshImporter.ReadGlb(Pack(root,invalid),budget.Reserve);});
        var nan=binary.ToArray();BinaryPrimitives.WriteSingleLittleEndian(nan,float.NaN);
        Reject<InvalidDataException>(()=>{using var bad=AuthoredStaticMeshImporter.ReadGlb(Pack(root,nan),budget.Reserve);});
        var extra=root.DeepClone().AsObject();extra["extras"]=new JsonObject{["author"]="fixture",["futureMetadata"]=true};
        using(var enriched=AuthoredStaticMeshImporter.ReadGlb(Pack(extra,binary),budget.Reserve))
            Need(enriched.Geometry.Primitives[0].Positions.Count==3 && Encoding.UTF8.GetString(enriched.SourceJson.Span).Contains("futureMetadata",StringComparison.Ordinal),"Harmless metadata prevented import or was discarded.");
        Reject<OperationCanceledException>(()=>{using var bad=AuthoredStaticMeshImporter.ReadGlb(valid,budget.Reserve,new(true));});
        Reject<ArchiveException>(()=>{using var bad=AuthoredStaticMeshImporter.ReadGlb(valid,new AssetMemoryBudget(1).Reserve);});
        Need(budget.UsedBytes==0,"Authored mesh budget leaked.");
        Console.WriteLine("PASS authored GLB and detached GPU: finite geometry, hierarchy, additive fields, exact index/position, packed normal/tangent/color, 4 UV sets, multi-buffer alignment, malformed/cancel/budget refusal.");
    }
}

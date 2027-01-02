using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Export.Models;

internal static class AuthoredFbxAdapterChecks
{
    internal static async Task RunAsync(string blender,string folder)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));var token=deadline.Token;
        var budget=new AssetMemoryBudget(512L<<20);
        foreach(string name in new[]{"original-cube","original-wedge"})
        {
            var fbx=File.ReadAllBytes(Path.Combine(folder,name+".fbx"));
            var expected=File.ReadAllBytes(Path.Combine(folder,name+".glb"));
            var sourceHash=Hash(fbx);
            var converted=await AuthoredFbxConverter.ConvertAsync(blender,fbx,budget.Reserve,token);
            using var old=AuthoredStaticMeshImporter.ReadGlb(expected,budget.Reserve,token);
            using var newer=AuthoredStaticMeshImporter.ReadGlb(converted,budget.Reserve,token);
            if(old.Geometry.Primitives.Count!=newer.Geometry.Primitives.Count||
                old.Geometry.Primitives.Zip(newer.Geometry.Primitives).Any(pair=>
                    !pair.First.Positions.SequenceEqual(pair.Second.Positions)||!pair.First.Indices.SequenceEqual(pair.Second.Indices)||
                    !(pair.First.Normals??[]).SequenceEqual(pair.Second.Normals??[]))||
                Hash(File.ReadAllBytes(Path.Combine(folder,name+".fbx")))!=sourceHash)
                throw new InvalidDataException("Local FBX adapter changed checked authored geometry or source.");
            Console.WriteLine($"PASS actual FBX adapter {name}: {fbx.Length} -> {converted.Length} bytes, {newer.Geometry.Primitives.Sum(p=>p.Positions.Count)} vertices, {newer.Geometry.Primitives.Sum(p=>p.Indices.Count)/3} triangles, sha={Hash(converted)}.");
        }
        try{await AuthoredFbxConverter.ConvertAsync(blender,new byte[40],budget.Reserve,token);throw new Exception("Malformed FBX accepted.");}
        catch(InvalidDataException){}
        try{await AuthoredFbxConverter.ConvertAsync(blender,new byte[40],budget.Reserve,new(true));throw new Exception("Canceled FBX accepted.");}
        catch(OperationCanceledException){}
        if(budget.UsedBytes!=0)throw new InvalidDataException("FBX adapter leaked memory.");
    }
    private static string Hash(byte[] b)=>Convert.ToHexStringLower(SHA256.HashData(b));
}

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Deviant.Browser;
using Deviant.Assets;
using Deviant.Core;

internal static class NativeRigidMeshRecipeChecks
{
    internal static void RunFixtures()
    {
        var budget=new AssetMemoryBudget(16<<20);
        byte[] authored=new byte[28];"glTF"u8.CopyTo(authored);
        var h=new string('a',64);var r=new NativeRigidMeshReceipt(1,h,1,2,3,4,5,6,h,h,h,h,h,Hash(authored));
        string json=JsonSerializer.Serialize(r);
        byte[] Wire(string manifest,byte[] body)
        {
            byte[] m=Encoding.UTF8.GetBytes(manifest),wire=new byte[80+m.Length+body.Length];
            "DMSHRCP1"u8.CopyTo(wire);BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(8),m.Length);
            BinaryPrimitives.WriteInt32LittleEndian(wire.AsSpan(12),body.Length);
            SHA256.HashData(m).CopyTo(wire,16);SHA256.HashData(body).CopyTo(wire,48);
            m.CopyTo(wire,80);body.CopyTo(wire,80+m.Length);return wire;
        }
        void Reject(byte[] wire)
        {try{using var x=NativeRigidMeshRecipe.Read(wire,budget);throw new Exception("Malformed recipe accepted.");}catch(InvalidDataException){}}
        var good=Wire(json,authored);
        using(var r1=NativeRigidMeshRecipe.Read(good,budget))
            if(r1.Receipt!=r||!r1.AuthoredGlb.Span.SequenceEqual(authored)||r1.NativeWrite!="Unsupported"||
                r1.NativeCompatibility!="Unverified")throw new InvalidDataException("Recipe wire differs.");
        string additive=json[..^1]+",\"Optional\":{\"Value\":2}}";
        using(var r2=NativeRigidMeshRecipe.Read(Wire(additive,authored),budget))
            if(!r2.Manifest.Span.SequenceEqual(Encoding.UTF8.GetBytes(additive)))throw new InvalidDataException("Additive metadata lost.");
        Reject(Wire(json[..^1]+",\"Version\":1}",authored));
        Reject(Wire(json.Replace("\"NativeMeshId\":5,",""),authored));
        Reject(Wire(json.Replace("\"Version\":1","\"Version\":2"),authored));
        var v2=r with{Version=2};
        var version2Wire=Wire(JsonSerializer.Serialize(v2),authored);
        version2Wire[7]=(byte)'2';
        using(var parsed2=NativeRigidMeshRecipe.Read(version2Wire,budget))
            if(parsed2.Receipt!=v2||!parsed2.AuthoredGlb.Span.SequenceEqual(authored))
                throw new InvalidDataException("Version2 recipe wire differs.");
        var v3=r with{Version=3,Placement=new(1,15005,"dc-object/2/2002/15005",h,.4f,.3f,.2f)};
        byte[] version3Wire=Wire(JsonSerializer.Serialize(v3),authored);version3Wire[7]=(byte)'3';
        using(var parsed3=NativeRigidMeshRecipe.Read(version3Wire,budget))
            if(parsed3.Receipt!=v3)throw new InvalidDataException("Version3 receipt differs.");
        byte[] missingPlacement=Wire(JsonSerializer.Serialize(v3 with{Placement=null}),authored);missingPlacement[7]=(byte)'3';Reject(missingPlacement);
        byte[] wrongNode=Wire(JsonSerializer.Serialize(v3 with{Placement=v3.Placement! with{NodeId=99}}),authored);wrongNode[7]=(byte)'3';Reject(wrongNode);
        byte[] zero=Wire(JsonSerializer.Serialize(v3 with{Placement=v3.Placement! with{DeltaX=0,DeltaY=0,DeltaZ=0}}),authored);zero[7]=(byte)'3';Reject(zero);
        var mismatched=good.ToArray();mismatched[7]=(byte)'2';Reject(mismatched);
        mismatched=version2Wire.ToArray();mismatched[7]=(byte)'3';Reject(mismatched);
        var changed=good.ToArray();changed[^1]^=1;Reject(changed);
        changed=good.ToArray();changed[80]^=1;Reject(changed);
        Reject(good[..^1]);Reject([..good,0]);
        changed=authored.ToArray();changed[4]=2;Reject(Wire(json,changed));
        try{using var p=NativeRigidMeshRecipe.Read(good,budget,new(true));throw new Exception("Cancellation missed.");}catch(OperationCanceledException){}
        if(budget.UsedBytes!=0)throw new InvalidDataException("Recipe parser memory lease leaked.");
        Console.WriteLine("PASS portable mesh recipe: bounded wire, additive metadata, missing/duplicate/stale fields, payload/hash/truncation/cancel refusal.");
    }

    internal static async Task<byte[]> CheckActualAsync(ArchiveSnapshot snapshot,NativeRigidMeshReceipt receipt,byte[] authored,
        string expectedCandidate,AssetMemoryBudget budget,CancellationToken token)
    {
        var wire=await NativeRigidMeshRecipe.CreateVerifiedAsync(snapshot,receipt,authored,budget,token);
        var selected=await NativeRigidMeshRecipe.CreateForSelectionAsync(snapshot,
            new(snapshot.IndexContentId,receipt.CatalogOrdinal),new(snapshot.IndexContentId,receipt.ContainerOrdinal,
                $"dc-object/6/2130/{receipt.NativeMeshId}"),authored,budget,token);
        if(!selected.AsSpan().SequenceEqual(wire))throw new InvalidDataException("Selection-derived recipe differs from exact pinned receipt.");
        if(wire.Length>authored.Length+8192)throw new InvalidDataException("Unexpected native recipe overhead.");
        using(var package=NativeRigidMeshRecipe.Read(wire,budget,token))
        {
            var result=await package.ReplayArchiveAsync(snapshot,budget,token);
            if(result.StoredSha256!=expectedCandidate||package.Receipt!=receipt||!package.AuthoredGlb.Span.SequenceEqual(authored)||
                package.NativeWrite!="Unsupported"||result.NativeWrite!="Unsupported")
                throw new InvalidDataException("Portable mesh recipe replay differs.");
        }
        try{await NativeRigidMeshRecipe.CreateVerifiedAsync(snapshot,receipt with{IndexContentId=new string('0',64)},authored,budget,token);throw new Exception("Foreign archive accepted.");}
        catch(InvalidDataException){}
        try{await NativeRigidMeshRecipe.CreateVerifiedAsync(snapshot,receipt with{OriginalContainerSha256=new string('0',64)},authored,budget,token);throw new Exception("Stale native container accepted.");}
        catch(InvalidDataException){}
        if(budget.UsedBytes!=0)throw new InvalidDataException("Recipe replay memory lease leaked.");
        Console.WriteLine($"PASS ACTUAL PORTABLE MESH RECIPE: {wire.Length} bytes, {authored.Length} authored GLB, hash={Hash(wire)}, exact local replay={expectedCandidate}; no stock asset bytes or retail write.");
        return wire;
    }
    internal static async Task ReplayFileAsync(string indexPath,string recipePath)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));var token=deadline.Token;
        var info=new FileInfo(recipePath);
        if(!info.Exists||info.Length is <109 or >17L<<20)throw new InvalidDataException("Recipe input limit.");
        var budget=new AssetMemoryBudget(384L<<20);
        var snapshot=await new Deviant.Archives.ArchiveReader().OpenAsync(indexPath,cancellationToken:token);
        byte[] wire=await File.ReadAllBytesAsync(recipePath,token);
        using(var package=NativeRigidMeshRecipe.Read(wire,budget,token))
        {
            var replay=await package.ReplayArchiveAsync(snapshot,budget,token);
            Console.WriteLine($"COLD REPLAY recipe={Hash(wire)}, native candidate={replay.StoredSha256}, bytes={replay.StoredBytes.Length}, NativeWrite={replay.NativeWrite}");
        }
        if(budget.UsedBytes!=0)throw new InvalidDataException("Cold replay memory lease leaked.");
    }
    private static string Hash(ReadOnlySpan<byte> b)=>Convert.ToHexStringLower(SHA256.HashData(b));
}

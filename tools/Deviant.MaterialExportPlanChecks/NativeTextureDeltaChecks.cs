using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Deviant.Browser;
using Deviant.Core;

internal static class NativeTextureDeltaChecks
{
    private static void Need(bool value,string label){if(!value)throw new InvalidDataException(label);}
    private static string Hash(ReadOnlySpan<byte> b)=>Convert.ToHexStringLower(SHA256.HashData(b));
    private static void Reject<T>(Action action) where T:Exception
    {try{action();}catch(T){return;}throw new InvalidOperationException("Expected "+typeof(T).Name);}
    internal static void Run(NativeTextureSource original)
    {
        var payload=original.Payloads.Single(); byte[] stock=payload.OriginalBytes.ToArray();
        stock.AsSpan(56,8).Clear(); // canonical zero-aligned table from a deliberately opaque old fixture
        string hash=Hash(stock);
        var source=original with{Payloads=[payload with{OriginalBytes=stock,Sha256=hash,Extent=payload.Extent with{PayloadSha256=hash}}]};
        var budget=new AssetMemoryBudget(32L<<20);
        byte[] authored=[0xf0,0x32,0x11,0xff];
        byte[] bytes=NativeTextureDeltaPackage.CreateDetached(source,1,0,1,1,authored,budget);
        NativeTextureDeltaPackage Read(byte[] b)=>NativeTextureDeltaPackage.Read(new MemoryStream(b),budget);
        var portable=Read(bytes);
        var changed=portable.ReplayDetached(source,budget);
        Need(!changed.FreshSourceVerified && changed.NativeWrite=="Unsupported" && changed.SharedUseOutsideSelection=="Unresolved" &&
            portable.Pixels.Span.SequenceEqual(authored) && changed.Candidate.StoredBytes.Span.Slice(68,4).SequenceEqual(authored) &&
            changed.Candidate.StoredBytes.Span[..68].SequenceEqual(stock.AsSpan(0,68)) &&
            changed.Candidate.StoredBytes.Span[72..].SequenceEqual(stock.AsSpan(72)) && Hash(stock)==hash &&
            portable.Receipt.IsSrgb==NativeTextureDecoder.IsSrgb(source),"Synthetic native delta differs outside the rectangle.");
        Reject<InvalidDataException>(()=>portable.ReplayDetached(source with{CatalogSha256=new string('1',64)},budget));
        Reject<InvalidDataException>(()=>portable.ReplayDetached(source with{NativeTextureIdentity=source.NativeTextureIdentity! with{MemberPath="dc-object/8/2137/103"}},budget));
        Reject<InvalidDataException>(()=>portable.ReplayDetached(source with{CatalogBindingCount=2},budget));
        Reject<InvalidDataException>(()=>NativeTextureDeltaPackage.CreateDetached(source,0,0,1,1,new byte[4],budget));
        Reject<InvalidDataException>(()=>NativeTextureDeltaPackage.CreateDetached(source,0,0,1,1,new byte[3],budget));
        Reject<InvalidDataException>(()=>NativeTextureDeltaPackage.CreateDetached(source,int.MaxValue,0,1,1,authored,budget));
        Reject<ArchiveException>(()=>NativeTextureDeltaPackage.Read(new MemoryStream(bytes),new AssetMemoryBudget(1)));
        Reject<OperationCanceledException>(()=>portable.ReplayDetached(source,budget,new(true)));
        var broken=bytes.ToArray();broken[12]^=1;Reject<InvalidDataException>(()=>Read(broken));
        Reject<InvalidDataException>(()=>Read(bytes.Concat(new byte[]{0}).ToArray()));
        byte[] WithManifest(string text)
        {
            var manifest=System.Text.Encoding.UTF8.GetBytes(text);
            var result=new byte[44+manifest.Length+authored.Length];
            "DTXDLT01"u8.CopyTo(result);BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(8),manifest.Length);
            SHA256.HashData(manifest).CopyTo(result,12);manifest.CopyTo(result,44);authored.CopyTo(result,44+manifest.Length);return result;
        }
        var json=JsonNode.Parse(portable.Manifest.Span)!.AsObject();
        json["FutureField"]=new JsonObject{["harmless"]=true};
        var additive=Read(WithManifest(json.ToJsonString()));
        Need(JsonNode.Parse(additive.Manifest.Span)!["FutureField"]!["harmless"]!.GetValue<bool>() &&
            additive.ReplayDetached(source,budget).Candidate.CandidateSha256==changed.Candidate.CandidateSha256,"Additive manifest lost.");
        json.Remove("OriginalMipSha256");Reject<InvalidDataException>(()=>Read(WithManifest(json.ToJsonString())));
        string duplicate=System.Text.Encoding.UTF8.GetString(portable.Manifest.Span);
        Reject<InvalidDataException>(()=>Read(WithManifest(duplicate.Insert(1,"\"Version\":1,"))));
        Need(budget.UsedBytes==0,"Delta fixture leaked memory.");
        Console.WriteLine("PASS portable native delta: exact rectangle, no-op/shape/stale/tamper/duplicate/missing/cancel/budget checks, additive receipt preserved.");
    }
}

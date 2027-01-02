using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Formats.Containers;
using Deviant.Formats.Models;

namespace Deviant.Export.Models;

public sealed record DetachedRigidContainerCandidate(ReadOnlyMemory<byte> StoredBytes,string StoredSha256,
    int AlternativeSize,DetachedSimpleRigidMeshCandidate Mesh)
{
    public string NativeWrite=>"Unsupported";
}

/// <summary>Rebuilds the observed two-GPU-package native container without moving the stock
/// texture package. Only a zero-filled 16-byte alignment gap may change in the raw suffix.</summary>
public static class DetachedRigidContainerWriter
{
    public static DetachedRigidContainerCandidate Rewrite(ReadOnlySpan<byte> source,ResourceIdentity owner,
        SourceRevision revision,SourceExtent original,uint alternativeSize,uint nativeId,string metadataHash,
        string gpuHash,DetachedAuthoredGpuEncoding authored,CancellationToken token=default)
    {
        if(source.Length>1<<20||original.PayloadSha256!=Hash(source)||owner.MemberPath!=null)
            throw Bad("Original container digest/profile mismatch.");
        var reader=new SegsContainerReader();
        var limits=new SegsDecodeLimits(1<<20,1<<20,16);
        var parsed=reader.Parse(source,owner,revision,original,alternativeSize,limits,token).Value
            ??throw Bad("Source outer SEGS is invalid.");
        if(parsed.AlternativeSizeMatchesRawSuffix!=true||parsed.RawSuffixExtent==null||
            parsed.Gaps.Any(g=>g.Bytes.Any(b=>b!=0))||parsed.Chunks.Any(c=>(c.EncodedOffsetTag&1)==0))
            throw Bad("Unsupported outer package layout.");
        int cursor=0;
        foreach(var chunk in parsed.Chunks)
        {
            if(chunk.RelativeOffset!=Align(cursor))throw Bad("Outer chunk alignment unsupported.");
            cursor=checked(chunk.RelativeOffset+chunk.CompressedLength);
        }
        var directory=ParseDirectory(parsed,owner,revision,original,token);
        var mesh=directory.Objects.SingleOrDefault(x=>x.NativeType==2130&&x.NativeId==nativeId)
            ??throw Bad("Original mesh missing.");
        var gpuFrames=directory.Objects.Where(x=>x.NativeType is 2130 or 2133&&x.WrapperFlag==1).ToArray();
        if(directory.Objects.Any(x=>x.WrapperFlag==1&&x.NativeType is not (2130 or 2133)&&!(x.NativeType==2137&&x.RawHeader.Length==34&&x.RawHeader[17]==1&&x.WrapperCount==1))||
            gpuFrames.Length!=2||gpuFrames.Any(x=>x.RawHeader.Length!=52||x.WrapperCount!=1||x.RawHeader[17]!=0))
            throw Bad("Unsupported GPU package inventory.");
        var texture=gpuFrames.SingleOrDefault(x=>x.NativeType==2133)??throw Bad("Original texture missing.");
        var h=mesh.RawHeader;var t=texture.RawHeader;
        int oldLength=checked((int)U32(h,36)),textureStart=checked((int)U32(t,44)),
            textureLength=checked((int)U32(t,36));
        if(U32(h,44)!=0||textureStart!=Align(oldLength)||oldLength<32||
            textureLength<32||textureStart+textureLength!=parsed.RawSuffix.Length||
            parsed.RawSuffix.AsSpan(oldLength,textureStart-oldLength).ContainsAnyExcept((byte)0))
            throw Bad("Unqualified GPU suffix layout or nonzero padding.");
        var textureBytes=parsed.RawSuffix.AsSpan(textureStart,textureLength);
        var textureExtent=parsed.RawSuffixExtent with{Offset=checked(parsed.RawSuffixExtent.Offset+textureStart),
            Length=textureLength,PayloadSha256=Hash(textureBytes)};
        var textureSegs=reader.Parse(textureBytes,texture.Identity,revision,textureExtent,limits:limits,cancellationToken:token).Value
            ??throw Bad("Original texture GPU package is invalid.");
        if(textureSegs.RawSuffix.Length!=0||textureSegs.DeclaredDecodedLength!=U32(t,40))
            throw Bad("Original texture descriptor mismatch.");
        var oldGpu=parsed.RawSuffix.AsSpan(0,oldLength);
        if(Hash(oldGpu)!=gpuHash)throw Bad("Original GPU digest mismatch.");
        var gpuExtent=parsed.RawSuffixExtent with{Length=oldLength,PayloadSha256=gpuHash};
        var changed=DetachedSimpleRigidMeshWriter.Rewrite(mesh,oldGpu,gpuExtent,revision,metadataHash,authored,token);
        if(Align(changed.GpuPackageBytes.Length)!=textureStart)
            throw Bad("Replacement cannot preserve texture alignment and offset.");
        byte[] prefix=parsed.DecodedPrefix.ToArray(),suffix=parsed.RawSuffix.ToArray();
        changed.ProposedFrameHeader.Span.CopyTo(prefix.AsSpan(checked((int)mesh.HeaderExtent.Offset)));
        changed.MetadataBytes.Span.CopyTo(prefix.AsSpan(checked((int)mesh.PayloadExtent.Offset)));
        suffix.AsSpan(0,textureStart).Clear();changed.GpuPackageBytes.Span.CopyTo(suffix);
        byte[] output;
        using(var payload=new MemoryStream())
        {
            var header=source[..parsed.DataStartOffset].ToArray();
            foreach(var chunk in parsed.Chunks)
            {
                token.ThrowIfCancellationRequested();
                int start=checked((int)chunk.DecodedExtent.Offset);
                var desired=prefix.AsSpan(start,chunk.DecodedLength);
                byte[] data;
                if(desired.SequenceEqual(chunk.DecodedBytes))
                    data=source.Slice(parsed.DataStartOffset+chunk.RelativeOffset,chunk.CompressedLength).ToArray();
                else
                {
                    using var compressed=new MemoryStream();
                    using(var zip=new ZLibStream(compressed,CompressionLevel.Optimal,true))zip.Write(desired);
                    data=compressed.ToArray();
                }
                if(data.Length is <1 or >ushort.MaxValue)throw Bad("Outer compressed size unsupported.");
                int aligned=Align(checked((int)payload.Length));
                while(payload.Length<aligned)payload.WriteByte(0);
                int table=16+chunk.Ordinal*8;
                BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(table),(ushort)data.Length);
                BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(table+4),(uint)aligned|1u);
                payload.Write(data);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12),(uint)payload.Length);
            output=new byte[header.Length+payload.Length+suffix.Length];
            header.CopyTo(output,0);payload.ToArray().CopyTo(output,header.Length);
            suffix.CopyTo(output,header.Length+(int)payload.Length);
        }
        string digest=Hash(output);
        var candidateExtent=original with{Length=output.Length,PayloadSha256=digest};
        var verified=reader.Parse(output,owner,revision,candidateExtent,alternativeSize,limits,token).Value
            ??throw Bad("Detached outer package failed independent decode.");
        if(!verified.DecodedPrefix.AsSpan().SequenceEqual(prefix)||!verified.RawSuffix.AsSpan().SequenceEqual(suffix)||
            !verified.RawSuffix.AsSpan(textureStart).SequenceEqual(parsed.RawSuffix.AsSpan(textureStart)))
            throw Bad("Detached outer contents or original texture changed.");
        var reread=ParseDirectory(verified,owner,revision,candidateExtent,token);
        if(reread.Objects.Count!=directory.Objects.Count)throw Bad("Directory count changed.");
        for(int i=0;i<directory.Objects.Count;i++)
        {
            var before=directory.Objects[i];var after=reread.Objects[i];
            if(before.Identity!=after.Identity||before.NativeType!=after.NativeType||before.NativeId!=after.NativeId||
                !(before.Identity==mesh.Identity?changed.ProposedFrameHeader.Span:before.RawHeader.AsSpan()).SequenceEqual(after.RawHeader)||
                !(before.Identity==mesh.Identity?changed.MetadataBytes.Span:before.RawPayload.Span).SequenceEqual(after.RawPayload.Span))
                throw Bad("Unexpected directory object change.");
        }
        var updated=reread.Objects.Single(x=>x.Identity==mesh.Identity);
        var gpu=reader.Parse(verified.RawSuffix.AsSpan(0,changed.GpuPackageBytes.Length),updated.Identity,revision,
            verified.RawSuffixExtent! with{Length=changed.GpuPackageBytes.Length,PayloadSha256=changed.GpuPackageSha256},limits:limits,cancellationToken:token).Value
            ??throw Bad("Detached nested GPU failed independent decode.");
        if(!new NativeMeshDataReader().TryRead(updated,out var metadata,out _,token)||metadata==null)
            throw Bad("Detached mesh metadata failed independent decode.");
        var shape=new NativeMeshGeometryDecoder().Decode(metadata,gpu.DecodedPrefix,0,token);
        if(!shape.Primitives.Single().Positions.SequenceEqual(changed.Geometry.Primitives.Single().Positions)||
            !shape.Primitives.Single().Indices.SequenceEqual(changed.Geometry.Primitives.Single().Indices)||Hash(source)!=original.PayloadSha256)
            throw Bad("Detached mesh geometry differs.");
        return new(output,digest,suffix.Length,changed);
    }

    private static NativeObjectDirectoryDocument ParseDirectory(SegsDocument seg,ResourceIdentity owner,
        SourceRevision revision,SourceExtent physical,CancellationToken token)
    {
        if(seg.DecodedPrefix.Length<40)throw Bad("Truncated native directory.");
        int bodyStart=checked(32+(int)U32(seg.DecodedPrefix,12));
        if(bodyStart>seg.DecodedPrefix.Length)throw Bad("Native directory extent invalid.");
        byte[] body=new byte[seg.DecodedPrefix.Length-bodyStart+seg.RawSuffix.Length];
        seg.DecodedPrefix.AsSpan(bodyStart).CopyTo(body);seg.RawSuffix.CopyTo(body,seg.DecodedPrefix.Length-bodyStart);
        var result=new NativeObjectDirectoryReader().Parse(seg.DecodedPrefix,body,owner,revision,
            new(owner,bodyStart,body.Length),[physical],token).Value??throw Bad("Native directory failed independent parse.");
        if(result.RemainderExtent?.Offset!=seg.DecodedPrefix.Length||result.RemainderBytes.Length!=seg.RawSuffix.Length)
            throw Bad("Native directory remainder mismatch.");
        return result;
    }
    private static int Align(int value)=>checked((value+15)&~15);
    private static uint U32(ReadOnlySpan<byte> bytes,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(bytes[at..]);
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static InvalidDataException Bad(string message)=>new(message);
}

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

/// <summary>Rebuilds an observed bounded native GPU package inventory. The fixed path retains
/// the original texture offset. The opt-in variable path relocates exact unselected GPU
/// bytes on 16-byte boundaries and updates the independently read body/alternative extents.</summary>
public static class DetachedRigidContainerWriter
{
    public static DetachedRigidContainerCandidate Rewrite(ReadOnlySpan<byte> source,ResourceIdentity owner,
        SourceRevision revision,SourceExtent original,uint alternativeSize,uint nativeId,string metadataHash,
        string gpuHash,DetachedAuthoredGpuEncoding authored,CancellationToken token=default)
        =>RewriteCore(source,owner,revision,original,alternativeSize,nativeId,metadataHash,gpuHash,authored,false,token);

    /// <summary>Opt-in resized detached GPU suffix; no live registration or retail write.</summary>
    public static DetachedRigidContainerCandidate RewriteVariable(ReadOnlySpan<byte> source,ResourceIdentity owner,
        SourceRevision revision,SourceExtent original,uint alternativeSize,uint nativeId,string metadataHash,
        string gpuHash,DetachedAuthoredGpuEncoding authored,CancellationToken token=default)
        =>RewriteCore(source,owner,revision,original,alternativeSize,nativeId,metadataHash,gpuHash,authored,true,token);

    private static DetachedRigidContainerCandidate RewriteCore(ReadOnlySpan<byte> source,ResourceIdentity owner,
        SourceRevision revision,SourceExtent original,uint alternativeSize,uint nativeId,string metadataHash,
        string gpuHash,DetachedAuthoredGpuEncoding authored,bool variable,CancellationToken token)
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
        if(directory.DataVersion!=23||directory.Objects.Any(x=>x.WrapperFlag==1&&x.NativeType is not (2130 or 2133)&&!(x.NativeType==2137&&x.RawHeader.Length==34&&x.RawHeader[17]==1&&x.WrapperCount==1))||
            gpuFrames.Length<2||gpuFrames.Length>(variable?16:2)||gpuFrames.Any(x=>x.RawHeader.Length!=52||x.WrapperCount!=1||x.RawHeader[17]!=0)||
            gpuFrames.Select(x=>x.Identity).Distinct().Count()!=gpuFrames.Length)
            throw Bad("Unsupported GPU package inventory.");
        // All raw suffix bytes must have a unique qualified wrapper or be exact alignment padding.
        // The inventory is ordered by physical placement, not object-directory order.
        var packages=gpuFrames.OrderBy(x=>U32(x.RawHeader,44)).ToArray();
        if(!variable&&(packages[0].Identity!=mesh.Identity||packages[1].NativeType!=2133))
            throw Bad("Fixed replacement requires the original two-package layout.");
        if(!packages.Any(x=>x.Identity==mesh.Identity))throw Bad("Selected mesh has no qualified GPU wrapper.");
        cursor=0;
        foreach(var frame in packages)
        {
            token.ThrowIfCancellationRequested();
            uint start=U32(frame.RawHeader,44),length=U32(frame.RawHeader,36),decoded=U32(frame.RawHeader,40);
            if(start!=Align(cursor)||length<32||start>(uint)parsed.RawSuffix.Length||
                length>(uint)parsed.RawSuffix.Length-start||decoded==0||decoded>limits.MaximumDecodedBytes||U32(frame.RawHeader,18)!=decoded||
                parsed.RawSuffix.AsSpan(cursor,(int)start-cursor).ContainsAnyExcept((byte)0))
                throw Bad("Unqualified GPU suffix layout or nonzero padding.");
            var bytes=parsed.RawSuffix.AsSpan((int)start,(int)length);
            var extent=parsed.RawSuffixExtent with{Offset=checked(parsed.RawSuffixExtent.Offset+start),Length=length,PayloadSha256=Hash(bytes)};
            var nested=reader.Parse(bytes,frame.Identity,revision,extent,limits:limits,cancellationToken:token).Value
                ??throw Bad("Original nested GPU package is invalid.");
            if(nested.RawSuffix.Length!=0||nested.DeclaredDecodedLength!=decoded)
                throw Bad("Original GPU descriptor mismatch.");
            cursor=checked((int)(start+length));
        }
        if(cursor!=parsed.RawSuffix.Length)throw Bad("Unowned GPU suffix bytes.");
        int oldStart=(int)U32(mesh.RawHeader,44),oldLength=(int)U32(mesh.RawHeader,36);
        var oldGpu=parsed.RawSuffix.AsSpan(oldStart,oldLength);
        if(Hash(oldGpu)!=gpuHash)throw Bad("Original GPU digest mismatch.");
        var gpuExtent=parsed.RawSuffixExtent with{Offset=checked(parsed.RawSuffixExtent.Offset+oldStart),Length=oldLength,PayloadSha256=gpuHash};
        var changed=variable?DetachedSimpleRigidMeshWriter.RewriteVariable(mesh,oldGpu,gpuExtent,revision,metadataHash,authored,token):
            DetachedSimpleRigidMeshWriter.Rewrite(mesh,oldGpu,gpuExtent,revision,metadataHash,authored,token);
        if(!uint.TryParse(changed.OriginalMaterial.Id,out uint materialId)||
            packages.Count(x=>x.NativeType==2133&&x.NativeId==materialId)!=1)
            throw Bad("Selected mesh material has no unique qualified GPU package.");
        var newStarts=new Dictionary<ResourceIdentity,int>();
        var newHeaders=new Dictionary<ResourceIdentity,byte[]>();
        cursor=0;
        foreach(var frame in packages)
        {
            int start=Align(cursor),length=frame.Identity==mesh.Identity?changed.GpuPackageBytes.Length:(int)U32(frame.RawHeader,36);
            if(!variable&&start!=(int)U32(frame.RawHeader,44))
                throw Bad("Replacement cannot preserve texture alignment and offset.");
            newStarts.Add(frame.Identity,start);
            byte[] header=frame.Identity==mesh.Identity?changed.ProposedFrameHeader.ToArray():frame.RawHeader.ToArray();
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(44),(uint)start);
            newHeaders.Add(frame.Identity,header);
            cursor=checked(start+length);
        }
        if(newStarts[mesh.Identity]!=oldStart)throw Bad("Selected GPU start changed before its replacement.");
        if(cursor>limits.MaximumStoredBytes||parsed.DecodedPrefix.Length+cursor>limits.MaximumDecodedBytes)
            throw Bad("Detached resized extent exceeds cap.");
        byte[] prefix=parsed.DecodedPrefix.ToArray(),suffix=new byte[cursor];
        int bodyStart=checked(32+(int)U32(prefix,12));
        if(U32(prefix,bodyStart-4)!=prefix.Length-bodyStart+parsed.RawSuffix.Length)
            throw Bad("Detached DC_DATA body size changed.");
        BinaryPrimitives.WriteUInt32LittleEndian(prefix.AsSpan(bodyStart-4),(uint)(prefix.Length-bodyStart+suffix.Length));
        foreach(var frame in packages)
        {
            token.ThrowIfCancellationRequested();
            newHeaders[frame.Identity].CopyTo(prefix,checked((int)frame.HeaderExtent.Offset));
            var bytes=frame.Identity==mesh.Identity?changed.GpuPackageBytes.Span:
                parsed.RawSuffix.AsSpan((int)U32(frame.RawHeader,44),(int)U32(frame.RawHeader,36));
            bytes.CopyTo(suffix.AsSpan(newStarts[frame.Identity]));
        }
        changed.MetadataBytes.Span.CopyTo(prefix.AsSpan(checked((int)mesh.PayloadExtent.Offset)));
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
        var verified=reader.Parse(output,owner,revision,candidateExtent,(uint)suffix.Length,limits,token).Value
            ??throw Bad("Detached outer package failed independent decode.");
        if(!verified.DecodedPrefix.AsSpan().SequenceEqual(prefix)||!verified.RawSuffix.AsSpan().SequenceEqual(suffix)||
            verified.AlternativeSizeMatchesRawSuffix!=true||verified.RawSuffixExtent==null)
            throw Bad("Detached outer contents changed.");
        var reread=ParseDirectory(verified,owner,revision,candidateExtent,token);
        if(reread.Objects.Count!=directory.Objects.Count)throw Bad("Directory count changed.");
        for(int i=0;i<directory.Objects.Count;i++)
        {
            var before=directory.Objects[i];var after=reread.Objects[i];
            if(before.Identity!=after.Identity||before.NativeType!=after.NativeType||before.NativeId!=after.NativeId||
                !(newHeaders.TryGetValue(before.Identity,out var header)?header.AsSpan():before.RawHeader.AsSpan()).SequenceEqual(after.RawHeader)||
                !(before.Identity==mesh.Identity?changed.MetadataBytes.Span:before.RawPayload.Span).SequenceEqual(after.RawPayload.Span))
                throw Bad("Unexpected directory object change.");
        }
        foreach(var frame in packages.Where(x=>x.Identity!=mesh.Identity))
        {
            int length=(int)U32(frame.RawHeader,36);
            if(!verified.RawSuffix.AsSpan(newStarts[frame.Identity],length).SequenceEqual(
                parsed.RawSuffix.AsSpan((int)U32(frame.RawHeader,44),length)))
                throw Bad("Unselected native GPU bytes changed.");
        }
        var updated=reread.Objects.Single(x=>x.Identity==mesh.Identity);
        int selectedStart=newStarts[mesh.Identity];
        var gpu=reader.Parse(verified.RawSuffix.AsSpan(selectedStart,changed.GpuPackageBytes.Length),updated.Identity,revision,
            verified.RawSuffixExtent with{Offset=checked(verified.RawSuffixExtent.Offset+selectedStart),Length=changed.GpuPackageBytes.Length,PayloadSha256=changed.GpuPackageSha256},limits:limits,cancellationToken:token).Value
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

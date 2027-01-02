using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Formats.Containers;
using Deviant.Formats.Models;

namespace Deviant.Export.Models;

public sealed record DetachedSimpleRigidMeshCandidate(ResourceIdentity OriginalIdentity,SourceRevision Revision,
    string OriginalMetadataSha256,string OriginalGpuPackageSha256,ResourceReference OriginalMaterial,
    ReadOnlyMemory<byte> MetadataBytes,string MetadataSha256,ReadOnlyMemory<byte> GpuPackageBytes,
    string GpuPackageSha256,ReadOnlyMemory<byte> ProposedFrameHeader,GeometryAsset Geometry,
    bool RequiresExtentChange)
{
    // The supplied detached evidence is not a verified live resource or allocation.
    public string NativeWrite=>"Unsupported";
}

/// <summary>Exact same-shape replacement of the observed simple rigid MESHDATA41 cube profile.
/// Preserves the complete stock metadata except independently qualified bounds; creates a
/// standalone canonical SEGS GPU package. The opt-in variable path updates the independently read count fields. No native data write.</summary>
public static class DetachedSimpleRigidMeshWriter
{
    private static readonly uint[] DescriptorWords=[0x00020001,0x010D0002,0x04050000];
    private static readonly int[] Strides=[4,12,4,0];
    public static DetachedSimpleRigidMeshCandidate Rewrite(NativeObjectFrame source,ReadOnlySpan<byte> storedGpu,
        SourceExtent gpuExtent,SourceRevision revision,string expectedMetadataSha256,
        DetachedAuthoredGpuEncoding authored,CancellationToken token=default)
        =>RewriteCore(source,storedGpu,gpuExtent,revision,expectedMetadataSha256,authored,false,token);

    /// <summary>Opt-in detached variable topology for the validated one- or two-segment rigid source profile.
    /// Count fields are patched explicitly; opaque control fields remain unchanged.
    /// A changed topology is not a qualified native runtime asset.</summary>
    public static DetachedSimpleRigidMeshCandidate RewriteVariable(NativeObjectFrame source,ReadOnlySpan<byte> storedGpu,
        SourceExtent gpuExtent,SourceRevision revision,string expectedMetadataSha256,
        DetachedAuthoredGpuEncoding authored,CancellationToken token=default)
        =>RewriteCore(source,storedGpu,gpuExtent,revision,expectedMetadataSha256,authored,true,token);

    private static DetachedSimpleRigidMeshCandidate RewriteCore(NativeObjectFrame source,ReadOnlySpan<byte> storedGpu,
        SourceExtent gpuExtent,SourceRevision revision,string expectedMetadataSha256,
        DetachedAuthoredGpuEncoding authored,bool variable,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(source);ArgumentNullException.ThrowIfNull(gpuExtent);
        ArgumentNullException.ThrowIfNull(revision);ArgumentNullException.ThrowIfNull(authored);
        token.ThrowIfCancellationRequested();
        if(source.Identity.IndexContentId!=revision.IndexContentId || source.NativeType!=2130||source.ClassCount!=3||
            source.RawPayload.Length!=348||source.PayloadExtent.Length!=348||source.WrapperFlag!=1||source.WrapperCount!=1||
            source.RawHeader.Length!=52||source.RawHeader[17]!=0||
            BinaryPrimitives.ReadUInt32LittleEndian(source.RawHeader)!=348||
            storedGpu.Length<34||storedGpu.Length>(variable?131104:2048)||gpuExtent.Length!=storedGpu.Length||
            gpuExtent.PayloadSha256!=Hash(storedGpu)||expectedMetadataSha256!=Hash(source.RawPayload.Span))
            throw Invalid("Simple rigid source frame or exact digest changed.");
        byte[] originalMetadata=source.RawPayload.ToArray(), originalHeader=source.RawHeader.ToArray();
        if(BinaryPrimitives.ReadUInt32LittleEndian(originalHeader.AsSpan(36))!=storedGpu.Length||
            BinaryPrimitives.ReadUInt32LittleEndian(originalHeader.AsSpan(40))!=BinaryPrimitives.ReadUInt32LittleEndian(originalHeader.AsSpan(18))||
            (!variable&&BinaryPrimitives.ReadUInt32LittleEndian(originalHeader.AsSpan(18))!=560))
            throw Invalid("Native frame GPU descriptor extent changed.");
        var metadata=new NativeMeshDataReader();
        if(!metadata.TryRead(source,out var stock,out var diagnostic,token)||stock==null)
            throw Invalid(diagnostic??"Invalid source MESHDATA.");
        if(stock.Groups is not [var group]||group.Parts is not [var part]||stock.VertexBuffers is not [var buffer]||
            stock.IndexCounts is not [var stockIndexCount]||group.HeaderWord1!=0||group.HeaderWord2!=0||group.Flag1!=0||group.Flag2!=0||
            buffer.ElementCount is <3 or >3276||stockIndexCount is <3 or >32760||stockIndexCount%3!=0||
            (!variable&&(buffer.ElementCount!=24||stockIndexCount!=36))||buffer.Flag!=0||buffer.Descriptors.Select(d=>d.Word).SequenceEqual(DescriptorWords)==false||
            !buffer.Streams.Select(s=>(int)s.Stride).SequenceEqual(Strides)||buffer.Streams.Any(s=>s.InlineExtent!=null)||
            part.LeadingWord!=3||part.StoredByte!=0||part.Flags!=0||part.VertexBufferIndex!=0||part.BaseVertex!=0||
            part.VertexCount!=buffer.ElementCount||part.IndexBufferIndex!=0||part.FirstIndex!=0||part.IndexCount!=stockIndexCount||
            part.TopologySelector!=0||part.Palette.Count!=0||part.VectorCount!=0||part.VectorExtent.Length!=0||
            (variable?part.Control is not (393536 or 393537 or 393539):part.Control!=393536)||part.Material.ResourceType!=2133||!uint.TryParse(part.Material.Id,out uint mat)||mat==0||
            stock.ReferenceControl!=0||stock.References.Count!=0||stock.ReferenceFactor!=null||
            !(stock.StoredWord==2139095039&&stock.TailFlag2==0||variable&&stock.StoredWord==1232348160&&stock.TailFlag2==1)||
            stock.Name!=""||stock.TailWord!=uint.MaxValue||stock.TailReference!=null||stock.TailFlag1!=0||
            stock.TailWord2!=0||stock.ClusterFlag!=0||stock.ClusterMetadata is not {Flag:0,EntryCount:0}||
            stock.BlendShapeMetadata?.Groups is not [{EntryCount:0}]||part.Bounds.Extra!=new Vector4(0,0,0,-float.MaxValue))
            throw Invalid("Source is not the observed single-part rigid split metadata profile.");
        int stockVertexCount=checked((int)buffer.ElementCount),stockIndices=checked((int)stockIndexCount);
        int stockDecodedSize=Align(checked(Align(stockIndices*2)+20*stockVertexCount));
        if(stockDecodedSize>(variable?131072:65536)||BinaryPrimitives.ReadUInt32LittleEndian(originalHeader.AsSpan(18))!=stockDecodedSize)
            throw Invalid("Original GPU extent does not match the qualified bounded stream layout.");
        int stockSegments=(stockDecodedSize+65535)/65536;
        var segs=new SegsContainerReader();
        var parsed=segs.Parse(storedGpu,source.Identity,revision,gpuExtent,
            limits:new(variable?131104:2048,stockDecodedSize,variable?2:1),cancellationToken:token).Value??throw Invalid("Invalid stock GPU SEGS.");
        int tableEnd=16+8*stockSegments,dataStart=Align(tableEnd);
        if(parsed.Version!=1||parsed.SegmentCount!=stockSegments||parsed.Chunks.Count!=stockSegments||
            parsed.DeclaredDecodedLength!=stockDecodedSize||parsed.TableEndOffset!=tableEnd||parsed.DataStartOffset!=dataStart||
            parsed.RawSuffix.Length!=0||parsed.DecodedPrefix.Length!=stockDecodedSize||
            parsed.Gaps.Any(g=>g.Bytes.Any(b=>b!=0)))
            throw Invalid("Source GPU is not the canonical observed compressed segment layout.");
        int storedEnd=0,decodedEnd=0;
        for(int i=0;i<stockSegments;i++)
        {
            var chunk=parsed.Chunks[i];
            int relative=Align(storedEnd),decoded=Math.Min(65536,stockDecodedSize-decodedEnd);
            if(chunk.Ordinal!=i||chunk.RelativeOffset!=relative||chunk.EncodedOffsetTag!=((uint)relative|1u)||
                chunk.DecodedLength!=decoded||chunk.DecodedLengthWord!=(decoded==65536?0:decoded)||
                chunk.DecodedExtent.Offset!=decodedEnd||chunk.CompressedLength==0||
                chunk.PhysicalExtent.Offset!=gpuExtent.Offset+dataStart+relative||
                chunk.PhysicalExtent.Length!=chunk.CompressedLength)
                throw Invalid("Stock GPU chunk order, extent or alignment changed.");
            storedEnd=checked(relative+chunk.CompressedLength);decodedEnd=checked(decodedEnd+decoded);
        }
        if(decodedEnd!=stockDecodedSize||parsed.DeclaredCompressedSpan!=storedEnd||storedGpu.Length!=dataStart+storedEnd)
            throw Invalid("Stock GPU extent contains unqualified bytes.");
        // Independent read of exact source geometry ensures the source actually decodes under its
        // own metadata; no raw source is silently replaced if the observed shape is invalid.
        var decoder=new NativeMeshGeometryDecoder();
        var sourceGeometry=decoder.Decode(stock,parsed.DecodedPrefix,0,token);
        if(sourceGeometry.Primitives is not [var stockPrimitive]||stockPrimitive.Positions.Count!=stockVertexCount||stockPrimitive.Indices.Count!=stockIndices)
            throw Invalid("Original rigid geometry count changed.");
        if(authored.Profile!=AuthoredGpuStreamProfile.ObservedRigidSplit||authored.GpuBytes.Length is <1 or >65536||
            authored.GpuSha256!=Hash(authored.GpuBytes.Span)||authored.Layouts is not [var layout]||
            (!variable&&(layout.VertexCount!=24||layout.IndexCount!=36))||
            layout.VertexCount is <3 or >3276||layout.IndexCount is <3 or >32760||layout.IndexCount%3!=0||
            layout.IndexOffset!=0||layout.VertexOffset!=Align(layout.IndexCount*2)||
            !layout.DescriptorWords.SequenceEqual(DescriptorWords)||!layout.StreamStrides.SequenceEqual(Strides)||
            !layout.StreamOffsets.SequenceEqual(new[]{layout.VertexOffset,layout.VertexOffset+4*layout.VertexCount,
                layout.VertexOffset+16*layout.VertexCount,layout.VertexOffset+20*layout.VertexCount})||
            authored.GpuBytes.Length!=Align(layout.VertexOffset+20*layout.VertexCount))
            throw Invalid("Authored geometry must match the qualified rigid split stream profile.");
        var desired=authored.GpuBytes.ToArray();
        var metadataBytes=originalMetadata.ToArray();
        int[] countOffsets=[24,33,67,79];
        uint[] stockCounts=[buffer.ElementCount,stockIndexCount,buffer.ElementCount,stockIndexCount];
        uint[] newCounts=[(uint)layout.VertexCount,(uint)layout.IndexCount,(uint)layout.VertexCount,(uint)layout.IndexCount];
        for(int i=0;i<countOffsets.Length;i++)
        {
            if(BinaryPrimitives.ReadUInt32LittleEndian(metadataBytes.AsSpan(countOffsets[i]))!=stockCounts[i])
                throw Invalid("Unqualified source count offset.");
            BinaryPrimitives.WriteUInt32LittleEndian(metadataBytes.AsSpan(countOffsets[i]),newCounts[i]);
        }
        if(!metadata.TryRead(source with{RawPayload=metadataBytes},out var resized,out diagnostic,token)||resized==null||
            resized.VertexBuffers.Single().ElementCount!=newCounts[0]||resized.IndexCounts.Single()!=newCounts[1]||
            resized.Groups.Single().Parts.Single().VertexCount!=newCounts[2]||resized.Groups.Single().Parts.Single().IndexCount!=newCounts[3])
            throw Invalid(diagnostic??"Independent reader rejected resized topology.");
        var geometry=decoder.Decode(resized,desired,0,token);
        if(geometry.Primitives is not [var primitive]||authored.Reconstructed.Primitives is not [var authoredPrimitive]||
            !primitive.Positions.SequenceEqual(authoredPrimitive.Positions)||!primitive.Indices.SequenceEqual(authoredPrimitive.Indices)||
            !primitive.Normals!.SequenceEqual(authoredPrimitive.Normals!)||
            !primitive.TextureCoordinates![0].SequenceEqual(authoredPrimitive.TextureCoordinates![0]))
            throw Invalid("Authored GPU bytes do not reconstruct the checked geometry.");
        // Compute both bounds from this independent decode, not a cached caller receipt.
        var groupBounds=AuthoredNativeMeshBounds.Create(primitive.Positions,true,group.Bounds.Extent,token);
        var partBounds=AuthoredNativeMeshBounds.Create(primitive.Positions,false,part.Bounds.Extent,token);
        int groupAt=CheckedOffset(group.Bounds.Extent),partAt=CheckedOffset(part.Bounds.Extent);
        if(Math.Abs(groupAt-partAt)<76)throw Invalid("Overlapping native bounds fields.");
        WriteBounds(metadataBytes.AsSpan(groupAt,76),groupBounds);
        WriteBounds(metadataBytes.AsSpan(partAt,76),partBounds);

        byte[] encoded;
        using(var compressed=new MemoryStream())
        {using(var zip=new ZLibStream(compressed,CompressionLevel.Optimal,true))zip.Write(desired);encoded=compressed.ToArray();}
        if(encoded.Length is <1 or >ushort.MaxValue)throw Invalid("Rebuilt GPU compressed size.");
        // The independently validated source may have two table entries. Emit a new canonical
        // single-segment header rather than keeping obsolete offsets or table contents.
        var gpuBytes=new byte[32+encoded.Length];
        "segs"u8.CopyTo(gpuBytes);
        BinaryPrimitives.WriteUInt16LittleEndian(gpuBytes.AsSpan(4),1);
        BinaryPrimitives.WriteUInt16LittleEndian(gpuBytes.AsSpan(6),1);
        BinaryPrimitives.WriteUInt32LittleEndian(gpuBytes.AsSpan(20),1);
        BinaryPrimitives.WriteUInt32LittleEndian(gpuBytes.AsSpan(8),(uint)desired.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(gpuBytes.AsSpan(12),(uint)encoded.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(gpuBytes.AsSpan(16),(ushort)encoded.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(gpuBytes.AsSpan(18),desired.Length==65536?(ushort)0:(ushort)desired.Length);
        encoded.CopyTo(gpuBytes,32);
        string gpuDigest=Hash(gpuBytes);
        var after=segs.Parse(gpuBytes,source.Identity,revision,gpuExtent with{Length=gpuBytes.Length,PayloadSha256=gpuDigest},
            limits:new(65568,65536,1),cancellationToken:token).Value??throw Invalid("Rebuilt GPU SEGS is invalid.");
        if(after.RawSuffix.Length!=0||!after.DecodedPrefix.AsSpan().SequenceEqual(desired))
            throw Invalid("Independently decoded GPU differs from authored stream.");
        var proposedHeader=originalHeader.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(proposedHeader.AsSpan(18),(uint)desired.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(proposedHeader.AsSpan(36),(uint)gpuBytes.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(proposedHeader.AsSpan(40),(uint)desired.Length);
        // No change to original relative offset: caller needs a separately qualified container
        // relocation before this proposed header may be used.
        var candidateFrame=source with{RawPayload=metadataBytes,RawHeader=proposedHeader};
        if(!metadata.TryRead(candidateFrame,out var rebuilt,out diagnostic,token)||rebuilt==null)
            throw Invalid(diagnostic??"Rebuilt complete metadata failed independent read.");
        if(rebuilt.Groups.Single().Parts.Single().Material!=part.Material||
            !rebuilt.Groups.Single().Bounds.Obb.SequenceEqual(groupBounds.Obb)||
            rebuilt.Groups.Single().Bounds.Extra!=groupBounds.Extra||
            !rebuilt.Groups.Single().Parts.Single().Bounds.Obb.SequenceEqual(partBounds.Obb)||
            rebuilt.Groups.Single().Parts.Single().Bounds.Extra!=partBounds.Extra)
            throw Invalid("Rebuilt bounds or original material changed.");
        for(int i=0;i<metadataBytes.Length;i++)
            if((i<groupAt||i>=groupAt+76)&&(i<partAt||i>=partAt+76)&&
                (!variable||!countOffsets.Any(at=>i>=at&&i<at+4))&&originalMetadata[i]!=metadataBytes[i])
                throw Invalid("Unqualified metadata bytes changed.");
        var rebuiltGeometry=decoder.Decode(rebuilt,after.DecodedPrefix,0,token);
        if(!rebuiltGeometry.Primitives.Single().Positions.SequenceEqual(primitive.Positions)||
            !rebuiltGeometry.Primitives.Single().Indices.SequenceEqual(primitive.Indices)||
            Hash(source.RawPayload.Span)!=expectedMetadataSha256||Hash(storedGpu)!=gpuExtent.PayloadSha256||
            !source.RawHeader.AsSpan().SequenceEqual(originalHeader))
            throw Invalid("Rebuilt mesh or original source changed.");
        token.ThrowIfCancellationRequested();
        return new(source.Identity,revision,expectedMetadataSha256,gpuExtent.PayloadSha256!,part.Material,
            metadataBytes,Hash(metadataBytes),gpuBytes,gpuDigest,proposedHeader,rebuiltGeometry,gpuBytes.Length!=storedGpu.Length);

        int CheckedOffset(DecodedExtent extent)
        {
            if(extent.Container!=source.PayloadExtent.Container||extent.Length!=76||extent.Offset<source.PayloadExtent.Offset||
                extent.Offset-source.PayloadExtent.Offset>metadataBytes.Length-76)throw Invalid("Native bounds extent changed.");
            return checked((int)(extent.Offset-source.PayloadExtent.Offset));
        }
    }
    private static void WriteBounds(Span<byte> bytes,NativeMeshBounds bounds)
    {
        if(bounds.Obb.Count!=15||bytes.Length!=76)throw Invalid("Bounds shape changed.");
        for(int i=0;i<15;i++)BinaryPrimitives.WriteSingleLittleEndian(bytes[(i*4)..],bounds.Obb[i]);
        BinaryPrimitives.WriteSingleLittleEndian(bytes[60..],bounds.Extra.X);
        BinaryPrimitives.WriteSingleLittleEndian(bytes[64..],bounds.Extra.Y);
        BinaryPrimitives.WriteSingleLittleEndian(bytes[68..],bounds.Extra.Z);
        BinaryPrimitives.WriteSingleLittleEndian(bytes[72..],bounds.Extra.W);
    }
    private static int Align(int n)=>checked((n+15)&~15);
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static InvalidDataException Invalid(string message)=>new(message);
}

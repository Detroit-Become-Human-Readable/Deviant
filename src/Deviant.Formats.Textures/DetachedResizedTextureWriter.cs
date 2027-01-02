using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Formats.Containers;

namespace Deviant.Formats.Textures;

/// <summary>A detached buffer only. The original extent is receipt metadata; the new bytes
/// have not been assigned an archive location or proven loadable by the native game.</summary>
public sealed record DetachedResizedTextureCandidate(SourceExtent OriginalExtent, string CandidateSha256,
    string DecodedSha256, ReadOnlyMemory<byte> StoredBytes, IReadOnlyList<int> ChangedSegments)
{
    public string NativeWrite => "Unsupported";
}

/// <summary>Opt-in reconstruction of the canonical zero-aligned ETF_RAW_/SEGS v1 layout.
/// Supports size changes in compressed chunks while retaining segmentation and all unedited streams.
/// It is separate from the v1 literal/exact-size edit contract.</summary>
public static class DetachedResizedTextureWriter
{
    private const int Wrapper = TextureBufferPatternInspector.HeaderLength;
    public static DetachedResizedTextureCandidate Rewrite(ReadOnlySpan<byte> original,
        ResourceIdentity identity, SourceRevision revision, SourceExtent extent, uint resourceType,
        int expectedDecodedLength, IReadOnlyList<TextureDecodedRangeEdit> edits, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(identity); ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(extent); ArgumentNullException.ThrowIfNull(edits);
        token.ThrowIfCancellationRequested();
        if (resourceType != 2229 || identity.MemberPath != null || identity.Ordinal < 0 ||
            string.IsNullOrWhiteSpace(identity.IndexContentId) || identity.IndexContentId != revision.IndexContentId ||
            !DetachedTextureBufferWriter.SafeRelativeSource(extent.RelativeSource) || extent.Length != original.Length ||
            extent.Offset < 0 || extent.Offset > long.MaxValue - TextureBufferPatternInspector.MaximumStoredBytes ||
            extent.PayloadSha256 is not {Length:64} sourceHash || original.Length is < Wrapper or > TextureBufferPatternInspector.MaximumStoredBytes ||
            expectedDecodedLength is < 1 or > TextureBufferPatternInspector.MaximumDecodedBytes ||
            edits.Count is < 1 or > DetachedTextureBufferWriter.MaximumEdits)
            throw Error("Invalid resize source, extent, type or bounds.");
        var source = original.ToArray();
        if (!StringComparer.OrdinalIgnoreCase.Equals(Hash(source),sourceHash))throw Error("The original texture digest changed.");
        var before=Parse(source,extent);
        var segs=before.Segments;
        CheckCanonical(source,segs);
        var desired=segs.DecodedPrefix.ToArray();
        int priorEnd=0;
        foreach(var edit in edits.OrderBy(e=>e?.Offset??int.MinValue))
        {
            token.ThrowIfCancellationRequested();
            if(edit==null || edit.Offset<priorEnd || edit.Replacement.Length<1 ||
                edit.Offset>expectedDecodedLength-edit.Replacement.Length || edit.OriginalSha256 is not {Length:64} ||
                !StringComparer.OrdinalIgnoreCase.Equals(Hash(segs.DecodedPrefix.AsSpan(edit.Offset,edit.Replacement.Length)),edit.OriginalSha256))
                throw Error("The decoded edit is stale, empty, overlapping or outside the original mip.");
            edit.Replacement.Span.CopyTo(desired.AsSpan(edit.Offset));
            priorEnd=checked(edit.Offset+edit.Replacement.Length);
        }

        // Keep the decoded words and compression kinds. Never reinterpret a 64 KiB
        // zero word as a compressed length, nor insert opaque bytes to force a fit.
        var segments = new List<(byte[] Bytes,int Offset,bool Compressed,bool Changed)>(segs.Chunks.Count);
        var changed=new List<int>();
        int span=0;
        foreach(var chunk in segs.Chunks)
        {
            token.ThrowIfCancellationRequested();
            int oldOffset=checked((int)(chunk.PhysicalExtent.Offset-extent.Offset));
            var encoded=source.AsSpan(oldOffset,checked((int)chunk.PhysicalExtent.Length)).ToArray();
            bool compressed=(chunk.EncodedOffsetTag&1)!=0;
            if(compressed&&!DetachedTextureBufferWriter.InflatesExactly(encoded,chunk.DecodedBytes,token))
                throw Error("The original compressed segment is not exactly one validated zlib stream.");
            var target=desired.AsSpan(checked((int)chunk.DecodedExtent.Offset),chunk.DecodedLength);
            bool modified=!target.SequenceEqual(chunk.DecodedBytes);
            if(modified)
            {
                changed.Add(chunk.Ordinal);
                if(compressed)
                {
                    using var output=new MemoryStream();
                    using(var zlib=new ZLibStream(output,CompressionLevel.Optimal,leaveOpen:true))zlib.Write(target);
                    if(output.Length is <1 or >ushort.MaxValue)throw Error("The changed compressed segment exceeds its 16-bit length field.");
                    encoded=output.ToArray();
                    if(!DetachedTextureBufferWriter.InflatesExactly(encoded,target,token))throw Error("The resized zlib segment failed strict validation.");
                }
                else encoded=target.ToArray();
            }
            span=Align(span);
            if(encoded.Length>TextureBufferPatternInspector.MaximumStoredBytes-Wrapper-segs.DataStartOffset-span)
                throw Error("The reconstructed ETF exceeds the stored-byte limit.");
            segments.Add((encoded,span,compressed,modified));span=checked(span+encoded.Length);
        }
        int dataStart=checked(Wrapper+segs.DataStartOffset);
        var result=new byte[checked(dataStart+span)];
        source.AsSpan(0,dataStart).CopyTo(result); // every opaque header byte stays intact
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(TextureBufferPatternInspector.CandidateLengthWordOffset),(uint)(result.Length-Wrapper));
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(Wrapper+12),(uint)span);
        for(int i=0;i<segments.Count;i++)
        {
            token.ThrowIfCancellationRequested();
            var segment=segments[i];int entry=Wrapper+SegsContainerReader.HeaderLength+i*SegsContainerReader.TableEntryLength;
            ushort length=segment.Compressed?checked((ushort)segment.Bytes.Length):segs.Chunks[i].CompressedLength;
            BinaryPrimitives.WriteUInt16LittleEndian(result.AsSpan(entry),length);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(entry+4),(uint)(segment.Offset+(segment.Compressed?1:0)));
            segment.Bytes.CopyTo(result.AsSpan(dataStart+segment.Offset));
        }
        string newHash=Hash(result);
        var reopened=Parse(result,extent with{Length=result.Length,PayloadSha256=newHash}).Segments;
        CheckCanonical(result,reopened);
        if(!reopened.DecodedPrefix.AsSpan().SequenceEqual(desired)||reopened.Chunks.Count!=segs.Chunks.Count ||
            !result.AsSpan(0,21).SequenceEqual(source.AsSpan(0,21)) || !result.AsSpan(25,7).SequenceEqual(source.AsSpan(25,7)))
            throw Error("Reopened resized texture did not reproduce the exact edit.");
        for(int i=0;i<segments.Count;i++)
        {
            token.ThrowIfCancellationRequested();
            var a=segs.Chunks[i];var b=reopened.Chunks[i];var expected=segments[i];
            int newOffset=checked((int)(b.PhysicalExtent.Offset-extent.Offset));
            int oldOffset=checked((int)(a.PhysicalExtent.Offset-extent.Offset));
            if(a.DecodedExtent!=b.DecodedExtent || a.DecodedLengthWord!=b.DecodedLengthWord ||
                (a.EncodedOffsetTag&1)!=(b.EncodedOffsetTag&1) || b.RelativeOffset!=expected.Offset ||
                b.PhysicalExtent.Length!=expected.Bytes.Length || !result.AsSpan(newOffset,expected.Bytes.Length).SequenceEqual(expected.Bytes) ||
                !expected.Changed&&!result.AsSpan(newOffset,expected.Bytes.Length).SequenceEqual(source.AsSpan(oldOffset,(int)a.PhysicalExtent.Length)))
                throw Error("The reconstructed segment table or unedited stream changed unexpectedly.");
        }
        token.ThrowIfCancellationRequested();
        return new(extent,newHash,Hash(desired),result,changed.AsReadOnly());

        TextureBufferPatternInspection Parse(byte[] bytes, SourceExtent origin)
        {
            var parsed=new TextureBufferPatternInspector().Parse(bytes,identity,revision,origin,resourceType,
                TextureBufferPatternProfile.ObservedEtfSeGsCandidateV1,cancellationToken:token).Value;
            if(parsed is null || parsed.Kind!=TextureBufferPatternKind.Raw || parsed.Segments.RawSuffix.Length!=0 ||
                parsed.Segments.DeclaredDecodedLength!=expectedDecodedLength || parsed.Segments.ActualDecodedLength!=expectedDecodedLength)
                throw Error("The ETF is not a complete supported raw SEGS buffer.");
            return parsed;
        }
        void CheckCanonical(byte[] bytes,SegsDocument document)
        {
            if(bytes.Length!=Wrapper+document.DataStartOffset+document.DeclaredCompressedSpan ||
                bytes.AsSpan(Wrapper+document.TableEndOffset,document.DataStartOffset-document.TableEndOffset).IndexOfAnyExcept((byte)0)>=0)
                throw Error("The original ETF has unknown table padding or suffix bytes.");
            int end=0;
            foreach(var chunk in document.Chunks)
            {
                token.ThrowIfCancellationRequested();
                int aligned=Align(end);
                if(chunk.RelativeOffset!=aligned || bytes.AsSpan(Wrapper+document.DataStartOffset+end,aligned-end).IndexOfAnyExcept((byte)0)>=0)
                    throw Error("The ETF has noncanonical physical order, oversized gaps or nonzero alignment bytes.");
                end=checked(aligned+(int)chunk.PhysicalExtent.Length);
            }
            if(end!=document.DeclaredCompressedSpan)throw Error("The ETF has an unqualified terminal gap.");
        }
    }
    private static int Align(int n)=>checked(n+15)&~15;
    private static string Hash(ReadOnlySpan<byte> data)=>Convert.ToHexStringLower(SHA256.HashData(data));
    private static TextureFormatException Error(string message)=>new("DetachedResizedTextureUnsupported",message);
}
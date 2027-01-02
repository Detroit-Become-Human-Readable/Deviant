using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Core;
using Microsoft.Win32.SafeHandles;

namespace Deviant.Archives;

/// <summary>An un-applied detached index/append preview. No full archive content receipt, native
/// loader proof, physical write authorization or verified sidecar interpretation is implied.</summary>
public sealed record ArchiveAppendPreview(ResourceRecord OriginalRow, ResourceRecord ProposedRow,
    string OriginalIndexSha256, string ProposedIndexSha256, string PhysicalSourceStamp,
    string OriginalPayloadSha256, string ProposedPayloadSha256, long OriginalVolumeLength,
    long NewVolumeLength, int AlignmentPadding, ReadOnlyMemory<byte> IndexBytes,
    ReadOnlyMemory<byte> AppendBytes, IReadOnlyList<ContentFileDigest> Sidecars)
{
    public string PayloadProfile { get; init; } = "ETF_RAW_";
    // The index fields are unsigned; native loader signed boundary behavior is not qualified.
    public bool CrossesSigned32BitBoundary => NewVolumeLength > int.MaxValue;
    public string NativeWrite => "Unsupported";
    public string NativeCompatibility => "Unverified";
    public string SidecarSemantics => "Unresolved";
    public string SourceScope => "ExactIndexAndSelectedStoredExtentOnly";
}

/// <summary>Read-only planning for a real PC v18 index. Copies the bounded index and candidate payload,
/// never the multi-gigabyte volume. Caller must separately qualify native payload semantics.</summary>
public static class ArchiveAppendPlanner
{
    public const int MaximumRecords=500_000;
    public const int MaximumIndexBytes=16*1024*1024;
    public const int MaximumPayloadBytes=16*1024*1024;
    public const int MaximumSidecarBytes=32*1024*1024;
    public static Task<ArchiveAppendPreview> PreviewRawTextureAsync(ArchiveSnapshot snapshot,
        long ordinal,string expectedOriginalSha256,ReadOnlyMemory<byte> replacement,string expectedReplacementSha256,
        int alignment,CancellationToken token=default)
        => PreviewAsync(snapshot,ordinal,expectedOriginalSha256,replacement,expectedReplacementSha256,alignment,false,token);

    /// <summary>Plans an unchanged-alternative-size SEGS type-29 replacement. This validates
    /// the stored framing only; caller must independently qualify all decoded native contents.
    /// No bytes are written to the live index, volume or dependency sidecars.</summary>
    public static Task<ArchiveAppendPreview> PreviewNativeContainerAsync(ArchiveSnapshot snapshot,
        long ordinal,string expectedOriginalSha256,ReadOnlyMemory<byte> replacement,string expectedReplacementSha256,
        int alignment,CancellationToken token=default)
        => PreviewAsync(snapshot,ordinal,expectedOriginalSha256,replacement,expectedReplacementSha256,alignment,true,token);

    private static async Task<ArchiveAppendPreview> PreviewAsync(ArchiveSnapshot snapshot,
        long ordinal,string expectedOriginalSha256,ReadOnlyMemory<byte> replacement,string expectedReplacementSha256,
        int alignment,bool nativeContainer,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(snapshot);token.ThrowIfCancellationRequested();
        if(alignment is <1 or >4096 || (alignment&(alignment-1))!=0)throw Error("InvalidAlignment","Choose a bounded power-of-two alignment.");
        if(snapshot.Version!=IndexLayout.SupportedVersion || snapshot.Records.Count is <1 or >MaximumRecords ||
            snapshot.IndexStamp.Length is <105 or >MaximumIndexBytes || !snapshot.IndexStamp.Reliable ||
            !snapshot.ReliableVolumeStamps || snapshot.Volumes.Count is <1 or >1024 ||
            snapshot.PhysicalSourceStamp!=SourceIdentity.PhysicalStamp(snapshot.Volumes) ||
            ordinal<0 || ordinal>=snapshot.Records.Count || replacement.Length is <32 or >MaximumPayloadBytes)
            throw Error("AppendPreviewLimit","The selected archive or replacement does not meet preview bounds.");
        var row=snapshot.Records[(int)ordinal];
        var name=Path.GetFileNameWithoutExtension(snapshot.IndexPath);
        if(row.Type!=(nativeContainer?29u:2229u) || row.Flags is not(0 or 1) ||
            (nativeContainer?row.AlternativeSize==0:row.AlternativeSize!=0) ||
            row.Validity!=ResourceValidity.Valid || row.StoredSize is <32 or >MaximumPayloadBytes ||
            row.VolumeName!=IndexLayout.VolumeName(name,row.Package) ||
            snapshot.Records.Count(r=>r.Type==row.Type&&r.Id==row.Id)!=1)
            throw Error("AppendPreviewRowUnsupported","The target row is not one unique observed payload-profile entry.");
        var matches=snapshot.Volumes.Where(v=>v.Package==row.Package).Take(2).ToArray();
        if(matches.Length!=1 || matches[0].RelativeName!=row.VolumeName || !matches[0].Stamp.Exists ||
            !matches[0].Stamp.Reliable || !IndexLayout.InBounds(row.Offset,row.StoredSize,matches[0].Stamp.Length))
            throw Error("AppendPreviewSourceMismatch","The selected indexed extent is unavailable.");
        var volume=matches[0];
        foreach(var other in snapshot.Records)
        {
            token.ThrowIfCancellationRequested();
            if(other.Ordinal==ordinal || other.Package!=row.Package || other.StoredSize<=0)continue;
            if(!IndexLayout.InBounds(other.Offset,other.StoredSize,volume.Stamp.Length) ||
                other.Offset<row.Offset+row.StoredSize&&row.Offset<other.Offset+other.StoredSize)
                throw Error("AppendPreviewOverlap","The selected volume contains an invalid or overlapping target extent.");
        }
        long offset=checked((volume.Stamp.Length+alignment-1)&~(long)(alignment-1));
        long end=checked(offset+replacement.Length);
        if(offset>uint.MaxValue || end>uint.MaxValue)throw Error("AppendPreviewFieldOverflow","The planned extent exceeds the PC v18 field bounds.");
        byte[] append=replacement.ToArray();
        if(!ValidEnvelope(append) || Hash(append)!=expectedReplacementSha256)throw Error("AppendPreviewPayloadMismatch","Replacement digest or qualified envelope differs.");

        var provider=new FileRevisionProvider();
        using var index=SourceIdentity.OpenPinned(snapshot.IndexPath);
        using var source=SourceIdentity.OpenPinned(volume.FilePath);
        SourceIdentity.EnsureUnchanged(provider,index,snapshot.IndexPath,snapshot.IndexStamp);
        SourceIdentity.EnsureUnchanged(provider,source,volume.FilePath,volume.Stamp);
        var sidecars=new List<(string Path,FileStamp Stamp,SafeFileHandle? Handle)>();
        try
        {
            foreach(string ext in new[]{".dep",".dbg"})
            {
                string path=Path.ChangeExtension(snapshot.IndexPath,ext);var stamp=provider.Capture(path);
                if(stamp.Error!=null || stamp.Exists&&(!stamp.Reliable||stamp.Length<0||stamp.Length>MaximumSidecarBytes))
                    throw Error("AppendPreviewSidecarLimit","A sidecar cannot be bounded and pinned for preview.");
                SafeFileHandle? handle=stamp.Exists?SourceIdentity.OpenPinned(path):null;
                sidecars.Add((path,stamp,handle));
                if(handle!=null)SourceIdentity.EnsureUnchanged(provider,handle,path,stamp);
            }
            byte[] originalIndex=await Read(index,0,checked((int)snapshot.IndexStamp.Length),token).ConfigureAwait(false);
            if(Hash(originalIndex)!=snapshot.IndexContentId)throw Error("SourceChanged","The current index digest changed.");
            var nextIndex=new byte[originalIndex.Length];IndexLayout.WriteIndex(nextIndex,snapshot);
            if(!nextIndex.AsSpan().SequenceEqual(originalIndex))throw Error("SourceChanged","The snapshot no longer serializes the exact original index.");
            byte[] stored=await Read(source,row.Offset,checked((int)row.StoredSize),token).ConfigureAwait(false);
            if(!ValidEnvelope(stored)||Hash(stored)!=expectedOriginalSha256)throw Error("AppendPreviewPayloadMismatch","Original stored payload digest or envelope changed.");
            var proposed=row with{Offset=offset,StoredSize=append.Length};
            IndexLayout.WriteRecord(nextIndex.AsSpan(IndexLayout.HeaderLength+checked((int)ordinal)*IndexLayout.RecordLength,IndexLayout.RecordLength),proposed,ordinal);
            var receipts=new List<ContentFileDigest>();
            foreach(var s in sidecars)
            {
                token.ThrowIfCancellationRequested();
                if(s.Handle!=null)
                {
                    string hash=await SourceIdentity.HashAsync(s.Handle,s.Stamp.Length,token).ConfigureAwait(false);
                    SourceIdentity.EnsureUnchanged(provider,s.Handle,s.Path,s.Stamp);
                    receipts.Add(new("sidecar",null,Path.GetFileName(s.Path),s.Stamp.Length,hash));
                }
                else
                {
                    if(!SourceIdentity.SameStamp(s.Stamp,provider.Capture(s.Path)))throw Error("SourceChanged","A sidecar appeared during preview.");
                    receipts.Add(new("absent-sidecar",null,Path.GetFileName(s.Path),0,""));
                }
            }
            SourceIdentity.EnsureUnchanged(provider,index,snapshot.IndexPath,snapshot.IndexStamp);
            SourceIdentity.EnsureUnchanged(provider,source,volume.FilePath,volume.Stamp);
            foreach(var v in snapshot.Volumes)
            {
                token.ThrowIfCancellationRequested();
                if(!SourceIdentity.SameStamp(v.Stamp,provider.Capture(v.FilePath)))throw Error("SourceChanged","An archive volume changed during preview.");
            }
            token.ThrowIfCancellationRequested();
            return new ArchiveAppendPreview(row,proposed,snapshot.IndexContentId,Hash(nextIndex),snapshot.PhysicalSourceStamp,
                expectedOriginalSha256,expectedReplacementSha256,volume.Stamp.Length,end,checked((int)(offset-volume.Stamp.Length)),
                nextIndex,append,receipts.AsReadOnly()){PayloadProfile=nativeContainer?"SEGS_TYPE29":"ETF_RAW_"};
        }
        finally{foreach(var s in sidecars)s.Handle?.Dispose();}
        bool ValidEnvelope(ReadOnlySpan<byte> bytes)=>nativeContainer?SegsEnvelope(bytes,row.AlternativeSize):RawEnvelope(bytes);
    }
    private static bool SegsEnvelope(ReadOnlySpan<byte> bytes,uint alternative)
    {
        if(bytes.Length<32||!bytes[..4].SequenceEqual("segs"u8)||
            BinaryPrimitives.ReadUInt16LittleEndian(bytes[4..])!=1)return false;
        int count=BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]);
        uint decoded=BinaryPrimitives.ReadUInt32LittleEndian(bytes[8..]),
            span=BinaryPrimitives.ReadUInt32LittleEndian(bytes[12..]);
        if(count is <1 or >2048||decoded==0||decoded>64<<20||span==0)return false;
        int start=(16+8*count+15)&~15;
        if(start>bytes.Length||span>(uint)(bytes.Length-start)||bytes.Length-start-span!=alternative)return false;
        long total=0,end=0;
        for(int i=0;i<count;i++)
        {
            var entry=bytes.Slice(16+i*8,8);
            uint stored=BinaryPrimitives.ReadUInt16LittleEndian(entry),
                length=BinaryPrimitives.ReadUInt16LittleEndian(entry[2..]),
                tag=BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]),offset=tag&~1u;
            if(length==0)length=65536;
            if((tag&1)==0){if(stored==0)stored=65536;if(stored!=length)return false;}
            else if(stored==0)return false;
            if(offset<end||offset>span||stored>span-offset)return false;
            end=(long)offset+stored;total+=length;
        }
        return total==decoded&&end==span;
    }
    private static bool RawEnvelope(ReadOnlySpan<byte> bytes)=>bytes.Length>=32&&bytes[..13].SequenceEqual("QZIP\0ETF_RAW_"u8)&&
        BinaryPrimitives.ReadUInt32LittleEndian(bytes[21..])==bytes.Length-32;
    private static async Task<byte[]> Read(SafeFileHandle source,long offset,int length,CancellationToken token)
    {
        var result=new byte[length];int at=0;
        while(at<length)
        {
            token.ThrowIfCancellationRequested();int n=await RandomAccess.ReadAsync(source,result.AsMemory(at),offset+at,token).ConfigureAwait(false);
            if(n==0)throw Error("SourceChanged","The selected source ended during preview.");at+=n;
        }
        return result;
    }
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static ArchiveException Error(string code,string message)=>new(code,message);
}
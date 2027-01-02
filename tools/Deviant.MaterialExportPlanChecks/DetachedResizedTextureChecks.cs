using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Archives;
using Deviant.Core;
using Deviant.Formats.Containers;
using Deviant.Formats.Textures;

internal static class DetachedResizedTextureChecks
{
    private static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
    private static int Align(int n) => (n+15)&~15;
    private static void Need(bool value,string label){if(!value)throw new InvalidDataException(label);}
    private static void Reject(Action action){try{action();}catch(TextureFormatException){return;}throw new InvalidOperationException("Expected resize refusal.");}
    private static byte[] Compress(byte[] bytes){using var ms=new MemoryStream();using(var z=new ZLibStream(ms,CompressionLevel.Optimal,true))z.Write(bytes);return ms.ToArray();}
    private static byte[] Fixture(byte[][] decoded,bool[] compressed,int extraGap=0)
    {
        byte[][] stored=decoded.Select((x,i)=>compressed[i]?Compress(x):x.ToArray()).ToArray();
        int start=32+Align(16+8*stored.Length); int span=0; var offsets=new int[stored.Length];
        for(int i=0;i<stored.Length;i++){span=Align(span)+(i==1?extraGap:0);offsets[i]=span;span+=stored[i].Length;}
        var bytes=new byte[start+span];"QZIP\0ETF_RAW_"u8.CopyTo(bytes);bytes.AsSpan(13,8).Fill(0x35);bytes.AsSpan(25,7).Fill(0x6a);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(21),(uint)(bytes.Length-32));"segs"u8.CopyTo(bytes.AsSpan(32));
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(36),1);BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(38),(ushort)stored.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(40),(uint)decoded.Sum(x=>x.Length));BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44),(uint)span);
        for(int i=0;i<stored.Length;i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(48+8*i),(ushort)(stored[i].Length==65536?0:stored[i].Length));
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(50+8*i),(ushort)(decoded[i].Length==65536?0:decoded[i].Length));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(52+8*i),(uint)(offsets[i]+(compressed[i]?1:0)));
            stored[i].CopyTo(bytes.AsSpan(start+offsets[i]));
        }
        return bytes;
    }
    internal static void Run()
    {
        var identity=new ResourceIdentity(new string('a',64),77);var revision=new SourceRevision(identity.IndexContentId,new string('b',64));
        byte[] random=new byte[4096];new Random(122).NextBytes(random);
        byte[][] input=[new byte[65536],random,new byte[4096],new byte[31]];bool[] compressed=[false,true,true,false];
        var source=Fixture(input,compressed);var saved=source.ToArray();var decoded=input.SelectMany(x=>x).ToArray();
        SourceExtent Extent(byte[] bytes)=>new("synthetic.dat",91,bytes.Length,Hash(bytes));
        TextureDecodedRangeEdit Edit(int offset,byte[] bytes)=>new(offset,Hash(decoded.AsSpan(offset,bytes.Length)),bytes);
        DetachedResizedTextureCandidate Rewrite(IReadOnlyList<TextureDecodedRangeEdit> edits,byte[]? bytes=null,SourceExtent? extent=null,CancellationToken token=default)
             =>DetachedResizedTextureWriter.Rewrite(bytes??source,identity,revision,extent??Extent(bytes??source),2229,decoded.Length,edits,token);
        SegsDocument Parse(byte[] bytes)=>new TextureBufferPatternInspector().Parse(bytes,identity,revision,Extent(bytes),2229,
            TextureBufferPatternProfile.ObservedEtfSeGsCandidateV1).Value!.Segments;
        var before=Parse(source);
        var shortEdit=Edit(65536,new byte[4096]);var shortResult=Rewrite([shortEdit]);
        var longEdit=Edit(65536+4096,random);var longResult=Rewrite([longEdit]);
        Need(shortResult.StoredBytes.Length<source.Length && longResult.StoredBytes.Length>source.Length,"Expected actual size changes.");
        var multi=Rewrite([Edit(3,[0x92]),shortEdit,longEdit]);var after=Parse(multi.StoredBytes.ToArray());
        byte[] want=decoded.ToArray();want[3]=0x92;shortEdit.Replacement.Span.CopyTo(want.AsSpan(shortEdit.Offset));longEdit.Replacement.Span.CopyTo(want.AsSpan(longEdit.Offset));
        Need(after.DecodedPrefix.SequenceEqual(want)&&multi.DecodedSha256==Hash(want)&&multi.OriginalExtent==Extent(source)&&
            multi.ChangedSegments.SequenceEqual([0,1,2])&&multi.StoredBytes.Span[..21].SequenceEqual(source.AsSpan(0,21))&&
            multi.StoredBytes.Span.Slice(25,7).SequenceEqual(source.AsSpan(25,7))&&
            multi.StoredBytes.Span.SequenceEqual(Rewrite([longEdit,shortEdit,Edit(3,[0x92])]).StoredBytes.Span)&&source.SequenceEqual(saved),"Detached multi-edit proof.");
        var oldTail=before.Chunks[3];var newTail=after.Chunks[3];
        Need(source.AsSpan((int)(oldTail.PhysicalExtent.Offset-91),(int)oldTail.PhysicalExtent.Length).SequenceEqual(
            multi.StoredBytes.Span.Slice((int)(newTail.PhysicalExtent.Offset-91),(int)newTail.PhysicalExtent.Length)),"Unchanged stored stream changed.");
        var noOp=Rewrite([Edit(0,[0])]);Need(noOp.StoredBytes.Span.SequenceEqual(source)&&noOp.ChangedSegments.Count==0,"No-op changed canonical bytes.");
        var gap=Fixture(input,compressed,16);Reject(()=>Rewrite([shortEdit],gap));
        var allZero=new byte[65536];var tooNoisy=new byte[65536];new Random(149).NextBytes(tooNoisy);
        var full=Fixture([allZero],[true]);
        Reject(()=>DetachedResizedTextureWriter.Rewrite(full,identity,revision,Extent(full),2229,65536,
            [new(0,Hash(allZero),tooNoisy)]));
        var paddedTable=Fixture([new byte[64],new byte[64],new byte[64]],[true,true,true]);paddedTable[72]=0xa6;
        Reject(()=>DetachedResizedTextureWriter.Rewrite(paddedTable,identity,revision,Extent(paddedTable),2229,192,
            [new(0,Hash(new byte[1]),new byte[]{1})]));
        var opaque=source.ToArray();int data=32+before.DataStartOffset;int index=before.Chunks[1].RelativeOffset+(int)before.Chunks[1].PhysicalExtent.Length;
        Need(index<before.Chunks[2].RelativeOffset,"Expected alignment gap.");opaque[data+index]=0xfe;Reject(()=>Rewrite([shortEdit],opaque));
        var suffix=source.Concat(new byte[]{0x42}).ToArray();BinaryPrimitives.WriteUInt32LittleEndian(suffix.AsSpan(21),(uint)(suffix.Length-32));Reject(()=>Rewrite([shortEdit],suffix));
        Reject(()=>Rewrite([shortEdit with{OriginalSha256=new string('0',64)}]));Reject(()=>Rewrite([shortEdit],extent:Extent(source) with{PayloadSha256=new string('0',64)}));
        Reject(()=>Rewrite([Edit(0,[1,2]),Edit(1,[3])]));Reject(()=>Rewrite([new(-1,new string('0',64),new byte[]{1})]));Reject(()=>Rewrite([]));
        try{Rewrite([shortEdit],token:new(true));throw new InvalidOperationException("Cancellation ignored.");}catch(OperationCanceledException){}
        Console.WriteLine("PASS variable-length ETF: shorter, longer, mixed edits, exact unchanged streams, no-op, canonical offsets, opaque gap/suffix/stale/overlap/cancel refused.");
    }
    internal static async Task CheckAppendReplacementAsync()
    {
        byte[] random=new byte[4096];new Random(122).NextBytes(random);
        byte[][] chunks=[random,new byte[4096]];
        var original=Fixture(chunks,[true,true]); var other=new byte[]{7,8,9,10};
        byte[] volume=[..new byte[]{3,2,1},..original,..other];
        byte[] idx=new byte[105+56];"QUANTICDREAMTABINDEX"u8.CopyTo(idx);
        BinaryPrimitives.WriteUInt32BigEndian(idx.AsSpan(20),18);BinaryPrimitives.WriteUInt32BigEndian(idx.AsSpan(101),2);
        void Row(byte[] bytes,int ordinal,uint type,uint flags,uint id,uint offset,uint size,uint alternate)
        {uint[] words=[type,flags,id,offset,size,alternate,0];for(int i=0;i<words.Length;i++)BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(105+28*ordinal+4*i),words[i]);}
        Row(idx,0,2229,0,7,3,(uint)original.Length,0);Row(idx,1,1234,0,8,(uint)(3+original.Length),(uint)other.Length,0);
        var temp=Directory.CreateTempSubdirectory("Deviant-resize-append-");var dirs=new List<DirectoryInfo>();var files=new List<string>();
        try
        {
            async Task<ArchiveSnapshot> Open(string name,byte[] index,byte[] data)
            {
                var d=temp.CreateSubdirectory(name);dirs.Add(d);
                foreach(var (filename,content) in new[]{("fixture.idx",index),("fixture.dat",data)})
                {var p=Path.Combine(d.FullName,filename);using var f=new FileStream(p,FileMode.CreateNew,FileAccess.Write);files.Add(p);f.Write(content);}
                return await new ArchiveReader().OpenAsync(Path.Combine(d.FullName,"fixture.idx"));
            }
            var snapshot=await Open("original",idx,volume);var receipt=await ArchiveVerifier.VerifyContentAsync(snapshot);
            var flagsIndex=idx.ToArray();Row(flagsIndex,0,2229,1,7,3,(uint)original.Length,0);
            var flagsSnapshot=await Open("flagged",flagsIndex,volume);var flagsReceipt=await ArchiveVerifier.VerifyContentAsync(flagsSnapshot);
            var altIndex=idx.ToArray();Row(altIndex,0,2229,0,7,3,(uint)original.Length,(uint)original.Length);
            var altSnapshot=await Open("alternate",altIndex,volume);var altReceipt=await ArchiveVerifier.VerifyContentAsync(altSnapshot);
            byte[] source29=[..original.AsSpan(32),7,8,9,10];
            byte[] replacement29=[..Fixture([new byte[4096],random],[true,true]).AsSpan(32),7,8,9,10];
            byte[] vol29=[..new byte[]{3,2,1},..source29,..other];
            var idx29=idx.ToArray();Row(idx29,0,29,1,7,3,(uint)source29.Length,4);
            Row(idx29,1,1234,0,8,(uint)(3+source29.Length),(uint)other.Length,0);
            var snap29=await Open("segs29",idx29,vol29);
            if(snap29.IndexStamp.Reliable&&snap29.ReliableVolumeStamps)
            {
                var p29=await ArchiveAppendPlanner.PreviewNativeContainerAsync(snap29,0,Hash(source29),replacement29,Hash(replacement29),16);
                var expected29=idx29.ToArray();Row(expected29,0,29,1,7,(uint)p29.ProposedRow.Offset,(uint)replacement29.Length,4);
                Need(p29.PayloadProfile=="SEGS_TYPE29"&&p29.IndexBytes.Span.SequenceEqual(expected29)&&
                    p29.AppendBytes.Span.SequenceEqual(replacement29)&&p29.ProposedRow.AlternativeSize==4&&
                    !p29.CrossesSigned32BitBoundary&&p29.NativeWrite=="Unsupported"&&p29.SidecarSemantics=="Unresolved",
                    "SEGS native preview changed unqualified index fields.");
                async Task Reject29(Func<Task> action){try{await action();}catch(ArchiveException){return;}throw new InvalidOperationException("Expected SEGS preview refusal.");}
                await Reject29(()=>ArchiveAppendPlanner.PreviewRawTextureAsync(snap29,0,Hash(source29),replacement29,Hash(replacement29),16));
                await Reject29(()=>ArchiveAppendPlanner.PreviewNativeContainerAsync(snapshot,0,Hash(original),replacement29,Hash(replacement29),16));
                await Reject29(()=>ArchiveAppendPlanner.PreviewNativeContainerAsync(snap29,0,Hash(source29),replacement29[..^1],Hash(replacement29.AsSpan(0,replacement29.Length-1)),16));
                var broken29=replacement29.ToArray();broken29[12]^=1;
                await Reject29(()=>ArchiveAppendPlanner.PreviewNativeContainerAsync(snap29,0,Hash(source29),broken29,Hash(broken29),16));
                broken29=replacement29.ToArray();BinaryPrimitives.WriteUInt32LittleEndian(broken29.AsSpan(28),1);
                await Reject29(()=>ArchiveAppendPlanner.PreviewNativeContainerAsync(snap29,0,Hash(source29),broken29,Hash(broken29),16));
                Need(File.ReadAllBytes(snap29.IndexPath).SequenceEqual(idx29)&&File.ReadAllBytes(snap29.Volumes.Single().FilePath).SequenceEqual(vol29),
                    "SEGS native preview wrote source files.");
                Console.WriteLine("PASS detached SEGS type29 append preview: exact row, suffix, wrong-profile, truncation, malformed span and overlap refusal.");
            }
            var id=new ResourceIdentity(snapshot.IndexContentId,0);var rev=new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp);
            var origin=new SourceExtent("fixture.dat",3,original.Length,Hash(original));
            var expected=chunks.SelectMany(x=>x).ToArray();
            var inputs=new Dictionary<uint,ReadOnlyMemory<byte>>{{0,volume}};
            foreach(var (label,offset,bytes) in new (string,int,byte[])[]{("shrink",0,new byte[4096]),("grow",4096,random)})
            {
                var candidate=DetachedResizedTextureWriter.Rewrite(original,id,rev,origin,2229,expected.Length,[new(offset,Hash(expected.AsSpan(offset,4096)),bytes)]);
                if(snapshot.IndexStamp.Reliable && snapshot.ReliableVolumeStamps)
                {
                    var preview=await ArchiveAppendPlanner.PreviewRawTextureAsync(snapshot,0,Hash(original),candidate.StoredBytes,candidate.CandidateSha256,16);
                    Need(preview.OriginalRow==snapshot.Records[0] && preview.AppendBytes.Span.SequenceEqual(candidate.StoredBytes.Span) &&
                        preview.NativeWrite=="Unsupported" && preview.Sidecars.Count==2 && preview.Sidecars.All(x=>x.Role=="absent-sidecar") &&
                        preview.ProposedRow.Offset==((volume.Length+15)&~15) && preview.ProposedRow.StoredSize==candidate.StoredBytes.Length,
                        "Preview did not preserve exact source/append evidence.");
                    var flagged=await ArchiveAppendPlanner.PreviewRawTextureAsync(flagsSnapshot,0,Hash(original),candidate.StoredBytes,candidate.CandidateSha256,16);
                    Need(flagged.ProposedRow.Flags==1 && flagged.NativeCompatibility=="Unverified","Preview dropped unqualified flags or claimed native compatibility.");
                    async Task RefusePreview(Func<Task> action){try{await action();}catch(ArchiveException){return;}throw new InvalidOperationException("Expected preview refusal.");}
                    await RefusePreview(()=>ArchiveAppendPlanner.PreviewRawTextureAsync(altSnapshot,0,Hash(original),candidate.StoredBytes,candidate.CandidateSha256,16));
                    await RefusePreview(()=>ArchiveAppendPlanner.PreviewRawTextureAsync(snapshot,1,Hash(other),candidate.StoredBytes,candidate.CandidateSha256,16));
                    await RefusePreview(()=>ArchiveAppendPlanner.PreviewRawTextureAsync(snapshot,0,new string('0',64),candidate.StoredBytes,candidate.CandidateSha256,16));
                    await RefusePreview(()=>ArchiveAppendPlanner.PreviewRawTextureAsync(snapshot,0,Hash(original),candidate.StoredBytes,new string('0',64),16));
                    await RefusePreview(()=>ArchiveAppendPlanner.PreviewRawTextureAsync(snapshot,0,Hash(original),candidate.StoredBytes,candidate.CandidateSha256,3));
                    try{await ArchiveAppendPlanner.PreviewRawTextureAsync(snapshot,0,Hash(original),candidate.StoredBytes,candidate.CandidateSha256,16,new(true));throw new InvalidOperationException("Preview cancellation ignored.");}catch(OperationCanceledException){}
                    Need(File.ReadAllBytes(snapshot.IndexPath).SequenceEqual(idx) && File.ReadAllBytes(snapshot.Volumes.Single().FilePath).SequenceEqual(volume),"Preview wrote source files.");
                    Console.WriteLine("PASS no-write append preview and flagged/stale/type/alternate/digest/alignment/cancel controls.");
                }
                var moved=ArchiveRelocator.AppendReplacement(snapshot,receipt,idx,inputs,0,Hash(original),candidate.StoredBytes,candidate.CandidateSha256,16);
                var reopened=await Open(label,moved.IndexBytes,moved.RelocatedVolumeBytes);
                int start=(volume.Length+15)&~15;
                var required=snapshot.Records[0] with{Offset=start,StoredSize=candidate.StoredBytes.Length};
                var independently=idx.ToArray();Row(independently,0,2229,0,7,(uint)start,(uint)candidate.StoredBytes.Length,0);
                Need(moved.OriginalRow==snapshot.Records[0] && moved.RelocatedRow==required &&
                    reopened.Records[0]==required&&reopened.Records[1]==snapshot.Records[1]&&moved.IndexBytes.SequenceEqual(independently)&&
                    moved.RelocatedVolumeBytes.AsSpan(0,volume.Length).SequenceEqual(volume)&&
                    moved.RelocatedVolumeBytes.AsSpan(volume.Length,start-volume.Length).IndexOfAnyExcept((byte)0)<0&&
                    moved.RelocatedVolumeBytes.AsSpan(start).SequenceEqual(candidate.StoredBytes.Span),"Detached row/append proof.");
                var read=await new ArchiveResourceResolver(reopened).ReadAsync(new(reopened.IndexContentId,0),0,candidate.StoredBytes.Length);
                var reread=new TextureBufferPatternInspector().Parse(read,new(reopened.IndexContentId,0),new(reopened.IndexContentId,reopened.PhysicalSourceStamp),
                    new("fixture.dat",start,read.Length,Hash(read)),2229,TextureBufferPatternProfile.ObservedEtfSeGsCandidateV1).Value!;
                var want=expected.ToArray();bytes.CopyTo(want.AsSpan(offset));Need(reread.Segments.DecodedPrefix.SequenceEqual(want),"Resized archive readback.");
                var checkedArchive=await ArchiveVerifier.VerifyContentAsync(reopened);Need(checkedArchive.IndexContentId!=receipt.IndexContentId && checkedArchive.Files.Single(x=>x.Role=="volume").Sha256==Hash(moved.RelocatedVolumeBytes),"Reopened archive content proof.");
                void Refuse(Action a){try{a();}catch(ArchiveException){return;}throw new InvalidOperationException("Expected append refusal.");}
                Refuse(()=>ArchiveRelocator.AppendReplacement(snapshot,receipt,idx,inputs,0,new string('f',64),candidate.StoredBytes,candidate.CandidateSha256,16));
                Refuse(()=>ArchiveRelocator.AppendReplacement(snapshot,receipt,idx,inputs,0,Hash(original),candidate.StoredBytes,new string('f',64),16));
                Refuse(()=>ArchiveRelocator.AppendReplacement(snapshot,receipt,idx,inputs,1,Hash(other),candidate.StoredBytes,candidate.CandidateSha256,16));
                Refuse(()=>ArchiveRelocator.AppendReplacement(flagsSnapshot,flagsReceipt,flagsIndex,inputs,0,Hash(original),candidate.StoredBytes,candidate.CandidateSha256,16));
                Refuse(()=>ArchiveRelocator.AppendReplacement(altSnapshot,altReceipt,altIndex,inputs,0,Hash(original),candidate.StoredBytes,candidate.CandidateSha256,16));
                // Undo is exact original index and unchanged volume prefix, not recompression.
                Need(idx.SequenceEqual(independently.Select((b,i)=>i>=105+12&&i<105+20?idx[i]:b)) && volume.SequenceEqual(moved.RelocatedVolumeBytes.AsSpan(0,volume.Length).ToArray()),"Source prefix changed.");
                Console.WriteLine($"PASS detached PC v18 {label}: {original.Length}->{candidate.StoredBytes.Length} bytes, reopened row and decoded data exact.");
            }
        }
        finally
        {
            foreach(var f in files)File.Delete(f);foreach(var d in dirs) d.Delete();temp.Delete();
        }
    }
}
using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Scenes;
using Deviant.Formats.Containers;

internal static class NativeIdentityCoverageChecks
{
    internal static async Task RunAsync(string index,bool largerOnly=false,bool prefixOnly=false)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(4));var token=deadline.Token;
        var snapshot=await new ArchiveReader().OpenAsync(index,cancellationToken:token);
        Need(snapshot.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","Unpinned index.");
        var provider=new FileRevisionProvider();string path=Path.ChangeExtension(snapshot.IndexPath,".dep");var stamp=provider.Capture(path);
        Need(stamp.Reliable&&stamp.Length==26030856,"Unexpected DEP extent.");
        byte[] dep=await File.ReadAllBytesAsync(path,token);
        Need(Convert.ToHexStringLower(SHA256.HashData(dep))=="c47f0fde7bd550ac88fca73ce67c97500460b788af5add98d18e756892ffee9e","Unpinned dependency table.");
        // Complete bounded cohort, not an extrapolation from a handful of examples.
        var all=snapshot.Records.Where(r=>r.Type==29).ToArray();
        const int small=16*1024*1024;
        var pool=all.Where(r=>r.Validity==ResourceValidity.Valid&&r.StoredSize>=32&&
            (largerOnly?r.StoredSize<=NativeContainerLease.MaximumStoredBytes&&r.AlternativeSize<=NativeContainerLease.MaximumDecodedBytes&&
                (r.StoredSize>small||r.AlternativeSize>small):r.StoredSize<=small&&r.AlternativeSize<=small)).ToArray();
        var selected=prefixOnly?all:pool;
        Console.WriteLine($"Native identity cohort: {selected.Length} of {all.Length} native type-29 rows, {all.Length-selected.Length} outside selected {(prefixOnly?"prefix-only":largerOnly?"larger-only":"16MiB")}/profile limits.");
        var ordinals=selected.Select(x=>x.Ordinal).ToHashSet();
        var expected=new Dictionary<long,(uint Type,uint Id)[]>();
        int at=28;
        foreach(var row in snapshot.Records)
        {
            token.ThrowIfCancellationRequested();
            Need(at+16<=dep.Length&&Word(dep,at)==row.Type&&Word(dep,at+4)==1&&Word(dep,at+8)==row.Id,"DEP owner order differs.");
            int count=checked((int)Word(dep,at+12));at+=16;
            Need((long)at+20L*count<=dep.Length,"Truncated DEP owner.");
            if(ordinals.Contains(row.Ordinal))
            {
                var pairs=new (uint,uint)[count];
                for(int i=0;i<count;i++)pairs[i]=(Word(dep,at+20*i),Word(dep,at+20*i+4));
                expected.Add(row.Ordinal,pairs);
            }
            at+=20*count;
        }
        Need(at==dep.Length&&expected.Count==selected.Length,"DEP extent or sample differs.");
        var memory=new AssetMemoryBudget(512L<<20);
        int parsed=0,exact=0,extraDirectory=0,extraDependency=0,invalid=0,duplicate=0;
        long nativeCount=0,depCount=0;
        var mismatchTypes=new Dictionary<uint,int>();
        foreach(var row in selected)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var native=prefixOnly?null:await NativeContainerLease.OpenMetadataAsync(snapshot,new(snapshot.IndexContentId,row.Ordinal),memory,token);
                var actual=prefixOnly?await ReadPrefixAsync(snapshot,row.Ordinal,token):native!.Directory.Objects.Select(x=>(Type:x.NativeType,Id:x.NativeId)).ToArray();
                native?.EnsureUnchanged();
                parsed++;
                var wanted=expected[row.Ordinal];
                nativeCount+=actual.Length;depCount+=wanted.Length;
                var actualCounts=actual.GroupBy(x=>x).ToDictionary(g=>g.Key,g=>g.Count());
                var wantedCounts=wanted.GroupBy(x=>x).ToDictionary(g=>g.Key,g=>g.Count());
                if(actualCounts.Any(x=>x.Value!=1)||wantedCounts.Any(x=>x.Value!=1))duplicate++;
                var absent=actualCounts.Where(x=>wantedCounts.GetValueOrDefault(x.Key)<x.Value).ToArray();
                var external=wantedCounts.Where(x=>actualCounts.GetValueOrDefault(x.Key)<x.Value).ToArray();
                if(absent.Length==0&&external.Length==0)exact++;
                else
                {
                    if(absent.Length>0)extraDirectory++;
                    if(external.Length>0)extraDependency++;
                    foreach(var item in absent)mismatchTypes[item.Key.Type]=mismatchTypes.GetValueOrDefault(item.Key.Type)+item.Value-wantedCounts.GetValueOrDefault(item.Key);
                    if(extraDirectory+extraDependency<=12)
                        Console.WriteLine($"MISMATCH {row.Ordinal}/{row.Id}: directory-only {string.Join(",",absent.Take(8).Select(x=>$"{x.Key.Type}/{x.Key.Id}"))}; DEP-only {string.Join(",",external.Take(8).Select(x=>$"{x.Key.Type}/{x.Key.Id}"))}");
                }
                if((largerOnly||prefixOnly)&&(parsed%128)==0)Console.WriteLine($"Identity coverage progress: {parsed} parsed / {selected.Length} selected.");
            }
            catch(ArchiveException error){invalid++;Console.WriteLine($"REFUSED {row.Ordinal}/{row.Id}: {error.Code}");}
            catch(InvalidDataException error){invalid++;Console.WriteLine($"REFUSED {row.Ordinal}/{row.Id}: {error.Message}");}
        }
        Need(parsed+invalid==selected.Length,"Coverage accounting mismatch.");
        Need(provider.Capture(path)==stamp&&memory.UsedBytes==0,"Source changed or budget leaked.");
        Console.WriteLine($"IDENTITY COVERAGE: {selected.Length} selected; {parsed} {(prefixOnly?"directory prefixes":"metadata")} parsed; {invalid} refused; {exact} exact native/DEP multisets; {extraDirectory} directory-only; {extraDependency} DEP-only; {duplicate} duplicate multisets; {nativeCount} native rows / {depCount} DEP refs.");
        Console.WriteLine("Directory-only type distribution: "+string.Join(",",mismatchTypes.OrderBy(x=>x.Key).Select(x=>$"{x.Key}:{x.Value}")));
        Console.WriteLine(prefixOnly?"Full fixed-pair directory coverage only; body frames, opaque references, allocation and registration are not proved.":"Bounded cohort only, not a globally exhaustive native ID allocation or registration proof.");
    }
    // Audit only: validate the entire outer SEGS table, then read independently
    // checksummed chunks intersecting the DC_INFO/DC_DATA headers, never frame bodies.
    private static async Task<(uint Type,uint Id)[]> ReadPrefixAsync(ArchiveSnapshot snapshot,long ordinal,CancellationToken token)
    {
        var row=snapshot.Records[checked((int)ordinal)];
        Need(row.Type==29&&row.Validity==ResourceValidity.Valid&&row.StoredSize>=32,"Unavailable native row.");
        var identity=new ResourceIdentity(snapshot.IndexContentId,ordinal);
        var revision=new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp);
        var resolver=new ArchiveResourceResolver(snapshot,new FileRevisionProvider());
        var extents=new List<SourceExtent>();
        async Task<byte[]> Read(long offset,int length)
        {
            var bytes=await resolver.ReadAsync(identity,offset,length,token);
            extents.Add(new(row.VolumeName,checked(row.Offset+offset),length,Convert.ToHexStringLower(SHA256.HashData(bytes))));
            return bytes;
        }
        var header=await Read(0,16);
        using var prefix=new MemoryStream();
        bool direct=header.AsSpan(0,5).SequenceEqual("QZIP\0"u8);
        var chunks=new List<(long Offset,int Stored,int Decoded,bool Compressed)>();
        long decodedLength=0,compressedEnd=0,logicalLength;
        if(direct) logicalLength=row.StoredSize-5;
        else
        {
            Need(header.AsSpan(0,4).SequenceEqual("segs"u8)&&U16(header,4)==1,"Unsupported SEGS prefix.");
            int count=U16(header,6);uint declared=Little(header,8),span=Little(header,12);
            Need(count>0&&declared>0&&span>0,"Invalid SEGS header.");
            int start=(16+count*8+15)&~15;
            compressedEnd=(long)start+span;
            Need(compressedEnd<=row.StoredSize,"SEGS span exceeds resource.");
            var table=await Read(16,start-16);
            long maxEnd=0;
            for(int i=0;i<count;i++)
            {
                token.ThrowIfCancellationRequested();
                int at=i*8,stored=U16(table,at),decoded=U16(table,at+2);uint tag=Little(table,at+4);
                bool compressed=(tag&1)!=0;
                if(decoded==0)decoded=65536;
                if(!compressed&&stored==0)stored=65536;
                long rel=tag&~1u,end=rel+stored;
                Need(stored>0&&(compressed||stored==decoded)&&end<=span,"Invalid SEGS chunk extent.");
                decodedLength+=decoded;maxEnd=Math.Max(maxEnd,end);
                chunks.Add((start+rel,stored,decoded,compressed));
            }
            Need(decodedLength==declared&&maxEnd==span,"SEGS total or span mismatch.");
            long previous=start;
            foreach(var c in chunks.OrderBy(c=>c.Offset))
            {
                Need(c.Offset>=previous,"Overlapping SEGS chunks.");
                previous=c.Offset+c.Stored;
            }
            logicalLength=checked(decodedLength+row.StoredSize-compressedEnd);
        }
        int next=0;
        async Task Ensure(int length)
        {
            Need(length>=24&&length<=24+262144*8+16&&length<=logicalLength,"Directory prefix size invalid.");
            if(direct)
            {
                if(prefix.Length<length)prefix.Write(await Read(5+prefix.Length,length-(int)prefix.Length));
                return;
            }
            while(prefix.Length<length&&next<chunks.Count)
            {
                var c=chunks[next++];
                var raw=await Read(c.Offset,c.Stored);
                prefix.Write(c.Compressed?SegsContainerReader.DecodeDeclaredZlibSegment(raw,c.Decoded):raw);
            }
            if(prefix.Length<length)
            {
                Need(prefix.Length==decodedLength,"SEGS decoded prefix mismatch.");
                prefix.Write(await Read(compressedEnd,length-(int)prefix.Length));
            }
        }
        await Ensure(24);
        var head=prefix.ToArray();
        Need(head.AsSpan(0,8).SequenceEqual("DC_INFO "u8)&&Little(head,8)==3,"Invalid DC_INFO signature/version.");
        uint body=Little(head,12),entries=Little(head,20);
        Need(entries<=262144&&body==8L+entries*8L,"DC_INFO count/length mismatch.");
        int directoryLength=checked(16+(int)body);
        await Ensure(directoryLength+16);
        var bytes=prefix.ToArray();
        Need(bytes.AsSpan(directoryLength,8).SequenceEqual("DC_DATA "u8)&&Little(bytes,directoryLength+8) is 22 or 23,"Invalid DC_DATA header.");
        long declaredBody=Little(bytes,directoryLength+12),available=logicalLength-directoryLength-16;
        Need(declaredBody<=available&&(!direct||declaredBody==available),"DC_DATA extent mismatch.");
        var result=new DcInfoDirectoryReader().Inspect(bytes.AsSpan(0,directoryLength),identity,revision,extents,token:token);
        var directory=result.Value??throw new InvalidDataException(string.Join("; ",result.Diagnostics));
        Need(directory.Entries.All(x=>x.Word0 is not (4091 or 4092)),"Unsupported language directory profile.");
        return directory.Entries.Select(x=>(x.Word0,x.Word1)).ToArray();
    }
    private static int U16(ReadOnlySpan<byte> data,int at)=>BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
    private static uint Little(ReadOnlySpan<byte> data,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
    private static uint Word(ReadOnlySpan<byte> data,int at)=>BinaryPrimitives.ReadUInt32BigEndian(data[at..]);
    private static void Need(bool c,string reason){if(!c)throw new InvalidDataException(reason);}
}

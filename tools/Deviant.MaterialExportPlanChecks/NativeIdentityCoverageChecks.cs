using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Scenes;

internal static class NativeIdentityCoverageChecks
{
    internal static async Task RunAsync(string index,bool largerOnly=false)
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
        var selected=pool;
        Console.WriteLine($"Bounded metadata cohort: {selected.Length} of {all.Length} native type-29 rows, {all.Length-selected.Length} outside selected {(largerOnly?"larger-only":"16MiB")}/profile limits.");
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
                using var native=await NativeContainerLease.OpenMetadataAsync(snapshot,new(snapshot.IndexContentId,row.Ordinal),memory,token);
                parsed++;
                var actual=native.Directory.Objects.Select(x=>(Type:x.NativeType,Id:x.NativeId)).ToArray();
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
                native.EnsureUnchanged();
                if(largerOnly&&(parsed%32)==0)Console.WriteLine($"Larger metadata progress: {parsed} parsed / {selected.Length} selected.");
            }
            catch(ArchiveException error){invalid++;Console.WriteLine($"REFUSED {row.Ordinal}/{row.Id}: {error.Code}");}
            catch(InvalidDataException error){invalid++;Console.WriteLine($"REFUSED {row.Ordinal}/{row.Id}: {error.Message}");}
        }
        Need(provider.Capture(path)==stamp&&memory.UsedBytes==0,"Source changed or budget leaked.");
        Console.WriteLine($"IDENTITY COVERAGE: {selected.Length} selected; {parsed} metadata parsed; {invalid} refused; {exact} exact native/DEP multisets; {extraDirectory} directory-only; {extraDependency} DEP-only; {duplicate} duplicate multisets; {nativeCount} native rows / {depCount} DEP refs.");
        Console.WriteLine("Directory-only type distribution: "+string.Join(",",mismatchTypes.OrderBy(x=>x.Key).Select(x=>$"{x.Key}:{x.Value}")));
        Console.WriteLine("Bounded cohort only, not a globally exhaustive native ID allocation or registration proof.");
    }
    private static uint Word(ReadOnlySpan<byte> data,int at)=>BinaryPrimitives.ReadUInt32BigEndian(data[at..]);
    private static void Need(bool c,string reason){if(!c)throw new InvalidDataException(reason);}
}

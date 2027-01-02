using System.Buffers.Binary;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Models;

internal static class NativeReferenceRemapChecks
{
    private static void Need(bool ok,string reason){if(!ok)throw new InvalidDataException(reason);}

    internal static void RunFixtures()
    {
        var owner=new ResourceIdentity(new string('a',64),1);
        var revision=new SourceRevision(owner.IndexContentId,new string('b',64));
        var physical=new SourceExtent("fixture.dat",0,512,new string('c',64));
        byte[] Node()
        {
            var b=new byte[196];Word(b,0,1);"NODE    "u8.CopyTo(b.AsSpan(4));Word(b,12,5);
            Word(b,160,2002);Word(b,164,2);
            Word(b,172,2002);Word(b,176,99);
            return b;
        }
        byte[] unknown=new byte[12];Word(unknown,1,2002);Word(unknown,5,2);
        byte[] shaderBytes=new byte[96];Word(shaderBytes,0,3);"COM_CONT"u8.CopyTo(shaderBytes.AsSpan(4));
        Word(shaderBytes,12,6);"LOADCONT"u8.CopyTo(shaderBytes.AsSpan(20));Word(shaderBytes,28,2);
        "SHADCUST"u8.CopyTo(shaderBytes.AsSpan(32));Word(shaderBytes,40,91);Word(shaderBytes,79,1);
        Word(shaderBytes,87,2137);Word(shaderBytes,91,17);
        var payloads=new (uint Type,uint Id,byte[] Bytes)[]{(2002,1,Node()),(2002,2,new byte[16]),(2002,2,new byte[16]),(9999,2,unknown),
            (2133,10,shaderBytes),(2137,17,new byte[16])};
        var prefix=new byte[24+payloads.Length*8+16];
        "DC_INFO "u8.CopyTo(prefix);Word(prefix,8,3);Word(prefix,12,(uint)(8+payloads.Length*8));
        Word(prefix,20,(uint)payloads.Length);
        using var body=new MemoryStream();
        for(int i=0;i<payloads.Length;i++)
        {
            var entry=payloads[i];Word(prefix,24+i*8,entry.Type);Word(prefix,28+i*8,entry.Id);
            byte[] header=new byte[13];Word(header,0,(uint)entry.Bytes.Length);body.Write(header);body.Write(entry.Bytes);
        }
        int data=prefix.Length-16;"DC_DATA "u8.CopyTo(prefix.AsSpan(data));
        Word(prefix,data+8,23);Word(prefix,data+12,(uint)body.Length);
        var doc=new Deviant.Formats.Containers.NativeObjectDirectoryReader().ParseMetadata(prefix,body.ToArray(),owner,
            revision,new(owner,prefix.Length,body.Length),[physical]).Value??throw new InvalidDataException("Fixture directory failed.");
        var audit=NativeReferenceRemapAudit.Inspect(doc,[physical]);
        var node=audit.Frames[0];var opaque=audit.Frames[3];
        Need(node.ReferenceSites.Count==2&&node.ReferenceSites[0].LocalResolution==ReferenceStatus.Ambiguous&&
            node.ReferenceSites[0].Targets.Count==2&&node.ReferenceSites[1].LocalResolution==ReferenceStatus.Missing&&
            opaque.ReferenceSites.Count==0&&opaque.UntypedLocalPairCandidates.Count==1&&
            audit.Frames[4].ReferenceSites is [{Field:"SHADCUST.Slot0",LocalResolution:ReferenceStatus.Unique,Type:2137,Id:17}]&&
            audit.Frames[4].UntypedLocalPairCandidates.Count==0&&
            !audit.CanRemap&&audit.AllocationStatus=="Unqualified","Synthetic local identity audit mismatched.");
        try{NativeReferenceRemapAudit.Inspect(doc with{Objects=doc.Objects.Take(3).ToArray()},[physical]);throw new Exception("Omitted directory member accepted.");}
        catch(InvalidDataException){}
        Console.WriteLine("PASS native reference audit: exact type/id, null slots, ambiguity/missing targets, opaque match, omitted directory member refusal; remap blocked.");
        static void Word(byte[] bytes,int at,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at),value);
    }

    internal static async Task RunAsync(string index)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(2));var token=deadline.Token;
        var budget=new AssetMemoryBudget(256L<<20);
        var source=await new ArchiveReader().OpenAsync(index,cancellationToken:token);
        Need(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","Unexpected pinned archive.");
        foreach(long ordinal in new long[]{39059,1619,137158})
        {
            using var lease=await NativeContainerLease.OpenAsync(source,new(source.IndexContentId,ordinal),budget,token);
            var directory=lease.Directory;SourceExtent[] physical=[lease.StoredSource.Extent];
            var audit=NativeReferenceRemapAudit.Inspect(directory,physical,token);
            Need(!audit.CanRemap&&audit.AllocationStatus=="Unqualified"&&audit.Frames.Count==directory.Objects.Count&&
                audit.Frames.All(x=>x.UnqualifiedRegions.Count>0),"Unqualified coverage incorrectly admitted.");
            var sites=audit.Frames.SelectMany(x=>x.ReferenceSites).ToArray();
            var raw=audit.Frames.SelectMany(x=>x.UntypedLocalPairCandidates).ToArray();
            int local=sites.Count(x=>x.LocalResolution==ReferenceStatus.Unique);
            Console.WriteLine($"AUDIT {ordinal}: {audit.Frames.Count} frames; {sites.Length} typed sites, {local} unique local, {raw.Length} opaque local-pair candidates; remap blocked.");
            foreach(var f in audit.Frames)
                foreach(var site in f.ReferenceSites)
                    Console.WriteLine($"{f.NativeType}/{f.NativeId} {site.Field} at {site.Extent.Offset-directory.Objects.Single(x=>x.Identity==f.Identity).PayloadExtent.Offset}: {site.Type}/{site.Id}, {site.LocalResolution}");
            foreach(var f in audit.Frames)
                foreach(var candidate in f.UntypedLocalPairCandidates)
                {
                    var sourceFrame=directory.Objects.Single(x=>x.Identity==f.Identity);
                    string tag=sourceFrame.RawPayload.Length>=16?System.Text.Encoding.ASCII.GetString(sourceFrame.RawPayload.Span.Slice(4,8)):"<short>";
                    Console.WriteLine($"OPAQUE {f.NativeType}/{f.NativeId} {tag} at {candidate.Extent.Offset-sourceFrame.PayloadExtent.Offset}: {candidate.Type}/{candidate.Id}");
                }
            if(ordinal==39059)
            {
                Need(local==8&&raw.Length==0&&sites.All(s=>s.LocalResolution==ReferenceStatus.Unique),"Menu source eight known local pairs not accounted for.");
                Need(sites.Any(s=>s.Field=="MESHDATA.Group0.Part0.Material"&&s.Type==2133&&s.Id==5749),"Material reference not decoded.");
                var original=directory.Objects.Single(x=>x.NativeType==2133&&x.NativeId==5749);
                var changed=original.RawPayload.ToArray();
                // An artificial local pair in otherwise opaque shader bytes is explicitly not a typed reference.
                int at=changed.Length-8;BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(at),2130);
                BinaryPrimitives.WriteUInt32LittleEndian(changed.AsSpan(at+4),194069);
                var frames=directory.Objects.Select(f=>f==original?f with{RawPayload=changed}:f).ToArray();
                try{NativeReferenceRemapAudit.Inspect(directory with{Objects=frames},physical,token);throw new Exception("Inconsistent raw preimage accepted.");}
                catch(InvalidDataException){}
                var body=directory.RawBody.ToArray();changed.CopyTo(body,(int)(original.PayloadExtent.Offset-directory.BodyExtent.Offset));
                var mutation=NativeReferenceRemapAudit.Inspect(directory with{Objects=frames,RawBody=body},physical,token);
                var shader=mutation.Frames.Single(f=>f.Identity==original.Identity);
                Need(shader.ReferenceSites.Count==0&&shader.UntypedLocalPairCandidates.Any(x=>x.Type==2130&&x.Id==194069&&x.Extent.Offset==original.PayloadExtent.Offset+at)&&
                    !mutation.CanRemap,"Opaque raw pair was misclassified as a typed reference.");
                var meshFrame=directory.Objects.Single(f=>f.NativeType==2130);
                Need(new NativeMeshDataReader().TryRead(meshFrame,out var normal,out _,token)&&normal!.ReferenceFields.Count==0&&
                    new NativeMeshDataReader().TryRead(meshFrame,out var captured,out _,token,captureReferenceFields:true)&&captured!.ReferenceFields.Count==2,
                    "Ordinary mesh parsing incurred extra audit field capture.");
                try{NativeReferenceRemapAudit.Inspect(directory,physical,new(true));throw new Exception("Canceled audit accepted.");}catch(OperationCanceledException){}
            }
            lease.EnsureUnchanged();
        }
        Need(budget.UsedBytes==0,"Reference audit leaked archive budget.");
        Console.WriteLine("PASS typed native remap preflight: real local site offsets, distinct opaque-match candidates, stale preimage refusal, no allocation or writer.");
    }
}

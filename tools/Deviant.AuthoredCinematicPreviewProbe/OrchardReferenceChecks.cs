using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;

// Offline witness for script -> explicit local alias -> external registry GC_ADDRESS.
// Sparse reads prove declaration-key coverage only. Never promote these to a scene projection.
internal static class OrchardReferenceChecks
{
    private const string IndexHash="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    private const string GroupHash="266af90431a19ce6acfdc7267b42f8475e85c80e2f715fbb31ea4d424a5676c6";
    private const int IndexSize=10465049;
    private const long Limit=64L<<20;
    private sealed record Case(uint Script,string Hash,ulong Worker,ulong Reference);
    private static readonly Case[] Cases=[
        new(15492,"8eb03507cbec553eebe181518beb55bfd31ebd5e7c9144f0b77ddf99f03f1e77",0x487FA390E1ED6ACA,0x6183687B2FB6C32C),
        new(15904,"a7be559cc76e889211f1fcde4c4b5db2481d74b87eaafb981415066e7801d2cd",0x630DF5515FEFD43F,0xA03E9737DE5DBC9A)
    ];
    private static void Check(bool ok,string message)
    {
        if(!ok)throw new InvalidDataException("Orchard reference: "+message);
    }
    private static string Sha(byte[] data)=>Convert.ToHexStringLower(SHA256.HashData(data));
    private static uint Word(byte[] b,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at));
    private static void Emit(string tag,object receipt)=>Console.WriteLine(tag+" "+JsonSerializer.Serialize(receipt));

    public static void Run(string input)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token=deadline.Token;
        var timer=Stopwatch.StartNew();
        var budget=new AssetMemoryBudget(384L<<20);
        var path=ArchiveReader.ResolveIndex(input);
        Check(Path.GetFileName(path).Equals("BigFile_PC.idx",StringComparison.OrdinalIgnoreCase),"index name");
        var provider=new FileRevisionProvider();
        long bytes=0,requests=0;
        VolumeSource Capture(uint package,string name)
        {
            var full=Path.Combine(Path.GetDirectoryName(path)!,name);
            var stamp=provider.Capture(full);
            Check(stamp is {Exists:true,Reliable:true,Error:null},"unreliable "+name);
            return new(package,name,full,stamp);
        }

        // One pinned handle per resource. Every requested range is charged even if it overlaps.
        void Read(VolumeSource volume,long offset,long size,Action<Func<int,int,byte[]>> action)
        {
            token.ThrowIfCancellationRequested();
            Check(IndexLayout.InBounds(offset,size,volume.Stamp.Length),"physical bounds");
            using var file=SourceIdentity.OpenPinned(volume.FilePath);
            SourceIdentity.EnsureUnchanged(provider,file,volume.FilePath,volume.Stamp);
            action((at,length)=>
            {
                token.ThrowIfCancellationRequested();
                Check(length>0&&length<=Limit-bytes&&IndexLayout.InBounds(at,length,size),"read bound");
                bytes+=length;requests++;
                var raw=new byte[length];
                for(int pos=0;pos<length;)
                {
                    int n=RandomAccess.Read(file,raw.AsSpan(pos),offset+at+pos);
                    if(n==0)throw new EndOfStreamException();
                    pos+=n;
                }
                return raw;
            });
            SourceIdentity.EnsureUnchanged(provider,file,volume.FilePath,volume.Stamp);
        }

        try
        {
            using var scratch=budget.Reserve(IndexSize+GameObjectRegistryReader.MaximumGroupDecodeBytes+(80L<<20),
                "pinned index, sparse declaration map, selected group and script metadata");
            var index=Capture(0,"BigFile_PC.idx");
            Check(index.Stamp.Length==IndexSize,"index length");
            byte[] table=[];
            Read(index,0,IndexSize,r=>table=r(0,IndexSize));
            Check(Sha(table)==IndexHash,"index digest");
            var rows=new List<ResourceRecord>();
            for(int at=IndexLayout.HeaderLength,i=0;at<table.Length;at+=IndexLayout.RecordLength,i++)
            {
                if((i&2047)==0)token.ThrowIfCancellationRequested();
                var span=table.AsSpan(at,IndexLayout.RecordLength);
                var type=BinaryPrimitives.ReadUInt32BigEndian(span);
                var id=BinaryPrimitives.ReadUInt32BigEndian(span[8..]);
                if(type is 19000 or 19001 || type==4288&&Cases.Any(c=>c.Script==id) || type==3&&id is 2125 or 2876)
                    rows.Add(IndexLayout.ReadRecord(span,i,"BigFile_PC"));
            }
            var volumes=rows.Select(r=>r.Package).Distinct().ToDictionary(p=>p,p=>Capture(p,IndexLayout.VolumeName("BigFile_PC",p)));
            var revision=new SourceRevision(IndexHash,SourceIdentity.PhysicalStamp(volumes.Values));
            ResourceRecord Exact(uint type,uint id)=>rows.Single(r=>r.Type==type&&r.Id==id);
            ResourceIdentity Identity(ResourceRecord row)=>new(IndexHash,row.Ordinal);
            SourceExtent Extent(ResourceRecord row,byte[] raw)=>new(row.VolumeName,row.Offset,row.StoredSize,Sha(raw));
            byte[] Full(ResourceRecord row)
            {
                Check(row.StoredSize is >0 and <=1048576,"full record too large");
                byte[] raw=[];
                Read(volumes[row.Package],row.Offset,row.StoredSize,r=>raw=r(0,(int)row.StoredSize));
                return raw;
            }

            var groups=rows.Where(r=>r.Type==19000).ToArray();
            var declarations=new Dictionary<ulong,List<(ResourceRecord Group,int Offset)>>();
            foreach(var row in groups)
                Read(volumes[row.Package],row.Offset,row.StoredSize,r=>Scan(row,r,(key,off)=>
                {
                    if(!declarations.TryGetValue(key,out var hits))declarations.Add(key,hits=[]);
                    hits.Add((row,off));
                }));
            var collections=rows.Where(r=>r.Type==19001).Select(row=>
            {
                var raw=Full(row);
                return GameObjectRegistryReader.ReadCollection(raw,Identity(row),revision,row.Id,Extent(row,raw),token);
            }).ToArray();
            int count=declarations.Values.Sum(v=>v.Count);
            Check(groups.Length==1156&&count==44214&&collections.Length==218,"coverage changed");
            Emit("CENSUS",new{revision,Groups=groups.Length,Declarations=count,Collections=collections.Length,Bytes=bytes});
            var selected=declarations[Cases[0].Reference].Single().Group;
            Check(selected==Exact(19000,selected.Id),"ambiguous native group");
            var (collection,member)=collections.SelectMany(c=>c.Members.Where(m=>m.Type==19000&&m.Id==selected.Id)
                .Select(m=>(c,m))).Single();
            Check(Identity(Exact(19001,collection.NativeId))==collection.Identity,"ambiguous collection");
            var payload=Full(selected);
            Check(Sha(payload)==GroupHash,"group digest");
            var group=GameObjectRegistryReader.ReadGroup(payload,Identity(selected),revision,selected.Id,Extent(selected,payload),token);
            Check(group.Complete&&group.Objects.Count==declarations.Values.SelectMany(v=>v).Count(d=>d.Group==selected)
                &&group.Objects.All(o=>declarations[o.Guid].Contains((selected,checked((int)o.GuidExtent.Offset)))),"sparse/full mismatch");
            Emit("GROUP",new{group.NativeId,group.StoredName,group.Identity,group.Source,Collection=collection.NativeId,
                CollectionSource=collection.Source,MemberOffset=member.Extent.Offset});
            var doc=new QdPropertyValueReader().Read(payload.AsMemory(27),group.Identity,revision,
                new(group.Identity,27,payload.Length-27),[group.Source],new(MaximumPayloadBytes:1048576,MaximumNodes:32768,
                    MaximumEdges:65536,MaximumRetainedBytes:32L<<20),token).Value??throw new InvalidDataException("No group properties");
            Check(doc.ConsumedExtent.Length==payload.Length-27,"group framing");
            // Follow only parents selected by exact full-width pointers. Each additional
            // body is pinned and decoded once. These are registry parents, never scene nodes.
            var parentHashes=new Dictionary<uint,string>
            {
                [7186]="c9e471bd2497c069f20907552a2d885ab3ddb79fd313f13fb452976c0ebad078",
                [3303]="d828718772ac9c7f8f83efb7ca30230de708bce3668f5f6f390760d62e2b7d95",
                [1214]="fdd523fc30fdd3e7913c22272a2d86eac237100434a0bc8fbcefd82c6c8bd00c",
                [928]="4dbd5a4bd8cbcd654f2a7c415b1cd77caaf997cbd3be207d26127b84462f2129"
            };
            var decoded=new Dictionary<uint,GameObjectRegistryGroup>{{selected.Id,group}};
            var collectionOwners=new HashSet<ulong>();
            var matrices=new List<Matrix4x4>();
            foreach(var pin in Cases)
            {
                var row=Exact(4288,pin.Script);
                var script=Full(row);
                Check(Sha(script)==pin.Hash,"script digest");
                VerifyLists(pin,row,script,Identity(row),revision,Extent(row,script),token);
                var address=Unique(pin.Reference);
                var worker=Unique(pin.Worker);
                Check(worker.CharacterCatalog?.CatalogId==2125&&address.Catalog==null&&address.CharacterCatalog==null&&
                    address.AuthoredPathStatus==GameObjectAuthoredPathStatus.Absent&&address.ChildPath==null,"catalog or path changed");
                var ancestors=new List<string>();
                var seen=new HashSet<ulong>{address.Guid};
                var node=address;
                while(node.ParentGuid is ulong parent&&parent>0)
                {
                    Check(seen.Add(parent)&&seen.Count<=32,"invalid ancestry");
                    node=Unique(parent);
                    Check(node.Catalog==null&&node.ChildPath==null&&node.AuthoredPathStatus==GameObjectAuthoredPathStatus.Absent,
                        "unexpected ancestor scene evidence");
                    ancestors.Add($"{parent:X16} {node.StoredLabel} (group {node.GroupNativeId})");
                }
                Check(seen.Count(collectionOwners.Contains)==1&&node.ParentGuid==0,"missing collection owner or root");
                Emit("DECLARATION",new{Guid=address.Guid.ToString("X16"),address.StoredLabel,Offset=address.GuidExtent.Offset,
                    Ancestors=ancestors,Worker=worker.Guid.ToString("X16"),Character=worker.CharacterCatalog,
                    SceneProjection="Refused: no GC_MESH catalog or authored object-reference path on this address"});
                matrices.Add(VerifyLiteral(doc,address,payload,token));
            }
            Check(matrices.Distinct().Count()==Cases.Length,"distinct typed addresses collapsed");
            foreach(uint id in new uint[]{2125,2876})
            {
                var row=Exact(3,id);
                var raw=Full(row);
                Check(raw.AsSpan(0,8).SequenceEqual("COM_CONT"u8)&&Word(raw,8)==6&&Word(raw,12)<=raw.Length-16&&
                    Word(raw,16)<=4096&&Word(raw,12)>=4+9*Word(raw,16),"catalog reference framing");
                var bodies=Enumerable.Range(0,(int)Word(raw,16)).Where(i=>Word(raw,20+9*i)==29).Select(i=>Word(raw,24+9*i));
                Emit("CATALOG",new{row.Id,row.Ordinal,Source=Extent(row,raw),Bodies=bodies.ToArray()});
            }
            foreach(var volume in volumes.Values.Append(index))
                Check(provider.Capture(volume.FilePath)==volume.Stamp,"source changed");
            token.ThrowIfCancellationRequested();
            Console.WriteLine("PASS two external literal addresses and four lists. No scene occurrence, attachment or owner composition verified.");

            GameObjectRegistryObject Unique(ulong key)
            {
                var hit=declarations[key].Single();
                var row=hit.Group;
                if(!decoded.TryGetValue(row.Id,out var owner))
                {
                    Check(Exact(19000,row.Id)==row&&parentHashes.ContainsKey(row.Id),"unexpected parent source");
                    var raw=Full(row);
                    Check(Sha(raw)==parentHashes[row.Id],"parent group digest");
                    owner=GameObjectRegistryReader.ReadGroup(raw,Identity(row),revision,row.Id,Extent(row,raw),token);
                    Check(owner.Complete,"incomplete parent group");
                    decoded.Add(row.Id,owner);
                    Emit("PARENT_GROUP",new{row.Id,row.Ordinal,owner.StoredName,owner.Source});
                    foreach(var entry in CollectionReferences(raw,owner,token))
                    {
                        if(entry.Id!=collection.NativeId)continue;
                        Check(collectionOwners.Add(entry.Guid),"duplicate owner field");
                        Emit("COLLECTION_REFERENCE",new{Guid=entry.Guid.ToString("X16"),entry.Id,entry.Offset});
                    }
                }
                return owner.Objects.Single(o=>o.GroupIdentity==Identity(row)&&o.Guid==key&&o.GuidExtent.Offset==hit.Offset);
            }
        }
        finally
        {
            using var process=Process.GetCurrentProcess();
            Emit("BUDGET",new{bytes,requests,Limit,budget.PeakBytes,budget.UsedBytes,process.PeakWorkingSet64,Seconds=timer.Elapsed.TotalSeconds});
            Check(budget.UsedBytes==0,"retained lease");
        }
    }

    // Fixed native component and attribute markers only. A group-collection link confirms
    // the chapter provenance but carries neither a catalog occurrence nor a matrix.
    private static IEnumerable<(ulong Guid,uint Id,long Offset)> CollectionReferences(byte[] raw,
        GameObjectRegistryGroup group,CancellationToken token)
    {
        var doc=new QdPropertyValueReader().Read(raw.AsMemory(27),group.Identity,group.Revision,
            new(group.Identity,27,raw.Length-27),[group.Source],new(MaximumPayloadBytes:1048576,MaximumNodes:32768,
                MaximumEdges:65536,MaximumRetainedBytes:32L<<20),token).Value??throw new InvalidDataException("No group properties");
        Check(doc.ConsumedExtent.Length==raw.Length-27,"collection owner framing");
        var nodes=doc.Nodes.ToDictionary(n=>n.NodeId);
        var children=doc.ChildEdges.ToLookup(e=>e.ParentNodeId,e=>nodes[e.TargetNodeId]);
        QdPropertyValueNode? Field(QdPropertyValueNode parent,uint name)=>
            children[parent.NodeId].SingleOrDefault(n=>n.PropertyNameHash==name);
        IEnumerable<QdPropertyValueNode> Items(QdPropertyValueNode parent,uint name)=>
            Field(parent,name) is {Kind:QdPropertyValueKind.Array} array?children[array.NodeId]:[];
        ulong? Key(QdPropertyValueNode parent,uint name)=>
            Field(parent,name) is {Kind:QdPropertyValueKind.SignedInteger} field?field.NumericBits:null;
        foreach(var obj in Items(nodes[doc.RootNodeId],0x0590BAE3))
        foreach(var component in Items(obj,0x076023F3).Where(c=>Key(c,0x04F8E898)==0x003F5AA7))
        foreach(var attr in Items(component,0x08FD4173))
        {
            token.ThrowIfCancellationRequested();
            if(Key(attr,0x0069ED58)!=0x106C5||Key(attr,0x04F8E898)!=0x067A1785||Key(attr,0x5C065)!=19001)continue;
            if(Field(attr,0x4F4) is not {SignedIntegerValue:>0 and <=uint.MaxValue,ValueExtent:{} extent} value||
                Field(obj,0x4EBF4) is not {RawValueBytes.Length:8,NumericBits:{} guid})
                throw new InvalidDataException("Invalid typed collection reference");
            yield return (guid,(uint)value.SignedIntegerValue.Value,extent.Offset);
        }
    }

    // Traverse only NOCHK -> root Objects -> immediate object Guid. A malformed field,
    // repeated Guid, unsupported width or incomplete table invalidates the whole census.
    private static void Scan(ResourceRecord row,Func<int,int,byte[]> read,Action<ulong,int> declare)
    {
        var raw=read(0,27);
        Check(raw.AsSpan(0,13).SequenceEqual("QZIP\0NOCHK___"u8)&&Word(raw,13)==1&&Word(raw,17)==row.StoredSize-21&&
            raw[21]==0&&raw[22]==0&&Word(raw,23)==row.StoredSize-27,"group framing");
        int[] Children(int at,uint hash,bool array=false)
        {
            var header=read(at,7);
            Check((header[0]&0xbf)==(array?0x89:0x88)&&Word(header,1)==hash,"container tag or name");
            int count=BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(5));
            if(count==0)return [];
            int width=(header[0]&0x40)==0?3:4;
            var offsets=read(at+7,count*width);
            var result=new int[count];
            for(int i=0;i<count;i++)
            {
                int pos=i*width;
                int delta=width==3?(offsets[pos]<<16)|(offsets[pos+1]<<8)|offsets[pos+2]:checked((int)Word(offsets,pos));
                result[i]=checked(at+delta);
            }
            return result;
        }
        int Field(int at,uint name)=>Children(at,0).Single(pos=>Word(read(pos+1,4),0)==name);
        foreach(int obj in Children(Field(27,0x0590BAE3),0x0590BAE3,true))
        {
            int guid=Field(obj,0x4EBF4);
            var value=read(guid,13);
            Check(value[0]==0xB1&&Word(value,1)==0x4EBF4,"expected full-width signed Guid");
            var key=BinaryPrimitives.ReadUInt64LittleEndian(value.AsSpan(5));
            Check(key!=0,"zero declaration");
            declare(key,guid+5);
        }
    }

    private static void VerifyLists(Case pin,ResourceRecord row,byte[] raw,ResourceIdentity id,SourceRevision revision,
        SourceExtent source,CancellationToken token)
    {
        var references=MovieCinematicBulkIndex.ParseOuterReferences(raw,out int body);
        int trailer=MovieCinematicBulkIndex.FindTrailer(raw,body,token)??throw new InvalidDataException("Missing script trailer");
        int length=raw.Length-trailer-9;
        var doc=new QdPropertyValueReader().Read(raw.AsMemory(trailer+6,length),id,revision,new(id,trailer+6,length),
            [source],new(MaximumPayloadBytes:65536,MaximumNodes:4096,MaximumEdges:8192,MaximumRetainedBytes:8L<<20),token)
            .Value??throw new InvalidDataException("No script properties");
        var aliases=MovieAliasEvidenceReader.FromProperties(doc,token);
        Check(aliases.Qualified&&doc.ConsumedExtent.Length==length,"alias scope");
        var props=MovieStoredObjectEvidenceReader.Read(doc,aliases,token).Where(p=>p.CatalogId==2876).ToArray();
        Check(props.Length==3&&props.Select(p=>p.ObjectGuid).Distinct().Count()==3&&
            props.All(p=>p.Kind==MovieStoredObjectTargetKind.Fallback)&&references.GetValueOrDefault((3u,2876u))==1,"apple scope");
        var (lists,rejected)=SceneLinkedTimelineReader.DiscoverFramedLists(raw,body,trailer,token);
        Check(rejected==0&&lists.All(l=>l.Complete)&&lists.Select(l=>l.Name).Order().SequenceEqual(["Movie","Movie_2"]),"lists");
        foreach(var list in lists)
        {
            var timeline=new MovieTimelineReader().DecodePrefix(4288,raw,list.Offset,list.End,token);
            Check(timeline.Complete&&timeline.ListEnd==list.End&&timeline.ListSha256==list.Sha256,"list extent");
            var actions=timeline.Actions.Where(a=>a.AnimationReference!=null).Select(a=>a.StartOffset).ToArray();
            var evidence=MovieAddressEvidenceReader.Read(raw,row,id,revision,source,actions,token);
            var keys=evidence.Actions.Select(a=>a.Keys.Primary).ToHashSet();
            Check(keys.Count==5&&actions.Length==5&&props.All(p=>keys.Contains(p.AliasKey))&&
                keys.Count(k=>aliases.Resolve(k).Candidates.Single().NestedKey is
                    {Status:MovieAliasNestedKeyStatus.Unique,Key:{} worker,Context:{Identifier:0,ValueOffset:not null,StoredText:""}}
                    &&worker==pin.Worker)==1,"worker/prop aliases");
            var reference=evidence.Actions.Select(a=>a.Keys.Secondary).Distinct().Single();
            Check(reference!=0&&evidence.Actions.All(a=>a.Keys.ParentEntity==0&&a.RelativeTo is
                {Kind:MovieRelativeTargetKind.DirectObject,SelectedSlot:MovieAddressSlot.Primary,Address:null,
                 Primary:{ObjectId:{} target,Context:{Identifier:0,ValueOffset:not null,StoredText:""}}}&&target==pin.Reference),
                "wrong common alias, parent key or context");
            Emit("LIST",new{pin.Script,pin.Hash,list.Name,list.Offset,list.End,list.Sha256,Alias=reference.ToString("X16"),
                Guid=pin.Reference.ToString("X16"),ValueOffset=evidence.Actions[0].RelativeTo.Primary!.ObjectIdOffset});
        }
    }

    private static Matrix4x4 VerifyLiteral(QdPropertyValueDocument doc,GameObjectRegistryObject declaration,byte[] raw,
        CancellationToken token)
    {
        // Reuse the private typed address recognizer on a registry Objects tree without
        // manufacturing a script alias or rewriting the source context.
        var type=typeof(MovieAddressEvidenceReader).GetNestedType("Resolver",BindingFlags.NonPublic)!;
        var resolver=Activator.CreateInstance(type,doc,token)!;
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var obj=type.GetMethod("ObjectByGuid",flags)!.Invoke(resolver,[declaration.Guid]);
        var literal=type.GetMethod("Address",flags)!.Invoke(resolver,[obj]) as MovieStoredAddress
            ??throw new InvalidDataException("No typed address");
        Check(literal.ObjectGuid==declaration.Guid&&literal.GuidOffset==declaration.GuidExtent.Offset&&
            literal.Position.W?.Value==1&&literal.LiteralTransformOnly,"unsupported literal");
        var matrix=CinematicRigLayout.StandaloneAddress(literal);
        // Independently recover the scalar payloads, including double precision, then
        // compare transformed basis points against elementary roll, pitch, heading rotations.
        float Number(MovieAddressNumber? number,uint field)
        {
            var n=number??throw new InvalidDataException("Missing scalar");
            int at=checked((int)n.Offset);
            Check(Word(raw,at-4)==field,"wrong scalar field");
            double value=raw[at-5] switch
            {
                0x82=>(sbyte)raw[at],
                0x92=>BinaryPrimitives.ReadInt16LittleEndian(raw.AsSpan(at))/100d,
                0xa2=>BinaryPrimitives.ReadSingleLittleEndian(raw.AsSpan(at)),
                0xb2=>BinaryPrimitives.ReadDoubleLittleEndian(raw.AsSpan(at)),
                _=>throw new InvalidDataException("Unsupported numeric tag")
            };
            Check(double.IsFinite(value)&&n.Value==value,"scalar payload disagreement");
            return (float)value;
        }
        var p=literal.Position;
        var r=literal.Rotation;
        Check(Number(p.W,'W')==1,"position W");
        var translation=new Vector3(Number(p.X,'X'),Number(p.Y,'Y'),Number(p.Z,'Z'));
        const float radians=MathF.PI/180;
        var expected=Matrix4x4.CreateRotationZ(Number(r.Roll,0x5962C)*radians)
            *Matrix4x4.CreateRotationX(Number(r.Pitch,0x570A98)*radians)
            *Matrix4x4.CreateRotationY(Number(r.Head,0x4EB74)*radians);
        float error=new[]{Vector3.UnitX,Vector3.UnitY,Vector3.UnitZ}.Max(v=>
            Vector3.Distance(Vector3.TransformNormal(v,matrix),Vector3.TransformNormal(v,expected)));
        Check(matrix.Translation==translation&&error<=1e-6f,"matrix disagreement");
        try
        {
            _=CinematicRigLayout.StandaloneAddress(literal with{LiteralTransformOnly=false});
            throw new InvalidOperationException("Variable-backed address admitted");
        }
        catch(InvalidDataException){ }
        Emit("LITERAL",new{Guid=declaration.Guid.ToString("X16"),literal.ComponentOffset,literal.TransformOffset,
            Position=new[]{p.X!.Value,p.Y!.Value,p.Z!.Value},Degrees=new[]{r.Head.Value,r.Pitch.Value,r.Roll.Value},
            Scale="attribute present, axes omitted",BasisError=error,RowMajor=matrix.ToString()});
        return matrix;
    }
}

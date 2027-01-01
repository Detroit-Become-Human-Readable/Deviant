using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Animation;
using Deviant.Formats.Narrative;

// A read-only conditional linkage witness. Never deserialize arbitrary runtime pointers,
// infer player activation or promote these diagnostic predictions to a rendered scene.
internal static class MixedLinkedChecks
{
    private const string IndexSha="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    // Pinned DEP c47f0fde: type 4288, 2..12 type 2033 dependencies, and one of
    // seven exact non-orchard type 3 controls, selected before any script reads.
    private static readonly int[] Scripts=[
        111537,129357,131196,131215,131224,131242,240456,240469,241719,241769,242199,261464,
        261602,261628,262345,262412,262521,262526,262531,262536,262650,262655,262660,262665,
        262670,262675,262680,262765,262776,262828,262865,262866,262892,262966,262980,262989,
        263050,263051,263052,263053,263184,263191,267247,267459,267605,267620,268537,270847];
    private static readonly uint[] Catalogs=[1598,2136,2143,2269,1512,1541,2691];
    private static string Sha(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void Need(bool ok,string reason){if(!ok)throw new InvalidDataException(reason);}
    private static void Report(string tag,object record)=>Console.WriteLine(tag+" "+JsonSerializer.Serialize(record));

    // PC ecf52321, 824C20 / AD0140 / 82511F..197. Equality of exact alias keys is
    // a conservative witness here, never a substitute for a resolved runtime handle.
    private readonly record struct Fields(float StartMs,ulong A,ulong B);
    private static Fields ReadFields(MovieTimelineAction action)
    {
        var data=action.EncodedAction.Span;
        int tag=data.IndexOf("MOVIEABC"u8);
        Need(tag>=0&&tag==data.LastIndexOf("MOVIEABC"u8)&&tag+72<=data.Length&&
            BinaryPrimitives.ReadUInt32LittleEndian(data[(tag+8)..])==6,"unexpected MOVIEABC frame");
        var raw=data[(tag+12)..];
        Need(BinaryPrimitives.ReadSingleLittleEndian(raw)==action.StoredStart&&
            BinaryPrimitives.ReadSingleLittleEndian(raw[4..])==action.StoredMiddleUnknown&&
            BinaryPrimitives.ReadSingleLittleEndian(raw[8..])==action.StoredEnd,"physical action fields changed");
        return new((float)(action.PhysicalTiming.StartSeconds!.Value*1000),
            BinaryPrimitives.ReadUInt64LittleEndian(raw[32..]),BinaryPrimitives.ReadUInt64LittleEndian(raw[48..]));
    }
    private static bool Accept(Fields item,Fields source)=>
        MathF.Abs(item.StartMs-source.StartMs)<=333.3333435058594f&&
        (source.A==0||source.A==item.A)&&(source.B==0||source.B==item.B);

    public static void Test()
    {
        var any=new Fields(0,0,0);
        var guarded=new Fields(0,0x123400000001,0xffee00000001);
        Need(Accept(guarded,any)&&Accept(guarded,guarded)&&!Accept(any,guarded)&&
            !Accept(guarded,guarded with{A=1})&&!Accept(guarded,guarded with{B=1})&&
            Accept(new(333.3333435058594f,0,0),any)&&!Accept(new(MathF.BitIncrement(333.3333435058594f),0,0),any)&&
            !Accept(new(float.NaN,0,0),any),"link filter gates");
        var actor=Matrix4x4.CreateRotationZ(MathF.PI/2)*Matrix4x4.CreateTranslation(10,20,0);
        var item=Matrix4x4.CreateTranslation(8,23,0);
        var anchor=Matrix4x4.CreateTranslation(5,7,0);
        var candidate=LinkedBase(item,actor,anchor);
        Need(Vector3.Distance(candidate.Translation,new(8,9,0))<.0001f,"inverse order");
        try{_=LinkedBase(item,default,anchor);throw new Exception("singular owner accepted");}catch(InvalidDataException){}
        Console.WriteLine("PASS asymmetric full-width qualifiers, inclusive native threshold, noncommuting inverse and singular refusal");
    }

    private static Matrix4x4 LinkedBase(Matrix4x4 item,Matrix4x4 actor,Matrix4x4 reference)
    {
        Need(Matrix4x4.Invert(actor,out var inverse),"singular owner");
        var result=item*inverse*reference;
        Need(float.IsFinite(result.Translation.LengthSquared())&&MathF.Abs(result.GetDeterminant()-1)<.0001f,"invalid composition");
        return result;
    }

    public static void Run(string input)
    {
        Test();
        var elapsed=Stopwatch.StartNew();
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token=timeout.Token;
        const int limit=14<<20;
        var budget=new AssetMemoryBudget(384L<<20);
        string path=ArchiveReader.ResolveIndex(input);
        Need(Path.GetFileName(path).Equals("BigFile_PC.idx",StringComparison.OrdinalIgnoreCase),"index name");
        var provider=new FileRevisionProvider();
        long bytes=0;
        var volumes=new Dictionary<uint,VolumeSource>();
        VolumeSource Capture(string name,uint package)
        {
            var full=Path.Combine(Path.GetDirectoryName(path)!,name);
            var stamp=provider.Capture(full);
            Need(stamp is {Reliable:true,Exists:true,Error:null},"source unavailable");
            return new(package,name,full,stamp);
        }
        byte[] Read(VolumeSource source,long offset,long size)
        {
            token.ThrowIfCancellationRequested();
            Need(size>0&&size<=limit-bytes&&IndexLayout.InBounds(offset,size,source.Stamp.Length),"read budget or bounds");
            bytes+=size;
            using var handle=SourceIdentity.OpenPinned(source.FilePath);
            SourceIdentity.EnsureUnchanged(provider,handle,source.FilePath,source.Stamp);
            var result=new byte[(int)size];
            for(int at=0;at<size;)
            {
                token.ThrowIfCancellationRequested();
                int n=RandomAccess.Read(handle,result.AsSpan(at),offset+at);
                if(n==0)throw new EndOfStreamException();at+=n;
            }
            SourceIdentity.EnsureUnchanged(provider,handle,source.FilePath,source.Stamp);
            return result;
        }
        var counts=new SortedDictionary<string,int>();
        void Note(string reason)=>counts[reason]=counts.GetValueOrDefault(reason)+1;
        try
        {
            using var lease=budget.Reserve(128L<<20,"linked movie exact index, timelines, QD and clip scratch");
            var index=Capture("BigFile_PC.idx",0);
            Need(index.Stamp.Length==10465049,"index length");
            var table=Read(index,0,index.Stamp.Length);
            Need(Sha(table)==IndexSha,"index digest");
            var selected=Scripts.ToHashSet();
            var scripts=new List<ResourceRecord>();
            var clips=new Dictionary<uint,ResourceRecord>();
            var registry=new List<ResourceRecord>();
            var duplicates=new HashSet<uint>();
            for(int i=0,at=IndexLayout.HeaderLength;at<table.Length;at+=IndexLayout.RecordLength,i++)
            {
                if((i&2047)==0)token.ThrowIfCancellationRequested();
                var span=table.AsSpan(at,IndexLayout.RecordLength);
                var type=BinaryPrimitives.ReadUInt32BigEndian(span);
                if(type==19001||type==19000&&BinaryPrimitives.ReadUInt32BigEndian(span[8..])==3317)
                    registry.Add(IndexLayout.ReadRecord(span,i,"BigFile_PC"));
                if(type!=2033&&!selected.Contains(i))continue;
                var row=IndexLayout.ReadRecord(span,i,"BigFile_PC");
                if(type==4288)scripts.Add(row);
                else if(type==2033&&!clips.TryAdd(row.Id,row))duplicates.Add(row.Id);
            }
            Need(scripts.Count==Scripts.Length&&scripts.Sum(r=>r.StoredSize)==551422,"script scope");
            var buffers=new Dictionary<long,byte[]>();
            var allowed=new HashSet<uint>();
            void AddVolume(ResourceRecord row)
            {
                if(!volumes.ContainsKey(row.Package))volumes.Add(row.Package,Capture(row.VolumeName,row.Package));
            }
            foreach(var row in scripts)
            {
                AddVolume(row);var raw=Read(volumes[row.Package],row.Offset,row.StoredSize);
                buffers.Add(row.Ordinal,raw);
                var refs=MovieCinematicBulkIndex.ParseOuterReferences(raw,out _);
                foreach(var key in refs.Keys.Where(k=>k.Item1==2033))
                    if(!duplicates.Contains(key.Item2)&&clips.TryGetValue(key.Item2,out var clip))
                    {allowed.Add(key.Item2);AddVolume(clip);}
            }
            foreach(var row in registry)AddVolume(row);
            var revision=new SourceRevision(IndexSha,SourceIdentity.PhysicalStamp(volumes.Values));
            Report("SCOPE",new{revision,Scripts=scripts.Count,ReferencedClips=allowed.Count});
            var sampled=new Dictionary<uint,Motion>();
            MovieStoredAddress? shared=null;
            string? refusal=null;
            MovieStoredAddress? External(ulong guid)
            {
                // Full-width Objects-array preflight located one declaration at 952+865924.
                // Confirm the positive declaration and collection without a full registry reread.
                if(guid!=0xD97A9973F520146FUL||shared!=null)return shared?.ObjectGuid==guid?shared:null;
                if(refusal!=null)throw new InvalidDataException(refusal);
                using var groupScratch=budget.Reserve(GameObjectRegistryReader.MaximumGroupDecodeBytes+(8L<<20),"selected group");
                var row=registry.Single(r=>r.Type==19000&&r.Id==3317);
                Need(row.Ordinal==952&&row.StoredSize==1122329&&registry.Count==219,"registry control");
                var bytes=Read(volumes[row.Package],row.Offset,row.StoredSize);
                var group=GameObjectRegistryReader.ReadGroup(bytes,new(IndexSha,row.Ordinal),revision,row.Id,
                    new(row.VolumeName,row.Offset,row.StoredSize,Sha(bytes)),token);
                var declaration=group.Objects.Single(o=>o.Guid==guid);
                Need(group.Complete&&declaration.GuidExtent.Offset==865924,"unqualified address group");
                var collection=registry.Where(r=>r.Type==19001).Select(r=>
                {
                    var body=Read(volumes[r.Package],r.Offset,r.StoredSize);
                    return GameObjectRegistryReader.ReadCollection(body,new(IndexSha,r.Ordinal),revision,r.Id,
                        new(r.VolumeName,r.Offset,r.StoredSize,Sha(body)),token);
                }).SelectMany(c=>c.Members.Where(m=>m.Type==19000&&m.Id==group.NativeId).Select(_=>c.NativeId)).Single();
                Report("REGISTRY",new{group.NativeId,group.StoredName,collection,declaration.StoredLabel,group.Source});
                try{return shared=GameObjectRegistryReader.ReadLiteralAddress(bytes,revision,group.Source,guid,declaration.GuidExtent,token);}
                catch(InvalidDataException error){refusal=error.Message;throw;}
            }
            foreach(var row in scripts)
            {
                token.ThrowIfCancellationRequested();
                try{Inspect(row,buffers[row.Ordinal],revision,Sample,Note,External,token);}
                catch(InvalidDataException e)when(row.Ordinal is not (129357 or 240469)&&!e.Message.StartsWith("read budget"))
                {Note("unqualified scripts");Report("REFUSAL",new{row.Ordinal,e.Message});}
            }
            foreach(var volume in volumes.Values.Append(index))
                Need(provider.Capture(volume.FilePath)==volume.Stamp,"source changed");
            token.ThrowIfCancellationRequested();
            Need(counts.GetValueOrDefault("conditional base and relative delta")==1&&
                counts.GetValueOrDefault("shared stored character/item key")==2&&
                counts.GetValueOrDefault("plain stored link")==17&&counts.GetValueOrDefault("stored item occurrences")==46,
                "directed stored-link controls changed");
            Report("RESULTS",new{counts,UniqueSampled=sampled.Count});

            Motion Sample(MovieTimelineAction action)
            {
                var key=action.AnimationReference!.Value.Id;
                Need(allowed.Contains(key),"clip identity");
                if(sampled.TryGetValue(key,out var known))return known;
                var row=clips[key];Need(row.StoredSize<=512*1024,"clip bound");
                var raw=Read(volumes[row.Package],row.Offset,row.StoredSize);
                var id=new ResourceIdentity(IndexSha,row.Ordinal);
                var hash=Sha(raw);
                var doc=new AnimationDataReader().Decode(raw,id,revision,new(row.VolumeName,row.Offset,row.StoredSize,hash),
                    AnimationReadProfile.Version14Blocks,token).Value??throw new InvalidDataException("clip framing");
                var layout=doc.Version14Layout??throw new InvalidDataException("clip version");
                if((layout.Flags&0x9000)!=0)throw new InvalidDataException($"Clip {key}: flags 0x{layout.Flags:X} include conditional header fields.");
                var desc=AnimationVersion14Streams.ReadDescriptor(doc,token);
                if(layout.PostTableRemainderResourceOffset is not long off||layout.PostTableRemainderLength is not long size||
                    size!=(long)desc.Sizing.AlignedSourceByteLength||off<0||size<0||off+size!=raw.Length)
                    throw new InvalidDataException("incomplete inline clip");
                using var samples=AnimationWideSamples.Read(doc,raw.AsMemory((int)off,(int)size),budget.Reserve,token);
                Need(samples.Tracks.Count(t=>t.Key==0)==1&&samples.Tracks[0].Key==0&&samples.Timing.Count<=8192,
                    "unknown owner track");
                // Actor joints may have relative channels. This diagnostic samples
                // only the independent key-zero owner, never any actor joint.
                Need((samples.Tracks[0].Flags&0x40)==0,"relative owner");
                int relativeChildren=samples.Tracks.Skip(1).Count(t=>(t.Flags&0x40)!=0);
                // Raw packed quaternions can differ from unit length. Test the same
                // interpolated and normalized owner that the actual preview consumes.
                var indices=Enumerable.Range(0,samples.Timing.Count);
                var rawError=indices.Max(i=>Math.Abs(samples.RawSample(i,0).Rotation.LengthSquared()-1));
                var roots=indices.Select(i=>samples.Sample(i*samples.Timing.Period,0)).ToArray();
                var result=new Motion(key,hash,layout.Flags,samples.SourceHeight,samples.Timing,roots,rawError,relativeChildren,samples.Tracks.Select(t=>t.Key).ToArray(),
                    samples.Sample((samples.Timing.Count-1)*samples.Timing.Period*.5f,0));
                sampled.Add(key,result);
                return result;
            }
        }
        finally
        {
            using var p=Process.GetCurrentProcess();
            Report("BUDGET",new{bytes,limit,budget.PeakBytes,budget.UsedBytes,p.PeakWorkingSet64,Seconds=elapsed.Elapsed.TotalSeconds});
            Need(budget.UsedBytes==0,"ledger");
        }
    }

    private sealed record Motion(uint Clip,string Hash,uint Flags,float Height,AnimationVersion14Timing Timing,
        AnimationTransformSample[] Frames,float RawError,int RelativeChildren,uint[] Keys,AnimationTransformSample Half)
    {
        public bool Changing=>Frames.Any(r=>r!=Frames[0]);
        public bool Rigid=>Frames.Append(Half).All(r=>r.Scale is {X:1,Y:1,Z:1}&&float.IsFinite(r.Translation.LengthSquared())&&
            Math.Abs(r.Rotation.LengthSquared()-1)<.00001f);
        public Matrix4x4 Matrix(AnimationTransformSample v)=>Matrix4x4.CreateFromQuaternion(
            new(v.Rotation.X,v.Rotation.Y,v.Rotation.Z,v.Rotation.W))*Matrix4x4.CreateTranslation(
            v.Translation.X,v.Translation.Y,v.Translation.Z);
    }

    // Same-reference controls can include several fallback characters. Check their
    // stored catalog declarations independently; this is not rig or model admission.
    private static void Common(ResourceRecord row,SceneLinkedTimelineEntry list,MovieTimelineAction[] actions,
        MovieAliasEvidence aliases,IReadOnlyList<MovieStoredObjectTarget> objects,QdPropertyValueDocument doc,
        Func<MovieTimelineAction,Motion> sample,Action<string> count,Func<ulong,MovieStoredAddress?> external,
        ResourceIdentity id,SourceRevision revision,SourceExtent extent,byte[] raw,CancellationToken token)
    {
        if(actions.Length<2||actions.Select(a=>a.StoredAliasKeys!.Value.Secondary).Distinct().Count()!=1||
            actions.Select(a=>a.StoredAliasKeys!.Value.Primary).Distinct().Count()!=actions.Length||
            actions.Select(a=>a.PhysicalTiming).Distinct().Count()!=1||actions.Select(a=>a.AnimationTiming).Distinct().Count()!=1||
            actions.Any(a=>a.StoredAliasKeys!.Value.Secondary==0||a.StoredAliasKeys.Value.ParentEntity!=0||
                a.AnimationTiming is not {StartFrame:0,Loops:1,Speed:1}||a.PhysicalTiming.LocalOffsetSeconds!=0||
                a.AnimationPlaybackProfile is not {UseAnimOffset:1,AnimMask:0,RawMpaaFlag1:1,RawMpaaFlag2:1}||
                CinematicOverlapCensus.ClassifyProfile(a.AnimationPlaybackProfile)!=CinematicOverlapCensus.Profile.Candidate))return;
        var evidence=MovieAddressEvidenceReader.Read(raw,row,id,revision,extent,actions.Select(a=>a.StartOffset).ToArray(),token);
        var reference=evidence.Actions.Select(a=>a.RelativeTo).Distinct().Single();
        var address=reference.Address;
        if(reference is {Kind:MovieRelativeTargetKind.DirectObject,Primary.ObjectId:{} guid})address=external(guid);
        if(address is not {LiteralTransformOnly:true,Position.W.Value:1})
            throw new InvalidDataException("no standalone address");
        var anchor=CinematicRigLayout.StandaloneAddress(address);
        var nodes=doc.Nodes.ToDictionary(n=>n.NodeId);
        var children=doc.ChildEdges.ToLookup(e=>e.ParentNodeId,e=>nodes[e.TargetNodeId]);
        QdPropertyValueNode? Field(QdPropertyValueNode obj,uint name)=>children[obj.NodeId].SingleOrDefault(c=>c.PropertyNameHash==name);
        IEnumerable<QdPropertyValueNode> ArrayField(QdPropertyValueNode obj,uint name)=>
            Field(obj,name) is {Kind:QdPropertyValueKind.Array} collection?children[collection.NodeId]:[];
        ulong? Number(QdPropertyValueNode obj,uint name)=>Field(obj,name) is {Kind:QdPropertyValueKind.SignedInteger} num?num.NumericBits:null;
        var all=ArrayField(nodes[doc.RootNodeId],0x0590BAE3).ToLookup(o=>Number(o,0x4EBF4));
        var roles=new List<object>();
        int actors=0,props=0,moving=0;
        foreach(var action in actions)
        {
            var key=action.StoredAliasKeys!.Value.Primary;
            Need(aliases.Resolve(key).Status==MovieAliasResolutionStatus.Unique&&all[key].Count()==1,"missing role");
            var alias=all[key].Single();
            var attributes=ArrayField(ArrayField(alias,0x076023F3).Single(c=>Number(c,0x04F8E898)==0x093609D3),0x08FD4173);
            var fallback=attributes.Single(a=>Number(a,0x04F8E898)==0x0DDDAA74&&Number(a,0x0069ED58)==0x050DC364);
            var primary=attributes.Single(a=>Number(a,0x04F8E898)==0x08E0A244&&Number(a,0x0069ED58)==0x050DC364);
            if(Number(primary,0x090BADA4) is >0||Field(fallback,0x090BADA4) is not
                {Kind:QdPropertyValueKind.SignedInteger,RawValueBytes.Length:8,NumericBits:{} target}||
                Field(fallback,0x0A65ACB4) is not {StringIsValidUtf8:true,StringDisplay:""}||all[target].Count()!=1)
                throw new InvalidDataException("no unique local fallback actor/item");
            var model=all[target].Single();
            var component=ArrayField(model,0x076023F3).Single();
            var marker=Number(component,0x04F8E898);
            Need(marker is 0x02DCBF62 or 0x08DE9AD5,"unsupported fallback component");
            var catalog=ArrayField(component,0x08FD4173).Single(a=>Number(a,0x04F8E898)==0x098A8317&&Number(a,0x0069ED58)==0x106C5);
            var catalogId=Number(catalog,0x4F4);
            Need(Number(catalog,0x5c065)==3&&catalogId is >0 and <=uint.MaxValue,"unqualified catalog");
            bool prop=marker==0x08DE9AD5;
            if(prop)Need(objects.Count(t=>t.AliasKey==key&&t.ObjectGuid==target&&t.CatalogId==catalogId)==1,"wrong item");
            var owner=sample(action);
            var spec=AuthoredCinematicSegmentSpec.FromAction(action);
            int last=(int)action.AnimationTiming!.EndFrame;
            bool bound=spec?.Bind(owner.Timing)!=null&&last>0&&last<owner.Frames.Length;
            bool changed=bound&&owner.Frames.Take(last+1).Any(r=>r!=owner.Frames[0]);
            var displacement=bound?owner.Frames.Take(last+1).Max(v=>Vector4.Distance(v.Translation,owner.Frames[0].Translation)):0;
            if(prop){props++;if(changed)moving++;}else actors++;
            roles.Add(new{action.StartOffset,action.StoredScriptName,Kind=prop?"Item":"Character",Catalog=catalogId,
                Target=target.ToString("X16"),owner.Clip,owner.Hash,owner.Rigid,owner.RelativeChildren,owner.Height,bound,changed,displacement,
                First=(owner.Matrix(owner.Frames[0])*anchor).Translation.ToString(),
                NonrootItemKeys=prop?owner.Keys.Where(k=>k!=0).Select(k=>k.ToString("X8")).ToArray():[]});
        }
        if(props==0||actors==0)return;
        count("shared stored character/item key");
        Report("COMMON",new{row.Ordinal,extent.PayloadSha256,list.Offset,list.Name,list.Sha256,
            Reference=actions[0].StoredAliasKeys!.Value.Secondary.ToString("X16"),Address=address?.ObjectGuid.ToString("X16"),
            Literal=address?.LiteralTransformOnly==true&&address.Position.W?.Value==1,actions[0].PhysicalTiming,
            actors,props,moving,roles});
    }

    private static void Inspect(ResourceRecord row,byte[] raw,SourceRevision revision,Func<MovieTimelineAction,Motion> sample,
        Action<string> count,Func<ulong,MovieStoredAddress?> external,CancellationToken token)
    {
        var refs=MovieCinematicBulkIndex.ParseOuterReferences(raw,out int body);
        if(MovieCinematicBulkIndex.FindTrailer(raw,body,token) is not int trailer){count("no trailer");return;}
        var id=new ResourceIdentity(IndexSha,row.Ordinal);
        var extent=new SourceExtent(row.VolumeName,row.Offset,row.StoredSize,Sha(raw));
        int size=raw.Length-trailer-9;
        var doc=new QdPropertyValueReader().Read(raw.AsMemory(trailer+6,size),id,revision,new(id,trailer+6,size),[extent],
            new(MaximumPayloadBytes:131072,MaximumNodes:32768,MaximumEdges:65536,MaximumRetainedBytes:16L<<20),token)
            .Value??throw new InvalidDataException("unqualified aliases");
        var aliases=MovieAliasEvidenceReader.FromProperties(doc,token);
        Need(doc.ConsumedExtent.Length==size&&aliases.Qualified,"alias extent");
        var objects=MovieStoredObjectEvidenceReader.Read(doc,aliases,token);
        var targets=objects.Where(t=>Catalogs.Contains(t.CatalogId)&&refs.GetValueOrDefault((3u,t.CatalogId))==1).ToArray();
        if(targets.Length==0){count("no exact selected item alias");return;}
        count("scripts with exact item");
        var (lists,rejected)=SceneLinkedTimelineReader.DiscoverFramedLists(raw,body,trailer,token);
        if(rejected>0)count("scripts with rejected framing");
        foreach(var list in lists)
        {
            if(!list.Complete){count("incomplete lists");continue;}
            var timeline=new MovieTimelineReader().DecodePrefix(4288,raw,list.Offset,list.End,token);
            Need(timeline.Complete&&timeline.ListEnd==list.End&&timeline.ListSha256==list.Sha256,"list bounds");
            var actions=timeline.Actions.Where(a=>a.AnimationReference!=null).ToArray();
            try{Common(row,list,actions,aliases,objects,doc,sample,count,external,id,revision,extent,raw,token);}
            catch(Exception e)when(e is InvalidOperationException or InvalidDataException&&!e.Message.StartsWith("read budget"))
            {Report("COMMON_REFUSAL",new{row.Ordinal,list.Offset,e.Message});}
            foreach(var item in actions.Where(a=>targets.Any(o=>o.AliasKey==a.StoredAliasKeys!.Value.Primary)))
            {
                token.ThrowIfCancellationRequested();
                var key=item.StoredAliasKeys!.Value;
                var target=targets.Single(t=>t.AliasKey==key.Primary);
                var p=item.AnimationPlaybackProfile!;
                count("stored item occurrences");
                if(key.Secondary==0){count("zero reference");continue;}
                var alias=aliases.Resolve(key.Secondary);
                if(alias.Status!=MovieAliasResolutionStatus.Unique){count("unavailable alias");continue;}
                var matches=actions.Where(a=>a.StoredAliasKeys!.Value.Primary==key.Secondary).ToArray();
                if(matches.Length!=1)
                {
                    count("not one stored source");
                    Report("UNLINKED",new{row.Ordinal,list.Offset,item.StartOffset,target.StoredObjectLabel,
                        Target=alias.Candidates.Single().StoredName,Matches=matches.Length});continue;
                }
                var actor=matches[0];var actorKeys=actor.StoredAliasKeys!.Value;var a=actor.AnimationPlaybackProfile!;
                var source=alias.Candidates.Single();
                if(item.PhysicalTiming.StartSeconds is null||actor.PhysicalTiming.StartSeconds is null)
                {count("indefinite start");continue;}
                var itemFields=ReadFields(item);var actorFields=ReadFields(actor);
                bool accepted=Accept(itemFields,actorFields)&&p.AnimMask==0&&a.AnimMask==0;
                var proof=MovieAddressEvidenceReader.Read(raw,row,id,revision,extent,[item.StartOffset,actor.StartOffset],token);
                var itemEvidence=proof.Actions.Single(v=>v.StartOffset==item.StartOffset);
                var actorEvidence=proof.Actions.Single(v=>v.StartOffset==actor.StartOffset);
                var address=actorEvidence.RelativeTo.Address;
                bool common=actor.PhysicalTiming==item.PhysicalTiming&&actor.PhysicalTiming.LocalOffsetSeconds==0&&
                    actor.PhysicalTiming.DurationSeconds is >0&&actor.AnimationTiming==item.AnimationTiming&&
                    actor.AnimationTiming is {StartFrame:0,Speed:1,Loops:1};
                bool plain=accepted&&common&&actorKeys.ParentEntity==0&&key.ParentEntity==0&&
                    CinematicOverlapCensus.ClassifyProfile(p)==CinematicOverlapCensus.Profile.Candidate&&
                    CinematicOverlapCensus.ClassifyProfile(a)==CinematicOverlapCensus.Profile.Candidate&&
                    p is {UseAnimOffset:1,RawMpaaFlag1:1,RawMpaaFlag2:1,BodyRetarget:1}&&a is {BodyRetarget:1};
                bool exact=itemEvidence.RelativeTo is {Kind:MovieRelativeTargetKind.DirectObject,Primary:{ObjectId:>0} direct}&&
                    source.NestedKey.Status==MovieAliasNestedKeyStatus.Unique&&source.NestedKey.Key==direct.ObjectId&&
                    direct.Context==source.NestedKey.Context&&direct.ObjectIdOffset==source.NestedKey.ValueOffset;
                count(plain?"plain stored link":"other profile");
                Report("LINK",new{row.Ordinal,Script=extent.PayloadSha256,List=list.Offset,list.Name,Action=item.StartOffset,
                    Item=target.StoredObjectLabel,target.CatalogId,ItemGuid=target.ObjectGuid.ToString("X16"),Role=source.StoredName,
                    ActorGuid=source.NestedKey.Key?.ToString("X16"),Key=key.Secondary.ToString("X16"),Source=actor.StartOffset,
                    Primary=actor.StoredScriptName,Peer=item.StoredScriptName,ItemClip=itemEvidence.Clip.Id,ActorClip=actorEvidence.Clip.Id,
                    itemFields,actorFields,accepted,common,plain,exact,ItemAbsolute=p.Absolute,ActorAbsolute=a.Absolute,
                    ActorBlend=a.StartBlendEnabled,ItemOffset=p.UseAnimOffset,ActorOffset=a.UseAnimOffset,RawFlag=p.RawMpaaFlag1,
                    Relation=itemEvidence.RelativeTo.Kind.ToString(),Anchor=actorEvidence.RelativeTo.Kind.ToString(),
                    AnchorId=address?.ObjectGuid.ToString("X16"),Literal=address?.LiteralTransformOnly,
                    OtherActions=timeline.Actions.Where(act=>act.AnimationReference==null).Select(act=>act.ClassId).ToArray()});
                if(!accepted||!common)continue;
                var prop=sample(item);
                Report("PROP",new{row.Ordinal,item.StartOffset,prop.Clip,prop.Hash,prop.Flags,prop.Height,prop.Changing,prop.Rigid,prop.RawError,prop.RelativeChildren});
                if(!plain||!exact||address is not {LiteralTransformOnly:true,Position.W.Value:1}||a.UseAnimOffset!=0||
                    prop.RelativeChildren!=0||prop.Height!=0||!prop.Rigid)continue;
                MovieAddressEvidenceReader.VerifyExternalReferences(raw,row,id,revision,extent,[source],[target],token);
                var worker=sample(actor);
                var segment=AuthoredCinematicSegmentSpec.FromAction(item)?.Bind(prop.Timing);
                Need(segment!=null&&worker.Rigid&&worker.Timing==prop.Timing&&
                    AuthoredCinematicSegmentSpec.FromAction(actor)?.Bind(worker.Timing)!=null&&
                    item.AnimationTiming!.EndFrame==prop.Timing.Count-1,"unmatched trim or nonrigid owner");
                var anchor=CinematicRigLayout.StandaloneAddress(address);
                var reference=worker.Matrix(worker.Frames[0]);
                var initial=prop.Matrix(prop.Frames[0]);var middle=prop.Matrix(prop.Half);
                var placed=LinkedBase(initial,reference,anchor);
                var half=LinkedBase(middle,reference,anchor);
                Need(Matrix4x4.Invert(initial,out var inverse)&&Vector3.Distance((middle*inverse*placed).Translation,half.Translation)<.0001f,
                    "delta/base disagreement");
                var last=LinkedBase(prop.Matrix(prop.Frames[^1]),reference,anchor);
                var back=LinkedBase(initial,reference,anchor);
                Need(placed==back,"non-reversible linked estimate");
                count("conditional base and relative delta");
                if(row.Ordinal==129357)
                    Need(item.StartOffset==731&&actor.StartOffset==357&&timeline.Actions.Count==3&&
                        timeline.Actions.All(action=>action.ClassId is 0xfba or 0x10bf)&&
                        Vector3.Distance(placed.Translation,new(19.35817f,.09915f,23.29524f))<.0001f,
                        "cleaner and broom control changed");
                Report("PREDICTION",new{row.Ordinal,item.StartOffset,worker.Hash,worker.Height,worker.Changing,worker.RawError,worker.RelativeChildren,
                    First=placed.Translation.ToString(),Half=half.Translation.ToString(),Last=last.Translation.ToString(),
                    WithoutInverse=(initial*anchor).Translation.ToString(),Reversed=(Matrix4x4.Invert(reference,out var inv)?inv*initial*anchor:default).Translation.ToString()});
            }
        }
    }
}

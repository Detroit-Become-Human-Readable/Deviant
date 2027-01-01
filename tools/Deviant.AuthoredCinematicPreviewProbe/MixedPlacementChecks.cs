using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Animation;
using Deviant.Formats.Narrative;

// Opt-in, read-only evidence for two orchard scripts and a separate moving-item control.
// No scan of game volumes, no name-based pairing, no synthesized scene transforms.
internal static class MixedPlacementChecks
{
    private const string IndexSha = "e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    private const int IndexSize = 10465049;
    private const long ReadLimit = 64L << 20;
    private sealed record Pin(int Ordinal, uint Id, uint Package, int Offset, int Size, string Hash,
        ulong ActorAlias, string Actor, uint Catalog, int Items, string[] Lists);
    private static readonly Pin[] Scripts =
    [
        new(113928,15492,9,437059584,8512,"8eb03507cbec553eebe181518beb55bfd31ebd5e7c9144f0b77ddf99f03f1e77",
            0x3E78ACE98BC5BFA1,"NPCOrchardGatherW01 - Alias",2876,3,["Movie","Movie_2"]),
        new(113971,15904,9,437420032,8512,"a7be559cc76e889211f1fcde4c4b5db2481d74b87eaafb981415066e7801d2cd",
            0x06386ABBA260DD58,"NPCOrchardGatherW03 - Alias",2876,3,["Movie","Movie_2"]),
        new(129357,11631,10,744464384,3934,"bf93aab8f559b4271744a1f568477ac4087daf0936945e0c2af22644c42d2ccb",
            0xE06FE6C0B116ECD5,"NPCOutsideManCleaner - Alias",1598,1,["Cycle"])
    ];
    // The ladder references participate in the list census only, never in the sampled group.
    private static readonly Dictionary<uint,string> ClipHashes = new()
    {
        [21128]="0eecc1308e0cbb71acd85329ab2706ff82c591dc8c7f58aa03537aba267fcf15",
        [21130]="5cf3fd27a1ecc46381680c7b0c4918bd0a016148734722361d0a4149dd288290",
        [26667]="330ccfc2c3aed623bb40799961b466b08fcec5bf07a59817ecac5a3fb8c0056d",
        [26668]="58839c2c501c0d6053797cc5d0f3162493baf3e1571f35395d12cfa0bc6e994c",
        [21131]="48eed130c93529562da7ad6dc66054ab45cbbb7a64aa0d980df808d3de5e3a68",
        [21133]="9b5b679f81f5dfef45e1ec341e0f4ec16a834d2533d2f479748f2ad345573d87",
        [26669]="02861a1f8bfc3e86b57193feed342f01d5c715f7104d28a8185f28821b55a333",
        [26670]="af67d5184a4d2d82b3053125fd6f949840459d0a5050742710973b3a8e09b021",
        [14215]="bd2d346c7b2bc3a47717059404be90a48a2bb725d58a4b97e4050c8d5c45f605",
        [14214]="1c6a9c6d68ca78eaff4885c0071267084d3bc4b62df412288becce9b06ca6d36",
    };
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private static void Emit(string kind, object receipt) => Console.WriteLine(kind+" "+JsonSerializer.Serialize(receipt,Json));
    private static string Hash(ReadOnlySpan<byte> b) => Convert.ToHexStringLower(SHA256.HashData(b));
    private static string Hex(ulong value) => value.ToString("X16");
    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException("Mixed placement: "+reason);
    }

    public static void Run(string input)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var watch = Stopwatch.StartNew();
        var budget = new AssetMemoryBudget(384L << 20);
        var path = ArchiveReader.ResolveIndex(input);
        Require(Path.GetFileName(path).Equals("BigFile_PC.idx",StringComparison.OrdinalIgnoreCase),"wrong index");
        var provider = new FileRevisionProvider();
        long requested = 0;
        var clips = new Dictionary<uint,AnimationWideSamples>();
        byte[] Read(VolumeSource volume, long offset, int length, string? sha = null)
        {
            ct.ThrowIfCancellationRequested();
            Require(length > 0 && length <= ReadLimit-requested && IndexLayout.InBounds(offset,length,volume.Stamp.Length),
                "extent or request cap");
            requested += length;
            using var file = SourceIdentity.OpenPinned(volume.FilePath);
            SourceIdentity.EnsureUnchanged(provider,file,volume.FilePath,volume.Stamp);
            var bytes = new byte[length];
            for (int done=0; done<length;)
            {
                ct.ThrowIfCancellationRequested();
                int n = RandomAccess.Read(file,bytes.AsSpan(done),offset+done);
                if (n==0) throw new EndOfStreamException();
                done += n;
            }
            SourceIdentity.EnsureUnchanged(provider,file,volume.FilePath,volume.Stamp);
            Require(sha==null || Hash(bytes)==sha,"pinned digest changed");
            return bytes;
        }

        VolumeSource Capture(uint package,string name)
        {
            var full = Path.Combine(Path.GetDirectoryName(path)!,name);
            var stamp = provider.Capture(full);
            Require(stamp is { Exists:true, Reliable:true, Error:null },"unreliable " + name);
            return new(package,name,full,stamp);
        }

        try
        {
            using var scratch = budget.Reserve(IndexSize+(96L<<20),"index, bounded QD graphs, clip headers and receipts");
            var index = Capture(0,"BigFile_PC.idx");
            Require(index.Stamp.Length==IndexSize,"index size");
            var bytes = Read(index,0,IndexSize,IndexSha);
            // Only validate the typed rows referenced by the previously reviewed scripts.
            var allowed = new HashSet<(uint,uint)>(Scripts.Select(p=>(4288u,p.Id)));
            foreach (uint id in ClipHashes.Keys.Concat(new uint[]{21129,21132}))
                allowed.Add((2033,id));
            foreach (var p in Scripts) allowed.Add((3,p.Catalog));
            var records = new Dictionary<(uint,uint),ResourceRecord>();
            for (int at=IndexLayout.HeaderLength,ordinal=0; at<bytes.Length; at+=IndexLayout.RecordLength,ordinal++)
            {
                if ((ordinal&2047)==0) ct.ThrowIfCancellationRequested();
                var key=(BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at)),BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at+8)));
                if (allowed.Contains(key))
                    Require(records.TryAdd(key,IndexLayout.ReadRecord(bytes.AsSpan(at,IndexLayout.RecordLength),ordinal,"BigFile_PC")),
                        "ambiguous typed identity");
            }
            Require(records.Count==allowed.Count && records.Values.All(r=>r.Package is 2 or 9 or 10),"missing or foreign row");
            var volumes = records.Values.Select(r=>r.Package).Distinct().ToDictionary(n=>n,n=>Capture(n,IndexLayout.VolumeName("BigFile_PC",n)));
            var revision = new SourceRevision(IndexSha,SourceIdentity.PhysicalStamp(volumes.Values));
            Emit("SOURCE",new{ScopedRevision=revision,Packages=volumes.Keys.Order(),IndexSize,ReadLimit});
            foreach (var pin in Scripts)
            {
                var script=records[(4288,pin.Id)];
                Require(script.Ordinal==pin.Ordinal && script.Package==pin.Package && script.Offset==pin.Offset &&
                    script.StoredSize==pin.Size,"different script locator");
                Inspect(pin,script,Read(volumes[script.Package],pin.Offset,pin.Size,pin.Hash),revision,records,Clip,ct);
            }
            foreach (var volume in volumes.Values.Append(index))
                Require(provider.Capture(volume.FilePath)==volume.Stamp,"source changed before completion");
            ct.ThrowIfCancellationRequested();
            Require(clips.Count==ClipHashes.Count,"incomplete clip scope");
            Console.WriteLine($"PASS {Scripts.Length} scripts, {Scripts.Sum(p=>p.Lists.Length)} complete lists, {clips.Count} unique inline clips. Placement and attachments unverified.");

            AnimationWideSamples Clip(uint id)
            {
                if (clips.TryGetValue(id,out var cached)) return cached;
                var row=records[(2033,id)];
                Require(row.StoredSize is >=48 and <=131072,"clip exceeds directed scope");
                var expected=ClipHashes[id];
                var raw=Read(volumes[row.Package],row.Offset,(int)row.StoredSize,expected);
                var extent=new SourceExtent(row.VolumeName,row.Offset,row.StoredSize,expected);
                var doc=new AnimationDataReader().Decode(raw,new(IndexSha,row.Ordinal),revision,extent,
                    AnimationReadProfile.Version14Blocks,ct).Value ?? throw new InvalidDataException("Missing v14 clip.");
                var layout=doc.Version14Layout ?? throw new InvalidDataException("Missing v14 framing.");
                var desc=AnimationVersion14Streams.ReadDescriptor(doc,ct);
                if (layout.PostTableRemainderResourceOffset is not long offset || layout.PostTableRemainderLength is not long length ||
                    length!=(long)desc.Sizing.AlignedSourceByteLength || offset<0 || offset+length!=raw.Length)
                    throw new InvalidDataException("Unsupported external or incomplete clip stream.");
                var samples=AnimationWideSamples.Read(doc,raw.AsMemory((int)offset,(int)length),budget.Reserve,ct);
                clips.Add(id,samples);
                int varied=0;
                for(int t=0;t<samples.Tracks.Count;t++)
                {
                    ct.ThrowIfCancellationRequested();
                    var first=samples.RawSample(0,t);
                    for(int f=1;f<samples.Timing.Count;f++)
                        if(first!=samples.RawSample(f,t)){varied++;break;}
                }
                Emit("CLIP",new{row.Ordinal,row.Id,row.StoredSize,extent.PayloadSha256,samples.Timing,samples.SourceHeight,
                    Tracks=samples.Tracks.Count,RawChangingTracks=varied,Owners=samples.Tracks.Where(t=>t.Key==0).Select(t=>t.Flags)});
                return samples;
            }
        }
        finally
        {
            foreach (var samples in clips.Values) samples.Dispose();
            using var process=Process.GetCurrentProcess();
            Console.WriteLine($"Reads {requested}/{ReadLimit}, tracked peak {budget.PeakBytes}/{budget.MaximumBytes}, final {budget.UsedBytes}, process peak {process.PeakWorkingSet64}, seconds {watch.Elapsed.TotalSeconds:F3}");
            Require(budget.UsedBytes==0,"retained frame memory");
        }
    }

    private static void Inspect(Pin pin,ResourceRecord row,byte[] bytes,SourceRevision revision,
        Dictionary<(uint,uint),ResourceRecord> records,Func<uint,AnimationWideSamples> clip,CancellationToken token)
    {
        var id=new ResourceIdentity(IndexSha,pin.Ordinal);
        var extent=new SourceExtent(row.VolumeName,row.Offset,row.StoredSize,pin.Hash);
        var refs=MovieCinematicBulkIndex.ParseOuterReferences(bytes,out int body);
        int trailer=MovieCinematicBulkIndex.FindTrailer(bytes,body,token) ?? throw new InvalidDataException("No exact trailer.");
        int size=bytes.Length-trailer-9;
        var qd=new QdPropertyValueReader().Read(bytes.AsMemory(trailer+6,size),id,revision,new(id,trailer+6,size),
            [extent],new(MaximumPayloadBytes:65536,MaximumStringBytes:4096,MaximumNodes:4096,MaximumEdges:8192,
                MaximumRetainedBytes:8L<<20),token).Value ?? throw new InvalidDataException("Missing alias property tree.");
        var aliases=MovieAliasEvidenceReader.FromProperties(qd,token);
        Require(qd.ConsumedExtent.Length==size && aliases.Qualified,"alias scope");
        var targets=MovieStoredObjectEvidenceReader.Read(qd,aliases,token);
        var (lists,rejected)=SceneLinkedTimelineReader.DiscoverFramedLists(bytes,body,trailer,token);
        Require(rejected==0 && lists.Count==pin.Lists.Length && lists.All(l=>l.Complete) &&
            lists.Select(l=>l.Name).Order().SequenceEqual(pin.Lists.Order()),"unexpected list scope");
        Emit("SCRIPT",new{pin.Ordinal,pin.Id,pin.Package,pin.Offset,pin.Size,pin.Hash,trailer,TrailerSha256=Hash(bytes.AsSpan(trailer))});

        // The public address inspector resolves Secondary. Probe the same production resolver
        // for Primary and ParentEntity without changing any serialized key or production API.
        var resolverType=typeof(MovieAddressEvidenceReader).GetNestedType("Resolver",BindingFlags.NonPublic)!;
        var resolver=Activator.CreateInstance(resolverType,qd,token)!;
        var resolve=resolverType.GetMethod("Resolve")!;
        var lookup=resolverType.GetMethod("ObjectByGuid",BindingFlags.Instance|BindingFlags.NonPublic)!;
        MovieRelativeTarget Resolve(ulong key)=>(MovieRelativeTarget)resolve.Invoke(resolver,[key,true])!;
        var nodes=qd.Nodes.ToDictionary(n=>n.NodeId);
        var children=qd.ChildEdges.ToLookup(e=>e.ParentNodeId,e=>nodes[e.TargetNodeId]);
        QdPropertyValueNode? Field(QdPropertyValueNode parent,uint marker)=>
            children[parent.NodeId].SingleOrDefault(n=>n.PropertyNameHash==marker);
        // Do not treat an editor folder parent as an attachment, or a reference as a transform.
        object? LocalObject(MovieRelativeTarget target)
        {
            var reference=target.SelectedSlot==MovieAddressSlot.Primary?target.Primary:target.Fallback;
            if(reference?.ObjectId is not >0 || lookup.Invoke(resolver,[reference.ObjectId.Value]) is not QdPropertyValueNode obj)
                return null;
            var parent=Field(obj,0xC5D8374);
            var components=Field(obj,0x76023F3);
            return new
            {
                EditorParent=parent?.SignedIntegerValue is long guid?Hex(unchecked((ulong)guid)):null,
                ParentOffset=parent?.ValueExtent?.Offset,
                Components=components==null?null:children[components.NodeId].Select(c=>new
                {
                    Marker=Field(c,0x4F8E898)?.NumericBits?.ToString("X8"),
                    Offset=c.HeaderExtent.Offset,Properties=Field(c,0x6CCD6A3)?.ChildCount,
                    Attributes=Field(c,0x8FD4173)?.ChildCount
                }).ToArray()
            };
        }
        var roles=new HashSet<ulong>();
        var reader=new MovieTimelineReader();
        foreach (var list in lists)
        {
            var doc=reader.DecodePrefix(4288,bytes,list.Offset,list.End,token);
            Require(doc.Complete && doc.ListEnd==list.End && doc.ListSha256==list.Sha256,"list digest");
            var actions=doc.Actions.Where(a=>a.AnimationReference!=null).ToArray();
            var evidence=MovieAddressEvidenceReader.Read(bytes,row,id,revision,extent,actions.Select(a=>a.StartOffset).ToArray(),token);
            var actor=aliases.Resolve(pin.ActorAlias).Candidates.Single();
            Require(actor.StoredName==pin.Actor,"changed actor alias");
            var props=targets.Where(t=>t.CatalogId==pin.Catalog).ToArray();
            Require(props.Length==pin.Items && props.Select(p=>p.ObjectGuid).Distinct().Count()==props.Length &&
                props.All(p=>p.Kind==MovieStoredObjectTargetKind.Fallback) && refs.GetValueOrDefault((3u,pin.Catalog))==1,
                "changed stored item scope");
            var keys=props.Select(p=>p.AliasKey).Append(actor.Key).ToHashSet();
            var selected=actions.Where(a=>keys.Contains(a.StoredAliasKeys!.Value.Primary)).ToArray();
            Require(selected.Length==keys.Count && selected.Select(a=>a.StoredAliasKeys!.Value.Primary).Distinct().Count()==keys.Count,
                "duplicate or missing role");
            double start=selected.Max(a=>a.PhysicalTiming.StartSeconds!.Value);
            double end=selected.Min(a=>a.PhysicalTiming.EndSeconds!.Value);
            Require(double.IsFinite(start) && double.IsFinite(end) && end>start,"no common interval");
            var relative=selected.Select(a=>a.StoredAliasKeys!.Value.Secondary).Distinct().ToArray();
            var anchor=relative.Length==1&&relative[0]!=0?Resolve(relative[0]):null;
            Emit("LIST",new{pin.Ordinal,list.Name,list.Offset,list.End,list.Sha256,list.DeclaredCount,
                CommonStart=start,ExclusiveEnd=end,CommonReference=anchor==null?null:Hex(relative[0]),
                CommonLiteralAddress=anchor?.Address?.LiteralTransformOnly==true});
            foreach (var action in actions)
            {
                var proof=evidence.Actions.Single(a=>a.StartOffset==action.StartOffset);
                var k=proof.Keys;
                Require(proof.ActionSha256==Hash(action.EncodedAction.Span) && proof.EndOffset==action.EndOffset &&
                    proof.Clip==action.AnimationReference && proof.RelativeTo==Resolve(k.Secondary),"action identity mismatch");
                foreach (ulong key in new[]{k.Primary,k.Secondary,k.ParentEntity})
                {
                    if (key==0 || !roles.Add(key))continue;
                    var alias=aliases.Resolve(key);var target=Resolve(key);
                    var item=targets.SingleOrDefault(t=>t.AliasKey==key);
                    if (item!=null)
                        Require((item.Kind==MovieStoredObjectTargetKind.Direct?target.Primary:target.Fallback)?.ObjectId==item.ObjectGuid,
                            "disagreeing item GUIDs");
                    Emit("ALIAS",new{pin.Ordinal,Key=Hex(key),alias.Status,Name=alias.Candidates.SingleOrDefault()?.StoredName,
                        target.AliasGuidOffset,target.Kind,target.SelectedSlot,LocalObject=LocalObject(target),Primary=Reference(target.Primary),
                        Fallback=Reference(target.Fallback),Address=target.Address is {} address?new{Guid=Hex(address.ObjectGuid),
                            address.LiteralTransformOnly,address.GuidOffset,address.TransformOffset,address.Position,address.Rotation,address.Scale}:null,
                        Item=item==null?null:new{Guid=Hex(item.ObjectGuid),item.StoredObjectLabel,item.Kind,item.CatalogId,
                            Catalog=records.GetValueOrDefault((3u,item.CatalogId))?.Ordinal,item.ObjectGuidOffset,item.AliasTargetOffset,item.CatalogIdOffset}});
                }
                var p=action.AnimationPlaybackProfile ?? throw new InvalidDataException("No animation profile.");
                var clipRow=records[(proof.Clip.Type,proof.Clip.Id)];
                Emit("ACTION",new{pin.Ordinal,list.Name,action.Index,proof.StartOffset,proof.EndOffset,proof.ActionSha256,
                    proof.KeysOffset,Entity=Hex(k.Primary),RelativeTo=Hex(k.Secondary),ParentEntity=Hex(k.ParentEntity),
                    Clip=clipRow.Ordinal,clipRow.Id,action.PhysicalTiming,action.AnimationTiming,p.Absolute,p.BodyRetarget,p.UseAnimOffset,
                    p.AttachAtStart,p.DetachAtStart,p.AttachAtEnd,p.DetachAtEnd,p.AnimMask,p.RawMpaaFlag1,p.RawMpaaFlag2,
                    Selected=keys.Contains(k.Primary)});
                if (!keys.Contains(k.Primary)) continue;
                Require(k.ParentEntity==0 && CinematicOverlapCensus.ClassifyProfile(p)==CinematicOverlapCensus.Profile.Candidate,
                    "selected group no longer has an isolated profile");
                var samples=clip(clipRow.Id);
                var segment=AuthoredCinematicSegmentSpec.FromAction(action)?.Bind(samples.Timing)
                    ?? throw new InvalidDataException("No verified trim.");
                int owner=Enumerable.Range(0,samples.Tracks.Count).Single(i=>samples.Tracks[i].Key==0);
                float At(double t)=>segment.SourceSeconds(t-segment.TimelineStart);
                var times=new[]{start,start+(end-start)*.5,Math.BitDecrement(end),start}.Select(At).ToArray();
                var roots=times.Select(t=>samples.Sample(t,owner)).ToArray();
                Require(roots[0]==roots[^1] && times[0]==times[^1],"reverse seek mismatch");
                Emit("OWNER",new{pin.Ordinal,list.Name,action.Index,Times=times,Changed=roots.Any(r=>r!=roots[0]),
                    StartRotation=new[]{roots[0].Rotation.X,roots[0].Rotation.Y,roots[0].Rotation.Z,roots[0].Rotation.W},
                    StartScale=new[]{roots[0].Scale.X,roots[0].Scale.Y,roots[0].Scale.Z},
                    Translation=roots.Take(3).Select(v=>new[]{v.Translation.X,v.Translation.Y,v.Translation.Z})});
            }
        }
        static object? Reference(MovieAddressReference? value)=>value==null?null:new
        {
            Guid=value.ObjectId is ulong guid?Hex(guid):null,value.ObjectIdOffset,value.AttributeOffset,
            Context=value.Context.Status,Scope=value.Context.Identifier is ulong scope?Hex(scope):null,
            ExplicitEmpty=value.Context.StoredText=="",value.Context.ValueOffset
        };
    }
}

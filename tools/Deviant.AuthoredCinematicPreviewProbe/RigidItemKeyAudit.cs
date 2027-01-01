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
using Deviant.Formats.Scenes;
using Deviant.Formats.Containers;

// Read-only comparison of ordinary item tables. A missing source channel is
// never discarded, rebound by ordinal, or granted a playback exception here.
internal static class RigidItemKeyAudit
{
    private const string IndexSha="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    private sealed record Diagnostic(uint Key,int Source,int? Selector,string Status);
    private sealed record Channel(int Index,int StoredIndex,int ConstantIndex,long Offset,byte Flags,
        bool Identity,bool Constant,bool ExactScale,int Frames);
    private sealed record Table(uint CatalogId,ResourceIdentity Root,CinematicStoredNode[] Children,bool HierarchyQualified);
    private static string Hash(ReadOnlySpan<byte> data)=>Convert.ToHexStringLower(SHA256.HashData(data));
    private static void Require(bool ok,string message){if(!ok)throw new InvalidDataException(message);}
    private static void Emit(string tag,object value)=>Console.WriteLine(tag+" "+JsonSerializer.Serialize(value));

    // Retail PC ecf52321: 3C1044/6A read NODE +30/+34. 3C1D40..3C1DDC
    // writes descriptor +110's primary key back into each +118 compact row
    // and preserves both selectors. 3C1E10..3C1E7E sorts rows, not selectors.
    // 3F3430..3F346B and 3F399A..3F39C8 merge unsigned full keys. Report both
    // the lookup and the conservative binding rule; no target exists on inequality.
    private static Diagnostic[] Merge(uint[] source,(uint Primary,uint Secondary)[] children)
    {
        Require(source.Length is >0 and <=4096&&source[0]==0&&children.Length<=4096&&
            source.Distinct().Count()==source.Length&&source.SequenceEqual(source.Order()),"invalid source key order");
        var rows=children.Select((n,i)=>(n.Primary,n.Secondary,Selector:i+1)).OrderBy(n=>n.Primary).ToArray();
        var result=new List<Diagnostic>{new(0,0,0,"Owner")};
        int p=0;
        for(int i=1;i<source.Length;i++)
        {
            uint key=source[i];
            while(p<rows.Length&&rows[p].Primary<key)p++;
            if(p>=rows.Length||rows[p].Primary!=key)
                result.Add(new(key,i,null,rows.Any(r=>r.Secondary==key)?"SecondaryOnly":"Absent"));
            else if(p+1<rows.Length&&rows[p+1].Primary==key)result.Add(new(key,i,null,"Ambiguous"));
            else result.Add(new(key,i,rows[p].Selector,rows[p].Secondary==key?"Exact":"SelectorMismatch"));
        }
        return result.ToArray();
    }

    public static void Test()
    {
        var rows=Merge([0,2,3,4,5,6,0x90000002],[(4,4),(2,2),(5,6),(0x90000002,0x90000002)]);
        Require(rows[0].Selector==0&&rows[1].Selector==2&&rows[2].Status=="Absent"&&rows[3].Selector==1&&
            rows[4].Status=="SelectorMismatch"&&rows[5].Status=="SecondaryOnly"&&rows[6].Selector==4,"ordinal or low-bit substitution");
        Require(Merge([0,2],[(2,2),(2,2)])[1].Status=="Ambiguous","ambiguous target");
        foreach(uint[] bad in new uint[][]{[1],[0,3,2],[0,1,1]})
        {
            try{_=Merge(bad,[(1,1)]);throw new Exception("bad source accepted");}
            catch(InvalidDataException){}
        }
        Console.WriteLine("PASS exact unsigned merge, missing middle key, preserved selectors, secondary-only, conflicts, order and duplicates");
        var id=new ResourceIdentity("test",1);
        var cat=new ResourceIdentity("test",2);
        string sha=new('a',64);
        var node=new CinematicStoredNode(id with{MemberPath="dc-object/1/2002/1"},5,5,sha);
        var model=new CinematicStoredCatalogSource(cat,sha,id,0,2,0,0,1,
            [node,node with{Identity=id with{MemberPath="dc-object/2/2002/2"}}],"fixture");
        var target=new MovieStoredObjectTarget(9,MovieStoredObjectTargetKind.Fallback,10,"standalone",
            new(MovieAliasTargetContextStatus.Text,0,"",10),42,12,14,16,18);
        var tracks=new CinematicItemTrackMetadata(sha,1,[0u],"fixture");
        var owner=new CinematicStoredItemLink(target,model,tracks,[]);
        bool Valid(CinematicStoredItemLink item)=>NativeRigidItemAnimationSession.CanAttempt(item);
        Require(!Valid(owner),"unverified one-row table");
        void SetFlag(byte value)
        {
            tracks=tracks with{SingleOwnerFlags=value};
            owner=owner with{Tracks=tracks};
        }
        SetFlag(0x17);
        Require(Valid(owner),"one exact moving owner without child tracks");
        SetFlag(0x14);
        Require(Valid(owner),"one static owner without child tracks");
        foreach(byte unsupported in new byte[]{0,1,0x40,0x57,0xff})
        {
            SetFlag(unsupported);Require(!Valid(owner),"unverified owner flags");
        }
        SetFlag(0x17);
        Require(!Valid(owner with{MatchingTrackNodes=[node]})&&
            !Valid(owner with{Tracks=tracks with{Keys=[5u]}})&&!Valid(owner with{Tracks=tracks with{Keys=[0u,0u]}})&&
            !Valid(owner with{Tracks=tracks with{TrackCount=2,Keys=[0u,0u]}})&&
            !Valid(owner with{Tracks=tracks with{TrackCount=2,Keys=[0u,6u]}})&&
            !Valid(owner with{Tracks=tracks with{TrackCount=2}})&&!Valid(owner with{Tracks=tracks with{ClipSha256=null}})&&
            !Valid(owner with{Model=model with{NodeArrayCount=1}})&&!Valid(owner with{Model=model with{SkeletonCount=1}})&&
            !Valid(owner with{Model=model with{NodeCount=1}})&&!Valid(owner with{Target=target with{ObjectGuid=0}})&&
            !Valid(owner with{Target=target with{Context=new(MovieAliasTargetContextStatus.Numeric,1,ValueOffset:1)}}),
            "unknown/duplicate keys, extra matches, foreign context, malformed owner or rigged model accepted");
        Console.WriteLine("PASS moving/static single owner, missing proof, wrong target and malformed/unsupported channel refusals");
    }

    public static async Task RunAsync(string input)
    {
        Test();
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token=deadline.Token;
        var timer=Stopwatch.StartNew();
        var path=ArchiveReader.ResolveIndex(input);
        using var indexFile=SourceIdentity.OpenPinned(path);
        using var depFile=SourceIdentity.OpenPinned(Path.ChangeExtension(path,".dep"));
        Require(RandomAccess.GetLength(indexFile)==10465049&&RandomAccess.GetLength(depFile)==26030856,"pinned metadata sizes");
        long reads=2*10465049+26030856;
        using var admission=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,n)=>
        {
            token.ThrowIfCancellationRequested();
            if(n<=0||Interlocked.Add(ref reads,n)>512L<<20)throw new InvalidOperationException("Item key census read limit.");
        });
        var budget=new AssetMemoryBudget(384L<<20);
        try
        {
            var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
            Require(source.IndexContentId==IndexSha&&source.ReliableVolumeStamps&&source.IndexStamp.Reliable,"pinned source");
            using var index=await MovieCinematicBulkIndex.ReadAsync(source,budget,token:token);
            Require(index.CompleteCandidateScope&&index.Scope.DependencySha256=="c47f0fde7bd550ac88fca73ce67c97500460b788af5add98d18e756892ffee9e","incomplete script scope");
            using var scratch=budget.Reserve(8L<<20,"bounded rigid target comparison");
            using var pinned=ArchiveSourceSession.Acquire(source,budget.Reserve);
            var resolver=new ArchiveResourceResolver(source);
            var links=index.Rows.SelectMany(r=>r.StoredItems.Select(item=>(Row:r,Item:item))).ToArray();
            var models=links.GroupBy(p=>p.Item.Model.Catalog).ToArray();
            Require(links.Length==115&&models.Length==15&&links.Select(p=>p.Row.Clip).Distinct().Count()==74,"control set changed");
            Emit("INDEX",new{index.VisitedScripts,Links=links.Length,Catalogs=models.Length,index.ItemClipBytesRead,reads});
            var tables=new Dictionary<ResourceIdentity,Table>();
            foreach(var model in models)
            {
                token.ThrowIfCancellationRequested();
                var item=model.First().Item;
                Require(model.All(p=>ReferenceEquals(item.Model,p.Item.Model)&&item.Target.CatalogId==p.Item.Target.CatalogId),
                    "conflicting catalog evidence");
                var table=await ReadTable(source,item,budget,token);
                tables.Add(model.Key,table);
                Emit("MODEL",new{table.CatalogId,model.Key.Ordinal,Container=item.Model.Container!.Ordinal,
                    Root=table.Root.MemberPath,Count=table.Children.Length,table.HierarchyQualified,
                    DifferentWords=table.Children.Count(n=>n.Word172!=n.Word176),Links=model.Count()});
            }
            var channels=new Dictionary<ResourceIdentity,Dictionary<uint,Channel>>();
            var totals=new SortedDictionary<string,int>();
            void Note(string key)=>totals[key]=totals.GetValueOrDefault(key)+1;
            var focus=new HashSet<long>();
            foreach(var relation in links.GroupBy(p=>(p.Item.Model.Catalog,p.Row.Clip)))
            {
                token.ThrowIfCancellationRequested();
                var (row,item)=relation.First();
                var target=tables[item.Model.Catalog];
                bool accepted=NativeRigidItemAnimationSession.CanAttempt(item);
                Require(row.Clip!=null&&relation.All(p=>p.Item.Tracks==item.Tracks&&NativeRigidItemAnimationSession.CanAttempt(p.Item)==accepted),
                    "inconsistent clip provenance");
                var keys=item.Tracks.Keys.ToArray();
                foreach(var _ in relation)Note(accepted?"strict candidate":"strict refusal");
                string? invalid=keys.Length==0?"no keys":!keys.Contains(0u)?"no owner":
                    keys.Distinct().Count()!=keys.Length?"duplicate source":
                    !keys.SequenceEqual(keys.Order())?"unsorted source":null;
                if(invalid!=null)
                {
                    Require(!accepted,"invalid key table was marked eligible");
                    Note("refused clip/model pairs");
                    foreach(var _ in relation)Note(invalid);
                    Emit("SOURCE_REFUSAL",new{target.CatalogId,Clip=row.RawClip.Id,Ordinal=row.Clip!.Ordinal,Reason=invalid,
                        Count=keys.Length,Links=relation.Count(),ContainsControl=keys.Contains(0x6e638b19u)});
                    continue;
                }
                var merge=Merge(keys,target.Children.Select(n=>(n.Word172,n.Word176)).ToArray());
                var missing=merge.Where(k=>k.Status is not ("Exact" or "Owner")).ToArray();
                if(keys.Length==1)
                {
                    foreach(var occurrence in relation)
                    {
                        long before=budget.UsedBytes;
                        try
                        {
                            Require(accepted&&target.HierarchyQualified,"candidate metadata incomplete");
                            bool moves=await CheckOwnerAsync(source,index,occurrence.Row,occurrence.Item,budget,token);
                            Note(moves?"owner motion":"owner static");
                        }
                        catch(InvalidDataException ex)
                        {
                            Emit("OWNER_REFUSAL",new{Script=occurrence.Row.Script.Ordinal,Clip=row.RawClip.Id,
                                row.StoredActionName,ex.Message,Flag=item.Tracks.SingleOwnerFlags});
                        }
                        Require(before==budget.UsedBytes,"owner-only lease leak");
                    }
                }
                if(missing.Length==0&&accepted&&row.RawClip.Id!=22516)continue;
                if(!channels.TryGetValue(row.Clip!,out var data))
                {
                    try{data=await ReadChannels(source,row,item,resolver,budget,token);}
                    catch(InvalidDataException error)when(row.RawClip.Id is not (22515 or 22516))
                    {
                        Emit("UNSUPPORTED",new{Id=row.RawClip.Id,error.Message});data=[];
                    }
                    channels.Add(row.Clip!,data);
                }
                var unmatched=missing.Select(m=>new
                {
                    Key=m.Key.ToString("X8"),m.Status,m.Source,
                    RootOnly=item.Model.Nodes.Any(n=>n.Identity==target.Root&&(n.Word172==m.Key||n.Word176==m.Key)),
                    OtherCatalogs=tables.Values.Where(t=>t!=target&&t.Children.Any(n=>n.Word172==m.Key||n.Word176==m.Key)).Select(t=>t.CatalogId).ToArray(),
                    Track=data.GetValueOrDefault(m.Key)
                }).ToArray();
                if(!accepted)
                {
                    Note("refused clip/model pairs");
                    string cause=keys.Length==1?"owner only":unmatched.Length==0?"other refusal":
                        string.Join("+",unmatched.Select(m=>m.Status).Distinct().Order());
                    foreach(var _ in relation)Note("links: "+cause);
                    if(keys.Length==1&&data.TryGetValue(0,out var root))
                        foreach(var _ in relation)Note(root.Constant?"owner only constant":"owner only moving");
                    foreach(var m in unmatched)
                    {
                        Note(m.Status);
                        Note(m.Track==null?"unsupported":m.Track.Identity?"constant identity":m.Track.Constant?"constant nonidentity":"moving");
                        if(m.OtherCatalogs.Length!=0)Note("occurs in other catalog");
                    }
                }
                Emit("PAIR",new{target.CatalogId,Clip=row.RawClip.Id,ClipOrdinal=row.Clip!.Ordinal,item.Tracks.ClipSha256,
                    Owner=data.GetValueOrDefault(0u),Keys=keys.Length,Label=item.Target.StoredObjectLabel,Links=relation.Count(),Scripts=relation.Select(p=>p.Row.Script.Ordinal).Distinct(),accepted,
                    ExactMatches=merge.Count(x=>x.Status=="Exact"),unmatched});
                if(row.RawClip.Id==22515)
                {
                    Require(!accepted&&target.CatalogId==1512&&target.HierarchyQualified&&target.Children.Length==12&&
                        unmatched is [{Key:"6E638B19",Status:"Absent",RootOnly:false,Track:{Index:3,StoredIndex:4,ConstantIndex:8,Flags:0x14,Identity:true,Frames:271}}]&&
                        item.Tracks.ClipSha256=="1a8ec1f8c228dd9972bdcfe9df31e834b5317dcfbcd8fd287277056f3534c953","exact fifth role changed");
                    foreach(var pair in relation)focus.Add(pair.Row.Script.Ordinal);
                    Emit("SELECTORS",merge.Select(m=>new{Key=m.Key.ToString("X8"),m.Selector,m.Status}));
                }
            }
            Require(focus.SetEquals([262345L,262412L])&&totals["strict candidate"]==84&&totals["strict refusal"]==31&&
                totals.GetValueOrDefault("owner motion")==9&&totals.GetValueOrDefault("owner static")==2,
                "directed list or strict controls changed");
            pinned.Session.EnsureCurrent();index.EnsureCurrent(source);token.ThrowIfCancellationRequested();
            Emit("PASS",totals);
        }
        finally
        {
            using var process=Process.GetCurrentProcess();
            Emit("BUDGET",new{reads,budget.PeakBytes,budget.UsedBytes,process.PeakWorkingSet64,Seconds=timer.Elapsed.TotalSeconds});
            Require(budget.UsedBytes==0,"retained item proof memory");
        }
    }

    private static async Task<bool> CheckOwnerAsync(ArchiveSnapshot source,MovieCinematicBulkIndex index,
        CinematicActionReference action,CinematicStoredItemLink item,AssetMemoryBudget budget,CancellationToken token)
    {
        using var session=await NativeRigidItemAnimationSession.OpenAsync(source,index,action,item,budget,token,previewStoredSegment:true);
        using var reference=await NativeInlineAnimationClipSession.OpenAsync(source,action.Clip!,action.RawClip.Id,budget,item.Tracks.ClipSha256,token);
        var geometry=session.Geometry;
        var nodes=geometry.Nodes;
        Require(session.OwnerOnly&&session.Clip==reference.Identity&&session.Catalog==item.Model.Catalog&&
            session.Revision==index.Revision&&ReferenceEquals(session.MemoryBudget,budget)&&nodes.Count==item.Model.NodeCount&&
            nodes.Count(n=>n.ParentKey==null)==1&&nodes[0].ParentKey==null&&reference.Samples.Tracks is [{Key:0}]&&
            reference.SecondaryTrackCount==0&&geometry.Primitives.Count>0,"owner-only source or hierarchy changed");
        var byName=nodes.Select((n,i)=>(n.Key,i)).ToDictionary(x=>x.Key,x=>x.i);
        var first=session.WorldPose(0,token);
        var basis=geometry.Primitives.ToDictionary(p=>p.Key,p=>Vector3.Transform(p.Positions[0],session.PrimitiveWorld(p.Key,first)));
        float displacement=0;
        bool motion=false;
        using(AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,n)=>throw new InvalidOperationException("seek reread "+stage)))
        {
            for(int step=0;step<=16;step++)
            {
                double time=session.Duration*step/16d;
                var values=reference.Samples.Sample((float)time,0);
                var q=values.Rotation;
                var expected=Matrix4x4.CreateFromQuaternion(new(q.X,q.Y,q.Z,q.W))*
                    Matrix4x4.CreateTranslation(values.Translation.X,values.Translation.Y,values.Translation.Z);
                var local=session.LocalPose(time,token);var world=session.WorldPose(time,token);
                Require(local[0]==expected&&world[0]==expected&&float.IsFinite(expected.GetDeterminant())&&
                    MathF.Abs(expected.GetDeterminant()-1)<.0001f,"root differs from independent clip sample");
                for(int i=1;i<nodes.Count;i++)
                    Require(SceneTransformMath.TryRead(nodes[i].Transform!,out var rest)&&rest==local[i]&&
                        world[i]==rest*world[byName[nodes[i].ParentKey!]],"child lost its exact parent or rest transform");
                foreach(var p in geometry.Primitives)
                {
                    var m=session.PrimitiveWorld(p.Key,world);
                    var node=nodes.Single(n=>n.PrimitiveKeys.Contains(p.Key));
                    Require(m==world[byName[node.Key]]&&m.M14==0&&m.M24==0&&m.M34==0&&m.M44==1,"wrong mesh binding");
                    motion|=m!=session.PrimitiveWorld(p.Key,first);
                    displacement=Math.Max(displacement,Vector3.Distance(Vector3.Transform(p.Positions[0],m),basis[p.Key]));
                }
            }
            Require(float.IsFinite(displacement)&&first.SequenceEqual(session.WorldPose(0,token)),"nonfinite or non-reversible motion");
            try{_=session.WorldPose(.0,new CancellationToken(true));throw new Exception("uncancelled seek");}
            catch(OperationCanceledException){}
            try{_=session.WorldPose(double.NaN,token);throw new Exception("invalid seek");}
            catch(ArgumentOutOfRangeException){}
        }
        await session.ValidateSourceAsync(token);
        // Exercise the existing export-input validation in memory only. No output file.
        using(var fbx=await session.CreateFbxInputsAsync(token:token))
            Require(fbx.Animation.Tracks is [{Keys.Count:>1}]&&fbx.Animation.Tracks[0].NodeKey==nodes[0].Key&&
                fbx.Animation.Identity==session.Clip&&fbx.Animation.DurationSeconds==session.Duration,"unexpected child animation");
        var lists=index.Cutscenes.Where(e=>e.ExactIndexedAnimations.Any(a=>ReferenceEquals(a,action)))
            .Select(e=>new{e.DisplayName,e.ListStart,e.ListEnd,e.Complete}).ToArray();
        Emit("OWNER",new{Script=action.Script.Ordinal,action.ActionStart,action.StoredActionName,action.RoleName,
            item.Target.StoredObjectLabel,item.Target.CatalogId,Clip=action.RawClip.Id,Ordinal=session.Clip.Ordinal,
            session.Duration,Segment=session.PreviewSegment?.Duration,Lists=lists,Nodes=nodes.Count,Meshes=geometry.Primitives.Count,
            Vertices=geometry.Primitives.Sum(p=>p.Positions.Count),motion,displacement,Root=first[0].Translation.ToString()});
        return motion;
    }

    private static async Task<Table> ReadTable(ArchiveSnapshot source,CinematicStoredItemLink item,AssetMemoryBudget budget,CancellationToken token)
    {
        using var lease=await NativeContainerLease.OpenMetadataAsync(source,item.Model.Container!,budget,token);
        var directory=lease.Directory;
        var nodes=new List<SceneNodeRecord>();
        foreach(var frame in directory.Objects.Where(f=>f.NativeType==2002))
        {
            var saved=item.Model.Nodes.Single(n=>n.Identity==frame.Identity);
            var decoded=new NodeRecordReader().Read(frame,lease.Revision,lease.SourceExtents,token:token).Value
                ??throw new InvalidDataException("unavailable ordinary NODE");
            Require(saved.Word172==decoded.Word172&&saved.Word176==decoded.Word176&&Hash(frame.RawPayload.Span)==saved.Sha256,
                "hierarchy source changed");
            nodes.Add(decoded);
        }
        Require(nodes.Count==item.Model.Nodes.Count&&nodes.Count is >1 and <=4096,"incomplete hierarchy");
        var hierarchy=new SceneHierarchyBuilder().Build(directory,nodes,new(4096,256),token);
        var root=hierarchy.Roots.Single();
        var lookup=hierarchy.Nodes.ToDictionary(n=>n.Identity);
        var retained=item.Model.Nodes.ToDictionary(n=>n.Identity);
        var order=new List<CinematicStoredNode>();
        var seen=new HashSet<ResourceIdentity>();
        void Walk(ResourceIdentity current)
        {
            token.ThrowIfCancellationRequested();
            Require(seen.Add(current),"repeated hierarchy node");
            if(current!=root)order.Add(retained[current]);
            foreach(var child in lookup[current].Children)Walk(child);
        }
        Walk(root);
        var native=new NativeReferenceResolver(directory);
        int rootEntities=0;
        foreach(var frame in directory.Objects.Where(f=>f.NativeType is 2009 or 2048 or 2049 or 2050 or 2064 or 2178))
        {
            if(!new SceneEntityReader().TryRead(frame,out var entity,out var error,token)||entity?.Node==null)
                throw new InvalidDataException(error??"missing item entity");
            var resolution=native.Resolve(entity.Node);
            Require(resolution.Status==ReferenceStatus.Unique&&resolution.Candidates.Count==1&&seen.Contains(resolution.Candidates[0]),
                "ambiguous entity node");
            if(resolution.Candidates[0]==root)rootEntities++;
        }
        lease.EnsureUnchanged();
        return new(item.Target.CatalogId,root,order.ToArray(),seen.Count==nodes.Count&&hierarchy.Diagnostics.Count==0&&
            hierarchy.Nodes.All(n=>n.TransformStatus==SceneTransformStatus.Available)&&rootEntities==1&&
            !directory.Objects.Any(f=>f.NativeType is 2013 or 2138));
    }

    private static async Task<Dictionary<uint,Channel>> ReadChannels(ArchiveSnapshot source,CinematicActionReference action,
        CinematicStoredItemLink item,ArchiveResourceResolver resolver,AssetMemoryBudget budget,CancellationToken token)
    {
        var row=source.FindRecord(action.Clip!.Ordinal)!;
        Require(row.Type==2033&&row.Id==action.RawClip.Id&&row.StoredSize is >=48 and <=1048576,"clip extent");
        using var scratch=budget.Reserve(row.StoredSize*16+(2L<<20),"inline control clip and constant channels");
        var raw=await resolver.ReadAsync(action.Clip,0,(int)row.StoredSize,token);
        Require(Hash(raw)==item.Tracks.ClipSha256,"stored clip digest changed");
        Require(item.Model.Catalog.IndexContentId==IndexSha,"foreign catalog");
        var doc=new AnimationDataReader().Decode(raw,action.Clip,new(IndexSha,source.PhysicalSourceStamp),
            new(row.VolumeName,row.Offset,row.StoredSize,item.Tracks.ClipSha256),AnimationReadProfile.Version14Blocks,token).Value
            ??throw new InvalidDataException("unqualified animation frame");
        var layout=doc.Version14Layout??throw new InvalidDataException("wrong clip version");
        var rows=layout.Tables.Single(t=>t.Kind=="0x40").Rows;
        Require(rows.Select(r=>r.Fields[0].Bits).SequenceEqual(item.Tracks.Keys),"primary table changed");
        if((layout.Flags&0x9000)!=0||layout.PostTableDiagnostics.Count!=0)
        {
            Emit("UNSUPPORTED",new{row.Id,layout.Flags,layout.PostTableDiagnostics});return [];
        }
        var desc=AnimationVersion14Streams.ReadDescriptor(doc,token);
        if(layout.PostTableRemainderResourceOffset is not long at||layout.PostTableRemainderLength is not long length||
            at<0||length<0||at+length!=raw.Length||length!=(long)desc.Sizing.AlignedSourceByteLength)
            throw new InvalidDataException("unqualified inline stream");
        using var samples=AnimationWideSamples.Read(doc,raw.AsMemory((int)at,(int)length),budget.Reserve,token);
        var result=new Dictionary<uint,Channel>();
        for(int i=0;i<samples.Tracks.Count;i++)
        {
            var track=samples.Tracks[i];var first=samples.RawSample(0,i);
            bool constant=true;
            for(int frame=1;frame<samples.Timing.Count;frame++)
            {
                token.ThrowIfCancellationRequested();
                if(samples.RawSample(frame,i)!=first){constant=false;break;}
            }
            bool unit=first.Scale is {X:1,Y:1,Z:1};
            bool identity=constant&&unit&&first.Rotation==new Vector4(0,0,0,1)&&first.Translation is {X:0,Y:0,Z:0};
            result.Add(track.Key,new(i,track.StoredIndex,track.ConstantIndex,rows[i].ResourceOffset,track.Flags,
                identity,constant,unit,samples.Timing.Count));
        }
        return result;
    }
}

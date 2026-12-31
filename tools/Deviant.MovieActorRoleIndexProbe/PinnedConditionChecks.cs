using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Status = Deviant.Formats.Narrative.MovieConditionStatus;

// Separate opt-in test. Never discovers clips, scenes or expression bodies for export.
internal static class PinnedConditionChecks
{
    private const string IndexSha="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    private const int IndexBytes=10465049;
    private static readonly Dictionary<long,(string Hash,int Count)> Directed=new()
    {
        [232613]=("75e332e1cdffdc81d5a36cc1d48dde04626603a3c5c992fc456e8bec166ec71b",4),
        [232195]=("76979aee2cbc283756ba75223276003c34fa266d05a5841660cef7e5bf0268a4",15),
        [39431]=("fdd8f5996979f20eab6c3df157e5659b86898ed84ea0d2e164ab0cd1542e67ea",1),
        [238087]=("1e813758fdee44e3479823749208ad8d1d4e1be1351ca08c8ffc661d5953f9df",1)
    };
    private static void Check(bool ok,string label)
    {
        if(!ok)throw new InvalidDataException("Condition graph: "+label);
    }

    internal static async Task Run(string path)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token=deadline.Token;
        Check(Path.IsPathFullyQualified(path)&&new FileInfo(path).Length==IndexBytes,"exact local index");
        var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        Check(source.IndexContentId==IndexSha&&source.IndexStamp.Reliable,"index digest and stamp");
        var revision=new SourceRevision(IndexSha,source.PhysicalSourceStamp);
        var budget=new AssetMemoryBudget(384L<<20);
        var groups=source.Records.Where(r=>r.Type is 19000 or 19001).ToArray();
        Check(groups.Count(r=>r.Type==19000)==1156 && groups.Count(r=>r.Type==19001)==218 &&
            groups.Sum(r=>r.StoredSize)==82432759,"bounded groups and collections");
        var candidates=source.Records.Where(r=>r.Type==4288 && r.StoredSize is >=2048 and <=131072 &&
            !Directed.ContainsKey(r.Ordinal)).ToArray();
        // Midpoint of every equal ordinal stratum. No filtering by chapter, label or result.
        Check(candidates.Length==4785,"sampling universe");
        var sample=Enumerable.Range(0,96).Select(i=>candidates[(2*i+1)*candidates.Length/192]).ToArray();
        var scripts=Directed.Keys.Select(source.RequireRecord).Concat(sample).ToArray();
        Check(sample.DistinctBy(r=>r.Package).Count()==23&&scripts.Sum(r=>r.StoredSize)==2363960&&
            scripts.All(r=>r.Type==4288&&r.Validity==ResourceValidity.Valid),"sample count and size");

        long total=2L*IndexBytes;
        int verifications=0;
        long expectedScript=0;
        bool registryPass=false;
        var groupSizes=groups.Select(r=>r.StoredSize).ToHashSet();
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,n)=>{
            token.ThrowIfCancellationRequested();
            Check(n>0 && n<=(160L<<20)-total,"bounded physical request");
            if(stage=="VerificationRead")Check(n==IndexBytes&&++verifications==1,"single shared index check");
            else if(stage=="ArchiveRead" && expectedScript==n)expectedScript=0;
            else Check(stage=="ArchiveRead"&&registryPass&&groupSizes.Contains(n),"unexpected read");
            total+=n;
        });
        await using(var pin=ArchiveSourceSession.Acquire(source,budget.Reserve))
        {
            using var scratch=budget.Reserve(16L<<20,"condition probe metadata");
            var selected=new List<(ResourceIdentity Id,string Sha,int[] Starts)>();
            using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach(var row in scripts)
            {
                var id=new ResourceIdentity(IndexSha,row.Ordinal);
                expectedScript=row.StoredSize;
                var bytes=await pin.Session.ReadAsync(id,0,(int)row.StoredSize,token);
                Check(expectedScript==0,"script read receipt");
                var hash=SHA256.HashData(bytes);
                string digest=Convert.ToHexStringLower(hash);
                var offsets=Offsets(bytes);
                if(Directed.TryGetValue(row.Ordinal,out var known))
                    Check(known.Hash==digest&&known.Count==offsets.Length,"directed script pin");
                else sha.AppendData(hash);
                if(offsets.Length>0)selected.Add((id,digest,offsets));
            }
            Check(Convert.ToHexStringLower(sha.GetHashAndReset())=="263e3c13a996e6cd18b7c7a0be41c0b9dd618c4cb63f249b416d8711a13a95c7" &&
                selected.Count==19 && selected.Sum(r=>r.Starts.Length)==63,"independent script and condition census");
            var first=selected[0];
            long baseline=budget.UsedBytes;
            var tiny=new AssetMemoryBudget(1);
            try { using var bad=await MovieConditionInspection.ReadAsync(source,revision,first.Id,first.Sha,first.Starts,tiny,token:token);
                throw new Exception("accepted budget"); }
            catch(ArchiveException e)when(e.Code=="AssetMemoryLimit"){Check(tiny.UsedBytes==0,"denied budget");}
            try { using var bad=await MovieConditionInspection.ReadAsync(source,revision with {PhysicalSourceStamp="foreign"},
                first.Id,first.Sha,first.Starts,budget,token:token);throw new Exception("foreign revision"); }
            catch(InvalidDataException){}
            try { using var bad=await MovieConditionInspection.ReadAsync(source,revision,first.Id,first.Sha,first.Starts,
                budget,token:new(true));throw new Exception("ignored cancellation"); }
            catch(OperationCanceledException){}
            expectedScript=source.RequireRecord(first.Id.Ordinal).StoredSize;
            using(var local=await MovieConditionInspection.ReadAsync(source,revision,first.Id,first.Sha,first.Starts,budget,token:token))
                Check(local.GetCurrent() is {ResolvedCount:1,HasUnresolvedReferences:true} e &&
                    e.References.Count(x=>x.Status==Status.NeedsRegistry)==3,"script-only selection");
            Check(expectedScript==0&&budget.UsedBytes==baseline,"local release");

            registryPass=true;
            long previous=total;
            using var registry=await SceneGameObjectRegistryIndex.ReadDeclarationsOnlyAsync(source,budget,token);
            Check(registry.SourceBytesRead==82432759 && total-previous==registry.SourceBytesRead &&
                registry.SceneRootCount==0,"declarations only");
            Check(registry.QualifiedGroups==1153 && registry.CollectionCount==218,"registry qualification changed");
            Console.WriteLine($"Registry {registry.QualifiedGroups}/{registry.GroupCount}, collections {registry.CollectionCount}, metadata {registry.SourceBytesRead} bytes.");
            baseline=budget.UsedBytes;
            previous=total;
            var extra=new List<MovieConditionReference>();
            foreach(var item in selected)
            {
                long before=total;
                expectedScript=source.RequireRecord(item.Id.Ordinal).StoredSize;
                var result=await registry.ReadConditionsAsync(item.Id,item.Sha,item.Starts,token);
                using(result)
                {
                    var graph=result.GetCurrent();
                    Check(expectedScript==0&&graph.Revision==revision && graph.Source.PayloadSha256==item.Sha &&
                        graph.Script==item.Id && graph.References.Select(e=>e.StartOffset).SequenceEqual(item.Starts),"exact action receipts");
                    foreach(var e in graph.References)
                    {
                        if(e.Declaration is not {} declaration){ Check(e.Reason!=null,"unresolved reason");continue; }
                        Check(e.Target?.ObjectId==declaration.OwnerId&&e.Keys.RawConditionKey2==declaration.EntryId&&
                            declaration.Expression.Container==declaration.Resource&&declaration.ExpressionSha256.Length==64&&
                            declaration.EntryGuid.Length==8 && declaration.OwnerGuid.Length==8,"full expression receipts");
                    }
                    var targets=graph.References.Where(e=>e.Status==Status.RegistryExpression)
                        .Select(e=>e.Declaration!).DistinctBy(d=>d.Resource).ToArray();
                    Check(total-before==graph.Source.Length+targets.Sum(t=>t.Source.Length),"one read per qualified group");
                    Check(targets.All(t=>t.Membership is { UsedNegativeMarkerCoverage:true } &&
                        t.Source.PayloadSha256 is {Length:64} && t.Membership.CollectionSource.PayloadSha256 is {Length:64}),
                        "incomplete registry requires exact marker exclusion and both digests");
                    if(Directed.ContainsKey(item.Id.Ordinal))
                    {
                        ValidateDirected(graph);
                        Console.WriteLine($"PASS {item.Id.Ordinal}: {graph.ResolvedCount} exact, {targets.Length} groups, {total-before} bytes.");
                    }
                    else extra.AddRange(graph.References);
                }
                try{result.GetCurrent();throw new Exception("retained disposed graph");}catch(ObjectDisposedException){}
                Check(budget.UsedBytes==baseline,"result released");
            }
            var groupIds=extra.Where(e=>e.Declaration?.Membership!=null)
                .Select(e=>e.Declaration!.Resource.Ordinal).Distinct().Order().ToArray();
            Check(extra.Count==42&&extra.Count(e=>e.Status==Status.ScriptExpression)==5&&
                extra.Count(e=>e.Status==Status.RegistryExpression)==37&&groupIds.Length==11,"held-out frame coverage");
            Console.WriteLine("96 additional scripts / 23 packages: "+string.Join(", ",extra.GroupBy(e=>e.Status).Select(g=>$"{g.Key} {g.Count()}")));
            Console.WriteLine($"Selected reads {total-previous}, external group ordinals {string.Join(',',groupIds)}.");
            registry.EnsureCurrent(source);pin.Session.EnsureCurrent();
        }
        Check(budget.UsedBytes==0&&verifications==1,"complete source and memory release");
        Console.WriteLine($"PASS requested {total} including index passes, peak {budget.PeakBytes}, final {budget.UsedBytes}.");
    }

    private static int[] Offsets(byte[] data)
    {
        ReadOnlySpan<byte> signature=[0xf7,0x10,0,0,6,0,0,0,.."COM_CONT"u8];
        var list=new List<int>();
        int markers=0;
        for(int p=0;p<=data.Length-12;p++)
        {
            if(data.AsSpan(p,12).SequenceEqual("SCPTCOND\x02\0\0\0"u8))markers++;
            if(data.Length-p<signature.Length||!data.AsSpan(p,signature.Length).SequenceEqual(signature))continue;
            Check(list.Count<256,"frame limit");
            var action=new MovieTimelineReader().DecodeActionFromSnapshot(4288,data,p);
            Check(action.ScriptCondition is {} condition&&condition.PayloadOffset==action.EndOffset-16&&
                condition.RawConditionKey1==BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(action.EndOffset-16))&&
                condition.RawConditionKey2==BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(action.EndOffset-8)),"independent condition keys");
            list.Add(p);
        }
        Check(list.Count==markers,"framed marker coverage");
        return list.ToArray();
    }

    private static void ValidateDirected(MovieConditionGraph graph)
    {
        Check(graph.ResolvedCount==graph.References.Count,"directed unresolved condition "+graph.Script.Ordinal+" "+
            string.Join(", ",graph.References.Where(e=>e.Declaration==null).Select(e=>e.Reason)));
        foreach(var edge in graph.References)
        {
            var d=edge.Declaration!;
            if(graph.Script.Ordinal==232195||graph.Script.Ordinal==232613&&edge.StartOffset==21366)
            {
                Check(edge.Alias.SelectedSlot==MovieAddressSlot.Fallback && d.Resource==graph.Script&&
                    d.Membership==null&&edge.Status==Status.ScriptExpression,"local fallback");
                if(graph.Script.Ordinal==232613)Check(d.OwnerId==0xAF74424EAEF9E6C3&&d.EntryGuid.Offset==102057&&
                    d.EntryId==0xA573E1544813BEC1&&edge.AliasKeyOffset==21578,"local entry offsets");
            }
            else
            {
                bool connor=graph.Script.Ordinal==39431;
                Check(edge.Status==Status.RegistryExpression&&edge.Alias.SelectedSlot==MovieAddressSlot.Primary&&
                    d.Resource.Ordinal==(connor?711:894)&&d.OwnerId==(connor?0x9889EB566FEC0C80UL:0x5B2707BDE4184542UL)&&
                    d.Membership?.Collection.Ordinal==(connor?82:98)&&d.Membership.Member.Offset==25&&
                    d.Source.PayloadSha256==(connor?"12d2bbd4d54855236d382bd2ef3d765a27b3eae617060bb7802b3eea9532700a":
                        "162a49cfdb3d3e4297148c461b5691e6d5ddfc2e03171f4008541f0f891d62b1"),"registry primary");
                if(connor)Check(d.EntryGuid.Offset==208844,"Connor entry offset");
                if(graph.Script.Ordinal==238087)Check(d.EntryGuid.Offset==156633,"Kara entry offset");
            }
        }
    }
}

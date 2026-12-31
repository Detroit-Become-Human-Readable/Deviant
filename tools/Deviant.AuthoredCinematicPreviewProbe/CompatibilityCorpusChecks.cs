using System.Diagnostics;
using System.Reflection;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Census=Deviant.Browser.CinematicOverlapCensus;
using Check=Deviant.Browser.CinematicOverlapQualification;

// Opt-in headless proof. Plan the indexed corpus but open payloads only for the previously
// reviewed first qualification manifest. A planned occurrence is never counted as sampled.
internal static class CompatibilityCorpusChecks
{
    const string First="d998ffb18d2f6a83eef7314d79af412adc5d6e4e7f85f12de9a7bb73805e7767";
    const string Second="9dd34632e08e214774065b65af96583e16ff1126d554cd933d83cdde3ce74049";
    const long MaximumBytes=1280L<<20;

    public static async Task RunAsync(string input)
    {
        using var deadline=new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var token=deadline.Token;
        long requested=0;
        void Admit(string stage,long bytes)
        {
            token.ThrowIfCancellationRequested();
            if(bytes<0||Interlocked.Add(ref requested,bytes)>MaximumBytes)throw new Check.ReadLimitException($"Corpus read bound at {stage}.");
        }
        var wall=Stopwatch.StartNew();
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(Admit);
        var path=ArchiveReader.ResolveIndex(input);
        using var idx=SourceIdentity.OpenPinned(path);
        using var dep=SourceIdentity.OpenPinned(Path.ChangeExtension(path,".dep"));
        if(RandomAccess.GetLength(idx)!=10465049||RandomAccess.GetLength(dep) is <28 or >67108864)
            throw new InvalidDataException("Unexpected input extents.");
        Admit("index",2L*10465049);Admit("dependency allowance",128L<<20);
        var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"||!source.IndexStamp.Reliable)
            throw new InvalidDataException("Index revision changed.");
        var budget=new AssetMemoryBudget(1024L<<20);
        try
        {
            using var movies=await MovieCinematicBulkIndex.ReadAsync(source,budget,token:token);
            using var registry=await CinematicRegistryRoleIndex.ReadAsync(source,movies,budget,token);
            using var rigs=await CinematicRigCompatibilityIndex.ReadAsync(source,movies,registry,budget,token);
            Console.WriteLine($"INDEX scripts {movies.VisitedScripts}/{movies.Scope.Candidates.Count}, actions {movies.Rows.Count}, lists {movies.Cutscenes.Count}, rig/clip pairs {rigs.Visited}/{rigs.Candidates}, charged {requested}, seconds {wall.Elapsed.TotalSeconds:F2}");
            Console.WriteLine("KEY STATUS "+string.Join(", ",rigs.Results.GroupBy(r=>r.Status).Select(g=>$"{g.Key}={g.Count()}")));
            if(!movies.CompleteCandidateScope||!rigs.Complete||rigs.Results.Any(r=>r.PlaybackVerified))
                throw new InvalidDataException("Incomplete metadata scope or inappropriate playback claim.");
            using var audit=budget.Reserve(16L<<20,"corpus audit metadata");
            var items=movies.Rows.SelectMany(a=>a.StoredItems.Select(i=>(Row:a,Item:i))).ToArray();
            if(items.Any(x=>x.Item.PlaybackQualified))throw new Exception("Stored item metadata was counted as playback.");
            Console.WriteLine($"ITEMS {items.Length} stored, {items.Count(x=>NativeRigidItemAnimationSession.CanAttempt(x.Item))} standalone key candidates");
            foreach(var item in items.Where(x=>NativeRigidItemAnimationSession.CanAttempt(x.Item)).DistinctBy(x=>x.Item.Model.Catalog).Take(8))
                Console.WriteLine($"ITEM script {item.Row.Script.Ordinal}@{item.Row.ActionStart} catalog {item.Item.Model.Catalog.Ordinal} clip {item.Row.Clip?.Ordinal} {item.Item.Target.StoredObjectLabel} / {item.Row.StoredActionName} (metadata only)");
            var entries=movies.Cutscenes.OrderBy(e=>e.DisplayName,StringComparer.OrdinalIgnoreCase).ThenBy(e=>e.Script.Ordinal).ThenBy(e=>e.ListStart).ToArray();
            Census.Binding? Bind(CinematicActionReference row)=>Census.FromRetained(row,registry,rigs);
            var allowance=Check.ResourceAllowanceForIndex(source.IndexStamp);
            Check.Manifest Build(Census.Result r)=>Check.BuildManifest(source,movies,registry,rigs,r,budget,token,allowance);
            long baseline=budget.UsedBytes,indexReads=requested;
            var all=new List<Census.Candidate>();
            bool Collect(Census.Candidate c)
            {
                if(all.Count>=Check.MaximumRetainedOccurrences)throw new InvalidDataException("Fixture census cap.");
                all.Add(c);return true;
            }
            var timer=Stopwatch.StartNew();
            var census=Census.Analyze(entries,Bind,budget,token,Collect);
            Console.WriteLine($"CENSUS {census.AnalyzedLists} analyzed, {census.CandidateLists} candidate lists, {all.Count} spans, {census.DistinctObjects} objects, {census.MissingActivityLists} missing activity, {census.BoundedOmissions} bounded omissions, {timer.Elapsed.TotalMilliseconds:F1} ms");
            if(all.Count!=496||census.Ranked.Count!=128||all.Select(Check.KeyFor).Distinct().Count()!=all.Count)
                throw new InvalidDataException("Pinned occurrence census changed.");

            // Isolate the old repeated materialization cost on exactly the same live indexes.
            // This is a lower bound for that old planning loop, not a playback benchmark.
            var request=typeof(AuthoredCinematicClipRequest).GetMethod("TryCreateExperimental",BindingFlags.Static|BindingFlags.NonPublic)!
                .CreateDelegate<Func<ArchiveSnapshot,MovieCinematicBulkIndex,CinematicRegistryRoleIndex,CinematicRigCompatibilityIndex,CinematicActionReference,CinematicCutsceneEntry,AuthoredCinematicClipRequest?>>();
            long allocations=GC.GetAllocatedBytesForCurrentThread();timer.Restart();
            foreach(var pair in census.Ranked)
            {
                token.ThrowIfCancellationRequested();
                if(request(source,movies,registry,rigs,pair.First,pair.Entry)==null||request(source,movies,registry,rigs,pair.Second,pair.Entry)==null)
                    throw new InvalidDataException("Retained pair missed by individual action admission.");
            }
            Console.WriteLine($"INDIVIDUAL request checks {2*census.Ranked.Count}: {timer.Elapsed.TotalMilliseconds:F2} ms, {GC.GetAllocatedBytesForCurrentThread()-allocations} allocated bytes");
            timer.Restart();allocations=GC.GetAllocatedBytesForCurrentThread();
            var first=Build(census);
            Console.WriteLine($"BATCH full plan {timer.Elapsed.TotalMilliseconds:F2} ms, {GC.GetAllocatedBytesForCurrentThread()-allocations} allocated bytes, hash {Check.Digest(first)}");
            if(Check.Digest(first)!=First||first.Groups.Count!=8||first.Groups.Sum(g=>g.Occurrences.Count)!=12)
                throw new InvalidDataException("Pinned first plan changed. No sample admitted.");
            var selected=census.Ranked[0];
            var foreign=Build(census with{Ranked=[selected with{Entry=selected.Entry with{}},selected with{First=selected.First with{}},
                selected with{Second=selected.Second with{}},selected with{Target=selected.Target with{ObjectGuid=0}}]});
            if(foreign.RejectedMetadata!=4||foreign.Groups.Count!=0)throw new InvalidDataException("Accepted cloned or unrelated source rows.");
            try{Check.BuildManifest(source,movies,registry,rigs,census,budget,new CancellationToken(true));throw new Exception("Missing cancellation.");}
            catch(OperationCanceledException){}
            var tiny=new AssetMemoryBudget(1024);
            try{Check.BuildManifest(source,movies,registry,rigs,census,tiny,token);throw new Exception("Missing budget refusal.");}
            catch(ArchiveException ex)when(ex.Code=="AssetMemoryLimit"&&tiny.UsedBytes==0){}
            if(requested!=indexReads||budget.UsedBytes!=baseline)throw new Exception("Planning read payloads or leaked memory.");

            var indexed=Check.ChargeIndexVerification(first,source.IndexStamp,First,10465049);
            if(indexed.RequestedBytes!=399544588||indexed.RequestedBytes>MaximumBytes-requested)throw new InvalidDataException("Reviewed allowance unavailable.");
            var readGate=new Check.RequestGuard(indexed.RequestedBytes);
            void Progress(Check.Group? group){if(group==null)readGate.End();else readGate.Begin(group);}
            Check.BatchResult batch;
            using(AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(readGate.Admit))
                batch=await Check.QualifyAsync(source,movies,registry,rigs,census,First,10465049,budget,Progress,token,allowance);
            if(batch.Cancelled||readGate.Active||budget.UsedBytes!=baseline||requested-indexReads!=readGate.TotalRequestedBytes)
                throw new InvalidDataException("Sampling did not settle.");
            var receipts=Check.MergeReceipts(new Dictionary<Check.ExactOccurrenceKey,Check.Qualification>(),batch,movies.Revision);
            foreach(var g in batch.Groups)
            foreach(var result in g.Occurrences)
            {
                var o=result.Occurrence;
                var match=census.Ranked.Single(c=>Check.KeyFor(c)==Check.KeyFor(g.Pair,o));
                Console.WriteLine($"SAMPLE {result.Outcome} {result.Samples} times, script {o.Script.Ordinal}@{o.ListStart}, actions {o.First.Index}/{o.Second.Index}, model {g.Pair.Rig.Container.Ordinal}, rig {g.Pair.Rig.NativeRigId}, {match.Entry.DisplayName}, {match.First.RoleName}, {match.First.StoredActionName} + {match.Second.StoredActionName}");
                if(result.Outcome!=Check.Qualification.SampledReferenceLocal||result.Samples!=3||result.Matrices<=0||result.FirstClipSha256?.Length!=64||result.SecondClipSha256?.Length!=64)
                    throw new InvalidDataException("Unproven sampled result.");
            }
            var next=Check.RankContinuation(entries,Bind,receipts,budget,token);
            var second=Build(next.Census);
            if(Check.Digest(second)!=Second||next.Census.RankedEligibleSpans!=484)throw new InvalidDataException("Continuation changed.");
            Console.WriteLine($"PASS first batch {receipts.Count} receipts, {readGate.TotalRequestedBytes} charged, next {next.Census.RankedEligibleSpans} unchecked; second plan {Check.Digest(second)}.");

            // Traverse every remaining candidate using only retained metadata. The local set records
            // scheduling decisions, never compatibility. Never feed invented results into the UI cache.
            var scheduled=receipts.Keys.ToHashSet();var plan=second;int plans=1;
            timer.Restart();
            while(plan.Groups.Count>0)
            {
                foreach(var group in plan.Groups)
                foreach(var occurrence in group.Occurrences)
                    if(!scheduled.Add(Check.KeyFor(group.Pair,occurrence)))throw new Exception("Duplicate scheduling.");
                plans++;
                if(scheduled.Count==all.Count)break;
                var remaining=Census.Analyze(entries,Bind,budget,token,c=>!scheduled.Contains(Check.KeyFor(c)));
                plan=Build(remaining);
            }
            if(!scheduled.SetEquals(all.Select(Check.KeyFor))||requested!=indexReads+readGate.TotalRequestedBytes||budget.UsedBytes!=baseline)
                throw new InvalidDataException("Corpus scheduling incomplete or leaked.");
            Console.WriteLine($"PASS {scheduled.Count} unique planned in {plans} batches, {all.Count-receipts.Count} unsampled, zero extra archive reads, {timer.Elapsed.TotalMilliseconds:F1} ms continuation planning.");
        }
        finally
        {
            Console.WriteLine($"TOTAL {requested}/{MaximumBytes} bytes, {wall.Elapsed.TotalSeconds:F1} seconds, peak ledger {budget.PeakBytes}, final ledger {budget.UsedBytes}.");
            if(budget.UsedBytes!=0)throw new InvalidOperationException("Corpus memory leak.");
        }
    }
}

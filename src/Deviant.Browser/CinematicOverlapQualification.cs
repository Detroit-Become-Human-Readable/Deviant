using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Formats.Animation;
using Deviant.Formats.Models;
using Deviant.Formats.Scenes;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>Read-only planning for bounded offline compatibility sampling. This is a manifest of
/// metadata candidates, not animation qualification, and never opens a clip or geometry.</summary>
public static class CinematicOverlapQualification
{
    public const int MaximumGroups=8,MaximumOccurrences=16,MaximumOccurrencesPerGroup=2,MaximumRankedSpans=128;
    public const long MaximumRequestedBytes=512L*1024*1024;
    public sealed record Rig(ResourceIdentity Catalog,ResourceIdentity Container,ResourceIdentity Skeleton,ResourceIdentity NodeArray,uint NativeRigId,string DirectorySha256);
    public sealed record Clip(ResourceIdentity Identity,uint NativeId,DecodedExtent KeyExtent);
    public sealed record Pair(Rig Rig,Clip First,Clip Second);
    public sealed record Request(ResourceIdentity Identity,uint Type,uint NativeId,string Volume,long Offset,long StoredBytes,long RequestedBytes);
    public sealed record ActionReceipt(int Index,int Start,int End,string Sha256,Clip Clip,ResourceIdentity Group,ResourceIdentity Collection,DecodedExtent GuidExtent,DecodedExtent CatalogPair);
    public sealed record Occurrence(SourceRevision Revision,ResourceIdentity Script,string ScriptSha256,int ListStart,int ListEnd,string ListSha256,ulong Role,ulong ObjectGuid,string Label,double Start,double End,ActionReceipt First,ActionReceipt Second,IReadOnlyList<Request> Requests);
    public sealed record Candidate(Pair Pair,Occurrence Occurrence,IReadOnlyList<Request> Shared);
    public sealed record Group(Pair Pair,IReadOnlyList<Request> Shared,IReadOnlyList<Occurrence> Occurrences,long RequestedBytes);
    public sealed record Manifest(int RankedSpans,int RetainedCandidates,int RejectedMetadata,int DeferredSpans,IReadOnlyList<Group> Groups,long RequestedBytes);

    public const int MaximumRetainedOccurrences=1024;
    public const long ContinuationReceiptBytes=2L*1024*1024;
    public sealed record ExactActionKey(int Index,int Start,int End,string Sha256,ResourceIdentity Clip,uint NativeId);
    public sealed record ExactOccurrenceKey(SourceRevision Revision,ResourceIdentity Script,string ScriptSha256,int ListStart,int ListEnd,string ListSha256,ulong Role,ulong ObjectGuid,
        ResourceIdentity Catalog,ResourceIdentity Container,ResourceIdentity Skeleton,ResourceIdentity NodeArray,ExactActionKey First,ExactActionKey Second,double Start,double End);
    public static ExactOccurrenceKey KeyFor(CinematicOverlapCensus.Candidate candidate)
    {
        var e=candidate.Entry;var target=candidate.Target;
        ExactActionKey Action(CinematicActionReference a,int index)=>new(index,a.ActionStart,a.ActionEnd,a.ActionSha256,a.Clip??throw new InvalidDataException("Missing exact overlap clip."),a.RawClip.Id);
        return new(e.Revision,e.Script,e.ScriptSha256,e.ListStart,e.ListEnd,e.ListSha256,candidate.Role,target.ObjectGuid,target.Catalog,target.Container,target.Skeleton,target.NodeArray,Action(candidate.First,candidate.FirstAction),Action(candidate.Second,candidate.SecondAction),candidate.Start,candidate.End);
    }
    public static ExactOccurrenceKey KeyFor(Pair pair,Occurrence occurrence)
    {
        var rig=pair.Rig;
        ExactActionKey Action(ActionReceipt a)=>new(a.Index,a.Start,a.End,a.Sha256,a.Clip.Identity,a.Clip.NativeId);
        return new(occurrence.Revision,occurrence.Script,occurrence.ScriptSha256,occurrence.ListStart,occurrence.ListEnd,occurrence.ListSha256,occurrence.Role,occurrence.ObjectGuid,rig.Catalog,rig.Container,rig.Skeleton,rig.NodeArray,Action(occurrence.First),Action(occurrence.Second),occurrence.Start,occurrence.End);
    }
    // Budget refusal is an attempted but unchecked occurrence; it must not be memoized as content incompatibility.
    public static bool Settled(Qualification q)=>Enum.IsDefined(q)&&q!=Qualification.BudgetRefused;
    public static bool RankedForContinuation(ExactOccurrenceKey key,IReadOnlyDictionary<ExactOccurrenceKey,Qualification> receipts,bool retryDeferred)=>
        retryDeferred?receipts.TryGetValue(key,out var outcome)&&outcome==Qualification.BudgetRefused:!receipts.ContainsKey(key);
    public sealed record ContinuationRank(CinematicOverlapCensus.Result Census,bool RetryDeferred,int MaximumOccurrences);
    public static ContinuationRank RankContinuation(IReadOnlyList<CinematicCutsceneEntry> entries,Func<CinematicActionReference,CinematicOverlapCensus.Binding?> bind,
        IReadOnlyDictionary<ExactOccurrenceKey,Qualification> receipts,AssetMemoryBudget memory,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(receipts.Count>MaximumRetainedOccurrences||receipts.Any(p=>!Enum.IsDefined(p.Value)))throw new InvalidDataException("Retained compatibility receipt bound.");
        if(receipts.Count>0&&(entries.Count==0||receipts.Keys.Any(k=>k.Revision!=entries[0].Revision)||entries.Any(e=>e.Revision!=entries[0].Revision)))throw new ArchiveException("SourceChanged","Retained compatibility query source changed.");
        CinematicOverlapCensus.Result Scan(bool retry)=>CinematicOverlapCensus.Analyze(entries,bind,memory,token,
            c=>RankedForContinuation(KeyFor(c),receipts,retry));
        var census=Scan(false);bool deferred=false;
        if(census.RankedEligibleSpans==0&&receipts.Values.Any(q=>q==Qualification.BudgetRefused)){deferred=true;census=Scan(true);}
        return new(census,deferred,deferred?MaximumOccurrences:Math.Min(MaximumOccurrences,MaximumRetainedOccurrences-receipts.Count));
    }
    public static IReadOnlyDictionary<ExactOccurrenceKey,Qualification> MergeReceipts(IReadOnlyDictionary<ExactOccurrenceKey,Qualification> previous,BatchResult batch,SourceRevision current)
    {
        if(previous.Count>MaximumRetainedOccurrences||previous.Any(p=>p.Key.Revision!=current||!Enum.IsDefined(p.Value)))throw new ArchiveException("SourceChanged","Retained qualification receipts do not match this source.");
        if(batch.Groups.Count>MaximumGroups||batch.Groups.Sum(g=>g.Occurrences.Count)>MaximumOccurrences)throw new InvalidDataException("Compatibility batch result bound.");
        var merged=new Dictionary<ExactOccurrenceKey,Qualification>(previous);
        var seen=new HashSet<ExactOccurrenceKey>();
        foreach(var group in batch.Groups)
        foreach(var outcome in group.Occurrences)
        {
            var o=outcome.Occurrence;
            if(o.First.Clip==o.Second.Clip||(o.First.Clip!=group.Pair.First&&o.First.Clip!=group.Pair.Second)||(o.Second.Clip!=group.Pair.First&&o.Second.Clip!=group.Pair.Second))throw new InvalidDataException("Foreign exact group receipt.");
            var key=KeyFor(group.Pair,o);
            if(key.Revision!=current||!Enum.IsDefined(outcome.Outcome)||!seen.Add(key)||merged.TryGetValue(key,out var existing)&&Settled(existing))
                throw new InvalidDataException("Duplicate, stale or already settled exact compatibility receipt.");
            if(!merged.ContainsKey(key)&&merged.Count>=MaximumRetainedOccurrences)throw new InvalidDataException("Retained compatibility receipt cap.");
            merged[key]=outcome.Outcome;
        }
        return new System.Collections.ObjectModel.ReadOnlyDictionary<ExactOccurrenceKey,Qualification>(merged);
    }
    private static bool SameOccurrence(Occurrence a,Occurrence b)=>a.Revision==b.Revision&&a.Script==b.Script&&a.ListStart==b.ListStart&&a.ListEnd==b.ListEnd&&a.ListSha256==b.ListSha256&&a.Role==b.Role&&a.First.Index==b.First.Index&&a.Second.Index==b.Second.Index&&a.Start==b.Start&&a.End==b.End;

    public static Manifest Plan(IReadOnlyList<Candidate> candidates,int rankedSpans,int rejectedMetadata,AssetMemoryBudget budget,CancellationToken token=default,long maximumBytes=MaximumRequestedBytes,int maximumOccurrences=MaximumOccurrences)
    {
        token.ThrowIfCancellationRequested();
        if(candidates.Count>MaximumRankedSpans||rankedSpans>MaximumRankedSpans||rankedSpans!=candidates.Count+rejectedMetadata||rejectedMetadata<0||maximumBytes is <0 or >MaximumRequestedBytes||maximumOccurrences is <1 or >MaximumOccurrences)throw new InvalidDataException("Overlap qualification planning bound.");
        using var scratch=budget.Reserve(2L*1024*1024,"bounded overlap qualification manifest");
        // One representative per exact pair. Prefer rig diversity, then fill by available candidate duration.
        // Duplicates do not increase priority or consume an additional occurrence slot.
        var groups=candidates.GroupBy(c=>c.Pair).Select(g=>
        {
            var unique=new List<Occurrence>();
            foreach(var c in g.OrderByDescending(x=>x.Occurrence.End-x.Occurrence.Start).ThenBy(x=>x.Occurrence.Script.Ordinal).ThenBy(x=>x.Occurrence.ListStart).ThenBy(x=>x.Occurrence.Role).ThenBy(x=>x.Occurrence.Start).ThenBy(x=>x.Occurrence.First.Index).ThenBy(x=>x.Occurrence.Second.Index))
            {
                token.ThrowIfCancellationRequested();
                if(double.IsFinite(c.Occurrence.Start)&&double.IsFinite(c.Occurrence.End)&&c.Occurrence.End>c.Occurrence.Start&&!unique.Any(o=>SameOccurrence(o,c.Occurrence)))unique.Add(c.Occurrence);
            }
            return (Pair:g.Key,Shared:g.First().Shared,Occurrences:unique.ToArray(),SharedConsistent:g.All(c=>c.Shared.SequenceEqual(g.First().Shared)));
        }).Where(g=>g.SharedConsistent&&g.Occurrences.Length>0)
          .OrderByDescending(g=>g.Occurrences.Take(MaximumOccurrencesPerGroup).Sum(o=>o.End-o.Start)).ThenBy(g=>g.Pair.Rig.Container.Ordinal).ThenBy(g=>g.Pair.Rig.Catalog.Ordinal).ThenBy(g=>g.Pair.Rig.NativeRigId).ThenBy(g=>g.Pair.First.Identity.Ordinal).ThenBy(g=>g.Pair.Second.Identity.Ordinal).ToArray();
        var selected=new List<Group>();var rigs=new HashSet<Rig>();var picked=new HashSet<Pair>();long used=0;int occurrences=0;
        foreach(bool diverse in new[]{true,false})
        foreach(var g in groups)
        {
            token.ThrowIfCancellationRequested();
            if(selected.Count>=MaximumGroups||occurrences>=maximumOccurrences)break;
            if(picked.Contains(g.Pair)||(diverse&&rigs.Contains(g.Pair.Rig)))continue;
            long bytes=Cost(g.Shared);if(bytes>maximumBytes-used)continue;
            var admitted=new List<Occurrence>();
            foreach(var o in g.Occurrences)
            {
                if(admitted.Count>=MaximumOccurrencesPerGroup||occurrences+admitted.Count>=maximumOccurrences)break;
                long extra=Cost(o.Requests);if(extra>maximumBytes-used-bytes)continue;
                bytes+=extra;admitted.Add(o);
            }
            if(admitted.Count==0)continue;
            selected.Add(new(g.Pair,g.Shared.ToArray(),admitted.ToArray(),bytes));picked.Add(g.Pair);rigs.Add(g.Pair.Rig);used+=bytes;occurrences+=admitted.Count;
        }
        token.ThrowIfCancellationRequested();
        return new(rankedSpans,candidates.Count,rejectedMetadata,candidates.Count-occurrences,selected.ToArray(),used);
        static long Cost(IReadOnlyList<Request> rs)
        {
            long sum=0;foreach(var r in rs){if(r.RequestedBytes<=0||r.StoredBytes<=0||r.RequestedBytes>MaximumRequestedBytes-sum)return MaximumRequestedBytes+1;sum+=r.RequestedBytes;}return rs.Count==0?MaximumRequestedBytes+1:sum;
        }
    }

    public static Manifest BuildManifest(ArchiveSnapshot source,MovieCinematicBulkIndex cinematic,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility,CinematicOverlapCensus.Result census,AssetMemoryBudget budget,CancellationToken token=default,long maximumResourceRequestedBytes=MaximumRequestedBytes,int maximumOccurrences=MaximumOccurrences)
    {
        token.ThrowIfCancellationRequested();cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);
        var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        if(compatibility.Revision!=revision||census.Ranked.Count>MaximumRankedSpans)throw new InvalidDataException("Foreign or unbounded overlap census.");
        // Reserve before allocating. Only retain identities wanted by this bounded rank (at most
        // 128 lists and 256 actions), never a fresh reference set of every action in the game.
        using var scratch=budget.Reserve(2L*1024*1024+MaximumRankedSpans*512L,"overlap qualification metadata join");
        var entries=Retained(cinematic.Cutscenes,census.Ranked.Select(c=>c.Entry));
        var rows=Retained(cinematic.Rows,census.Ranked.SelectMany(c=>new[]{c.First,c.Second}));
        HashSet<T> Retained<T>(IReadOnlyList<T> all,IEnumerable<T> requested) where T:class
        {
            var missing=new HashSet<T>(requested,ReferenceEqualityComparer.Instance);
            var found=new HashSet<T>(ReferenceEqualityComparer.Instance);
            for(int i=0;missing.Count!=0&&i<all.Count;i++)
            {
                if((i&1023)==0)token.ThrowIfCancellationRequested();
                var item=all[i];
                if(missing.Remove(item))found.Add(item);
            }
            return found;
        }
        var candidates=new List<Candidate>();int rejected=0;
        // Exact source rows only. The fourfold request factor is a conservative planned upper bound
        // for normal one-group metadata verification/decode; the eventual reader must enforce it.
        Request? Read(ResourceIdentity? id,uint type,long cap,int multiplier)
        {
            if(id is not {} i||i.IndexContentId!=revision.IndexContentId||i.MemberPath is not null||i.Ordinal<0||i.Ordinal>=source.Records.Count||
                source.Records[(int)i.Ordinal] is not {Validity:ResourceValidity.Valid} record||record.Type!=type||record.Ordinal!=i.Ordinal||record.StoredSize<=0||record.StoredSize>cap)return null;
            return new(i,type,record.Id,record.VolumeName,record.Offset,record.StoredSize,checked(record.StoredSize*multiplier));
        }
        foreach(var c in census.Ranked)
        {
            token.ThrowIfCancellationRequested();
            var e=c.Entry;
            if(!entries.Contains(e)||e.Revision!=revision||!e.Complete||!rows.Contains(c.First)||!rows.Contains(c.Second)||!e.ExactIndexedAnimations.Any(x=>ReferenceEquals(x,c.First))||!e.ExactIndexedAnimations.Any(x=>ReferenceEquals(x,c.Second))||
                c.First.Script!=e.Script||c.Second.Script!=e.Script||c.First.ScriptSha256!=e.ScriptSha256||c.Second.ScriptSha256!=e.ScriptSha256||
                c.First.Keys.Primary!=c.Role||c.Second.Keys.Primary!=c.Role||c.FirstAction==c.SecondAction||c.First.Clip==c.Second.Clip){rejected++;continue;}
            // Source freshness brackets the complete plan. Never build playback requests for
            // unselected candidates. QualifyGroup still constructs and revalidates every selected request.
            if(AuthoredCinematicClipRequest.MatchExperimental(c.First,registry,compatibility) is not {} a||
                AuthoredCinematicClipRequest.MatchExperimental(c.Second,registry,compatibility) is not {} b||
                a.Role.ObjectGuid!=c.Target.ObjectGuid||b.Role.ObjectGuid!=c.Target.ObjectGuid||a.Catalog!=c.Target.Catalog||b.Catalog!=c.Target.Catalog||
                a.Evidence.Pair.Container!=c.Target.Container||b.Evidence.Pair.Container!=c.Target.Container||a.SourceRig!=c.Target.Skeleton||b.SourceRig!=c.Target.Skeleton||a.Evidence.NodeArrayIdentity!=c.Target.NodeArray||b.Evidence.NodeArrayIdentity!=c.Target.NodeArray||
                a.Evidence.Pair.RigId!=b.Evidence.Pair.RigId||a.Role.Model?.DirectorySha256 is not {Length:64} dir||dir!=b.Role.Model?.DirectorySha256||
                a.Evidence.ClipKeyExtent is not {} ak||b.Evidence.ClipKeyExtent is not {} bk){rejected++;continue;}
            var container=Read(c.Target.Container,29,NativeContainerLease.MaximumStoredBytes,4);var ca=Read(a.Clip,2033,8*1024*1024,4);var cb=Read(b.Clip,2033,8*1024*1024,4);
            var script=Read(e.Script,4288,8*1024*1024,2);var catalog=Read(c.Target.Catalog,3,long.MaxValue/4,1);
            if(container is null||ca is null||cb is null||script is null||catalog is null||ca.NativeId!=c.First.RawClip.Id||cb.NativeId!=c.Second.RawClip.Id||ak.Container!=a.Clip||bk.Container!=b.Clip){rejected++;continue;}
            var clipA=new Clip(a.Clip,ca.NativeId,ak);var clipB=new Clip(b.Clip,cb.NativeId,bk);
            var ra=Receipt(a,c.FirstAction,clipA);var rb=Receipt(b,c.SecondAction,clipB);
            if(ra is null||rb is null){rejected++;continue;}
            var pair=new Pair(new(c.Target.Catalog,c.Target.Container,c.Target.Skeleton,c.Target.NodeArray,a.Evidence.Pair.RigId,dir),clipA.Identity.Ordinal<clipB.Identity.Ordinal?clipA:clipB,clipA.Identity.Ordinal<clipB.Identity.Ordinal?clipB:clipA);
            Request[] shared=clipA.Identity.Ordinal<clipB.Identity.Ordinal?[container,ca,cb]:[container,cb,ca];
            Request[] requests=[script,ra.Value.Group,ra.Value.Collection,catalog with{RequestedBytes=9},script,rb.Value.Group,rb.Value.Collection,catalog with{RequestedBytes=9}];
            candidates.Add(new(pair,new(revision,e.Script,e.ScriptSha256,e.ListStart,e.ListEnd,e.ListSha256,c.Role,c.Target.ObjectGuid,e.DisplayName,c.Start,c.End,ra.Value.Receipt,rb.Value.Receipt,requests),shared));
        }
        token.ThrowIfCancellationRequested();cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);
        return Plan(candidates,census.Ranked.Count,rejected,budget,token,maximumResourceRequestedBytes,maximumOccurrences);
        (ActionReceipt Receipt,Request Group,Request Collection)? Receipt(AuthoredCinematicClipRequest.ExperimentalMatch request,int index,Clip clip)
        {
            var group=Read(request.Role.Group,19000,GameObjectRegistryReader.MaximumGroupBytes,2);var collection=Read(request.Role.Collection,19001,1024*1024,2);
            if(group is null||collection is null||request.Role.GuidExtent is not {} guid||guid.Container!=group.Identity||request.Role.Model?.CatalogPairExtent is not {} cp||cp.Container!=request.Catalog||cp.Length!=9)return null;
            return(new(index,request.Action.ActionStart,request.Action.ActionEnd,request.Action.ActionSha256,clip,group.Identity,collection.Identity,guid,cp),group,collection);
        }
    }
    /// <summary>Conservative index allowance before planning a new user-selected batch.</summary>
    public static long ResourceAllowanceForIndex(FileStamp stamp)
    {
        if(!stamp.Exists||!stamp.Reliable||stamp.Length<=0)throw new ArchiveException("SourceChanged","Reliable current index verification is unavailable.");
        if(stamp.Length>MaximumRequestedBytes/MaximumGroups)throw new ReadLimitException("Full index verification leaves no bounded batch allowance.");
        return MaximumRequestedBytes-stamp.Length*MaximumGroups;
    }    public static string Digest(Manifest manifest)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manifest))).ToLowerInvariant();
    public sealed record IndexedManifest(string ReviewedResourceManifestSha256,long IndexVerificationBytes,IReadOnlyList<Group> Groups,long RequestedBytes);
    /// <summary>Charge the full current index SHA verification once per pinned group. Unreliable
    /// index stamps may require additional verification on every request and are refused.</summary>
    public static IndexedManifest ChargeIndexVerification(Manifest manifest,FileStamp stamp,string approvedResourceDigest,long approvedIndexBytes)
    {
        string digest=Digest(manifest);
        if(digest!=approvedResourceDigest||!stamp.Exists||!stamp.Reliable||stamp.Length!=approvedIndexBytes||stamp.Length<=0)
            throw new ArchiveException("SourceChanged","Exact reviewed manifest or reliable index-verification extent changed.");
        if(manifest.Groups.Count>MaximumGroups||manifest.RequestedBytes<0||manifest.RequestedBytes>MaximumRequestedBytes||
            stamp.Length>(MaximumRequestedBytes-manifest.RequestedBytes)/Math.Max(1,manifest.Groups.Count))
            throw new ReadLimitException("Full index verification exceeds the reviewed batch request bound.");
        var groups=manifest.Groups.Select(g=>g with{RequestedBytes=checked(g.RequestedBytes+stamp.Length)}).ToArray();
        long total=groups.Sum(g=>g.RequestedBytes);
        if(total!=checked(manifest.RequestedBytes+stamp.Length*groups.Length)||total>MaximumRequestedBytes)
            throw new ReadLimitException("Index verification request accounting mismatch.");
        return new(digest,stamp.Length,groups,total);
    }
    public enum Qualification { SampledReferenceLocal,UnsupportedRig,UnsupportedClip,UnsupportedProfileOrTrim,UnavailableScalar,UnsupportedCompactSelectors,SelectorCollision,InvalidReferencePose,BudgetRefused }
    public sealed record OccurrenceResult(Occurrence Occurrence,Qualification Outcome,string? Diagnostic,string? FirstClipSha256=null,string? SecondClipSha256=null,int Samples=0,int Matrices=0,int UntouchedMatrices=0,int Scalars=0,int PrimarySelectors=0,int ScalarSelectors=0,int AbsentPrimary=0);
    public sealed record GroupResult(Pair Pair,IReadOnlyList<OccurrenceResult> Occurrences);
    public sealed record BatchResult(string ManifestSha256,IReadOnlyList<GroupResult> Groups,int DeferredOccurrences,bool Cancelled);
    public sealed class ReadLimitException(string message):Exception(message);
    /// <summary>Conservative request admission for a single sequential batch. Install its Admit method
    /// in the caller's existing outer admission scope; never replace another admission guard.</summary>
    public sealed class RequestGuard(long maximumBytes)
    {
        private Group? active;
        public long TotalRequestedBytes{get;private set;}
        public long GroupRequestedBytes{get;private set;}
        public bool Active=>active is not null;
        public void Begin(Group group)
        {
            if(active is not null||maximumBytes is <1 or >MaximumRequestedBytes||group.RequestedBytes<=0||group.RequestedBytes>maximumBytes-TotalRequestedBytes)
                throw new ReadLimitException("Qualification group exceeds current total or overlaps another group.");
            GroupRequestedBytes=0;active=group;
        }
        public void Admit(string stage,long bytes)
        {
            if(active is null||bytes<=0||bytes>active.RequestedBytes-GroupRequestedBytes||bytes>maximumBytes-TotalRequestedBytes)
                throw new ReadLimitException("Approved qualification exact request bound exceeded or unexpected source read outside group.");
            GroupRequestedBytes+=bytes;TotalRequestedBytes+=bytes;
        }
        public long End()
        {
            if(active is null)throw new ReadLimitException("No active qualification group.");
            active=null;return GroupRequestedBytes;
        }
    }

    /// <summary>Run only a separately approved, exact current manifest. The caller must supply a single outer
    /// archive read-admission callback enforcing the announced group and total request bounds. This routine
    /// never replaces an upstream admission guard. Source changes, read-bound exceptions and unexpected
    /// errors abandon the entire requested run; cancellation returns only settled, current group receipts.</summary>
    public static async Task<BatchResult> QualifyAsync(ArchiveSnapshot source,MovieCinematicBulkIndex cinematic,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility,CinematicOverlapCensus.Result census,string approvedDigest,long approvedIndexBytes,AssetMemoryBudget budget,Action<Group?> progress,CancellationToken token=default,long maximumResourceRequestedBytes=MaximumRequestedBytes,int maximumOccurrences=MaximumOccurrences)
    {
        ArgumentNullException.ThrowIfNull(progress);
        var manifest=BuildManifest(source,cinematic,registry,compatibility,census,budget,token,maximumResourceRequestedBytes,maximumOccurrences);
        var indexed=ChargeIndexVerification(manifest,source.IndexStamp,approvedDigest,approvedIndexBytes);
        string digest=indexed.ReviewedResourceManifestSha256;
        using var wall=CancellationTokenSource.CreateLinkedTokenSource(token);wall.CancelAfter(TimeSpan.FromMinutes(3));var ct=wall.Token;
        var rev=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        var results=new List<GroupResult>();int total=manifest.Groups.Sum(g=>g.Occurrences.Count);bool cancelled=false;
        foreach(var group in indexed.Groups)
        {
            if(ct.IsCancellationRequested){cancelled=true;break;}
            cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);
            long baseline=budget.UsedBytes;
            progress(group);
            GroupResult settled;
            try{settled=await QualifyGroup(group,ct).ConfigureAwait(false);}
            catch(OperationCanceledException)when(ct.IsCancellationRequested){cancelled=true;break;}
            catch(ArchiveException e)when(e.Code=="AssetMemoryLimit"){settled=RefusedGroup(group,Qualification.BudgetRefused,e.Message);}
            finally{progress(null);if(budget.UsedBytes!=baseline)throw new InvalidOperationException("Overlap group memory ledger did not settle.");}
            cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);results.Add(settled);
        }
        cinematic.EnsureCurrent(source);registry.EnsureCurrent(source);
        return new(digest,results.ToArray(),total-results.Sum(g=>g.Occurrences.Count),cancelled);
        static GroupResult RefusedGroup(Group g,Qualification q,string reason)=>new(g.Pair,g.Occurrences.Select(o=>new OccurrenceResult(o,q,reason)).ToArray());

        async Task<GroupResult> QualifyGroup(Group group,CancellationToken ct)
        {
            var pair=group.Pair;
            using var scratch=budget.Reserve(64L*1024*1024,"bounded independent overlap reference rig and samples");
            await using var pinned=ArchiveSourceSession.Acquire(source,(size,category)=>budget.Reserve(size,category));
            await pinned.Session.ValidateIndexAsync(ct).ConfigureAwait(false);
            // Revalidate each exact original action independently before accessing clip or rig payload.
            var actions=new List<(Occurrence Occurrence,MovieTimelineAction A,MovieTimelineAction B)>();
            var refused=new List<OccurrenceResult>();
            foreach(var o in group.Occurrences)
            {
                ct.ThrowIfCancellationRequested();
                var candidate=census.Ranked.SingleOrDefault(c=>c.Entry.Script==o.Script&&c.Entry.ListStart==o.ListStart&&c.Entry.ListEnd==o.ListEnd&&c.Entry.ListSha256==o.ListSha256&&c.Role==o.Role&&c.FirstAction==o.First.Index&&c.SecondAction==o.Second.Index&&c.Start==o.Start&&c.End==o.End);
                if(candidate is null)throw new ArchiveException("SourceChanged","Selected exact occurrence absent from current census.");
                var ar=AuthoredCinematicClipRequest.TryCreateExperimental(source,cinematic,registry,compatibility,candidate.First,candidate.Entry);
                var br=AuthoredCinematicClipRequest.TryCreateExperimental(source,cinematic,registry,compatibility,candidate.Second,candidate.Entry);
                if(ar is null||br is null||ar.Role.ObjectGuid!=o.ObjectGuid||br.Role.ObjectGuid!=o.ObjectGuid||ar.Clip!=o.First.Clip.Identity||br.Clip!=o.Second.Clip.Identity)
                    throw new ArchiveException("SourceChanged","Reviewed exact occurrence or source join changed.");
                var a=await ar.RevalidateExperimentalAsync(source,budget,ct).ConfigureAwait(false);
                var b=await br.RevalidateExperimentalAsync(source,budget,ct).ConfigureAwait(false);
                if(a.Decoded is not {} first||b.Decoded is not {} second||a.Segment is null||b.Segment is null||
                    CinematicOverlapCensus.ClassifyProfile(first.AnimationPlaybackProfile)!=CinematicOverlapCensus.Profile.Candidate||CinematicOverlapCensus.ClassifyProfile(second.AnimationPlaybackProfile)!=CinematicOverlapCensus.Profile.Candidate)
                {refused.Add(new(o,Qualification.UnsupportedProfileOrTrim,"Exact stored action is not a transition-free direct source."));continue;}
                actions.Add((o,first with{Index=o.First.Index},second with{Index=o.Second.Index}));
            }
            if(actions.Count==0)return new(pair,refused.ToArray());
            NativeContainerLease? lease=null;NativeInlineAnimationClipSession? firstClip=null,secondClip=null;
            try
            {
                NativeSkeletonNodeArrayBindingDocument rig;NativeNodeArrayBodyDocument body;NativeAnimationReferencePose reference;
                try
                {
                    lease=await NativeContainerLease.OpenMetadataAsync(source,pair.Rig.Container,budget,ct).ConfigureAwait(false);
                    if(!lease.IsMetadataOnly)throw new InvalidDataException("Metadata-only rig required.");
                    if(Convert.ToHexString(SHA256.HashData(lease.Directory.RawDirectory)).ToLowerInvariant()!=pair.Rig.DirectorySha256)
                        throw new ArchiveException("SourceChanged","Exact reviewed rig directory changed.");
                    var skeletons=lease.Directory.FindNative(2013,pair.Rig.NativeRigId).Take(2).ToArray();
                    if(skeletons.Length!=1||skeletons[0].Identity!=pair.Rig.Skeleton)throw new ArchiveException("SourceChanged","Exact reviewed skeleton member changed.");
                    var skel=skeletons[0];
                    if(!new SceneEntityReader().TryRead(skel,out var entity,out var error,ct)||entity is null||
                        !new NativeSkeletonReader().TryRead(skel,entity,out var sk,out error,ct)||sk is null)throw new InvalidDataException(error);
                    if(sk.EntityNode is not {} nodeRef||!uint.TryParse(nodeRef.Id,out var nodeId)||nodeId!=pair.Rig.NativeRigId)throw new InvalidDataException("Exact typed skeleton NODEAR reference unavailable.");
                    var nodes=lease.Directory.FindNative(2138,nodeId).Take(2).ToArray();
                    if(nodes.Length!=1||nodes[0].Identity!=pair.Rig.NodeArray)throw new ArchiveException("SourceChanged","Exact reviewed NODEAR member changed.");
                    body=new NativeNodeArrayBodyReader().Read(new NativeNodeArrayReader().Read(nodes[0],rev,lease.SourceExtents,token:ct),token:ct).Value??throw new InvalidDataException("Exact NODEAR body unavailable.");
                    if(!new NativeSkeletonNodeArrayBindingReader().TryRead(sk,rev,body,out var bound,out error,ct)||bound is null)throw new InvalidDataException(error);
                    rig=bound;
                    if(rig.SkeletonIdentity!=pair.Rig.Skeleton||rig.NodeArrayIdentity!=pair.Rig.NodeArray||rig.Revision!=rev)throw new ArchiveException("SourceChanged","Exact rig binding changed.");
                    var raw=body.Nodes.Select(n=>Matrix4x4.CreateScale(n.Components.BasisScale())*Matrix4x4.CreateFromQuaternion(n.Components.QuaternionXyzw())*Matrix4x4.CreateTranslation(n.Components.Translation())).ToArray();
                    if(raw.Length is <1 or >8192)throw new InvalidDataException("Reference node cap.");
                    var globals=new Matrix4x4[raw.Length];var state=new byte[raw.Length];
                    // Iterative chain expansion to avoid untrusted recursion depth.
                    for(int i=0;i<raw.Length;i++)
                    {
                        ct.ThrowIfCancellationRequested();var chain=new List<int>();int at=i;
                        while(at>=0&&state[at]!=2)
                        {
                            ct.ThrowIfCancellationRequested();if(state[at]==1)throw new InvalidDataException("Reference cycle.");state[at]=1;chain.Add(at);
                            uint parent=body.Nodes[at].StoredParent;if(parent!=uint.MaxValue&&parent>=raw.Length)throw new InvalidDataException("Reference parent outside rig.");
                            at=parent==uint.MaxValue?-1:(int)parent;
                        }
                        var basis=at<0?Matrix4x4.Identity:globals[at];
                        for(int j=chain.Count-1;j>=0;j--){int node=chain[j];basis=raw[node]*basis;globals[node]=basis;state[node]=2;}
                    }
                    reference=NativeAnimationReferencePose.Create(body,globals,token:ct);
                }
                catch(InvalidDataException e){return new(pair,refused.Concat(actions.Select(a=>new OccurrenceResult(a.Occurrence,Qualification.UnsupportedRig,e.Message))).ToArray());}
                var audit=NativeAnimationRigBinding.AuditBoundCompactSelectors(rig,body,rev,ct);
                var target=NativeSecondaryAnimationProjection.AuditBoundTarget(rig,body,rev,ct);
                if(audit is null||target is null)return new(pair,refused.Concat(actions.Select(a=>new OccurrenceResult(a.Occurrence,Qualification.UnsupportedRig,"Exact compact or scalar target mapping unavailable."))).ToArray());
                try
                {
                    firstClip=await NativeInlineAnimationClipSession.OpenAsync(source,pair.First.Identity,pair.First.NativeId,budget,token:ct).ConfigureAwait(false);
                    secondClip=await NativeInlineAnimationClipSession.OpenAsync(source,pair.Second.Identity,pair.Second.NativeId,budget,token:ct).ConfigureAwait(false);
                }
                catch(InvalidDataException e){return new(pair,refused.Concat(actions.Select(a=>new OccurrenceResult(a.Occurrence,Qualification.UnsupportedClip,e.Message))).ToArray());}
                foreach(var (o,a,b) in actions)
                {
                    ct.ThrowIfCancellationRequested();
                    var ca=o.First.Clip==pair.First?firstClip:secondClip;var cb=o.Second.Clip==pair.First?firstClip:secondClip;
                    if(ca.Identity!=o.First.Clip.Identity||cb.Identity!=o.Second.Clip.Identity||ca.Identity==cb.Identity)throw new ArchiveException("SourceChanged","Occurrence source order changed.");
                    var p=a.AnimationPlaybackProfile!;var q=b.AnimationPlaybackProfile!;
                    var sa=NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,ca,p,rev,ct);var sb=NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,cb,q,rev,ct);
                    var ta=AuthoredCinematicSegmentSpec.FromAction(a)?.Bind(ca.Samples.Timing);var tb=AuthoredCinematicSegmentSpec.FromAction(b)?.Bind(cb.Samples.Timing);
                    OccurrenceResult Fail(Qualification outcome,string diagnostic)=>new(o,outcome,diagnostic,ca.Extent.PayloadSha256,cb.Extent.PayloadSha256);
                    if(ta is null||tb is null||o.Start<ta.TimelineStart||o.End>ta.TimelineEnd||o.Start<tb.TimelineStart||o.End>tb.TimelineEnd){refused.Add(Fail(Qualification.UnsupportedProfileOrTrim,"Exact authored trim does not contain candidate span."));continue;}
                    if(sa is null||sb is null||sa.Tracks.Concat(sb.Tracks).Any(t=>t.Status is NativeAnimationRigBinding.SparseCompactTrackStatus.SpecialTableOnly or NativeAnimationRigBinding.SparseCompactTrackStatus.OutsideStoredSelectorBound)){refused.Add(Fail(Qualification.UnsupportedCompactSelectors,"Exact compact source or stored selector bounds unavailable."));continue;}
                    NativeSecondaryAnimationProjection.Projection? Scalar(NativeInlineAnimationClipSession c,MovieAnimationPlaybackProfile profile)
                    {
                        if(c.SecondaryTrackCount==0)return null;
                        var mask=CinematicIntervalSweep.ProjectStoredMask(profile with{BodyRetarget=0},rig.Entries.Select(e=>new CinematicIntervalSweep.MaskRigJoint(e.Descriptor.Key,e.Node.StoredParent)).ToArray(),ct);
                        return mask is null?null:NativeSecondaryAnimationProjection.Project(target,rig,c,mask,rev,ct);
                    }
                    var xa=Scalar(ca,p);var xb=Scalar(cb,q);
                    if(ca.SecondaryTrackCount!=0&&xa is null||cb.SecondaryTrackCount!=0&&xb is null||xa?.Tracks.Any(t=>t.Status==NativeSecondaryAnimationProjection.TrackStatus.Absent)==true||xb?.Tracks.Any(t=>t.Status==NativeSecondaryAnimationProjection.TrackStatus.Absent)==true){refused.Add(Fail(Qualification.UnavailableScalar,"Exact independent scalar source/target mapping unavailable."));continue;}
                    var pa=sa.Tracks.Where(t=>t.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible).ToArray();var pb=sb.Tracks.Where(t=>t.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible).ToArray();
                    var va=xa?.Tracks.Where(t=>t.Status==NativeSecondaryAnimationProjection.TrackStatus.Eligible).ToArray()??[];var vb=xb?.Tracks.Where(t=>t.Status==NativeSecondaryAnimationProjection.TrackStatus.Eligible).ToArray()??[];
                    if(!NativeAnimationRigBinding.AreExperimentalSelectorsDisjoint([pa.Select(t=>t.TargetSelector!.Value).ToArray(),pb.Select(t=>t.TargetSelector!.Value).ToArray()],[va.Select(t=>t.ScalarOrdinal!.Value).ToArray(),vb.Select(t=>t.ScalarOrdinal!.Value).ToArray()],rig.Entries.Count,target.StoredScalarCount,ct)){refused.Add(Fail(Qualification.SelectorCollision,"Primary/owner or independent scalar selectors overlap."));continue;}
                    var inputs=new[]{new NativeAnimationRigBinding.ExperimentalTimedSource(sa,ca,a),new NativeAnimationRigBinding.ExperimentalTimedSource(sb,cb,b)};
                    var primary=pa.Select(r=>(Source:ca,Profile:p,Segment:ta,Row:r)).Concat(pb.Select(r=>(Source:cb,Profile:q,Segment:tb,Row:r))).ToDictionary(r=>r.Row.TargetSelector!.Value);
                    var scalars=va.Select(r=>(Source:ca,Segment:ta,Row:r)).Concat(vb.Select(r=>(Source:cb,Segment:tb,Row:r))).ToDictionary(r=>r.Row.ScalarOrdinal!.Value);
                    var defaults=target.Rows.ToDictionary(r=>r.ScalarOrdinal,r=>r.StoredDefault);
                    int count=0,untouched=0,scalarCount=0,sampled=0;bool unavailable=false;
                    foreach(double t in new[]{o.Start,o.Start+(o.End-o.Start)*.5,Math.BitDecrement(o.End)})
                    {
                        ct.ThrowIfCancellationRequested();
                        var got=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs,t,rev,ct);
                        if(got is null){unavailable=true;break;}
                        var reversed=NativeAnimationRigBinding.ReconstructExperimentalReferenceOverlay(rig,body,reference,inputs.Reverse().ToArray(),t,rev,ct);
                        if(reversed is null||!got.LocalMatrices.SequenceEqual(reversed.LocalMatrices)||!got.IndependentSecondaryValues.SequenceEqual(reversed.IndependentSecondaryValues)||got.OwnerLocal!=reversed.OwnerLocal||got.OwnerSource!=reversed.OwnerSource||!got.Sources.SequenceEqual(reversed.Sources))
                            throw new InvalidOperationException("Disjoint source order changed reference overlay.");
                        if(got.RoleKey!=o.Role||got.Sources.Count!=2||got.Sources.Any(r=>r.ActionIndex==a.Index?(r.ClipIdentity!=ca.Identity||r.SourceSeconds!=ta.SourceSeconds(t-ta.TimelineStart)):r.ActionIndex!=b.Index||r.ClipIdentity!=cb.Identity||r.SourceSeconds!=tb.SourceSeconds(t-tb.TimelineStart)))throw new InvalidOperationException("Sample receipt mismatch.");
                        for(int j=0;j<rig.MatrixCount;j++)
                        {
                            ct.ThrowIfCancellationRequested();var expected=Matrix(reference.References[j]);
                            if(primary.TryGetValue(checked((ushort)(j+1)),out var row))
                            {
                                var v=row.Source.Samples.Sample(row.Segment.SourceSeconds(t-row.Segment.TimelineStart),row.Row.SourceTrack);var basis=reference.References[j];
                                if((row.Source.Samples.Tracks[row.Row.SourceTrack].Flags&0x40)!=0)
                                {
                                    float ratio=row.Profile.BodyRetarget==1?AnimationRetargeting.TranslationRatio(row.Source.Samples.SourceHeight,reference.Height):1;
                                    var qr=Quaternion.Multiply(new Quaternion(basis.Rotation.X,basis.Rotation.Y,basis.Rotation.Z,basis.Rotation.W),new Quaternion(v.Rotation.X,v.Rotation.Y,v.Rotation.Z,v.Rotation.W));
                                    var tr=Vector3.Transform(new Vector3(v.Translation.X,v.Translation.Y,v.Translation.Z)*ratio,new Quaternion(basis.Rotation.X,basis.Rotation.Y,basis.Rotation.Z,basis.Rotation.W))+new Vector3(basis.Translation.X,basis.Translation.Y,basis.Translation.Z);
                                    expected=Matrix4x4.CreateScale(new Vector3(v.Scale.X,v.Scale.Y,v.Scale.Z)*new Vector3(basis.Scale.X,basis.Scale.Y,basis.Scale.Z))*Matrix4x4.CreateFromQuaternion(qr)*Matrix4x4.CreateTranslation(tr);
                                }
                                else expected=Matrix(v);
                            }
                            else untouched++;
                            if(got.LocalMatrices[j]!=expected)throw new InvalidOperationException("Independent reference-local sample mismatch.");count++;
                        }
                        for(ushort j=0;j<target.StoredScalarCount;j++)
                        {
                            float expected=scalars.TryGetValue(j,out var row)?row.Source.Samples.Secondary!.Sample(row.Segment.SourceSeconds(t-row.Segment.TimelineStart),row.Row.SourceTrack):defaults[j];
                            if(!float.IsFinite(expected)||got.IndependentSecondaryValues[j]!=expected)throw new InvalidOperationException("Independent scalar sample mismatch.");scalarCount++;
                        }
                        if(primary.TryGetValue(0,out var own))
                        {
                            var expected=Matrix(own.Source.Samples.Sample(own.Segment.SourceSeconds(t-own.Segment.TimelineStart),own.Row.SourceTrack));
                            if(got.OwnerLocal!=expected||got.OwnerSource!=own.Source.Identity)throw new InvalidOperationException("Independent owner sample mismatch.");
                        }
                        else if(got.OwnerLocal!=Matrix4x4.Identity||got.OwnerSource is not null)throw new InvalidOperationException("Unowned sample mismatch.");
                        sampled++;
                    }
                    if(unavailable){refused.Add(Fail(Qualification.InvalidReferencePose,"At least one required sample could not reconstruct the reference-local approximation."));continue;}
                    refused.Add(new(o,Qualification.SampledReferenceLocal,null,ca.Extent.PayloadSha256,cb.Extent.PayloadSha256,sampled,count,untouched,scalarCount,primary.Count,scalars.Count,sa.Tracks.Concat(sb.Tracks).Count(t=>t.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Absent)));
                }
                firstClip.EnsureUnchanged();secondClip.EnsureUnchanged();lease.EnsureUnchanged();
                return new(pair,refused.ToArray());
            }
            finally{secondClip?.Dispose();firstClip?.Dispose();lease?.Dispose();}
        }
        static Matrix4x4 Matrix(AnimationTransformSample v)=>Matrix4x4.CreateScale(v.Scale.X,v.Scale.Y,v.Scale.Z)*Matrix4x4.CreateFromQuaternion(new(v.Rotation.X,v.Rotation.Y,v.Rotation.Z,v.Rotation.W))*Matrix4x4.CreateTranslation(v.Translation.X,v.Translation.Y,v.Translation.Z);
    }

}

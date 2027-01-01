using System.Globalization;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Rigid = Deviant.Browser.NativeRigidItemAnimationSession;

// Opt-in local archive check. Each item starts with no shared session. The caller never
// opens one for it, so the per-item bound detects repeated index hashes during mesh reads.
internal static class RigidSourceLeaseChecks
{
    private sealed record Control(long Script,int Offset,long Clip,long Catalog,long Container,
        int Parts,int Vertices,string IdentityDigest);

    private static readonly Control[] Controls =
    [
        new(262521,766,262522,237616,237617,1,84,
            "762a68575d9356d06beab339402a1ca85e883ef21a0a1b5a417d671f8226310c"),
        new(131215,907,131218,129544,129545,3,3943,
            "5d79f6dff807e7d92cc00fbbebfc9bc2e26d5df1283436491a6c7bfab3074585"),
        new(261602,1328,261624,261603,261604,4,1475,
            "8446f0315e0e490aa90d558a80976a646931f80fcc83cc192c83b1716deb8bb2"),
        new(262526,766,262527,261465,261466,6,2463,
            "7c4074287c69ab52c99e2554b624d9681b191007bc942c19ab7be1a30b0d8d08")
    ];

    public static async Task RunAsync(string input)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var token = timeout.Token;
        var path = ArchiveReader.ResolveIndex(input);
        using var idx = SourceIdentity.OpenPinned(path);
        using var dep = SourceIdentity.OpenPinned(Path.ChangeExtension(path,".dep"));
        const long indexBytes = 10465049;
        long dependencyBytes = RandomAccess.GetLength(dep);
        if(RandomAccess.GetLength(idx)!=indexBytes || dependencyBytes is <28 or >67108864)
            throw new InvalidDataException("Unexpected archive extents.");

        long charged = 2*indexBytes+dependencyBytes;
        using var guard = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,bytes) =>
        {
            token.ThrowIfCancellationRequested();
            if(bytes<=0 || Interlocked.Add(ref charged,bytes)>1024L<<20)
                throw new InvalidOperationException("Total archive request cap.");
        });
        var source = await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4" ||
           !source.IndexStamp.Reliable || !source.ReliableVolumeStamps)
            throw new InvalidDataException("Requires the reviewed archive with reliable stamps.");

        var budget = new AssetMemoryBudget(1024L<<20);
        try
        {
            using var index = await MovieCinematicBulkIndex.ReadAsync(source,budget,token:token);
            if(!index.CompleteCandidateScope) throw new InvalidDataException("Incomplete cinematic candidate scope.");
            long baseline = budget.UsedBytes;
            Console.WriteLine($"Indexed {index.VisitedScripts} scripts, {index.StoredItemLinks} item links, {charged} charged.");

            void Settled(ArchiveSnapshot snapshot)
            {
                using var remaining = ArchiveSourceSession.TryAcquire(snapshot);
                if(remaining!=null || budget.UsedBytes!=baseline)
                    throw new InvalidOperationException("Rigid load retained a session or budget reservation.");
            }

            var owner=index.Rows.Single(r=>r.Script.Ordinal==113993&&r.RawClip.Id==40748);
            var ownerItem=owner.StoredItems.Single();
            if(!ownerItem.Tracks.OwnerOnly||!Rigid.CanAttempt(ownerItem))throw new InvalidDataException("Owner-only control unavailable.");
            await CheckFailuresAsync(source,index,owner,ownerItem,budget,token);
            Settled(source);
            Console.WriteLine("PASS owner-only exact source and lease refusal controls.");
            foreach(var pin in Controls)
            {
                var action = index.Rows.Single(a=>a.Script.Ordinal==pin.Script && a.ActionStart==pin.Offset && a.Clip?.Ordinal==pin.Clip);
                var item = action.StoredItems.Single(i=>i.Model.Catalog.Ordinal==pin.Catalog && i.Model.Container?.Ordinal==pin.Container);
                var digest = SourceIdentity.HashFields("rigid-source-v1",
                    [item.Target.ObjectGuid.ToString(CultureInfo.InvariantCulture),action.ScriptSha256,action.ActionSha256,
                     item.Model.CatalogSha256!,item.Tracks.ClipSha256!]);
                if(digest!=pin.IdentityDigest || !Rigid.CanAttempt(item))
                    throw new InvalidDataException("Exact object, script, action, catalog or clip changed.");
                Settled(source);
                if(pin==Controls[0])
                {
                    await CheckFailuresAsync(source,index,action,item,budget,token);
                    Settled(source);
                }

                long before = charged;
                int indexHashes = 0, ranges = 0;
                using var cap = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,bytes)=>
                {
                    if(charged-before>16L<<20) throw new InvalidOperationException("16 MiB item request limit.");
                    if(stage!="VerificationRead") return;
                    if(bytes==indexBytes) indexHashes++;
                    else ranges++;
                });
                using(var session = await Rigid.OpenAsync(source,index,action,item,budget,token))
                {
                    if(session.MemoryBudget!=budget || session.Revision!=index.Revision || session.Clip!=action.Clip ||
                       session.Catalog!=item.Model.Catalog || !double.IsFinite(session.Duration) || session.Duration<=0)
                        throw new InvalidOperationException("Rigid source identity, budget or clock mismatch.");
                    long opened = charged;
                    var start = session.WorldPose(0,token);
                    var mid = session.WorldPose(session.Duration/2,token);
                    var end = session.WorldPose(Math.BitDecrement(session.Duration),token);
                    var parts = session.Geometry.Primitives;
                    if(parts.Count!=pin.Parts || parts.Sum(p=>p.Positions.Count)!=pin.Vertices ||
                       parts.Any(p=>session.PrimitiveWorld(p.Key,start)==session.PrimitiveWorld(p.Key,mid) &&
                                    session.PrimitiveWorld(p.Key,start)==session.PrimitiveWorld(p.Key,end)) ||
                       !start.SequenceEqual(session.WorldPose(0,token)) || charged!=opened)
                        throw new InvalidOperationException("Geometry, motion or read-free reverse seek changed.");
                    await session.ValidateSourceAsync(token);
                    if(indexHashes!=1 || ranges<2 || charged<=opened)
                        throw new InvalidOperationException("Index reuse or independent range/source checks missing.");
                }
                Settled(source);
                Console.WriteLine($"PASS {pin.Script}@{pin.Offset} catalog {pin.Catalog} clip {pin.Clip}: {pin.Parts} moving parts, {pin.Vertices} vertices, {indexHashes} index hash, {ranges} verified ranges, {charged-before}/16777216 charged.");
            }
        }
        finally
        {
            Console.WriteLine($"Charged {charged}, peak {budget.PeakBytes}, final {budget.UsedBytes}.");
            if(budget.UsedBytes!=0) throw new InvalidOperationException("Rigid check leaked reservations.");
        }
    }

    private static async Task CheckFailuresAsync(ArchiveSnapshot source,MovieCinematicBulkIndex index,
        CinematicActionReference action,CinematicStoredItemLink item,AssetMemoryBudget budget,CancellationToken token)
    {
        long baseline = budget.UsedBytes;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        async Task Reject(ArchiveSnapshot snapshot,CinematicActionReference row,CinematicStoredItemLink link,
            CancellationToken ct,string expected,AssetMemoryBudget? limit=null)
        {
            long requests = 0;
            using var guard = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,bytes)=>
            {
                requests+=bytes;
                if(requests>16L<<20) throw new InvalidOperationException("Failure test cap.");
                if(ct==stop.Token)
                {
                    if(stage=="ArchiveRead") stop.Cancel();
                    return;
                }
                // Index verification is charged before checking the held file stamp. A stale
                // stamp may incur that single charge, but must never reach an asset read.
                if(expected!="SourceChanged" || stage!="VerificationRead" || requests!=source.IndexStamp.Length)
                    throw new InvalidOperationException("Unexpected request during rejected preflight.");
            });
            try
            {
                using var unexpected = await Rigid.OpenAsync(snapshot,index,row,link,limit??budget,ct);
                throw new InvalidOperationException("Unexpected rigid admission.");
            }
            catch(ArchiveException e) when(e.Code==expected) {}
            catch(InvalidDataException) when(expected=="Foreign") {}
            catch(OperationCanceledException) when(expected=="Cancel" && ct.IsCancellationRequested) {}
            using var leaked = ArchiveSourceSession.TryAcquire(snapshot);
            if(leaked!=null || budget.UsedBytes!=baseline || limit is {UsedBytes: not 0})
                throw new InvalidOperationException("Failed load did not release its source or budget.");
        }

        await Reject(source,action with {},item,token,"Foreign");
        await Reject(source,action,item with {},token,"Foreign");
        await Reject(source,action,item,new CancellationToken(true),"Cancel");
        var stale = source with { IndexStamp=source.IndexStamp with { FileIdentity="stale" } };
        await Reject(stale,action,item,token,"SourceChanged");
        await Reject(source,action,item,token,"AssetMemoryLimit",new AssetMemoryBudget(1024));
        await Reject(source,action,item,stop.Token,"Cancel");
        token.ThrowIfCancellationRequested();
        if(!stop.IsCancellationRequested) throw new InvalidOperationException("Missed in-flight cancellation.");
        Console.WriteLine("PASS exact membership, stale stamp, budget denial, cancellation before and during a read, release.");
    }
}

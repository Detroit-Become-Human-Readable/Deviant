using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;

internal static class MixedMaskedActorChecks
{
    internal static async Task RunAsync(string input)
    {
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(60));var ct=cancel.Token;
        var path=ArchiveReader.ResolveIndex(input);
        using var idx=SourceIdentity.OpenPinned(path);
        if(RandomAccess.GetLength(idx)!=10465049)throw new InvalidDataException("index");
        long charged=2*10465049;
        var budget=new AssetMemoryBudget(384L<<20);
        using var guard=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,n)=>{
            ct.ThrowIfCancellationRequested();
            if(n<=0||Interlocked.Add(ref charged,n)>96L<<20)throw new InvalidOperationException("probe read limit");
        });
        try
        {
            var source=await new ArchiveReader().OpenAsync(path,cancellationToken:ct);
            if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4")
                throw new InvalidDataException("different archive");
            ResourceIdentity Id(int n)=>new(source.IndexContentId,n);
            using var pin=ArchiveSourceSession.Acquire(source,budget.Reserve);
            using var scratch=budget.Reserve(16L<<20,"directed mixed selector proof");
            var bytes=await pin.Session.ReadAsync(Id(84341),0,1161,ct);
            if(Convert.ToHexStringLower(SHA256.HashData(bytes))!="81c5fe78b1ad1111e671a153cade2a3462b396a9368ff76fbc33c4aa07877df8"||
                source.Records[84341] is not {Type:3,Id:2072}||source.Records[84342] is not {Type:29,Id:4457})
                throw new InvalidDataException("catalog scope");
            using var model=await NativeContainerLease.OpenMetadataAsync(source,Id(84342),budget,ct);
            var skeleton=model.Directory.Objects.Single(o=>o.NativeType==2013);
            var descriptor=new AssetDescriptor(skeleton.Identity,model.Revision,"Characters","stored",null,AssetAvailability.Available,
                AssetCompleteness.Partial,AssetCapabilities.Preview,[],model.SourceExtents);
            await using var refs=new CatalogReferenceProvider(source,budget);
            using var catalog=await refs.ReadAsync(Id(84341),ct);
            var bound=new CharacterModelBindingReader().Read(model,descriptor,Id(84341),catalog.Result,new(),ct);
            if(bound.Diagnostic!=null||bound.SelectedIdentity!=skeleton.Identity||bound.CatalogIdentity!=Id(84341))
                throw new InvalidDataException(bound.Diagnostic??"rig");
            using var session=await NativeSkeletonBindingSession.FromContainerAsync(model,bound,model.Revision,ct);
            using var lease=session.AcquireLease();
            var rig=lease.Binding!;var body=lease.NodeArray!;
            var audit=NativeAnimationRigBinding.AuditBoundCompactSelectors(rig,body,model.Revision,ct)??throw new InvalidDataException("no selector proof");
            var scalars=NativeSecondaryAnimationProjection.AuditBoundTarget(rig,body,model.Revision,ct)??throw new InvalidDataException("no scalar table");
            using var mask=await NativeInlineAnimationClipSession.OpenAsync(source,Id(9212),14272,budget,
                "a7a1e6cbb01862a9ed4d341c48c42bfe72935b0a38436459d925892951dfbd9e",ct);
            Console.WriteLine($"RIG {rig.SkeletonIdentity.MemberPath} NODEAR {body.Identity.MemberPath} slots={audit.StoredSelectorLimit}/{rig.Entries.Count} scalar={scalars.StoredScalarCount} decoded={mask.Samples.Secondary!=null}");
            foreach(var (ordinal,offset,clip,clipId,sha) in new[]{
                (113993,326,113996,40747u,"5310cafebd93d66349dce30deed42a56d35582dff29e3950f159476c7083ac65"),
                (114000,341,114003,38457u,"e09c312cb739cec64beeecbb8ac04de4be36bda3b8ae03a93a1d42916cdd5895")})
            {
                var raw=await pin.Session.ReadAsync(Id(ordinal),0,(int)source.Records[ordinal].StoredSize,ct);
                string expectedScript=ordinal==113993?"7b0cd783d4fc9fce9410dd0bab19cc91de4fd28283d3c242191bf4e47eb969fb":
                    "adc2a03db7647842c113c9911175138b8d0913ccb65377cfe5df897904275994";
                if(Convert.ToHexStringLower(SHA256.HashData(raw))!=expectedScript)
                    throw new InvalidDataException("Changed list source.");
                using var main=await NativeInlineAnimationClipSession.OpenAsync(source,Id(clip),clipId,budget,sha,ct);
                var doc=new MovieTimelineReader().DecodePrefix(4288,raw,offset,raw.Length,ct);
                if(!doc.Complete)throw new InvalidDataException("list");
                var primary=doc.Actions.Single(a=>a.AnimationReference?.Id==clipId);
                var coverage=new HashSet<ushort>();
                int layers=0;
                foreach(var action in doc.Actions.Where(a=>a.StoredAliasKeys?.Primary==primary.StoredAliasKeys?.Primary)
                    .OrderBy(a=>a!=primary))
                {
                    var stream=action.Index==primary.Index?main:mask;
                    var projection=NativeAnimationRigBinding.ProjectSparseCompactSource(audit,rig,stream,action.AnimationPlaybackProfile,model.Revision,ct)
                        ??throw new InvalidDataException("bad projection");
                    var summary=string.Join(", ",projection.Tracks.GroupBy(r=>r.Status).Select(g=>$"{g.Key}={g.Count()}"));
                    var selectors=projection.Tracks.Where(t=>t.Status==NativeAnimationRigBinding.SparseCompactTrackStatus.Eligible)
                        .Select(t=>t.TargetSelector!.Value).ToArray();
                    var collision=selectors.Count(coverage.Contains);
                    if(action==primary)coverage.UnionWith(selectors);
                    var eligibility=(CinematicIntervalSweep.MaskEligibility)typeof(CinematicIntervalSweep)
                        .GetMethod("ProjectCompactMaskEligibility",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static)!
                        .Invoke(null,[action.AnimationPlaybackProfile,
                            rig.Entries.Select(e=>new CinematicIntervalSweep.MaskRigJoint(e.Descriptor.Key,e.Node.StoredParent)).ToArray(),ct])!;
                    var scalar=action==primary?null:NativeSecondaryAnimationProjection.Project(scalars,rig,stream,eligibility,model.Revision,ct);
                    var secondary=scalar==null?"none":string.Join(", ",scalar.Tracks.GroupBy(r=>r.Status).Select(g=>$"{g.Key}={g.Count()}"));
                    var segment=AuthoredCinematicSegmentSpec.FromAction(action)?.Bind(stream.Samples.Timing);
                    if(segment==null||projection.EligibleTracks!=projection.Tracks.Count||collision!=0||
                        action.AnimationReference?.Id!=stream.NativeId||selectors.Contains((ushort)0)!=(action==primary)||
                        (action==primary?selectors.Length!=79:selectors.Length!=58||scalar?.Tracks.Count(t=>
                        t.Status==NativeSecondaryAnimationProjection.TrackStatus.Eligible)!=14))
                        throw new InvalidDataException("Unqualified character selectors or segment.");
                    if(action!=primary)layers++;
                    Console.WriteLine($"ROW {ordinal}/{action.Index} role={action.StoredAliasKeys!.Value.Primary:X16} clip={stream.NativeId} mask={projection.Mask} {summary},scalar={secondary},conflicts={collision},owner={selectors.Contains((ushort)0)},trim=[{segment?.TimelineStart},{segment?.TimelineEnd})");
                }
                if(layers!=(ordinal==113993?2:3))throw new InvalidDataException("Incorrect mask occurrence count.");
            }
            pin.Session.EnsureCurrent();model.EnsureUnchanged();
        }
        finally
        {
            Console.WriteLine($"reads={charged} peak={budget.PeakBytes} final={budget.UsedBytes}");
            if(budget.UsedBytes!=0)throw new Exception("ledger");
        }
    }
}

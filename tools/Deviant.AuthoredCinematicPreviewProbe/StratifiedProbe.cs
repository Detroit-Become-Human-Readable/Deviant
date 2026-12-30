using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Export.Models;

internal static class StratifiedProbe
{
    private const int PlannedSkinned=24,PlannedRigid=12;
    private const long MaximumBytes=4L*1024*1024*1024,MaximumModel=64L*1024*1024,MaximumClip=2L*1024*1024;
    private sealed class ReadLimitException:Exception {}
    private sealed class ReadGate(long maximum)
    {
        private readonly object sync=new();
        private long bytes;private bool exhausted;
        private readonly Dictionary<string,long> byStage=new(StringComparer.Ordinal);
        public long Bytes{get{lock(sync)return bytes;}}
        public bool Exhausted{get{lock(sync)return exhausted;}}
        public IReadOnlyDictionary<string,long> ByStage{get{lock(sync)return new Dictionary<string,long>(byStage);}}
        public void Admit(string stage,long requested)
        {
            lock(sync)
            {
                if(requested<0||exhausted||requested>maximum-bytes){exhausted=true;throw new ReadLimitException();}
                bytes+=requested;byStage[stage]=byStage.GetValueOrDefault(stage)+requested;
            }
        }
    }
    public static void TestAdmission()
    {
        int callbacks=0;var gate=new ReadGate(10);
        using(AssetLoadDiagnostics.Measure("ArchiveRead",requestedBytes:99)){}
        using(AssetLoadDiagnostics.UseArchiveReadAdmission((stage,bytes)=>{callbacks++;gate.Admit(stage,bytes);}))
        {
            using(AssetLoadDiagnostics.Measure("ArchiveRead",requestedBytes:7)){}
            using(AssetLoadDiagnostics.Measure("Other",requestedBytes:100)){}
            using(AssetLoadDiagnostics.UseArchiveReadAdmission((_,_)=>{}))
            {using(AssetLoadDiagnostics.Measure("CatalogRead",requestedBytes:100)){}}
            using(AssetLoadDiagnostics.Measure("VerificationRead",requestedBytes:3)){}
            bool reached=false;try{using var read=AssetLoadDiagnostics.Measure("CatalogRead",requestedBytes:1);reached=true;}
            catch(ReadLimitException){}
            if(reached||gate.Bytes!=10||!gate.Exhausted||callbacks!=3)
                throw new InvalidOperationException("Pre-read admission failed strict limit or nested scope.");
        }
        using(AssetLoadDiagnostics.Measure("ArchiveRead",requestedBytes:99)){}
        if(callbacks!=3)throw new InvalidOperationException("Default diagnostic scope affected.");
        // Admission happens even when no timing listener is subscribed.
        Console.WriteLine("PASS admission before read, exact cap, scoped nesting, ignored nonarchive stage and unchanged default.");
    }
    private sealed record Candidate(CinematicActionReference Action,CinematicRegistryRoleEvidence Role,CinematicRigCompatibility Compatibility)
    {
        public ResourceIdentity Catalog=>Compatibility.Pair.Catalog;
        public ResourceIdentity Container=>Compatibility.Pair.Container;
        public ResourceIdentity Clip=>Compatibility.Pair.Clip;
        public uint Rig=>Compatibility.Pair.RigId;
    }
    private sealed record RigidCandidate(CinematicActionReference Action,CinematicStoredItemLink Item)
    {
        public ResourceIdentity Catalog=>Item.Model.Catalog;
        public ResourceIdentity Container=>Item.Model.Container!;
        public ResourceIdentity Clip=>Action.Clip!;
    }
    private sealed class Outcome(string kind,long catalog,long container,long clip,string label,string name)
    {
        public string Kind{get;}=kind;public long Catalog{get;}=catalog;public long Container{get;}=container;
        public long Clip{get;}=clip;public string Label{get;}=label;public string Name{get;}=name;
        public string Stage{get;set;}="Source";
        public bool SourceVerified{get;set;}public bool FinitePreview{get;set;}public bool StrictInput{get;set;}public bool IndependentChannels{get;set;}
        public int JointsOrNodes{get;set;}public int MovingJointsOrNodes{get;set;}public long Vertices{get;set;}public long ChangedVertices{get;set;}
        public bool? InPlace{get;set;}public float? OwnerWitness{get;set;}public bool OwnerRootChangesAtSamples{get;set;}
        public int ExportKeys{get;set;}public double Duration{get;set;}public int Samples{get;set;}
        public long RequestedBytes{get;set;}public double Seconds{get;set;}public string? Diagnostic{get;set;}
        public bool TimedOut{get;set;}
        public string Motion=>!FinitePreview?"Unqualified":Kind=="sequential"?"Exact isolated action samples":MovingJointsOrNodes>0&&ChangedVertices>0?"Finite nonconstant sampled pose/geometry":
            MovingJointsOrNodes>0||ChangedVertices>0?"Finite partial sampled motion":"Finite static at samples";
    }
    public static async Task RunAsync(string input,
        Action<NativeAnimationRigBinding,FbxAnimationExportInput,CancellationToken> independent,
        Action<NativeRigidItemAnimationSession,FbxRigidAnimationExportInput,CancellationToken> independentRigid,long maximumBytes=MaximumBytes,
        RoundtripProbe? roundtrip=null,bool previewOnly=false,bool sequentialOnly=false)
    {
        TestAdmission();
        using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(8));var token=stop.Token;var watch=Stopwatch.StartNew();
        if(maximumBytes<=0||maximumBytes>MaximumBytes)throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if(previewOnly)maximumBytes=Math.Min(maximumBytes,2L*1024*1024*1024);
        if(sequentialOnly)maximumBytes=Math.Min(maximumBytes,1280L*1024*1024);
        var gate=new ReadGate(maximumBytes);using var admission=AssetLoadDiagnostics.UseArchiveReadAdmission(gate.Admit);
        string path=ArchiveReader.ResolveIndex(input);var dep=Path.ChangeExtension(path,".dep");
        // Hold write-denying source pins while precharging the two uninstrumented full-file paths.
        using var indexPin=SourceIdentity.OpenPinned(path);using var depPin=SourceIdentity.OpenPinned(dep);
        long idxLength=RandomAccess.GetLength(indexPin),depLength=RandomAccess.GetLength(depPin);
        if(idxLength<=0||depLength<=0||depLength>64L*1024*1024)throw new InvalidDataException("Unqualified initial archive extent.");
        gate.Admit("IndexOpen",checked(idxLength*2));gate.Admit("DependencyUpperBound",128L*1024*1024);
        var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        if(source.IndexStamp.Length!=idxLength)throw new InvalidDataException("Index extent changed before qualification.");
        var budget=new AssetMemoryBudget(2L*1024*1024*1024);var outcomes=new List<Outcome>();
        string? halt=null;int planned=0,attempted=0;long indexBytes=0;
        try
        {
            // The cinematic index is retained only because rigid source session admission requires
            // exact reference identity against that index. Other metadata indexes are disposed before pairs.
            using var cinematic=await MovieCinematicBulkIndex.ReadAsync(source,budget,token:token);
            List<AuthoredCinematicClipRequest> skinned=[];List<RigidCandidate> rigid=[];
            CinematicSequenceRequest[] sequences=[];
            using(var registry=await CinematicRegistryRoleIndex.ReadAsync(source,cinematic,budget,token))
            using(var compat=await CinematicRigCompatibilityIndex.ReadAsync(source,cinematic,registry,budget,token))
            using(var scratch=budget.Reserve(checked(16L*1024*1024+cinematic.Rows.Count*128L),"stratified pair selection scratch"))
            {
                if(sequentialOnly)
                {
                    sequences=SequentialPreviewChecks.Select(source,cinematic,registry,compat,Within,Size,token);
                    planned=sequences.Length;
                }
                else SelectPairs(registry,compat);
            }
            void SelectPairs(CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compat)
            {
                var eligible=new List<Candidate>();var seen=new HashSet<(ResourceIdentity,ResourceIdentity,uint,ResourceIdentity)>();
                foreach(var action in cinematic.Rows)
                {
                    token.ThrowIfCancellationRequested();
                    if(string.IsNullOrWhiteSpace(action.StoredActionName)||registry.ForAction(action) is not {} r||compat.ForAction(action,registry) is not {} p||
                       !AuthoredCinematicClipRequest.CanAttempt(r,p)||!Within(p.Pair.Container,p.Pair.Clip))continue;
                    if(seen.Add((p.Pair.Catalog,p.Pair.Container,p.Pair.RigId,p.Pair.Clip)))eligible.Add(new(action,r,p));
                }
                // Select four exact different model variants on a known shared stored clip; never infer pairing.
                var selected=new List<Candidate>();var usedModel=new HashSet<(ResourceIdentity,ResourceIdentity,uint)>();
                bool Add(Candidate c)
                {
                    if(selected.Count>=PlannedSkinned||!usedModel.Add((c.Catalog,c.Container,c.Rig)))return false;
                    selected.Add(c);return true;
                }
                var shared=eligible.Where(c=>c.Action.StoredActionName=="X0050X_DEFAULT_STD_MK_MANGEN_CYC")
                    .GroupBy(c=>c.Clip).OrderByDescending(g=>g.Count()).ThenBy(g=>g.Key.Ordinal).FirstOrDefault()?
                    .OrderBy(c=>Size(c.Container)).ThenBy(c=>c.Catalog.Ordinal).ToArray()??[];
                if(shared.Length>=4)foreach(int at in new[]{0,shared.Length/3,shared.Length*2/3,shared.Length-1})Add(shared[at]);
                int sharedSelected=selected.Count;
                // Known authored labels are sampling strata only, not identity joins.
                foreach(string label in new[]{"Kara","Alice","Connor","Markus","Hank","Luther","Todd","North","Simon","Josh","Gun","Car"})
                    foreach(var candidate in Ordered(eligible.Where(c=>StringComparer.OrdinalIgnoreCase.Equals(c.Role.DeclarationLabel,label))))
                        if(Add(candidate))break;
                // Prefer several exact small nonhuman/prop-like rig families; no name/type guess.
                foreach(var candidate in Ordered(eligible.Where(c=>c.Compatibility.PrimaryTracks<=32)))
                {if(selected.Count>=20)break;Add(candidate);}
                int[] boundaries=[16,32,64,128,256,int.MaxValue];
                for(int round=0;selected.Count<PlannedSkinned&&round<8;round++)
                {
                    int lower=0;
                    foreach(int upper in boundaries)
                    {
                        var choices=Ordered(eligible.Where(c=>c.Compatibility.PrimaryTracks>lower&&c.Compatibility.PrimaryTracks<=upper));
                        foreach(var candidate in choices)if(Add(candidate))break;
                        lower=upper;if(selected.Count>=PlannedSkinned)break;
                    }
                }
                foreach(var candidate in Ordered(eligible)){if(selected.Count>=PlannedSkinned)break;Add(candidate);}
                skinned=selected.Select(c=>AuthoredCinematicClipRequest.Create(source,cinematic,registry,compat,c.Action)).ToList();
                var allRigid=cinematic.Rows.Where(a=>a.Clip is not null&&a.ClipFrame.Qualified&&!string.IsNullOrWhiteSpace(a.StoredActionName))
                    .SelectMany(a=>a.StoredItems.Where(NativeRigidItemAnimationSession.CanAttempt).Select(i=>new RigidCandidate(a,i)))
                    .Where(c=>Within(c.Container,c.Clip)).GroupBy(c=>(c.Catalog,c.Container,c.Clip))
                    .Select(g=>g.OrderBy(c=>c.Action.Script.Ordinal).ThenBy(c=>c.Action.ActionStart).First())
                    .OrderBy(c=>Size(c.Clip)).ThenBy(c=>c.Catalog.Ordinal).ThenBy(c=>c.Clip.Ordinal).ToArray();
                rigid=allRigid.GroupBy(c=>(c.Catalog,c.Container)).OrderBy(g=>g.Key.Catalog.Ordinal).Select(g=>g.First()).Take(PlannedRigid).ToList();
                foreach(var c in allRigid)if(rigid.Count<PlannedRigid&&!rigid.Contains(c))rigid.Add(c);
                planned=skinned.Count+rigid.Count;
                Console.WriteLine($"PLAN eligible exact dedup skinned {eligible.Count}, shared variants {sharedSelected}, selected skinned {skinned.Count}, rigid {rigid.Count}, distinct rigid catalogs {rigid.Select(c=>c.Catalog).Distinct().Count()}");
                if(planned!=PlannedSkinned+PlannedRigid||sharedSelected!=4)
                    throw new InvalidDataException("Exact stratified sample scope unavailable under the preflight limits.");
                if(previewOnly)
                {
                    void ReportPaths(string group,IEnumerable<CinematicActionReference> rows)
                    {
                        var actions=rows.ToArray();
                        var paths=actions.GroupBy(a=>registry.ForAction(a)?.AuthoredPath.Status.ToString()??"NoRegistryRole").ToDictionary(g=>g.Key,g=>g.Count());
                        Console.WriteLine(JsonSerializer.Serialize(new{group,Rows=actions.Length,RelativeKeys=actions.Count(a=>a.Keys.Secondary!=0),
                            RelativeRoles=actions.Count(a=>a.RelativeRole is not null),ParentKeys=actions.Count(a=>a.Keys.ParentEntity!=0),
                            ParentRoles=actions.Count(a=>a.ParentRole is not null),Paths=paths}));
                    }
                    ReportPaths("Rig pairs",eligible.Select(c=>c.Action));
                    ReportPaths("Rig sample",selected.Select(c=>c.Action));
                    ReportPaths("Rigid sample",rigid.Select(c=>c.Action));
                    Console.WriteLine($"Registry paths {registry.AuthoredPathsRetained}, partial {registry.AuthoredPathsPartial}, exact scene roots {registry.Roles.Count(r=>r.AuthoredPath.Evidence?.Root is not null)}");
                }
                if(roundtrip is not null)
                {
                    skinned=[skinned[0]];
                    if(skinned[0].Clip.Ordinal!=22112 || skinned[0].Role.DeclarationLabel!="AndBasicM16")
                        throw new InvalidDataException("Exact first shared-clip sample identity changed.");
                    var broomAction=cinematic.Rows.Single(c=>c.Script.Ordinal==129357&&c.ActionStart==731&&c.Clip!.Ordinal==33627);
                    var broom=new RigidCandidate(broomAction,broomAction.StoredItems.Single(i=>i.Model.Catalog.Ordinal==33236&&i.Model.Container!.Ordinal==33237&&NativeRigidItemAnimationSession.CanAttempt(i)));
                    rigid=[broom,
                           allRigid.Single(c=>c.Catalog.Ordinal==129544&&c.Container.Ordinal==129545&&c.Clip.Ordinal==131216)];
                    planned=3;
                }
                IEnumerable<Candidate> Ordered(IEnumerable<Candidate> cs)=>cs.OrderBy(c=>Size(c.Clip)).ThenBy(c=>Size(c.Container))
                    .ThenBy(c=>c.Catalog.Ordinal).ThenBy(c=>c.Clip.Ordinal);
            }
            indexBytes=gate.Bytes;
            Console.WriteLine($"PLAN admission bytes after indexes {indexBytes:N0}; ledger {budget.UsedBytes:N0}");
            foreach(var request in sequences)
            {
                var anchor=request.Entry.SingleRoleOverlapActivity!.Actions.MinBy(a=>a.Start).ExactRow;
                var first=request.Candidates.Single(c=>ReferenceEquals(c.Action,anchor));
                var result=new Outcome("sequential",first.Catalog.Ordinal,first.Evidence.Pair.Container.Ordinal,first.Clip.Ordinal,
                    first.Role.DeclarationLabel??"Unknown role",request.Entry.DisplayName);
                await RunPair(result,async ct=>{
                    (result.Samples,result.Vertices,result.Duration)=await SequentialPreviewChecks.VerifyAsync(source,request,budget,ct);
                    result.SourceVerified=true;result.FinitePreview=true;result.Stage="Complete";
                });
                if(halt is not null)break;
            }
            // Alternate rig and rigid strata from the already fixed selection so a deadline never biases
            // all coverage toward the first class. Each exact pair is attempted at most once.
            for(int i=0;i<Math.Max(skinned.Count,rigid.Count);i++)
            {
                if(i<skinned.Count){await RunSkinned(skinned[i]);if(halt is not null)break;}
                if(i<rigid.Count){await RunRigid(rigid[i]);if(halt is not null)break;}
            }
            async Task RunSkinned(AuthoredCinematicClipRequest request)
            {
                var result=new Outcome("rigged",request.Catalog.Ordinal,request.Evidence.Pair.Container.Ordinal,request.Clip.Ordinal,
                    request.Role.DeclarationLabel??"Unknown role",request.ExportClipName);
                await RunPair(result,async ct=>{
                    await request.RevalidateAsync(source,budget,ct);result.SourceVerified=true;
                    result.Stage="Preview";
                    using var container=await NativeContainerLease.OpenMetadataAsync(source,request.Evidence.Pair.Container,budget,ct);
                    await using var provider=new CatalogReferenceProvider(source,budget);
                    using var refs=await provider.ReadAsync(request.Catalog,ct);
                    var descriptor=new AssetDescriptor(request.SourceRig,request.Revision,"Characters","Exact authored model",null,
                        AssetAvailability.Available,AssetCompleteness.Partial,AssetCapabilities.Preview,[],container.SourceExtents);
                    var binding=new CharacterModelBindingReader().Read(container,descriptor,request.Catalog,refs.Result,new(),ct);
                    if(binding.Diagnostic is not null)throw new InvalidDataException(binding.Diagnostic);
                    var detail=binding.Lods.FirstOrDefault(l=>l.Selection is not null&&l.Diagnostic is null)??
                        throw new InvalidDataException("No qualified selected rig mesh group.");
                    using var rigSession=await NativeSkeletonBindingSession.FromContainerAsync(container,binding,request.Revision,ct);
                    using var rig=rigSession.AcquireLease();
                    await using var textureCatalog=new TextureCatalogSession(source,request.Revision,referenceProvider:provider);
                    using var pause=textureCatalog.PauseBackgroundDiscovery();
                    await using var texture=new NativeTextureSession(textureCatalog);
                    var loader=new NativeModelSession(texture,budget);
                    using var snapshot=await loader.LoadSnapshotAsync(container,request.Catalog,[detail.Selection!],token:ct,maximumPreviewDimension:128,bindRig:rig);
                    using var session=await CompatibleArchiveClipSession.OpenAsync(source,binding,snapshot.Meshes.Values.Single(),request.Selector,budget,ct);
                    session.EnsureUnchanged();
                    if(session.Descriptor.Identity!=request.Clip||session.Binding.SkeletonIdentity!=request.SourceRig||session.Selector.InlineSha256 is null)
                        throw new InvalidDataException("Exact native preview source mismatch.");
                    result.OwnerWitness=session.OwnerOnlyMotionWitnessSeconds;
                    if(result.OwnerWitness!=session.Binding.FindOwnerOnlyMotionWitness(ct))throw new InvalidDataException("Owner-only witness differs.");
                    bool inPlace=result.OwnerWitness is null;result.InPlace=inPlace;result.Duration=session.Binding.Timing.Duration;
                    if(!double.IsFinite(result.Duration)||result.Duration<=0)throw new InvalidDataException("Invalid sampled duration.");
                    var times=Enumerable.Range(1,8).Select(n=>(float)(result.Duration*n/8)).ToList();
                    if(result.OwnerWitness is float witness&&!times.Contains(witness))times.Add(witness);
                    var start=session.Binding.GlobalPose(0,inPlace,ct);var root=session.Binding.RootLocalAt(0);
                    if(start.Any(m=>!Finite(m))||!Finite(root))throw new InvalidDataException("Nonfinite initial pose.");
                    result.JointsOrNodes=start.Length;
                    using var first=session.CreateFrame(0,inPlace,ct);
                    result.Vertices=first.Primitives.Values.Sum(p=>(long)p.Positions.Count);
                    if(result.Vertices==0||first.Primitives.Values.Any(p=>p.Positions.Any(v=>!Finite(v))))throw new InvalidDataException("Invalid initial geometry.");
                    foreach(float t in times)
                    {
                        ct.ThrowIfCancellationRequested();var pose=session.Binding.GlobalPose(t,inPlace,ct);var owner=session.Binding.RootLocalAt(t);
                        if(pose.Length!=start.Length||pose.Any(m=>!Finite(m))||!Finite(owner))throw new InvalidDataException("Nonfinite sampled pose.");
                        result.OwnerRootChangesAtSamples|=owner!=root;
                        if(previewOnly)
                        {
                            var local=session.Binding.LocalPose(t);
                            var placed=session.Binding.GlobalPose(t,false,ct);
                            var isolated=session.Binding.GlobalPose(t,true,ct);
                            if(!session.Binding.Joints.Any(j=>j.ParentOrdinal is null))throw new InvalidDataException("Missing top joint.");
                            foreach(var j in session.Binding.Joints.Where(j=>j.ParentOrdinal is null))
                            {
                                int i=j.NodeOrdinal;
                                if(isolated[i]!=local[i]||placed[i]!=local[i]*owner||!Finite(placed[i]))
                                    throw new InvalidDataException("Stored owner composition differs from top joint reference.");
                            }
                        }
                        result.MovingJointsOrNodes=Math.Max(result.MovingJointsOrNodes,start.Zip(pose).Count(p=>Changed(p.First,p.Second)));
                        using var frame=session.CreateFrame(t,inPlace,ct);long changed=0;
                        foreach(var (key,p) in first.Primitives)
                        {
                            if(!frame.Primitives.TryGetValue(key,out var later)||p.Positions.Count!=later.Positions.Count)
                                throw new InvalidDataException("Sampled geometry extent changed.");
                            for(int v=0;v<p.Positions.Count;v++)
                            {
                                if((v&1023)==0)ct.ThrowIfCancellationRequested();
                                if(!Finite(later.Positions[v]))throw new InvalidDataException("Nonfinite sampled vertex.");
                                if(Vector3.DistanceSquared(p.Positions[v],later.Positions[v])>1e-10f)changed++;
                            }
                        }
                        result.ChangedVertices=Math.Max(result.ChangedVertices,changed);
                    }
                    result.Samples=times.Count+1;result.FinitePreview=true;
                    if(previewOnly){result.Stage="Complete";return;}
                    result.Stage="StrictInput";
                    using var export=await session.CreateFbxInputsAsync(request.ExportClipName,ct);
                    var animation=export.Animation;
                    if(animation.Identity!=request.Clip||animation.SkeletonIdentity!=request.SourceRig||animation.Revision!=request.Revision||
                       animation.Name!=request.ExportClipName||animation.Tracks.Count!=session.Binding.Joints.Count)
                        throw new InvalidDataException("Exact strict animation input identity mismatch.");
                    result.ExportKeys=ValidateKeys(animation.Tracks.Select(t=>t.Keys),ct);
                    await animation.ValidateSourceRevision(ct);result.StrictInput=true;
                    if(result.JointsOrNodes<=32&&result.ExportKeys<=50_000)
                    {result.Stage="IndependentChannels";independent(session.Binding,animation,ct);result.IndependentChannels=true;}
                    if(roundtrip is not null)
                    {
                        result.Stage="RoundtripWrite";
                        var mesh=snapshot.Meshes.Values.Single();
                        var selection=new NativeModelFbxExportSelection(mesh.Key,mesh.Identity,mesh.GroupIndex,detail.LodOrdinal,
                            new(mesh.Identity,mesh.Key,detail.LodOrdinal,mesh.GroupIndex));
                        await roundtrip.WriteSkinnedAsync(source.SourceRoot,snapshot,selection,session,export,request.Catalog,
                            request.Evidence.Pair.Container,result.Vertices,ct);
                    }
                    result.Stage="Complete";
                });
            }
            async Task RunRigid(RigidCandidate chosen)
            {
                var result=new Outcome("rigid",chosen.Catalog.Ordinal,chosen.Container.Ordinal,chosen.Clip.Ordinal,
                    chosen.Item.Target.StoredObjectLabel,chosen.Action.StoredActionName!);
                await RunPair(result,async ct=>{
                    using var item=await NativeRigidItemAnimationSession.OpenAsync(source,cinematic,chosen.Action,chosen.Item,budget,ct);
                    if(item.Catalog!=chosen.Catalog||item.Clip!=chosen.Clip||item.ClipName!=chosen.Action.StoredActionName)
                        throw new InvalidDataException("Exact rigid source identity mismatch.");
                    result.SourceVerified=true;result.Stage="Preview";result.Duration=item.Duration;
                    if(!double.IsFinite(result.Duration)||result.Duration<=0)throw new InvalidDataException("Invalid rigid duration.");
                    var first=item.WorldPose(0,ct);if(first.Any(m=>!Finite(m)))throw new InvalidDataException("Nonfinite initial rigid pose.");
                    result.JointsOrNodes=first.Length;result.Vertices=item.Geometry.Primitives.Sum(p=>(long)p.Positions.Count);
                    if(result.Vertices==0)throw new InvalidDataException("Empty rigid geometry.");
                    for(int n=1;n<=8;n++)
                    {
                        ct.ThrowIfCancellationRequested();var pose=item.WorldPose(item.Duration*n/8,ct);
                        if(pose.Length!=first.Length||pose.Any(m=>!Finite(m)))throw new InvalidDataException("Nonfinite sampled rigid pose.");
                        result.MovingJointsOrNodes=Math.Max(result.MovingJointsOrNodes,first.Zip(pose).Count(p=>Changed(p.First,p.Second)));
                        long changed=0;
                        foreach(var primitive in item.Geometry.Primitives)
                        {
                            var a=item.PrimitiveWorld(primitive.Key,first);var b=item.PrimitiveWorld(primitive.Key,pose);
                            int v=0;foreach(var p in primitive.Positions)
                            {
                                if((v++&1023)==0)ct.ThrowIfCancellationRequested();
                                var x=Vector3.Transform(p,a);var y=Vector3.Transform(p,b);
                                if(!Finite(x)||!Finite(y))throw new InvalidDataException("Nonfinite rigid sampled vertex.");
                                if(Vector3.DistanceSquared(x,y)>1e-10f)changed++;
                            }
                        }
                        result.ChangedVertices=Math.Max(result.ChangedVertices,changed);
                    }
                    result.Samples=9;result.FinitePreview=true;
                    if(previewOnly){result.Stage="Complete";return;}
                    result.Stage="StrictInput";
                    using var export=await item.CreateFbxInputsAsync(token:ct);var animation=export.Animation;
                    if(animation.Identity!=chosen.Clip||animation.GeometryIdentity!=chosen.Catalog||animation.Name!=chosen.Action.StoredActionName)
                        throw new InvalidDataException("Exact rigid strict input mismatch.");
                    result.ExportKeys=ValidateKeys(animation.Tracks.Select(t=>t.Keys),ct);
                    await animation.ValidateSourceRevision(ct);result.StrictInput=true;
                    if(result.ExportKeys<=50_000){result.Stage="IndependentChannels";independentRigid(item,animation,ct);result.IndependentChannels=true;}
                    if(roundtrip is not null)
                    {
                        result.Stage="RoundtripWrite";
                        await roundtrip.WriteRigidAsync(item,animation,chosen.Container,result.Vertices,ct);
                    }
                    result.Stage="Complete";
                });
            }
            async Task RunPair(Outcome result,Func<CancellationToken,Task> work)
            {
                if(gate.Exhausted||token.IsCancellationRequested){halt=gate.Exhausted?"Requested archive cap":"Global deadline";return;}
                var timer=Stopwatch.StartNew();long starting=gate.Bytes,ledger=budget.UsedBytes;attempted++;
                using var pair=CancellationTokenSource.CreateLinkedTokenSource(token);pair.CancelAfter(TimeSpan.FromSeconds(roundtrip is null?30:60));
                try
                {
                    // One pair at a time; async dispose waits for its owned read producers to retire.
                    await using var pin=ArchiveSourceSession.Acquire(source,(size,category)=>budget.Reserve(size,category));
                    await work(pair.Token);pair.Token.ThrowIfCancellationRequested();
                }
                catch(OperationCanceledException){result.TimedOut=true;result.Diagnostic=token.IsCancellationRequested?"Global deadline":"Per-pair deadline";}
                catch(ReadLimitException){result.Diagnostic="Requested archive cap";}
                catch(ArchiveException e)when(e.Code=="SourceChanged"){result.Diagnostic=e.Message;halt="Source revision changed";}
                catch(Exception e)when(e is InvalidDataException or IOException or InvalidOperationException or OverflowException)
                {result.Diagnostic=e.Message;}
                finally
                {
                    result.RequestedBytes=gate.Bytes-starting;result.Seconds=timer.Elapsed.TotalSeconds;
                    if(result.Seconds>(roundtrip is null?30:60)){result.TimedOut=true;result.Diagnostic??="Per-pair deadline exceeded during cooperative cleanup";}
                    if(budget.UsedBytes!=ledger){halt="Pair ledger did not return to baseline";result.Diagnostic??=halt;}
                    if(gate.Exhausted)halt="Requested archive cap";
                    if(token.IsCancellationRequested)halt="Global deadline";
                    outcomes.Add(result);Console.WriteLine(JsonSerializer.Serialize(result));
                }
            }
        }
        catch(ReadLimitException){halt="Requested archive cap before sample completed";}
        catch(OperationCanceledException){halt="Global deadline";}
        finally
        {
            Console.WriteLine(JsonSerializer.Serialize(new{Planned=planned,Attempted=attempted,NotAttempted=planned-attempted,
                Sources=outcomes.Count(o=>o.SourceVerified),FinitePreviews=outcomes.Count(o=>o.FinitePreview),
                Moving=outcomes.Count(o=>o.FinitePreview&&o.MovingJointsOrNodes>0&&o.ChangedVertices>0),
                StaticAtSamples=outcomes.Count(o=>o.Kind!="sequential"&&o.FinitePreview&&o.MovingJointsOrNodes==0&&o.ChangedVertices==0),
                PartialMotion=outcomes.Count(o=>o.FinitePreview&&(o.MovingJointsOrNodes>0)!=(o.ChangedVertices>0)),
                StrictInputs=outcomes.Count(o=>o.StrictInput),Independent=outcomes.Count(o=>o.IndependentChannels),
                TimedOut=outcomes.Count(o=>o.TimedOut),RequestedBytes=gate.Bytes,IndexPhaseBytes=indexBytes,
                gate.ByStage,PeakLedger=budget.PeakBytes,FinalLedger=budget.UsedBytes,Seconds=watch.Elapsed.TotalSeconds,Halt=halt}));
        }
        if(gate.Bytes>maximumBytes||budget.PeakBytes>budget.MaximumBytes||budget.UsedBytes!=0)
            throw new InvalidOperationException("Stratified sample exceeded strict read or memory ledger bounds.");
        if(roundtrip is not null&&(outcomes.Count!=3||outcomes.Any(o=>o.Stage!="Complete"||o.Diagnostic is not null)))throw new InvalidDataException("Exact roundtrip export sample did not complete.");
        if((previewOnly||sequentialOnly)&&(halt is not null||attempted!=planned||outcomes.Any(o=>!o.FinitePreview||o.Diagnostic is not null)))throw new InvalidDataException("Bounded preview sample did not complete.");
        bool Within(ResourceIdentity model,ResourceIdentity clip)=>Size(model)>0&&Size(model)<=MaximumModel&&Size(clip)>=4096&&Size(clip)<=MaximumClip;
        long Size(ResourceIdentity id)=>source.Records[(int)id.Ordinal].StoredSize;
    }
    private static int ValidateKeys(IEnumerable<IReadOnlyList<FbxJointAnimationKey>> tracks,CancellationToken token)
    {
        int total=0,trackCount=0;
        foreach(var track in tracks)
        {
            token.ThrowIfCancellationRequested();if(track.Count<2)throw new InvalidDataException("Strict input track lacks keys.");
            trackCount++;double prior=double.NegativeInfinity;
            foreach(var key in track)
            {
                if((total&1023)==0)token.ThrowIfCancellationRequested();
                if(!double.IsFinite(key.TimeSeconds)||key.TimeSeconds<=prior||key.LocalTransform.Elements.Any(v=>!float.IsFinite(v)))
                    throw new InvalidDataException("Strict input key not finite or monotonic.");
                prior=key.TimeSeconds;total++;
            }
        }
        if(trackCount==0||total>2_000_000)throw new InvalidDataException("Strict input track/key extent invalid.");
        return total;
    }
    private static bool Finite(Vector3 v)=>float.IsFinite(v.X)&&float.IsFinite(v.Y)&&float.IsFinite(v.Z);
    private static bool Finite(Matrix4x4 m)=>new[]{m.M11,m.M12,m.M13,m.M14,m.M21,m.M22,m.M23,m.M24,m.M31,m.M32,m.M33,m.M34,m.M41,m.M42,m.M43,m.M44}.All(float.IsFinite);
    private static bool Changed(Matrix4x4 a,Matrix4x4 b)=>
        MathF.Abs(a.M11-b.M11)>1e-6f||MathF.Abs(a.M12-b.M12)>1e-6f||MathF.Abs(a.M13-b.M13)>1e-6f||MathF.Abs(a.M14-b.M14)>1e-6f||
        MathF.Abs(a.M21-b.M21)>1e-6f||MathF.Abs(a.M22-b.M22)>1e-6f||MathF.Abs(a.M23-b.M23)>1e-6f||MathF.Abs(a.M24-b.M24)>1e-6f||
        MathF.Abs(a.M31-b.M31)>1e-6f||MathF.Abs(a.M32-b.M32)>1e-6f||MathF.Abs(a.M33-b.M33)>1e-6f||MathF.Abs(a.M34-b.M34)>1e-6f||
        MathF.Abs(a.M41-b.M41)>1e-6f||MathF.Abs(a.M42-b.M42)>1e-6f||MathF.Abs(a.M43-b.M43)>1e-6f||MathF.Abs(a.M44-b.M44)>1e-6f;
}

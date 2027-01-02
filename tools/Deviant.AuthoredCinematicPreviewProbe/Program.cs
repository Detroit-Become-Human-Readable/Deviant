using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using System.Numerics;
using System.Text.Json;
using Deviant.Formats.Narrative;
using Deviant.Core;
using Deviant.Export.Models;
if(args is ["--material-project",var scratch]){MaterialProjectChecks.Run(scratch);return;}
if(args is [var projectSource,"--material-project",var projectPath]){await MaterialOverrideChecks.RunAsync(projectSource,projectPath);return;}
if(args is ["--material-overrides"]){MaterialOverrideChecks.Synthetic();return;}
if(args is [var materialSource,"--material-overrides"]){await MaterialOverrideChecks.RunAsync(materialSource);return;}
if(args is ["--multi-root-masks"]){MultiRootMaskChecks.Synthetic();return;}
if(args is [var masksSource,"--multi-root-masks"]){await MultiRootMaskChecks.RunAsync(masksSource);return;}
if(args is [var rigidSource,"--rigid-source-lease"]){await RigidSourceLeaseChecks.RunAsync(rigidSource);return;}
if(args is ["--rigid-key-audit"]){RigidItemKeyAudit.Test();return;}
if(args is [var auditSource,"--rigid-key-audit"]){await RigidItemKeyAudit.RunAsync(auditSource);return;}
if(args is [var mixedSource,"--mixed-corpus"]){await MixedCorpusChecks.RunAsync(mixedSource);return;}
if(args is [var pairSource,"--actor-scene"]){await ActorSceneChecks.Run(pairSource);return;}
if(args is ["--cinematic-materials"]){CinematicMaterialChecks.Synthetic();return;}
if(args is [var materialIndex,"--cinematic-materials"]){await CinematicMaterialChecks.Run(materialIndex);return;}
if(args is [var maskProof,"--mixed-mask-profile"]){await MixedMaskedActorChecks.RunAsync(maskProof);return;}
if(args is [var placementSource,"--mixed-placement"]){MixedPlacementChecks.Run(placementSource);return;}
if(args is [var referenceSource,"--orchard-reference"]){OrchardReferenceChecks.Run(referenceSource);return;}
if(args is ["--mixed-linked"]){MixedLinkedChecks.Test();return;}
if(args is [var linkedSource,"--mixed-linked"]){MixedLinkedChecks.Run(linkedSource);return;}
if(args is [var archive,"--compatibility-corpus"]){await CompatibilityCorpusChecks.RunAsync(archive);return;}
if(args.Contains("--segment-preview")){await RunSegmentProofAsync(args[0]);return;}
if(args.Length==3&&args[1]=="--kara-order-corrected"){await KaraRotationOrderRoundtripProbe.RunAsync(args[0],args[2],ValidateIndependentChannels,true);return;}
if(args.Length==3&&args[1]=="--kara-order-roundtrip"){await KaraRotationOrderRoundtripProbe.RunAsync(args[0],args[2],ValidateIndependentChannels);return;}
if(args.Contains("--roundtrip")){await StratifiedProbe.RunAsync(args[0],ValidateIndependentChannels,ValidateRigidChannels,1536L*1024*1024,new RoundtripProbe(args[2]));return;}
if(args.Contains("--precision-gates")){ValidateLinearPrecisionGate();return;}
if(args.Contains("--strict-intervals")){await StrictIntervalProbe.RunAsync(args[0]);return;}
if(args.Contains("--stratified")||args.Contains("--stratified-gates")||args.Contains("--preview-sample")||args.Contains("--sequential-sample"))
{
    if(args.Contains("--stratified-gates")){StratifiedProbe.TestAdmission();SequentialPreviewChecks.TestDiscovery();return;}
    var capArg=args.SingleOrDefault(a=>a.StartsWith("--archive-byte-cap=",StringComparison.Ordinal));
    long cap=capArg is null?4L*1024*1024*1024:long.Parse(capArg["--archive-byte-cap=".Length..],System.Globalization.CultureInfo.InvariantCulture);
    await StratifiedProbe.RunAsync(args[0],ValidateIndependentChannels,ValidateRigidChannels,cap,
        previewOnly:args.Contains("--preview-sample"),sequentialOnly:args.Contains("--sequential-sample"));return;
}
var source=await new ArchiveReader().OpenAsync(args[0]);using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(12));var token=stop.Token;var budget=new AssetMemoryBudget(1024L*1024*1024);
if(args.Length>1&&args[1]=="--gates")
{
    var id=new ResourceIdentity(source.IndexContentId,232207);var cat=new ResourceIdentity(source.IndexContentId,177407);var container=new ResourceIdentity(source.IndexContentId,177508);
    var rig=container with{MemberPath="dc-object/269/2013/356"};var node=container with{MemberPath="dc-object/270/2138/356"};
    var model=new CinematicCharacterCatalogMetadata(1250,cat,container,new(cat,20,9),new(container,0,24),"fixture",[356],[356],0,0,0,"fixture");
    var role=new CinematicRegistryRoleEvidence(new(new(source.IndexContentId,232195),1),"script","trailer",1,GameObjectRegistryStatus.Unique,"fixture",2,null,null,null,new(1250,new(cat,0,4),new(cat,4,4)),null,false,model);
    var key=new CinematicRigCompatibility(new(id,cat,container,356),CinematicRigKeyStatus.PrimaryKeysMatch,1,83,82,0,0,true,false,"fixture"){SkeletonIdentity=rig,NodeArrayIdentity=node};
    if(!AuthoredCinematicClipRequest.CanAttempt(role,key)||AuthoredCinematicClipRequest.CanAttempt(role,key with{Status=CinematicRigKeyStatus.MissingOrAmbiguousRigKeys})||
       AuthoredCinematicClipRequest.CanAttempt(role,key with{TrackFlagsQualified=false})||AuthoredCinematicClipRequest.CanAttempt(role,key with{RootRelativeFlag=true})||
       AuthoredCinematicClipRequest.CanAttempt(role with{Status=GameObjectRegistryStatus.Ambiguous},key)||AuthoredCinematicClipRequest.CanAttempt(role,key with{SkeletonIdentity=null}))
        throw new InvalidOperationException("Attempt gate accepted unsupported profile.");
    Console.WriteLine("PASS exact candidate gate; missing/ambiguous keys, flags, root-relative, registry ambiguity and missing rig identity reject.");
    var row=source.Records[(int)id.Ordinal];
    using(var cancel=new CancellationTokenSource()){cancel.Cancel();try{using var clip=await NativeInlineAnimationClipSession.OpenAsync(source,id,row.Id,budget,token:cancel.Token);throw new InvalidOperationException("cancel ignored");}catch(OperationCanceledException){Console.WriteLine("PASS pre-cancelled inline source rejected");}}
    try{using var clip=await NativeInlineAnimationClipSession.OpenAsync(source,id,row.Id+1,budget,token:token);throw new InvalidOperationException("foreign ID accepted");}catch(InvalidDataException){Console.WriteLine("PASS wrong exact native inline ID rejected");}
    try{using var clip=await NativeInlineAnimationClipSession.OpenAsync(source,id with{IndexContentId="foreign"},row.Id,budget,token:token);throw new InvalidOperationException("foreign revision accepted");}catch(InvalidDataException){Console.WriteLine("PASS foreign archive identity rejected");}
    if(budget.UsedBytes!=0)throw new InvalidOperationException("Negative gate memory leaked.");return;
}
if(args.Contains("--items"))
{
    using(var cinematic=await MovieCinematicBulkIndex.ReadAsync(source,budget,token:token))
    {
        var candidates=cinematic.Rows.Where(a=>!string.IsNullOrWhiteSpace(a.StoredActionName)&&a.ClipFrame.Qualified)
            .SelectMany(a=>a.StoredItems.Where(NativeRigidItemAnimationSession.CanAttempt).Select(i=>(Action:a,Item:i))).ToArray();
        var groups=candidates.GroupBy(x=>x.Item.Model.Catalog).OrderBy(g=>g.Key.Ordinal).ToArray();
        Console.WriteLine($"Exact rigid named candidate usages {candidates.Length}, distinct model catalogs {groups.Length}");
        int movingQualified=0,staticQualified=0,failedCatalogs=0;
        foreach(var group in groups)
        {
            token.ThrowIfCancellationRequested();
            var labels=string.Join(", ",group.Select(x=>x.Item.Target.StoredObjectLabel).Distinct(StringComparer.OrdinalIgnoreCase));
            var matching=group.DistinctBy(x=>x.Action.Clip).OrderBy(x=>source.Records[(int)x.Action.Clip!.Ordinal].StoredSize).Take(3).ToArray();
            bool movedAndExported=false,staticAndExported=false;
            Console.WriteLine($"Rigid catalog {group.Key.Ordinal}: {labels}; {matching.Length} bounded exact candidates");
            foreach(var chosen in matching)
            {
                try
                {
                    using var item=await NativeRigidItemAnimationSession.OpenAsync(source,cinematic,chosen.Action,chosen.Item,budget,token);
                    var first=item.WorldPose(0,token);int changed=0,vertices=item.Geometry.Primitives.Sum(p=>p.Positions.Count),moving=0;
                    for(int sampleIndex=1;sampleIndex<=8;sampleIndex++)
                    {
                        var later=item.WorldPose(item.Duration*sampleIndex/8,token);
                        if(first.Length!=later.Length||first.Zip(later).Any(p=>!Finite(p.First)||!Finite(p.Second)))throw new InvalidDataException("Nonfinite rigid world pose.");
                        moving=Math.Max(moving,first.Zip(later).Count(p=>p.First!=p.Second));
                        int frameChanged=0;
                        foreach(var primitive in item.Geometry.Primitives)
                        {
                            var a=item.PrimitiveWorld(primitive.Key,first);var b=item.PrimitiveWorld(primitive.Key,later);
                            foreach(var p in primitive.Positions){var x=Vector3.Transform(p,a);var y=Vector3.Transform(p,b);if(!float.IsFinite(x.X)||!float.IsFinite(x.Y)||!float.IsFinite(x.Z)||!float.IsFinite(y.X)||!float.IsFinite(y.Y)||!float.IsFinite(y.Z))throw new InvalidDataException("Nonfinite rigid vertex.");if(Vector3.DistanceSquared(x,y)>1e-10)frameChanged++;}
                        }
                        changed=Math.Max(changed,frameChanged);
                    }
                    Console.WriteLine($"RIGID PREVIEW {item.StoredLabel} clip {item.Clip.Ordinal}: {moving}/{first.Length} moving nodes, {changed}/{vertices} changed vertices over nine samples.");
                    using var export=await item.CreateFbxInputsAsync(token:token);
                    if(export.Animation.Identity!=chosen.Action.Clip||export.Animation.GeometryIdentity!=chosen.Item.Model.Catalog||
                       export.Animation.Tracks.Any(t=>t.Keys.Count<2||t.Keys.Any(k=>k.LocalTransform.Elements.Any(v=>!float.IsFinite(v)))))
                        throw new InvalidDataException("Exact rigid export input mismatch.");
                    ValidateRigidChannels(item,export.Animation,token);
                    Console.WriteLine(JsonSerializer.Serialize(new{Rigid=true,Label=item.StoredLabel,item.ClipName,Catalog=item.Catalog.Ordinal,Clip=item.Clip.Ordinal,item.Duration,Nodes=first.Length,MovingNodes=moving,Vertices=vertices,ChangedVertices=changed,ExportTracks=export.Animation.Tracks.Count,ExportKeys=export.Animation.Tracks.Sum(t=>t.Keys.Count)}));
                    if(moving>0&&changed>0){movedAndExported=true;break;}
                    staticAndExported=true;
                }
                catch(InvalidDataException e){Console.WriteLine($"RIGID NOT QUALIFIED {chosen.Item.Target.StoredObjectLabel}, clip {chosen.Action.Clip?.Ordinal}: {e.Message}");}
            }
            if(movedAndExported)movingQualified++;else if(staticAndExported)staticQualified++;else failedCatalogs++;
        }
        if(groups.Length<10||movingQualified<7||movingQualified+staticQualified<9)throw new InvalidOperationException("Actual rigid catalog scope or moving baseline differed.");
        Console.WriteLine($"RIGID actual catalog coverage {groups.Length}: nonconstant + strict inputs {movingQualified}; no movement observed at nine samples but strict inputs {staticQualified}; unqualified {failedCatalogs}");
    }
    if(budget.UsedBytes!=0)throw new InvalidOperationException("Rigid probe budget leaked.");
    Console.WriteLine($"RIGID budget 0; peak {budget.PeakBytes}");return;
}
bool diverse=args.Contains("--diverse");
var requests=new List<AuthoredCinematicClipRequest>();
var sampledRoles=new Dictionary<ResourceIdentity,string>();
using(var cinematic=await MovieCinematicBulkIndex.ReadAsync(source,budget,token:token))
using(var registry=await CinematicRegistryRoleIndex.ReadAsync(source,cinematic,budget,token))
using(var compatibility=await CinematicRigCompatibilityIndex.ReadAsync(source,cinematic,registry,budget,token))
{
    if(diverse)
    {
        // Names are only a stratified fixture selection criterion. Every chosen
        // action still must pass the exact stored catalog/rig/clip identity gate.
        var eligible=cinematic.Rows.Where(a=>!string.IsNullOrWhiteSpace(a.StoredActionName)&&AuthoredCinematicClipRequest.CanAttempt(registry.ForAction(a),compatibility.ForAction(a,registry)))
            .Select(a=>(Action:a,Role:registry.ForAction(a)!)).ToArray();
        Console.WriteLine($"Available exact named actions {eligible.Length:N0}; labels {eligible.Select(x=>x.Role.DeclarationLabel).Distinct(StringComparer.OrdinalIgnoreCase).Count():N0}");
        foreach(var label in new[]{"Connor","Markus","Hank","Luther","Todd","Gun","Car"})
        {
            token.ThrowIfCancellationRequested();
            var candidates=eligible.Where(x=>string.Equals(x.Role.DeclarationLabel,label,StringComparison.OrdinalIgnoreCase))
                .GroupBy(x=>x.Role.Model!.Catalog!).OrderByDescending(g=>g.Select(x=>x.Action.Clip).Distinct().Count()).ThenBy(g=>g.Key.Ordinal).ToArray();
            if(candidates.Length==0){Console.WriteLine($"Exact stored label '{label}' has no qualified named candidate");continue;}
            var chosen=candidates.FirstOrDefault(g=>!sampledRoles.ContainsKey(g.Key));if(chosen is null)continue;
            sampledRoles.Add(chosen.Key,label);
            var sample=chosen.Select(x=>x.Action).DistinctBy(a=>a.Clip).OrderBy(a=>source.Records[(int)a.Clip!.Ordinal].StoredSize)
                .Where(a=>source.Records[(int)a.Clip!.Ordinal].StoredSize>=4096).Take(3).ToArray();
            Console.WriteLine($"LABEL {label}: exact catalog {chosen.Key.Ordinal}, {sample.Length} bounded clip candidates");
            requests.AddRange(sample.Select(a=>AuthoredCinematicClipRequest.Create(source,cinematic,registry,compatibility,a)));
        }
    }
    else
    {
        // Exact authored variants previously qualified from the registry catalog pair. Select by numeric identity,
        // never by model/clip label proximity; only a bounded handful of shortest actual clips per variant.
        foreach(uint catalog in new uint[]{819,1250,1613})
        {
            var rows=cinematic.Rows.Where(a=>a.Script.Ordinal==232195&&registry.ForAction(a)?.StoredCharacterCatalog?.CatalogId==catalog&&AuthoredCinematicClipRequest.CanAttempt(registry.ForAction(a),compatibility.ForAction(a,registry)))
                .DistinctBy(a=>a.Clip).OrderBy(a=>source.Records[(int)a.Clip!.Ordinal].StoredSize).Take(5).ToArray();
            Console.WriteLine($"CATALOG {catalog}: {rows.Length} exact attempt candidates");
            requests.AddRange(rows.Select(a=>AuthoredCinematicClipRequest.Create(source,cinematic,registry,compatibility,a)));
        }
    }
}
Console.WriteLine($"After compact indexes disposed: {budget.UsedBytes}");
var success=0;var previews=new HashSet<uint>();var exports=new HashSet<uint>();bool exactKara232209Export=false;var exportFailures=new List<(uint Catalog,long Clip,string Error)>();
foreach(var group in requests.GroupBy(r=>r.Catalog))
{
    foreach(var request in group)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            await request.RevalidateAsync(source,budget,token);
            using(var inline=await NativeInlineAnimationClipSession.OpenAsync(source,request.Clip,request.Action.RawClip.Id,budget,token:token))
                Console.WriteLine($"Inline {request.Clip.Ordinal} duration {inline.Samples.Timing.Duration}, tracks {inline.Samples.Tracks.Count}");
            using var container=await NativeContainerLease.OpenMetadataAsync(source,request.Evidence.Pair.Container,budget,token);
            using var refs=new LocalizationReferenceReader();var catRefs=await refs.ReadAsync(source,request.Catalog,token);
            var descriptor=new AssetDescriptor(request.SourceRig,request.Revision,"Characters","Exact authored model",null,AssetAvailability.Available,AssetCompleteness.Partial,AssetCapabilities.Preview,[],container.SourceExtents);
            var binding=new CharacterModelBindingReader().Read(container,descriptor,request.Catalog,catRefs,new(),token);
            if(binding.Diagnostic is not null)throw new InvalidDataException(binding.Diagnostic);
            var detail=binding.Lods.First(l=>l.Selection is not null&&l.Diagnostic is null);
            using var rigSession=await NativeSkeletonBindingSession.FromContainerAsync(container,binding,request.Revision,token);using var rig=rigSession.AcquireLease();
            await using var textureCatalog=new TextureCatalogSession(source,request.Revision);using var pause=textureCatalog.PauseBackgroundDiscovery();await using var texture=new NativeTextureSession(textureCatalog);
            var loader=new NativeModelSession(texture,budget);
            using var snapshot=await loader.LoadSnapshotAsync(container,request.Catalog,[detail.Selection!],token:token,maximumPreviewDimension:128,bindRig:rig);
            var mesh=snapshot.Meshes.Values.Single();
            using var session=await CompatibleArchiveClipSession.OpenAsync(source,binding,mesh,request.Selector,budget,token);
            var ownerWitness=session.OwnerOnlyMotionWitnessSeconds;
            session.EnsureUnchanged();
            if(ownerWitness!=session.Binding.FindOwnerOnlyMotionWitness(token))throw new InvalidDataException("Owner only witness not reproducible.");
            if(diverse&&request.Role.StoredCharacterCatalog!.CatalogId==2535&&request.Clip.Ordinal==252123)
            {
                if(ownerWitness is not float witness||witness<=0||witness>session.Binding.Timing.Duration)
                    throw new InvalidOperationException("Exact Gun owner-only proof was not obtained.");
                var localA=session.Binding.LocalPose(0);var localB=session.Binding.LocalPose(witness);
                if(localA.Length!=localB.Length||localA.Zip(localB).Any(p=>!Near(p.First,p.Second)))
                    throw new InvalidDataException("Owner-only witness had changing bound local pose.");
                var rootA=session.Binding.RootLocalAt(0);var rootB=session.Binding.RootLocalAt(witness);
                if(rootA==rootB)throw new InvalidDataException("Owner-only witness did not move evaluated root.");
                Console.WriteLine($"PASS full-sample owner-only Gun witness {witness:R} seconds, constant evaluated locals, changing native owner.");
            }
            else if(diverse&&ownerWitness is not null)
                throw new InvalidDataException("Ordinary moving local-track model incorrectly classified owner-only.");
            if(diverse&&request.Role.StoredCharacterCatalog!.CatalogId is 2535 or 1551)
            {
                using var canceled=new CancellationTokenSource();canceled.Cancel();
                try{_ =session.Binding.FindOwnerOnlyMotionWitness(canceled.Token);throw new InvalidOperationException("Owner proof ignored cancel.");}
                catch(OperationCanceledException){Console.WriteLine("PASS owner proof cancellation");}
            }
            var mid=session.Binding.Timing.Duration/2;
            bool inPlace=ownerWitness is null;
            var first=session.Binding.GlobalPose(0,inPlace,token);var second=session.Binding.GlobalPose(mid,inPlace,token);
            if(first.Length!=second.Length||first.Zip(second).Any(p=>!Finite(p.First)||!Finite(p.Second)))throw new InvalidDataException("Nonfinite authored preview joint matrix.");
            int moving=first.Zip(second).Count(p=>p.First!=p.Second);
            if(moving==0&&diverse)
            {
                // The ordinary character view defaults to in-place; a prop's
                // authored motion may reside entirely in the owner track.
                var rootA=session.Binding.RootLocalAt(0);var rootB=session.Binding.RootLocalAt(mid);
                if(rootA!=rootB){inPlace=false;first=session.Binding.GlobalPose(0,false,token);second=session.Binding.GlobalPose(mid,false,token);moving=first.Zip(second).Count(p=>p.First!=p.Second);}
            }
            if(first.Zip(second).Any(p=>!Finite(p.First)||!Finite(p.Second)))throw new InvalidDataException("Nonfinite authored owner-motion pose.");
            using var f0=session.CreateFrame(0,inPlace,token);using var fm=session.CreateFrame(mid,inPlace,token);
            int changed=0;long vertices=0;
            foreach(var (k,p) in f0.Primitives){var q=fm.Primitives[k];if(p.Positions.Count!=q.Positions.Count)throw new InvalidDataException("Preview vertex count changed.");vertices+=p.Positions.Count;for(int i=0;i<p.Positions.Count;i++){var a=p.Positions[i];var b=q.Positions[i];if(!float.IsFinite(a.X)||!float.IsFinite(a.Y)||!float.IsFinite(a.Z)||!float.IsFinite(b.X)||!float.IsFinite(b.Y)||!float.IsFinite(b.Z))throw new InvalidDataException("Nonfinite authored preview vertex.");if(a!=b)changed++;}}
            if(moving==0||changed==0)throw new InvalidDataException("No observed nonconstant authored preview, including owner motion.");
            uint catalogId=request.Role.StoredCharacterCatalog!.CatalogId;previews.Add(catalogId);
            Console.WriteLine(JsonSerializer.Serialize(new{Preview=true,Catalog=catalogId,Clip=request.Clip.Ordinal,Model=request.Evidence.Pair.Container.Ordinal,Duration=session.Binding.Timing.Duration,OwnerWitness=ownerWitness,InPlace=inPlace,MovingJoints=moving,Joints=first.Length,Vertices=vertices,ChangedVertices=changed}));
            if(session.Descriptor.Identity!=request.Clip||session.Binding.SkeletonIdentity!=request.SourceRig||session.Selector.InlineSha256 is null)throw new InvalidDataException("Preview exact source identity mismatch.");
            try
            {
                using var invalid=await NativeInlineAnimationClipSession.OpenAsync(source,request.Clip,request.Action.RawClip.Id,budget,expectedSha256:new string('0',64),token:token);
                throw new InvalidOperationException("Foreign inline source digest accepted.");
            }
            catch(Deviant.Core.ArchiveException e)when(e.Code=="SourceChanged"){Console.WriteLine("PASS wrong exact clip digest rejected");}
            try
            {
            using var exported=await session.CreateFbxInputsAsync(request.ExportClipName,token);
            Console.WriteLine(JsonSerializer.Serialize(new{Catalog=request.Role.StoredCharacterCatalog!.CatalogId,request.Clip.Ordinal,Model=request.Evidence.Pair.Container.Ordinal,Skeleton=request.SourceRig.MemberPath,Duration=session.Binding.Timing.Duration,OwnerWitness=ownerWitness,InPlace=inPlace,MovingJoints=moving,Joints=first.Length,Vertices=vertices,ChangedVertices=changed,ExportClipName=request.ExportClipName,ExportJoints=exported.Skeleton.Joints.Count,SelectorSHA=session.Selector.InlineSha256}));
            if(catalogId==1613||diverse&&session.Binding.Joints.Count<=32) ValidateIndependentChannels(session.Binding, exported.Animation, token);
            exports.Add(catalogId);if(catalogId==819&&request.Clip.Ordinal==232209)exactKara232209Export=true;success++;break;
            }catch(InvalidDataException e){exportFailures.Add((catalogId,request.Clip.Ordinal,e.Message));Console.WriteLine($"EXPORT NOT QUALIFIED catalog {catalogId}, clip {request.Clip.Ordinal}: {e.Message}");}
        }
        catch(Exception e)when(e is InvalidDataException or IOException or InvalidOperationException or Deviant.Core.ArchiveException){Console.WriteLine($"FAILED catalog {request.Role.StoredCharacterCatalog!.CatalogId} clip {request.Clip.Ordinal}: {e.Message}");}
    }
}
int expectedVariants=requests.Select(r=>r.Catalog).Distinct().Count();
Console.WriteLine($"PREVIEW VARIANTS {previews.Count}/{expectedVariants}; EXPORT INPUT VARIANTS {exports.Count}/{expectedVariants}; budget {budget.UsedBytes}, peak {budget.PeakBytes}");
if(!diverse&&(!previews.SetEquals(new uint[]{819,1250,1613})||!exports.SetEquals(new uint[]{819,1250,1613})||!exactKara232209Export))throw new InvalidOperationException("Authored actual preview/export scope differed.");
if(diverse&&(expectedVariants<7||previews.Count<7||exports.Count<7))throw new InvalidOperationException("Diverse actual variant baseline regressed.");
if(budget.UsedBytes!=0)throw new InvalidOperationException("Budget leaked.");
static async Task RunSegmentProofAsync(string input)
{
    using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));var token=timeout.Token;
    const long cap=256L*1024*1024;long requested=0;
    void Admit(string stage,long bytes){token.ThrowIfCancellationRequested();if(bytes<0||bytes>cap-requested)throw new InvalidDataException("Segment proof archive cap.");requested+=bytes;}
    using var admission=AssetLoadDiagnostics.UseArchiveReadAdmission(Admit);
    string idx=ArchiveReader.ResolveIndex(input);Admit("IndexOpen",checked(new FileInfo(idx).Length*2));
    var source=await new ArchiveReader().OpenAsync(idx,cancellationToken:token);
    if(source.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4")throw new InvalidDataException("Pinned archive differs.");
    var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
    var budget=new AssetMemoryBudget(2L*1024*1024*1024);
    ResourceIdentity Id(long n)=>new(source.IndexContentId,n);
    string Hash(byte[] bytes)=>Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();
    var clock=MoviePhysicalTiming.FromRaw(1000,500,2000);
    var rawSpec=new AuthoredCinematicSegmentSpec(clock,new(1,2,3,100));
    var synthetic=new Deviant.Formats.Animation.AnimationVersion14Timing(121,.1f,12f);
    var sample=rawSpec.Bind(synthetic)??throw new InvalidDataException("Synthetic valid segment refused.");
    if(MathF.Abs(sample.SourceSeconds(0)-1.3f)>1e-6f||MathF.Abs(sample.SourceSeconds(sample.Duration)-3.3f)>1e-6f||
       (rawSpec with{Animation=new(2,1,3,100)}).Bind(synthetic) is not null||
       (rawSpec with{Animation=new(0,1,3,100)}).Bind(synthetic) is not null||
       (rawSpec with{Animation=new(1,-1,3,100)}).Bind(synthetic) is not null||
       (rawSpec with{Animation=new(1,1,3,-1)}).Bind(synthetic) is not null||
       (rawSpec with{Animation=new(1,1,3,4)}).Bind(synthetic) is not null||
       (rawSpec with{Clock=MoviePhysicalTiming.FromRaw(2,0,-1)}).Bind(synthetic) is not null||
       (rawSpec with{Clock=MoviePhysicalTiming.FromRaw(1000,-100,2000)}).Bind(synthetic) is not null||
       (rawSpec with{Animation=new(1,1,3,121)}).Bind(synthetic) is not null)
        throw new InvalidDataException("Synthetic segment profile failed.");
    try{sample.SourceSeconds(double.NaN);throw new InvalidDataException("Nonfinite seek accepted.");}catch(ArgumentOutOfRangeException){}
    try{sample.SourceSeconds(sample.Duration+1);throw new InvalidDataException("Outside seek accepted.");}catch(ArgumentOutOfRangeException){}
    Console.WriteLine("PASS positive speed/trim/offset; reverse, zero/infinite/multiple loops, negative sentinel, outside trim and invalid seek refused");
    try
    {
        using var pin=ArchiveSourceSession.Acquire(source,(bytes,why)=>budget.Reserve(bytes,why));
        var resolver=new ArchiveResourceResolver(source);var scriptRow=source.Records[232195];var script=await resolver.ReadAsync(Id(232195),0,(int)scriptRow.StoredSize,token);
        if(Hash(script)!="76979aee2cbc283756ba75223276003c34fa266d05a5841660cef7e5bf0268a4")throw new InvalidDataException("Pinned script differs.");
        await Model(229093,229094,819,688,"df57a83bf8e189b1785c965cb88921727d68cced115e75f82226f80da7d115a7",232209,28546,
            [(263182,263539,105f,237f,3899.999755859375f),(280535,280892,105f,237f,3766.66650390625f)]);
        await Model(177407,177508,1250,356,"0eb04814c823e6619133bb7669ee7686e737cf2d8cdd8bf267f6145c2280fefa",232207,28527,
            [(95699,96056,0f,275f,9166.666015625f)]);
        async Task Model(long catOrd,long modelOrd,uint catalogId,uint rigId,string directoryHash,long clipOrd,uint clipId,
            (int Start,int End,float TrimStart,float TrimEnd,float ClockEnd)[] occurrences)
        {
            token.ThrowIfCancellationRequested();var cat=Id(catOrd);var model=Id(modelOrd);var cr=source.Records[(int)catOrd];var mr=source.Records[(int)modelOrd];
            if(cr.Type!=3||cr.Id!=catalogId||mr.Type!=29||cr.StoredSize>36884||
               source.Records.Count(r=>r.Type==3&&r.Id==catalogId)!=1||source.Records.Count(r=>r.Type==29&&r.Id==mr.Id)!=1)throw new InvalidDataException("Exact catalog identity mismatch.");
            var cb=await resolver.ReadAsync(cat,0,(int)cr.StoredSize,token);
            var table=MovieCinematicBulkIndex.ParseOuterReferences(cb,out var body);
            if(table.GetValueOrDefault((29u,mr.Id))!=1||table.Keys.Count(k=>k.Item1==29)!=1||body+16!=cb.Length||!cb.AsSpan(body,8).SequenceEqual("LOADCONT"u8))throw new InvalidDataException("Catalog model pair differs.");
            using var container=await NativeContainerLease.OpenMetadataAsync(source,model,budget,token);
            if(Hash(container.Directory.RawDirectory)!=directoryHash)throw new InvalidDataException("Pinned rig directory differs.");
            var frame=container.Directory.FindNative(2013,rigId).Single();
            await using var provider=new CatalogReferenceProvider(source,budget);using var refs=await provider.ReadAsync(cat,token);
            var descriptor=new AssetDescriptor(frame.Identity,revision,"Characters","Exact authored model",null,AssetAvailability.Available,AssetCompleteness.Partial,AssetCapabilities.Preview,[],container.SourceExtents);
            var binding=new CharacterModelBindingReader().Read(container,descriptor,cat,refs.Result,new(),token);
            if(binding.Diagnostic is not null)throw new InvalidDataException(binding.Diagnostic);
            var detail=binding.Lods.First(l=>l.Selection is not null&&l.Diagnostic is null);
            using var rigSession=await NativeSkeletonBindingSession.FromContainerAsync(container,binding,revision,token);using var rig=rigSession.AcquireLease();
            await using var textureCatalog=new TextureCatalogSession(source,revision,referenceProvider:provider);
            using var pause=textureCatalog.PauseBackgroundDiscovery();await using var texture=new NativeTextureSession(textureCatalog);
            var loader=new NativeModelSession(texture,budget);
            using var snapshot=await loader.LoadSnapshotAsync(container,cat,[detail.Selection!],token:token,maximumPreviewDimension:128,bindRig:rig);
            var mesh=snapshot.Meshes.Values.Single();
            using var session=await CompatibleArchiveClipSession.OpenAsync(source,binding,mesh,new(clipOrd,clipId,TopLevelInline:true),budget,token);
            if(session.Binding.SkeletonIdentity!=frame.Identity||session.Binding.ClipIdentity!=Id(clipOrd)||session.Selector.InlineSha256 is null)throw new InvalidDataException("Exact clip/rig binding changed.");
            double previousDuration=-1;
            foreach(var occurrence in occurrences)
            {
                token.ThrowIfCancellationRequested();
                var action=new MovieTimelineReader().DecodeActionFromSnapshot(4288,script,occurrence.Start,token);
                if(action.EndOffset!=occurrence.End||action.AnimationReference!=new MovieTypedReference(2033,clipId)||action.MotionGraphSource is not null||
                   action.AnimationTiming is not {Loops:1,Speed:1} a||a.StartFrame!=occurrence.TrimStart||a.EndFrame!=occurrence.TrimEnd||
                   action.StoredStart!=0||action.StoredMiddleUnknown!=0||action.StoredEnd!=occurrence.ClockEnd)throw new InvalidDataException("Exact authored occurrence differs.");
                var spec=AuthoredCinematicSegmentSpec.FromAction(action)??throw new InvalidDataException("Exact direct profile refused.");
                var segment=spec.Bind(session.Binding.Timing)??throw new InvalidDataException("Exact direct trim binding refused.");
                if(previousDuration==segment.Duration)throw new InvalidDataException("Distinct occurrence timing collapsed.");
                previousDuration=segment.Duration;
                Matrix4x4[]? initial=null;int moving=0;
                var times=new List<float>();
                foreach(double fraction in new[]{0d,.5d,1d})
                {
                    // Independent expected time from pinned authored trim frame and known
                    // stored interval (offset0/speed1); not from the segment mapper.
                    float expected=occurrence.TrimStart*session.Binding.Timing.Period+(float)(occurrence.ClockEnd*fraction)/1000f;
                    float mapped=segment.SourceSeconds(segment.Duration*fraction);times.Add(mapped);
                    if(mapped!=expected)throw new InvalidDataException($"Source time differs {mapped:R}/{expected:R}.");
                    var pose=session.Binding.GlobalPose(mapped,true,token);var independent=session.Binding.GlobalPose(expected,true,token);
                    if(pose.Length!=independent.Length||pose.Zip(independent).Any(p=>!Finite(p.First)||p.First!=p.Second))throw new InvalidDataException("Exact source pose comparison failed.");
                    if(initial is null)initial=pose;else moving=Math.Max(moving,initial.Zip(pose).Count(p=>p.First!=p.Second));
                    using var visible=session.CreateFrame(mapped,true,token);
                    using var sourceFrame=session.CreateFrame(expected,true,token);
                    foreach(var (key,p) in visible.Primitives)
                    {var q=sourceFrame.Primitives[key];if(p.Positions.Count!=q.Positions.Count||p.Positions.Zip(q.Positions).Any(v=>v.First!=v.Second||!float.IsFinite(v.First.X)||!float.IsFinite(v.First.Y)||!float.IsFinite(v.First.Z)))throw new InvalidDataException("Mapped preview mesh/source sample mismatch.");}
                }
                if(moving==0)throw new InvalidDataException("No observed motion within exact authored segment.");
                session.EnsureUnchanged();
                Console.WriteLine(JsonSerializer.Serialize(new{Catalog=catalogId,Clip=clipOrd,occurrence.Start,occurrence.End,segment.Duration,SourceTimes=times,MovingJoints=moving,TotalJoints=initial!.Length,FullSourceDuration=session.Binding.Timing.Duration}));
            }
        }
    }
    finally{Console.WriteLine($"DIRECTED SEGMENT requested {requested:N0}; peak ledger {budget.PeakBytes:N0}; final {budget.UsedBytes:N0}");}
    if(budget.UsedBytes!=0)throw new InvalidDataException("Segment proof ledger leaked.");
}
static bool Near(Matrix4x4 a,Matrix4x4 b)
{
    var x=new[]{a.M11,a.M12,a.M13,a.M14,a.M21,a.M22,a.M23,a.M24,a.M31,a.M32,a.M33,a.M34,a.M41,a.M42,a.M43,a.M44};
    var y=new[]{b.M11,b.M12,b.M13,b.M14,b.M21,b.M22,b.M23,b.M24,b.M31,b.M32,b.M33,b.M34,b.M41,b.M42,b.M43,b.M44};
    return x.Zip(y).All(p=>float.IsFinite(p.First)&&float.IsFinite(p.Second)&&MathF.Abs(p.First-p.Second)<=.000001f);
}
static bool Finite(Matrix4x4 m)=>new[]{m.M11,m.M12,m.M13,m.M14,m.M21,m.M22,m.M23,m.M24,m.M31,m.M32,m.M33,m.M34,m.M41,m.M42,m.M43,m.M44}.All(float.IsFinite);

static void ValidateIndependentChannels(NativeAnimationRigBinding binding,FbxAnimationExportInput input,CancellationToken token)
{
    // Reconstruct the actual writer's sequential per-joint Euler channel path from retained matrices,
    // then independently evaluate rotations using double-precision analytic matrix
    // comparison, away from the sampler's exact validation fractions.
    var tracks=input.Tracks;int joints=tracks.Count, count=tracks[0].Keys.Count;
    if(joints!=binding.Joints.Count||tracks.Any(t=>t.Keys.Count!=count))throw new InvalidDataException("Readback tracks mismatch.");
    var prior=new (Vector3 T,Vector3 S,Vector3 E)[joints];
    double maxRot=0,maxTrans=0,maxScale=0,maxRoundedT=0,maxRoundedS=0,maxLegacyT=0,maxLegacyS=0;long checks=0;
    for(int k=0;k<count;k++)
    {
        token.ThrowIfCancellationRequested();
        var current=new (Vector3 T,Vector3 S,Vector3 E)[joints];double time=tracks[0].Keys[k].TimeSeconds;
        for(int j=0;j<joints;j++)
        {
            var key=tracks[j].Keys[k];if(key.TimeSeconds!=time)throw new InvalidDataException("Readback time mismatch.");
            var e=key.LocalTransform.Elements;
            var m=new Matrix4x4(e[0],e[1],e[2],e[3],e[4],e[5],e[6],e[7],e[8],e[9],e[10],e[11],e[12],e[13],e[14],e[15]);
            if(!Matrix4x4.Decompose(m,out var s,out var q,out var t))throw new InvalidDataException("Readback decomposition.");
            var xyz=FbxEulerContinuity.ToCanonical(Quaternion.Normalize(q),tracks[j].RotationOrder);
            if(k>0)xyz=FbxEulerContinuity.NearestEquivalent(xyz,prior[j].E,tracks[j].RotationOrder);
            current[j]=(t,s,xyz);
        }
        if(k>0)
        {
            double before=tracks[0].Keys[k-1].TimeSeconds;
            // Different from production sixteenth-fractions, including endpoints.
            foreach(double frac in Enumerable.Range(0,18).Select(i=>i==0?0d:i==17?1d:(2*i-1)/32d))
            {
                float seconds=(float)(before+(time-before)*frac);
                var locals=binding.LocalPose(seconds);var owner=binding.RootLocalAt(seconds);
                for(int j=0;j<joints;j++)
                {
                    var m=locals[j];if(binding.Joints[j].ParentOrdinal is null)m*=owner;
                    if(!Matrix4x4.Decompose(m,out var s,out var q,out var t))throw new InvalidDataException("Native readback decomposition.");
                    var a=prior[j];var b=current[j];double f=frac;
                    double x=(a.E.X+(b.E.X-(double)a.E.X)*f)*Math.PI/180;
                    double y=(a.E.Y+(b.E.Y-(double)a.E.Y)*f)*Math.PI/180;
                    double z=(a.E.Z+(b.E.Z-(double)a.E.Z)*f)*Math.PI/180;
                    double sx=Math.Sin(x),cx=Math.Cos(x),sy=Math.Sin(y),cy=Math.Cos(y),sz=Math.Sin(z),cz=Math.Cos(z);
                    // Independently construct row XYZ rotation matrix, then compare to
                    // native normalized quaternion matrix via Frobenius distance.
                    double qx=q.X,qy=q.Y,qz=q.Z,qw=q.W;
                    double n=qx*qx+qy*qy+qz*qz+qw*qw;
                    double[] stored=[cy*cz,cy*sz,-sy,sx*sy*cz-cx*sz,sx*sy*sz+cx*cz,sx*cy,cx*sy*cz+sx*sz,cx*sy*sz-sx*cz,cx*cy];
                    if(tracks[j].RotationOrder!=FbxRotationOrder.Xyz)stored=KaraRotationOrderRoundtripProbe.IndependentMatrix(x,y,z,tracks[j].RotationOrder);
                    double[] actual=[1-2*(qy*qy+qz*qz)/n,2*(qx*qy+qz*qw)/n,2*(qx*qz-qy*qw)/n,
                        2*(qx*qy-qz*qw)/n,1-2*(qx*qx+qz*qz)/n,2*(qy*qz+qx*qw)/n,
                        2*(qx*qz+qy*qw)/n,2*(qy*qz-qx*qw)/n,1-2*(qx*qx+qy*qy)/n];
                    double sum=0;for(int lane=0;lane<9;lane++){double d=stored[lane]-actual[lane];sum+=d*d;}
                    double r=2*Math.Asin(Math.Clamp(Math.Sqrt(sum/8),0,1));
                    var trans=IndependentLinearErrors(a.T,b.T,t,f);var scale=IndependentLinearErrors(a.S,b.S,s,f);double te=trans.Exact,se=scale.Exact;
                    maxRoundedT=Math.Max(maxRoundedT,trans.Rounded);maxRoundedS=Math.Max(maxRoundedS,scale.Rounded);maxLegacyT=Math.Max(maxLegacyT,trans.Legacy);maxLegacyS=Math.Max(maxLegacyS,scale.Legacy);
                    if(!double.IsFinite(r)||!double.IsFinite(te)||!double.IsFinite(se))throw new InvalidDataException("Nonfinite independent channel readback.");
                    maxRot=Math.Max(maxRot,r);maxTrans=Math.Max(maxTrans,te);maxScale=Math.Max(maxScale,se);checks++;
                }
            }
        }
        prior=current;
    }
    Console.WriteLine($"INDEPENDENT CHANNEL READBACK {checks} comparisons; max rotation {maxRot:R}; translation {maxTrans:R}; scale {maxScale:R}; final-rounded T/S {maxRoundedT:R}/{maxRoundedS:R}; legacy float T/S {maxLegacyT:R}/{maxLegacyS:R}; {count} frames");
    var limits=new NativeAnimationFbxSamplingOptions();
    if(maxRot>limits.MaximumRotationErrorRadians||maxTrans>limits.MaximumTranslationError||maxScale>limits.MaximumScaleError||maxRoundedT>limits.MaximumTranslationError||maxRoundedS>limits.MaximumScaleError)
        throw new InvalidDataException("Independent channel readback exceeds unchanged tolerances.");
}
static void ValidateRigidChannels(NativeRigidItemAnimationSession item,FbxRigidAnimationExportInput input,CancellationToken token)
{
    var tracks=input.Tracks;var nodeMap=item.Geometry.Nodes.Select((n,i)=>(n.Key,i)).ToDictionary(x=>x.Key,x=>x.i,StringComparer.Ordinal);
    var indices=tracks.Select(t=>nodeMap[t.NodeKey]).ToArray();int count=tracks[0].Keys.Count;
    if(tracks.Any(t=>t.Keys.Count!=count))throw new InvalidDataException("Rigid readback track times differ.");
    var prior=new (Vector3 T,Vector3 S,Vector3 E)[tracks.Count];
    double maxRot=0,maxTrans=0,maxScale=0,maxRoundedT=0,maxRoundedS=0,maxLegacyT=0,maxLegacyS=0;long checks=0;
    for(int k=0;k<count;k++)
    {
        token.ThrowIfCancellationRequested();
        var current=new (Vector3 T,Vector3 S,Vector3 E)[tracks.Count];double time=tracks[0].Keys[k].TimeSeconds;
        for(int j=0;j<tracks.Count;j++)
        {
            var key=tracks[j].Keys[k];if(key.TimeSeconds!=time)throw new InvalidDataException("Rigid readback time mismatch.");
            var e=key.LocalTransform.Elements;
            var m=new Matrix4x4(e[0],e[1],e[2],e[3],e[4],e[5],e[6],e[7],e[8],e[9],e[10],e[11],e[12],e[13],e[14],e[15]);
            if(!Matrix4x4.Decompose(m,out var s,out var q,out var t))throw new InvalidDataException("Rigid readback decomposition.");
            var xyz=FbxEulerContinuity.ToCanonicalXyz(Quaternion.Normalize(q));
            if(k>0)xyz=FbxEulerContinuity.NearestEquivalent(xyz,prior[j].E);
            current[j]=(t,s,xyz);
        }
        if(k>0)
        {
            double before=tracks[0].Keys[k-1].TimeSeconds;
            foreach(double frac in Enumerable.Range(0,18).Select(i=>i==0?0d:i==17?1d:(2*i-1)/32d))
            {
                var locals=item.LocalPose(before+(time-before)*frac,token);
                for(int j=0;j<tracks.Count;j++)
                {
                    if(!Matrix4x4.Decompose(locals[indices[j]],out var s,out var q,out var t))throw new InvalidDataException("Rigid native readback decomposition.");
                    var a=prior[j];var b=current[j];
                    double x=(a.E.X+(b.E.X-(double)a.E.X)*frac)*Math.PI/180;
                    double y=(a.E.Y+(b.E.Y-(double)a.E.Y)*frac)*Math.PI/180;
                    double z=(a.E.Z+(b.E.Z-(double)a.E.Z)*frac)*Math.PI/180;
                    double sx=Math.Sin(x),cx=Math.Cos(x),sy=Math.Sin(y),cy=Math.Cos(y),sz=Math.Sin(z),cz=Math.Cos(z);
                    double qx=q.X,qy=q.Y,qz=q.Z,qw=q.W,n=qx*qx+qy*qy+qz*qz+qw*qw;
                    double[] stored=[cy*cz,cy*sz,-sy,sx*sy*cz-cx*sz,sx*sy*sz+cx*cz,sx*cy,cx*sy*cz+sx*sz,cx*sy*sz-sx*cz,cx*cy];
                    double[] actual=[1-2*(qy*qy+qz*qz)/n,2*(qx*qy+qz*qw)/n,2*(qx*qz-qy*qw)/n,
                        2*(qx*qy-qz*qw)/n,1-2*(qx*qx+qz*qz)/n,2*(qy*qz+qx*qw)/n,
                        2*(qx*qz+qy*qw)/n,2*(qy*qz-qx*qw)/n,1-2*(qx*qx+qy*qy)/n];
                    double sum=0;for(int lane=0;lane<9;lane++){double d=stored[lane]-actual[lane];sum+=d*d;}
                    double r=2*Math.Asin(Math.Clamp(Math.Sqrt(sum/8),0,1));
                    var trans=IndependentLinearErrors(a.T,b.T,t,frac);var scale=IndependentLinearErrors(a.S,b.S,s,frac);double te=trans.Exact,se=scale.Exact;
                    maxRoundedT=Math.Max(maxRoundedT,trans.Rounded);maxRoundedS=Math.Max(maxRoundedS,scale.Rounded);maxLegacyT=Math.Max(maxLegacyT,trans.Legacy);maxLegacyS=Math.Max(maxLegacyS,scale.Legacy);
                    if(!double.IsFinite(r)||!double.IsFinite(te)||!double.IsFinite(se))throw new InvalidDataException("Nonfinite independent rigid channel readback.");
                    maxRot=Math.Max(maxRot,r);maxTrans=Math.Max(maxTrans,te);maxScale=Math.Max(maxScale,se);checks++;
                }
            }
        }
        prior=current;
    }
    var limits=new NativeAnimationFbxSamplingOptions();
    Console.WriteLine($"RIGID INDEPENDENT CHANNELS {checks} comparisons; max rotation {maxRot:R}; translation {maxTrans:R}; scale {maxScale:R}; final-rounded T/S {maxRoundedT:R}/{maxRoundedS:R}; legacy float T/S {maxLegacyT:R}/{maxLegacyS:R}");
    if(maxRot>limits.MaximumRotationErrorRadians||maxTrans>limits.MaximumTranslationError||maxScale>limits.MaximumScaleError||maxRoundedT>limits.MaximumTranslationError||maxRoundedS>limits.MaximumScaleError)
        throw new InvalidDataException("Independent rigid readback exceeds unchanged tolerance.");
}
static (double Exact,double Rounded,double Legacy) IndependentLinearErrors(Vector3 a,Vector3 b,Vector3 source,double f)
{
    // Independent weighted-endpoint evaluation, not the production difference-based helper.
    double x=(1-f)*a.X+f*b.X,y=(1-f)*a.Y+f*b.Y,z=(1-f)*a.Z+f*b.Z;
    double dx=x-source.X,dy=y-source.Y,dz=z-source.Z;
    double ex=(double)(float)x-source.X,ey=(double)(float)y-source.Y,ez=(double)(float)z-source.Z;
    return(Math.Sqrt(dx*dx+dy*dy+dz*dz),Math.Sqrt(ex*ex+ey*ey+ez*ez),Vector3.Distance(Vector3.Lerp(a,b,(float)f),source));
}
static void ValidateLinearPrecisionGate()
{
    // Real-valued linear channels retain the same float keys. Find a deterministic
    // near-boundary synthetic source value whose extra legacy interpolation rounding
    // would wrongly reject an otherwise sufficient exact linear curve.
    Vector3 a=new(-237.7638f,15.274216f,34.7756f),b=new(-237.76381f,15.274696f,34.775604f);
    var limits=new NativeAnimationFbxSamplingOptions();double guard=limits.MaximumTranslationError*.95;
    bool exercised=false;
    for(int n=1;n<32;n++)
    {
        double f=n/32d;
        float x=(float)((1-f)*a.X+f*b.X),y=(float)((1-f)*a.Y+f*b.Y),z=(float)((1-f)*a.Z+f*b.Z);
        foreach(float px in new[]{MathF.BitDecrement(x),x,MathF.BitIncrement(x)})
        foreach(float py in new[]{MathF.BitDecrement(y),y,MathF.BitIncrement(y)})
        foreach(float pz in new[]{MathF.BitDecrement(z),z,MathF.BitIncrement(z)})
        {
            var source=new Vector3(px,py,pz);var independent=IndependentLinearErrors(a,b,source,f);
            var measured=AnimationFbxLinearChannels.Measure(a,b,source,f);
            if(Math.Abs(measured.Exact-independent.Exact)>1e-12||Math.Abs(measured.Rounded-independent.Rounded)>1e-12)throw new InvalidOperationException("Independent linear precision differs.");
            if(independent.Legacy>guard&&independent.Exact<=guard&&independent.Rounded<=limits.MaximumTranslationError){exercised=true;}
        }
    }
    var bad=new Vector3(-237.7648f,15.2744f,34.7756f);
    if(!exercised||AnimationFbxLinearChannels.Measure(a,b,bad,.5).Exact<=limits.MaximumTranslationError||
       AnimationFbxLinearChannels.Measure(a,a,a,0)!=(0d,0d)||AnimationFbxLinearChannels.Measure(b,b,b,1)!=(0d,0d))
        throw new InvalidOperationException("Synthetic safe-roundoff / genuinely bad required input precision gates failed.");
    // An exact line may meet the guard yet its final float result may violate the
    // public limit. The latter is an independent required admission gate.
    var large=new Vector3(256,0,0);var next=new Vector3(MathF.BitIncrement(256),0,0);
    var roundedBad=AnimationFbxLinearChannels.Measure(large,next,large,.51);
    if(roundedBad.Exact>guard||roundedBad.Rounded<=limits.MaximumTranslationError)
        throw new InvalidOperationException("Final-rounded required rejection control invalid.");
    Console.WriteLine("PASS exact float endpoint linear channel arithmetic, harmless intermediate roundoff, genuine bad required error, exact endpoints; original limits unchanged.");
}

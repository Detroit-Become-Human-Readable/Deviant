using System.IO;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows.Threading;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Catalog;
using Deviant.Core;
using Deviant.Desktop;
using Deviant.Formats.Textures;
using Deviant.Formats.Shaders;
using HelixToolkit.SharpDX;
using HelixToolkit.SharpDX.Shaders;

internal static class Program
{
    const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;
    static int count;
    static void Check(bool condition, string name) { if (!condition) throw new Exception(name); Console.WriteLine("PASS " + name); count++; }
    static object Get(object value, string name) => value.GetType().GetProperty(name, Flags)!.GetValue(value)!;
    static bool Suppressed(object lease) => (bool)Get(lease, "SuppressCoverage");
    static bool Unavailable(object lease) => (bool)Get(lease, "IsUnavailable");
    static async Task<IDisposable> Acquire(AssetViewportService service, RenderAssetSnapshot snapshot,
        RenderMaterial source, MeshPrimitive primitive, bool scene, bool deferred = false, CancellationToken token = default)
    {
        var method = typeof(AssetViewportService).GetMethod("AcquireMaterialAsync", Flags)!;
        var task = (Task)method.Invoke(service, [snapshot, source, primitive, token, deferred, null, null, 0, scene, false])!;
        await task;
        return (IDisposable)Get(task, "Result");
    }
    static (bool Qualified,bool Saturated) ForwardedOpacity(string text)
    {
        var type=typeof(NativeMaterialReader);
        var tokens=type.GetMethod("Lex",Flags)!.Invoke(null,[text,CancellationToken.None])!;
        var main=type.GetMethod("Function",Flags)!.Invoke(null,[tokens,"main"]);
        if(main is null)return (false,false);
        object?[] args=[tokens,main,"MaterialAttributes",CancellationToken.None,false];
        return ((bool)type.GetMethod("ForwardsPixelOpacity",Flags)!.Invoke(null,args)!,(bool)args[4]!);
    }
    [STAThread] static int Main(string[] args)
    {
        if(args.Length==3&&args[0]=="--subtree-transaction")return GallerySubtreeTransactionChecks.Run(args[1],args[2]);
        if(args.Length==1&&args[0]=="--renderer-fence")return RendererFenceChecks.Run();
        if(args.Length==3&&args[0]=="--subtree-preview")return SubtreePreviewChecks.RunAsync(args[1],args[2]).GetAwaiter().GetResult();
        return RunExisting(args);
    }
    private static int RunExisting(string[] args)
    {
        var dispatch = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatch));
        int code = 1;
        dispatch.BeginInvoke(new Action(async () =>
        {
            try { await Run(args); code = 0; }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { dispatch.BeginInvokeShutdown(DispatcherPriority.Background); }
        }));
        Dispatcher.Run();
        return code;
    }
    static async Task Run(string[] args)
    {
        if(args is ["--detached-placement-render",var placedIndex,var placementOutput]){await DetachedRigidMeshRenderChecks.RunAsync(placedIndex,placementOutput,true);return;}
        if(args is ["--detached-rigid-render",var detachedIndex,var renderOutput]){await DetachedRigidMeshRenderChecks.RunAsync(detachedIndex,renderOutput);return;}
        if (args is ["--project-png"]) { ProjectPngChecks.Run(); return; }
        if (args is ["--project-layout"]) { await ProjectPanelChecks.CheckLayoutAsync(); return; }
        if (args is ["--project-visual" or "--project-ui" or "--project-ui-png", var indexPath, var projectDirectory])
        {
            await ProjectMaterialChecks.RunAsync(indexPath, projectDirectory, args[0]!="--project-visual", args[0]=="--project-ui-png");
            return;
        }
        var identity = new ResourceIdentity(new string('a', 64), 1, "fixture");
        var revision = new SourceRevision(identity.IndexContentId, "fixture");
        var scope = new DecodedExtent(identity, 0, 64);
        var budget = new AssetMemoryBudget(256L*1024*1024);
        using var snapshot = new RenderAssetSnapshot(revision, new Dictionary<string,RenderMesh>(), [],
            new Dictionary<ResourceIdentity,RenderMaterial>(), new(Vector3.Zero, Vector3.One), [], [], new(0,0,0,0,0,0), [], budget);
        MeshPrimitive primitive = new("quad", PrimitiveTopology.Triangles,
            [Vector3.Zero, Vector3.UnitX, Vector3.UnitY], [0,1,2], IndexElementFormat.UInt16, [],
            [Vector3.UnitZ,Vector3.UnitZ,Vector3.UnitZ], TextureCoordinates: [[Vector2.Zero,Vector2.UnitX,Vector2.UnitY]]);
        var uv = new MaterialExpression(MaterialExpressionOperation.Input, MaterialValueType.Vector2, [], Input: MaterialInput.Uv0);
        var sample = new MaterialExpression(MaterialExpressionOperation.TextureSample, MaterialValueType.Vector4, [uv], TextureSlot: 7);
        var opacity = new MaterialExpression(MaterialExpressionOperation.Swizzle, MaterialValueType.Scalar, [sample], Components:"a");
        MaterialExpression Scalar(float value) => new(MaterialExpressionOperation.Constant, MaterialValueType.Scalar, [], [value]);
        var color = new MaterialExpression(MaterialExpressionOperation.Constant, MaterialValueType.Vector3, [], [1,0,0]);
        var translucent = new MaterialSurfaceGraph(color, opacity, null, [MaterialInput.Uv0], [7], []);
        var cutout = translucent with { AlphaCutoff = Scalar(.5f) };
        var opaque = new MaterialSurfaceGraph(color, null, null, [], [], []);
        var pixels = new byte[] {255,0,0,64,255,0,0,255,255,0,0,0,255,0,0,192};
        string hash = Convert.ToHexString(SHA256.HashData(pixels));
        var texId = identity with { Ordinal=2 };
        var tex = new RenderTexture(texId, TextureSurface.RestoreRgba8(2,2,pixels,false,false,0,
            TextureStorageFormat.Rgba8,"RGBA8",hash,new(),texId,revision),hash);
        RenderMaterial Material(long ordinal, MaterialSurfaceGraph graph, byte blend, bool present) =>
            new(new MaterialAsset(identity with { Ordinal=ordinal },revision,"fixture",[],[],[])
            { SurfaceGraph=graph, NativeRenderParameters=new(2,blend,0,0,0,scope) },
            present ? new Dictionary<int,RenderTexture> { [7]=tex } : new Dictionary<int,RenderTexture>());
        var solid = Material(3,opaque,0,false);
        var blended = Material(4,translucent,1,true);
        var cut = Material(5,cutout,0,true);
        var absent = Material(6,translucent,1,false);
        var unusedOpaqueAlpha = Material(7,translucent,0,false);
        var unsupportedOpaqueAlpha = Material(8,opaque with { Diagnostics = ["MaterialOpacityUnsupported"] },0,false);
        var unavailableCutout = Material(9,cutout,0,false);
        var verifiedOpaque = Material(10,opaque with { Diagnostics = ["MaterialOpacityUnsupported","MaterialAlphaCutoffUnsupported","MaterialCoverageDiscardAbsent"] },0,false);
        var unverifiedOpaque = Material(11,opaque with { Diagnostics = ["MaterialOpacityUnsupported","MaterialAlphaCutoffUnsupported"] },0,false);
        var verifiedButBlended = Material(12,opaque with { Diagnostics = ["MaterialOpacityUnsupported","MaterialAlphaCutoffUnsupported","MaterialCoverageDiscardAbsent"] },1,false);
        using var service = new AssetViewportService();
        service.SetGpuMaximum(512L*1024*1024);
        using (var lease = await Acquire(service,snapshot,solid,primitive,true,true))
            Check(!Suppressed(lease), "opaque placeholder stays visible");
        foreach (var source in new[] {blended,cut})
            using (var lease = await Acquire(service,snapshot,source,primitive,true,true))
                Check(Suppressed(lease) && !Unavailable(lease), "coverage-dependent placeholder is not falsely opaque");
        foreach (var source in new[] { unusedOpaqueAlpha, unsupportedOpaqueAlpha, verifiedOpaque })
        {
            using (var pending = await Acquire(service,snapshot,source,primitive,true,true))
                Check(!Suppressed(pending),"known opaque unused-alpha placeholder remains visible");
            using (var lease = await Acquire(service,snapshot,source,primitive,true))
                Check(!Suppressed(lease)&&!Unavailable(lease),"known opaque color pass survives unused unavailable alpha");
        }
        foreach (var source in new[] {unavailableCutout,unverifiedOpaque,verifiedButBlended})
            using (var lease = await Acquire(service,snapshot,source,primitive,true))
                Check(Suppressed(lease)&&Unavailable(lease),"unqualified or actually required coverage still suppresses surface");
        Check(MaterialGraphCompiler.Compile(translucent).HasOpacity &&
            MaterialGraphCompiler.Compile(translucent).TextureSlots.SequenceEqual(new[]{7}), "known coverage graph references actual opacity texture");
        var cutProgram = MaterialGraphCompiler.Compile(cutout);
        Check(cutProgram.HasAlphaCutoff && cutProgram.Body.Contains("clip(surfaceOpacity"), "known cutout shader applies coverage clip");
        using (var lease = await Acquire(service,snapshot,blended,primitive,true))
        {
            Check(!Suppressed(lease) && !Unavailable(lease) && (bool)Get(lease,"IsTransparent") && (bool)Get(lease,"SurfaceMapped"),
                "native alpha material compiles and binds actual opacity texture");
            var technique=service.EffectsManager[(string)Get(lease,"TechniqueName")];
            Check(technique![DefaultPassNames.DepthPrepass].IsNULL,"blended material has no opaque depth prepass");
        }
        using (var lease = await Acquire(service,snapshot,cut,primitive,true))
        {
            Check(!Suppressed(lease) && !Unavailable(lease) && !(bool)Get(lease,"IsTransparent") &&
                (bool)Get(lease,"SurfaceMapped"), "real cutout texture binds without alpha blend substitution");
            Check(!service.EffectsManager[(string)Get(lease,"TechniqueName")]![DefaultPassNames.DepthPrepass].IsNULL,
                "opaque cutout depth pass retains coverage shader");
        }
        using (var lease = await Acquire(service,snapshot,absent,primitive,true))
        {
            Check(Suppressed(lease) && Unavailable(lease), "missing coverage scene surface omitted, not abort or opaque");
            Check(((IReadOnlyList<string>)Get(lease,"Diagnostics")).Any(d=>d.Contains("slot 7")&&d.Contains("geometry retained")),
                "missing coverage identifies role and slot with explicit partial diagnostic");
        }
        try { using var invalid = await Acquire(service,snapshot,absent,primitive,false); throw new Exception("standalone missing accepted"); }
        catch (InvalidDataException error) when (error.Message.Contains("slot 7")) { Check(true,"strict standalone coverage refusal"); }
        // Same material identity, different verified source resident texture key: no stale missing reuse.
        using (var lease = await Acquire(service,snapshot,Material(6,translucent,1,true),primitive,true))
            Check(!Suppressed(lease) && !Unavailable(lease), "newly available coverage texture retries correctly");
        service.ReleaseShaderBytecodeCache();
        Check(budget.UsedBytes==0,"fixture CPU leases released");
        const string saturatedForward = """
            layout(location=0) out vec4 out_color0;
            layout(location=1) out vec4 out_color1;
            float saturate(float value) {return isnan(value)?0.0:clamp(value,0.0,1.0);}
            void ExportPixel(vec3 fColor,float fOpacity,vec2 fScreenCoord) {
                out_color0.rgb=fColor;out_color0.a=saturate(fOpacity);out_color1.r=0.0;
            }
            void main() {
                S_MATERIAL_ATTRIBUTES MaterialAttributes=ComputeHypershade();
                float fOpacity=saturate(MaterialAttributes.transparency);
                vec3 vfColor=LightingResult.fSpecularLighting+(LightingResult.fDiffuseLighting*fOpacity.xxx)+(MaterialAttributes.emissiveColor*fEmissiveIntensity);
                vfColor=(vfColor*vhFogColor.a)+(vhFogColor.rgb*fOpacity);
                ExportPixel(vfColor,fOpacity,gl_FragCoord.xy);
            }
            """;
        Check(ForwardedOpacity(saturatedForward)==(true,true),"exact native saturated forward alpha and auxiliary red flag qualified");
        bool Weighted(params string[] snippets)
        {
            var sources=snippets.Select((text,i)=>
            {
                var bytes=System.Text.Encoding.UTF8.GetBytes(text);
                return new StoredGlslSource(identity,revision,i,text,bytes,default,Convert.ToHexString(SHA256.HashData(bytes)),
                    "#version 450",new("fixture",0,bytes.Length),[],scope,scope,[],true);
            }).ToArray();
            return NativeMaterialReader.HasOpacityWeightedDiffuse(new(identity,revision,sources,[],[],[]),CancellationToken.None);
        }
        Check(Weighted(saturatedForward),"verified diffuse opacity weighting");
        Check(!Weighted(saturatedForward.Replace("fOpacity.xxx","vec3(1.0)")),"missing diffuse multiplier refused");
        Check(!Weighted(saturatedForward,saturatedForward),"duplicate forward passes refused");
        const string localShadow = "S_MATERIAL_ATTRIBUTES ComputeHypershade(){vec4 out_color0;MaterialAttributes.mayaNodeColor=out_color0;return MaterialAttributes;}";
        var dynamicFlag=saturatedForward.Replace("out vec4 out_color1","out float out_color1").Replace("out_color1.r=0.0;",
            "uint flags=int(texelFetch(sampler2D(g_rb2DPassTextures[8+glslHack].rHandle.xy),ivec2(fScreenCoord),0).r*255.0);out_color1.r=float(flags|16)*(1.0/255.0);");
        Check(ForwardedOpacity(dynamicFlag+localShadow)==(true,true),"native auxiliary pass flag read preserves framebuffer alpha");
        Check(Weighted(dynamicFlag+localShadow),"auxiliary flag pass keeps exact diffuse multiplier");
        Check(!ForwardedOpacity(dynamicFlag.Replace("flags|16","flags|8")).Qualified,"unknown auxiliary flag variant stays unqualified");
        Check(!ForwardedOpacity(dynamicFlag.Replace("out_color1.r=float","out_color0.a=float")).Qualified,"auxiliary flag cannot write primary alpha");
        Check(!ForwardedOpacity(dynamicFlag+"vec4 texelFetch(sampler2D s,ivec2 p,int lod){return vec4(0.0);}").Qualified,"foreign texelFetch helper refused");
        Check(ForwardedOpacity(saturatedForward+localShadow)==(true,true),"exact local hypershade shadow cannot alter framebuffer alpha");
        Check(!ForwardedOpacity(saturatedForward+localShadow.Replace("mayaNodeColor","transparency")).Qualified,"local shadow read into coverage not qualified");
        Check(!ForwardedOpacity(saturatedForward+localShadow.Replace("vec4 out_color0;","vec4 out_color0;out_color0.a=0.3;")).Qualified,"extra output mutation refuses qualification");
        foreach(var invalid in new[]{
            saturatedForward.Replace("clamp(value,0.0,1.0)","clamp(value,0.0,0.5)"),
            saturatedForward.Replace("out_color1.r=0.0","out_color1.a=fOpacity"),
            saturatedForward.Replace("out_color0.a=saturate(fOpacity)","out_color0.a=1.0"),
            saturatedForward.Replace("ExportPixel(vfColor,fOpacity","fOpacity=0.0;ExportPixel(vfColor,fOpacity"),
            saturatedForward.Replace("float fOpacity=saturate","MaterialAttributes.transparency=1.0;float fOpacity=saturate"),
            saturatedForward.Replace("vec3 vfColor=","UnknownBorrow(fOpacity);vec3 vfColor="),
            saturatedForward+"void ExportPixel(vec3 color,float alpha,vec2 coord){out_color0.a=alpha;}"
        }) Check(!ForwardedOpacity(invalid).Qualified,"modified native coverage path remains unsupported");
        Console.WriteLine($"SYNTHETIC checks={count}");
        if(args.Length==3&&args[0] is "--catalog-evidence" or "--authored-path"){await Actual(args[1],args[2],service,[64905],true,args[0]=="--authored-path");return;}
        if(args.Length>=2)
        {
            long[]? requested=null;
            if(args.Length>2)
            {
                if(args.Length>12||args.Skip(2).Any(a=>!long.TryParse(a,out var n)||n<0))
                    throw new ArgumentException("Supply 1-10 distinct nonnegative scene ordinals.");
                requested=args.Skip(2).Select(long.Parse).ToArray();
                if(requested.Distinct().Count()!=requested.Length)throw new ArgumentException("Duplicate scene ordinal.");
            }
            await Actual(args[0], args[1], service,requested);
        }
    }
    static async Task Actual(string path,string scratch,AssetViewportService service,long[]? requested,bool catalogEvidenceOnly=false,bool authoredPath=false)
    {
        SQLitePCL.Batteries_V2.Init();
        bool sweep=requested is not null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(sweep?8:3));
        using var io=sweep?new SweepIoBudget(timeout,16UL*1024*1024*1024):null;
        if(sweep)Console.WriteLine("SWEEP limits: max 10 scenes, 8 minutes total, 120 seconds per scene, 2GiB shared CPU budget, 512MiB GPU budget, 64px textures, 256MiB metadata cache, 16GiB process transfer I/O; no prepared scene cache.");
        var token=timeout.Token;
        var archive=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
        if(archive.IndexContentId!="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4")throw new Exception("Unexpected archive");
        var budget=new AssetMemoryBudget(2L*1024*1024*1024);
        if(!sweep)using(var source=await NativeContainerLease.OpenMetadataAsync(archive,new(archive.IndexContentId,124576),budget,token,allowLargeData:true))
        {
            var frame=source.Directory.Objects.Single(f=>f.NativeType==2217&&f.NativeId==239);
            using var reservation=budget.Reserve(4L*1024*1024,"procedural metadata fixture");
            var result=new NativeProceduralTextureReader().Read(frame,source.Revision,source.PhysicalExtents,token:token);
            if(result.Value is { } value)
                Console.WriteLine($"PROCTEX {value.Identity.Key} output={value.OutputModeWord:X8} sampler={value.SamplerWord:X8} typed={value.TypedReference.NativeTypeWord}:{value.TypedReference.NativeIdWord} refs={string.Join(',',value.TextureReferences.Select(r=>$"{r.NativeTypeWord}:{r.NativeIdWord}"))} powerlen={value.PowerController.PayloadLengthWord} powerword={value.PowerController.RawValueWord:X8} speedlen={value.SpeedController.PayloadLengthWord} speedword={value.SpeedController.RawValueWord:X8}");
            else Console.WriteLine($"PROCTEX refusal {string.Join(',',result.Diagnostics)}");
        }
        if(!sweep&&Environment.GetEnvironmentVariable("DEVIANT_COVERAGE_METADATA_ONLY")=="1")
        {
            foreach(var problem in new (long ordinal,uint id)[]{(112446,75294),(124576,89905),(24321,75865),(106539,60503),(24913,43513),(15014,71714),(15014,76405),(15014,63918),(13161,48746),(13161,48760),(13481,90380),(13481,48678),(13481,90381),(13481,90382),(112829,69058),(15497,75746),(15497,75748),(15497,86983),(15497,86984),(15741,76883)})
            {
                using var source=await NativeContainerLease.OpenMetadataAsync(archive,new(archive.IndexContentId,problem.ordinal),budget,token,allowLargeData:true);
                var frame=source.Directory.Objects.Single(f=>f.NativeType==2133&&f.NativeId==problem.id);
                using var package=await NativeGpuReader.ReadAsync(source,frame.Identity,token);
                var scan=StoredGlslReader.Scan(package.Decoded,token);
                foreach(var glsl in scan.Sources)
                {
                    var text=glsl.Text!;
                    var proof=ForwardedOpacity(text);
                    Console.WriteLine($"COVERAGE {problem.ordinal}/{problem.id} region={glsl.RegionOrdinal} proof={proof} bytes={glsl.Utf8Bytes.Length} sha={glsl.Sha256}");
                }
            }
            return;
        }
        if(!sweep&&Environment.GetEnvironmentVariable("DEVIANT_SCENE_METADATA_ONLY")=="1")
        foreach(var sample in new (long ordinal,uint id)[]{(15341,54843),(112446,75287),(124576,72480),(64909,85289),(124576,89905)})
        {
            using var source=await NativeContainerLease.OpenMetadataAsync(archive,new(archive.IndexContentId,sample.ordinal),budget,token,allowLargeData:true);
            var frame=source.Directory.Objects.Single(f=>f.NativeType==2133&&f.NativeId==sample.id);
            using var package=await NativeGpuReader.ReadAsync(source,frame.Identity,token);
            var scan=StoredGlslReader.Scan(package.Decoded,token);
            foreach(var glsl in scan.Sources)
            {
                var lines=glsl.Text!.Split('\n'); var matches=lines.Where(l=>l.Contains("discard")||l.Contains("alphaTestValue =")||l.Contains("alphaTestValue=")||l.Contains("transparency =")).Take(12).Select(l=>l.Trim());
                Console.WriteLine($"SOURCE {sample.ordinal}/{sample.id} region={glsl.RegionOrdinal} bytes={glsl.Utf8Bytes.Length}: {string.Join(" | ",matches)}");
            }
        }
        using var cache=new CacheManager(Path.Combine(scratch,"settings"),new CacheSettings(Path.Combine(scratch,"cache"),256L*1024*1024));
        var aliases=new AliasStore(Path.Combine(scratch,"library"));
        await using var shared=new CatalogReferenceProvider(archive,budget);
        await using var catalogs=new TextureCatalogSession(archive,new(archive.IndexContentId,archive.PhysicalSourceStamp),referenceProvider:shared);
        using var pause=catalogs.PauseBackgroundDiscovery();
        await using var textures=new NativeTextureSession(catalogs);
        await using var scenes=await SceneCatalogSession.OpenAsync(archive,cache,aliases,token:token);
        var models=new NativeModelSession(textures,budget);
        await using var renderer=new SceneRenderSession(archive,models,budget,null);
        foreach(long ordinal in requested??new long[]{124463,64905})
        {
            if(token.IsCancellationRequested)break;
            using var sceneTimeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            if(sweep)sceneTimeout.CancelAfter(TimeSpan.FromSeconds(120));
            var sceneToken=sceneTimeout.Token;
            var watch=System.Diagnostics.Stopwatch.StartNew();
            var before=budget.UsedBytes;var readBefore=io?.Transferred??0;var phase="section";
            try
            {
            var section=await scenes.LoadAsync(new(archive.IndexContentId,ordinal),sceneToken);
            var branch=section.Result.Value!.CatalogInstances.First();
            Console.WriteLine($"SCENE {ordinal} {section.Descriptor.Label} {branch.CatalogName}");
            using var authoredFixture=authoredPath?await AuthoredPathChecks.PrepareAsync(archive,budget,section,sceneToken,Check):null;
            phase="geometry";
            var renderRequest=new SceneRenderRequest(section,branch.Identity,new GeometryBounds(new(-1),new(1)),
                !catalogEvidenceOnly&&(sweep||ordinal==124463)?SceneRenderScope.Scene:SceneRenderScope.Branch)
                {AllowLargeData=true,MaximumPreviewDimension=64,AuthoredCaptureManifest=authoredFixture?.Manifest};
            if(authoredFixture is not null)
            {
                var key=typeof(SceneRenderSession).GetMethod("CreatePreparedKey",BindingFlags.Static|BindingFlags.NonPublic)!;
                Check(Equals(key.Invoke(null,[renderRequest,section.Result.Revision]),
                    key.Invoke(null,[renderRequest with{AuthoredCaptureManifest=null},section.Result.Revision])),
                    "targeted preference does not change prepared scene cache key");
            }
            using var rendered=await renderer.LoadAsync(renderRequest,token:sceneToken);
            Console.WriteLine($"SCENE {ordinal} meshes={rendered.Meshes.Count} occurrences={rendered.Occurrences.Count} materials={rendered.Materials.Count} issues={rendered.Issues.Count}");
            if(catalogEvidenceOnly)
            {
                await renderer.VerifyResidentAsync(rendered,sceneToken);
                var evidence=rendered.CatalogOccurrenceEvidence??throw new Exception("Missing settled fresh occurrence evidence");
                Check(evidence.SceneOwner==section.Result.Value.SourceContainer&&evidence.Revision==rendered.Revision&&!evidence.ScopeComplete,"actual settled exact branch scope");
                Check(evidence.Candidates.Count>0&&evidence.Candidates.All(r=>r.InstancePath[0]==branch.Identity&&rendered.SourceExtents.Contains(r.CatalogTableExtent)),"actual catalog receipts are backed by verified resident source extents");
                foreach(var row in evidence.Candidates)
                {
                    var parent=row.InstancePath.Count==1?null:evidence.Candidates.Single(r=>r.InstancePath.SequenceEqual(row.InstancePath.Take(row.InstancePath.Count-1)));
                    Check(row.ContainerWorld is {} local&&SceneCatalogOccurrenceLedger.TryCompose(local,parent?.World??Matrix4x4.Identity,out var composed)&&composed==row.World,"actual independently retained container-world composed receipt");
                    Console.WriteLine($"OCCURRENCE depth={row.InstancePath.Count} catalog={row.CatalogId}:{row.Catalog.Ordinal} companion={row.Companion.Ordinal} node={row.Node.Key} world={row.World.Translation} instance={string.Join(">",row.InstancePath.Select(p=>p.Key))}");
                }
                var actualRoot=evidence.Candidates.Single(r=>r.InstancePath.Count==1&&r.CatalogId==2666&&r.Catalog.Ordinal==64906&&r.Companion.Ordinal==64907&&r.Node.MemberPath=="dc-object/0/2002/394759");
                var actualChild=evidence.Candidates.Single(r=>r.InstancePath.Count==2&&r.CatalogId==2664&&r.Catalog.Ordinal==64908&&r.Companion.Ordinal==64909&&r.Node.MemberPath=="dc-object/2/2002/394757");
                Check(actualChild.InstancePath[0]==actualRoot.InstancePath[0]&&actualChild.InstancePath[1].MemberPath=="dc-object/4/2207/34332"&&actualChild.InstancePath[1].Ordinal==actualRoot.Companion.Ordinal&&actualChild.Node.Ordinal==actualRoot.Companion.Ordinal,"actual exact nested ENTCATLG catalog and NODE witness, not inferred from mesh or names");
                Check(rendered.Occurrences.Count==435&&rendered.Meshes.Count==435&&rendered.Materials.Count==24,"actual existing healthy branch renderer output unchanged");
                if(authoredFixture is not null)await AuthoredPathChecks.RunAsync(archive,budget,evidence,section,rendered,authoredFixture,sceneToken,Check);
                var linkedContext=new SceneLinkedCutsceneContext(evidence.SceneOwner,evidence.Revision,section.Descriptor.Label);
                var inspected=linkedContext.WithResident(archive,rendered);
                if(authoredFixture is null)
    Check(inspected.InspectedCatalogPlacements==2&&!inspected.FullCatalogScope&&inspected.DisplayText.Contains("Fun Fair Cyclo. Actor placement unverified. 2 stored catalog placements inspected in the loaded view."),"actual settled resident adds only friendly typed catalog count; actor placement remains unverified");
                else Check(evidence.TargetedOnly&&inspected.InspectedCatalogPlacements is null&&!inspected.FullCatalogScope,
                    "targeted subset never claims generic catalog count or full scene scope");
                Check(inspected.WithResident(archive,null).InspectedCatalogPlacements is null&&inspected.WithResident(archive with{PhysicalSourceStamp="stale"},rendered).InspectedCatalogPlacements is null,"missing resident and foreign revision discard optional placement count");
                Console.WriteLine($"OCCURRENCE RESULT count={evidence.Candidates.Count} nested={evidence.Candidates.Count(r=>r.InstancePath.Count>1)} unresolved={evidence.Unresolved} capped={evidence.Capped}; scene geometry={rendered.Occurrences.Count}");
                if(authoredFixture is not null&&Environment.GetEnvironmentVariable("DEVIANT_PREPARED_WITNESS")=="1")
                {
                    // Prepare through the ordinary cache writer, then retire the cold snapshot.
                    // The warm render request has identical geometry key and no metadata read fallback.
                    var witnessCachePath=Path.Combine(scratch,"witness-cache");
                    Check(!Directory.Exists(witnessCachePath)||!Directory.EnumerateFiles(witnessCachePath,"*.scene",SearchOption.AllDirectories).Any(),"actual warm witness fixture uses an empty prepared cache");
                    using var witnessCache=new CacheManager(Path.Combine(scratch,"witness-settings"),
                        new CacheSettings(Path.Combine(scratch,"witness-cache"),256L*1024*1024));
                    await using var warmRenderer=new SceneRenderSession(archive,models,budget,witnessCache);
                    var key=(string)typeof(SceneRenderSession).GetMethod("CreatePreparedKey",Flags)!.Invoke(null,[renderRequest,rendered.Revision])!;
                    var beforeWitness=SceneStoredTargetPresentation.Create(authoredFixture.Link,section,archive,rendered);
                    var expectedMesh=rendered.Meshes.Count;var expectedOcc=rendered.Occurrences.Count;var expectedMaterials=rendered.Materials.Count;
                    var expectedSource=rendered.SourceExtents.ToArray();
                    await (Task)typeof(SceneRenderSession).GetMethod("StorePreparedSceneAsync",Flags)!.Invoke(warmRenderer,[key,rendered,sceneToken])!;
                    rendered.Dispose();
                    long retiredBudget=budget.UsedBytes;
                    var metrics=new PreparedWitnessMetrics();
                    using var subscription=AssetLoadDiagnostics.Listener.Subscribe(metrics);
                    using(var warm=await warmRenderer.LoadAsync(renderRequest,token:sceneToken))
                    {
                        Check(metrics.Hits==1&&metrics.Misses==0&&metrics.ArchiveDecodeReads==0,"actual prepared scene cache hit without geometry source decode");
                        Check(warm.Meshes.Count==expectedMesh&&warm.Occurrences.Count==expectedOcc&&warm.Materials.Count==expectedMaterials&&
                            warm.SourceExtents.SequenceEqual(expectedSource),"actual cache geometry materials and verified source inventory unchanged");
                        var after=SceneStoredTargetPresentation.Create(authoredFixture.Link,section,archive,warm);
                        Check(after==beforeWitness&&after.Text.Contains("(0, 0, 75)")&&warm.CatalogOccurrenceEvidence is {TargetedOnly:true,ScopeComplete:false,ManifestPartial:false},
                            "actual retired and reopened cache preserves exact stored script target and subset flags");
                        var exact=SceneAuthoredPathProjection.Project(authoredFixture.Group,authoredFixture.Link.Declaration!.Guid,
                            authoredFixture.Root,warm.CatalogOccurrenceEvidence!,sceneToken);
                        Check(exact.Receipt is {} receipt&&receipt.Terminal.Ordinal==64909&&receipt.Terminal.MemberPath=="dc-object/334/2064/12095"&&
                            receipt.StoredWorld.Translation==new Vector3(0,0,75),"actual warm witness terminal identity and stored transform unchanged");
                        Console.WriteLine($"PREPARED WITNESS hit={metrics.Hits}; decode={metrics.ArchiveDecodeReads}; verification bytes={metrics.VerificationBytes}; witness bytes={budget.CategoryUsage.GetValueOrDefault("prepared scene authored witness")}");
                    }
                    Check(budget.CategoryUsage.GetValueOrDefault("prepared scene authored witness")==0&&budget.UsedBytes==retiredBudget,
                        "actual warm snapshot releases witness and geometry budget");
                }
                continue;
            }
            if(sweep)
            {
                Console.WriteLine($"SWEEP GEOMETRY {ordinal} skipped={rendered.HasSkippedGeometry} included={rendered.Coverage.IncludedOccurrences} parts={rendered.Coverage.RenderedParts} issues={string.Join(',',rendered.Issues.GroupBy(i=>i.Code).Select(g=>$"{g.Key}:{g.Count()}"))}");
                foreach(var issue in rendered.Issues.Where(i=>i.SkippedGeometryKey is not null).Take(8))
                    Console.WriteLine($"SWEEP SKIPPED {ordinal} {issue.Identity.Key} {issue.Code} {issue.Message}");
                phase="retention";await renderer.VerifyResidentAsync(rendered,sceneToken);
                Console.WriteLine($"SWEEP RESIDENT {ordinal} verified");
            }
            phase="materials";
            int unavailable=0, known=0, opaque=0;
            var omittedIds = new HashSet<ResourceIdentity>();
            var seen = new HashSet<ResourceIdentity>();
            foreach(var grouped in rendered.Materials.Values.Where(m=>m.Asset.NativeRenderParameters?.BlendSelector==0&&m.Asset.SurfaceGraph?.Diagnostics.Contains("MaterialOpacityUnsupported")==true).GroupBy(m=>m.Asset.SurfaceGraph!.AlphaCutoff is { } c ? $"{c.Operation}:{c.ValueType}:{string.Join(',',c.Constants??[])}:{string.Join(',',m.Asset.SurfaceGraph.Diagnostics)}" : $"null:{string.Join(',',m.Asset.SurfaceGraph!.Diagnostics)}"))
                Console.WriteLine($"OPAQUE-CUTOFF {grouped.Count()} {grouped.Key}");
            if(!sweep&&Environment.GetEnvironmentVariable("DEVIANT_SCENE_METADATA_ONLY")=="1") continue;
            foreach(var mesh in rendered.Meshes.Values)
            foreach(var primitive in mesh.Geometry.Primitives)
            {
                if(mesh.MaterialsByPrimitive?.TryGetValue(primitive.Key,out var id)!=true || id is null || !rendered.Materials.TryGetValue(id,out var mat) || !seen.Add(id))continue;
                var graph=mat.Asset.SurfaceGraph;
                bool coverage=graph?.Opacity is not null||graph?.AlphaCutoff is not null||graph?.Diagnostics.Any(d=>d is "MaterialOpacityUnsupported" or "MaterialAlphaCutoffUnsupported" or "MaterialRefractionCoverageUnavailable")==true;
                if(!coverage){opaque++;continue;}
                using var lease=await Acquire(service,rendered,mat,primitive,true,token:sceneToken);
                if(Unavailable(lease))
                {
                    unavailable++; omittedIds.Add(id);
                    if(!Suppressed(lease)) throw new Exception("Opaque invalid material");
                    if(!sweep||unavailable<=20)Console.WriteLine($"PARTIAL {id.Key} slots={string.Join(',',mat.TexturesBySlot.Keys)} expected={string.Join(',',graph!.TextureSlots)} blend={mat.Asset.NativeRenderParameters?.BlendSelector} diagnostics={string.Join('|',(IReadOnlyList<string>)Get(lease,"Diagnostics"))}");
                    foreach(var issue in rendered.Issues.Where(x=>x.Identity==id).Take(sweep?2:int.MaxValue)) if(!sweep||unavailable<=20)Console.WriteLine($"SOURCE ISSUE {issue.Identity.Key} {issue.Code} {issue.Message}");
                    foreach(var slot in graph!.TextureSlots.Where(s=>!mat.TexturesBySlot.ContainsKey(s)&&s>=0&&s<mat.Asset.References.Count).Take(sweep?8:int.MaxValue)) if(!sweep||unavailable<=20)Console.WriteLine($"MISSING SLOT {slot} {mat.Asset.References[slot]}");
                }
                else known++;
            }
            int affectedOccurrences = rendered.Occurrences.Count(row =>
                rendered.Meshes[row.GeometryKey].MaterialsByPrimitive?.Values.Any(omittedIds.Contains)==true);
            int fullyOmittedOccurrences = rendered.Occurrences.Count(row =>
                rendered.Meshes[row.GeometryKey].MaterialsByPrimitive is { Count: > 0 } bindings &&
                rendered.Meshes[row.GeometryKey].Geometry.Primitives.All(primitive =>
                    bindings.TryGetValue(primitive.Key,out var materialId)&&omittedIds.Contains(materialId)));
            Console.WriteLine($"SCENE {ordinal} coverage-known={known} coverage-omitted={unavailable} other={opaque} affected-occurrences={affectedOccurrences} fully-omitted-occurrences={fullyOmittedOccurrences} retained-occurrences={rendered.Occurrences.Count} peak={budget.PeakBytes}");
            foreach(var issue in rendered.Issues.Where(x=>x.Code.Contains("Texture")||x.Identity.MemberPath?.Contains("/2217/")==true).Take(sweep?12:int.MaxValue))
                Console.WriteLine($"SOURCE TEXTURE ISSUE {issue.Identity.Key} {issue.Code} {issue.Message}");
            Check(rendered.Meshes.Count>0&&rendered.Occurrences.Count>0,"actual scene retains geometry "+ordinal);
            if(!sweep&&ordinal==124463) Check(unavailable>0 && unavailable<known,"actual failing section has scoped unavailable coverage while valid materials remain");
            if(!sweep&&ordinal==64905) Check(unavailable==0,"healthy scene no coverage-dependent omissions");
            if(sweep)Console.WriteLine($"SWEEP RESULT {ordinal} status={(rendered.HasSkippedGeometry||unavailable>0?"partial":"complete")} phase=materials");
            }
            catch(Exception error) when(sweep&&!catalogEvidenceOnly)
            {
                var code=error is ArchiveException archiveError?archiveError.Code:error.GetType().Name;
                Console.WriteLine($"SWEEP RESULT {ordinal} status={(error is OperationCanceledException?"bounded-stop":"failed")} phase={phase} code={code} message={error.Message}");
                if(error.Data["MemoryAdmission"] is {} admission)Console.WriteLine($"SWEEP MEMORY {ordinal} {System.Text.Json.JsonSerializer.Serialize(admission)}");
            }
            finally
            {
                if(sweep)
                {
                    service.ReleaseShaderBytecodeCache();
                    Console.WriteLine($"SWEEP DRAIN {ordinal} seconds={watch.Elapsed.TotalSeconds:F2} asset-before={before} asset-after={budget.UsedBytes} peak={budget.PeakBytes} process-transfer={(io?.Transferred??0)-readBefore}");
                }
            }
        }
        if(sweep)Console.WriteLine($"SWEEP END cancelled={token.IsCancellationRequested} transfer={io?.Transferred??0} io-cap={io?.ReachedLimit??false}");
    }
    // Only our diagnostic process is queried; no target-process access.
    private sealed class PreparedWitnessMetrics:IObserver<KeyValuePair<string,object?>>
    {
        public int Hits,Misses,ArchiveDecodeReads;
        public long VerificationBytes;
        public void OnNext(KeyValuePair<string,object?> item)
        {
            if(item.Value is not AssetLoadMeasurement m)return;
            if(m.Stage=="PreparedScene"&&m.CacheHit==true)Interlocked.Increment(ref Hits);
            if(m.Stage=="PreparedScene"&&m.CacheHit==false)Interlocked.Increment(ref Misses);
            if(m.Stage is "ArchiveRead" or "CatalogRead")Interlocked.Increment(ref ArchiveDecodeReads);
            if(m.Stage=="VerificationRead")Interlocked.Add(ref VerificationBytes,m.RequestedBytes);
        }
        public void OnError(Exception error){}
        public void OnCompleted(){}
    }
    private sealed class SweepIoBudget:IDisposable
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct Counters{public ulong ReadOps,WriteOps,OtherOps,ReadBytes,WriteBytes,OtherBytes;}
        [System.Runtime.InteropServices.DllImport("kernel32.dll",SetLastError=true)]
        [return:System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool GetProcessIoCounters(IntPtr process,out Counters counters);
        private readonly System.Diagnostics.Process process=System.Diagnostics.Process.GetCurrentProcess();
        private readonly System.Threading.Timer timer;
        private readonly ulong baseline,limit;
        private long transferred;private int reached;
        public ulong Transferred=>(ulong)Interlocked.Read(ref transferred);
        public bool ReachedLimit=>Volatile.Read(ref reached)!=0;
        private ulong Read(){if(!GetProcessIoCounters(process.Handle,out var value))throw new System.ComponentModel.Win32Exception();return checked(value.ReadBytes+value.WriteBytes);}
        public SweepIoBudget(CancellationTokenSource cancellation,ulong limit)
        {
            this.limit=limit;baseline=Read();
            timer=new System.Threading.Timer(_=>
            {
                try
                {
                    var current=Read();if(current<baseline)throw new InvalidDataException("I/O counter reset.");
                    var bytes=current-baseline;Interlocked.Exchange(ref transferred,checked((long)bytes));
                    if(bytes>=this.limit){Interlocked.Exchange(ref reached,1);cancellation.Cancel();}
                }
                catch{Interlocked.Exchange(ref reached,1);try{cancellation.Cancel();}catch(ObjectDisposedException){}}
            },null,0,250);
        }
        public void Dispose(){timer.Dispose();process.Dispose();}
    }
}

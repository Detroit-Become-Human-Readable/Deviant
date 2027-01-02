using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;

internal static class CinematicMaterialChecks
{
    private static void Need(bool ok,string reason){if(!ok)throw new InvalidDataException(reason);}
    private static readonly MethodInfo Inspect=typeof(CinematicMaterialBindings).GetMethod("Inspect",
        BindingFlags.NonPublic|BindingFlags.Static)!;

    internal static void Synthetic()
    {
        var rev=new SourceRevision("source","fixture");
        var mesh=new ResourceIdentity("source",2,"dc-object/0/2130/7");
        var shader=mesh with{MemberPath="dc-object/1/2133/8"};
        var reference=new ResourceReference(IdentifierNamespace.Native,"8",mesh,2133);
        var part=new MeshPrimitive("part",PrimitiveTopology.Triangles,[Vector3.Zero,Vector3.UnitX,Vector3.UnitY],
            [0u,1u,2u],IndexElementFormat.UInt32,[new("sub",0,3,[reference])]);
        var color=new MaterialExpression(MaterialExpressionOperation.Constant,MaterialValueType.Vector3,[],[.2f,.3f,.4f]);
        var alpha=new MaterialExpression(MaterialExpressionOperation.Constant,MaterialValueType.Scalar,[],[.5f]);
        var graph=new MaterialSurfaceGraph(color,null,null,[],[],[]);
        var state=new NativeMaterialRenderParameters(1,0,0,0,0,new(shader,12,35));
        var source=new MaterialAsset(shader,rev,"surface-expression",[],[],[]){SurfaceGraph=graph,NativeRenderParameters=state};
        var material=new RenderMaterial(source,new Dictionary<int,RenderTexture>());
        CinematicSurface Test(MeshPrimitive p,RenderMaterial? m)=>(CinematicSurface)Inspect.Invoke(null,
            [rev,new ResourceIdentity("source",1),p,mesh,0,0,null,shader,m,CancellationToken.None])!;
        CinematicSurface Graph(MaterialSurfaceGraph g,uint blend=0)=>Test(part,material with{
            Asset=source with{SurfaceGraph=g,NativeRenderParameters=state with{StoredBlendSelector=blend}}});
        Need(Test(part,material).Coverage==CinematicCoverage.Opaque,"opaque");
        Need(Graph(graph with{Opacity=alpha},1).Coverage==CinematicCoverage.Blended,"blend");
        Need(Graph(graph with{Opacity=alpha},3).Coverage==CinematicCoverage.Unavailable,"lit additive overlay became opaque lighting");
        Need(Graph(graph with{Opacity=alpha},6).Coverage==CinematicCoverage.Unavailable,"unverified premultiplied lighting");
        Need(Test(part,material with{Asset=source with{SurfaceGraph=graph with{Opacity=alpha},
            NativeRenderParameters=state with{StoredBlendSelector=6,ProgramMode=10}}}).Coverage==CinematicCoverage.Unavailable,
            "mode alone cannot prove a diffuse multiplier");
        Need(Graph(graph with{Opacity=alpha,AlphaCutoff=alpha}).Coverage==CinematicCoverage.Cutout,"cutout");
        Need(Graph(graph with{Opacity=alpha,AlphaCutoff=alpha},1).Coverage==CinematicCoverage.BlendedCutout,"blend and cutout");
        Need(Graph(graph with{Diagnostics=["MaterialAlphaCutoffUnsupported","MaterialCoverageDiscardAbsent"]}).Coverage==CinematicCoverage.Opaque,"known discard absence");
        foreach(var invalid in new[]{
            Test(part,null),Test(part with{Submeshes=[]},material),
            Test(part with{Submeshes=[new("ambiguous",0,3,[reference,reference])]},material),
            Test(part,material with{Asset=source with{NativeRenderParameters=null}}),
            Graph(graph,1),Graph(graph,8),Graph(graph with{BaseColor=null}),
            Graph(graph with{TextureSlots=[0]}),Graph(graph with{AlphaCutoff=alpha}),
            Graph(graph with{Diagnostics=["MaterialAlphaCutoffUnsupported"]}),
            Graph(graph with{Diagnostics=["MaterialRefractionCoverageUnavailable"]}),
            Graph(graph with{Opacity=alpha,Diagnostics=["MaterialOpacityUnsupported"]},1),
            Graph(graph with{Opacity=alpha,Diagnostics=["MaterialOpacitySourcesDisagree"]},1),
            Graph(graph with{Diagnostics=["MaterialAlphaCutoffWidthUnsupported"]})})
            Need(invalid.Coverage==CinematicCoverage.Unavailable&&invalid.Material==null&&invalid.Refusal!=null,"unproved surface admitted");
        try{Test(part,material with{Asset=source with{Revision=new("source","foreign")}});throw new Exception("stale source");}
        catch(TargetInvocationException e)when(e.InnerException is InvalidDataException){}
        Console.WriteLine("PASS exact shader, four coverage modes, discard proof, missing/ambiguous and stale refusals");
    }

    public static async Task Run(string input)
    {
        Synthetic();
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(240));var token=deadline.Token;
        var budget=new AssetMemoryBudget(768L<<20);
        var path=ArchiveReader.ResolveIndex(input);
        using var idx=SourceIdentity.OpenPinned(path);using var dep=SourceIdentity.OpenPinned(Path.ChangeExtension(path,".dep"));
        Need(RandomAccess.GetLength(idx)==10465049&&RandomAccess.GetLength(dep)==26030856,"index sizes");
        var watch=Stopwatch.StartNew();
        long charged=2*10465049L+(128L<<20);
        using var limit=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,bytes)=>
        {
            token.ThrowIfCancellationRequested();
            if(bytes<=0||Interlocked.Add(ref charged,bytes)>(1536L<<20))throw new InvalidOperationException("fixture read cap");
        });
        try
        {
            var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
            Need(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"&&source.ReliableVolumeStamps,"revision");
            using var index=await MovieCinematicBulkIndex.ReadAsync(source,budget,token:token);
            using var registry=await CinematicRegistryRoleIndex.ReadAsync(source,index,budget,token);
            using var compatibility=await CinematicRigCompatibilityIndex.ReadAsync(source,index,registry,budget,token);
            Need(index.CompleteCandidateScope&&!registry.AuthoredPathsPartial,"metadata scope");
            Console.WriteLine($"BASE {charged} bytes");
            foreach(var (ordinal,list) in new[]{(304568,427),(292428,732),(114000,341),(240469,435)})
            {
                var entry=index.Cutscenes.Single(e=>e.Script.Ordinal==ordinal&&e.ListStart==list);
                long before=budget.UsedBytes;
                await using(var refs=new CatalogReferenceProvider(source,budget))
                await using(var catalog=new TextureCatalogSession(source,entry.Revision,referenceProvider:refs))
                using(var pause=catalog.PauseBackgroundDiscovery())
                await using(var texture=new NativeTextureSession(catalog))
                {
                    var models=new NativeModelSession(texture,budget);
                    if(ordinal is 304568 or 292428)
                    {
                        using var session=await CinematicActorSceneSession.OpenAsync(source,index,registry,compatibility,entry,refs,models,budget,token);
                        var plan=session.Plan;
                        using var first=session.SampleAt(plan.Start,token);
                        using var actor=session.BorrowActorMaterials(token);
                        long retained=budget.UsedBytes;
                        using(var pressure=budget.Reserve(budget.MaximumBytes-retained-32768,"controlled material pressure"))
                        {
                            try{using var bad=session.BorrowActorMaterials(token);throw new Exception("ignored material budget");}
                            catch(ArchiveException ex)when(ex.Code=="AssetMemoryLimit"){}
                        }
                        Need(budget.UsedBytes==retained,"failed material admission leaked");
                        long read=charged;
                        try{using var bad=await session.OpenObjectMaterialsAsync(models,new CancellationToken(true));throw new Exception("ignored cancellation");}
                        catch(OperationCanceledException){}
                        Need(read==charged,"read on cancellation");
                        using var obj=await session.OpenObjectMaterialsAsync(models,token);
                        Console.WriteLine($"PREP {ordinal} extra={charged-read}");
                        using var noReads=Guard();
                        Check(ordinal,"actor",actor,first.ActorPose.Primitives.Values,token);
                        Check(ordinal,"scene",obj,session.SceneGeometry.Primitives,token);
                        Need(obj.Occurrence==session.Occurrence,"foreign scene occurrence");
                        foreach(var t in new[]{plan.Start+(plan.End-plan.Start)*.53,Math.BitDecrement(plan.End),plan.Start})
                        {
                            using var pose=session.SampleAt(t,token);
                            Same(actor,first.ActorPose,pose.ActorPose);
                            Need(pose.ObjectTransforms.Count==obj.TotalParts,"object part count");
                            if(t==plan.Start)Need(pose.ObjectTransforms.All(p=>first.ObjectTransforms[p.Key]==p.Value),"object reverse");
                            actor.EnsureCurrent();obj.EnsureCurrent();
                        }
                        obj.Dispose();
                        try{obj.ForPrimitive(session.SceneGeometry.Primitives[0]);throw new Exception("disposed binding");}
                        catch(ObjectDisposedException){}
                        using var restored=session.SampleAt(plan.Start,token);
                        Need(restored.ObjectTransforms.All(k=>first.ObjectTransforms[k.Key]==k.Value),"geometry unavailable after material disposal");
                    }
                    else
                    {
                        using var group=await CinematicMixedPreviewGroupSession.OpenAsync(source,index,registry,compatibility,entry,refs,models,budget,token);
                        using var first=group.SampleAt(1,token);
                        var layout=await group.GetStoredLayoutAsync(first,token);
                        using var objects=await group.OpenSceneObjectsAsync(token);
                        Need(objects.Actions.Count==2&&layout.UsesAbsoluteOwners,"missing mixed scene");
                        using var actor=group.BorrowActorMaterials(0,token);
                        using var second=first.SecondActor==null?null:group.BorrowActorMaterials(1,token);
                        Check(ordinal,"actor",actor,first.ActorPose.Primitives.Values,token);
                        if(second!=null)Check(ordinal,"second",second,first.SecondActor!.Pose.Primitives.Values,token);
                        foreach(var action in objects.Actions)
                        {
                            long read=charged;
                            using var obj=await objects.OpenObjectMaterialsAsync(models,action,token);
                            Console.WriteLine($"PREP {ordinal}@{action.Row.ActionStart} extra={charged-read}");
                            Need(ReferenceEquals(obj.Occurrence,action.Occurrence),"wrong object occurrence");
                            using var noReads=Guard();
                            Check(ordinal,"scene",obj,action.Geometry.Primitives,token);
                            var start=action.Clock.TimelineStart;
                            foreach(var t in new[]{start,start+action.Clock.Duration*.5,Math.BitDecrement(action.Clock.TimelineEnd),start})
                            {
                                using var frame=group.SampleAt(t,token);
                                var current=objects.Sample(frame,token).Single(p=>ReferenceEquals(p.Action,action));
                                Need(current.Matrices.Count==obj.TotalParts,"object parts");
                                Same(actor,first.ActorPose,frame.ActorPose);
                                if(second!=null)Same(second,first.SecondActor!.Pose,frame.SecondActor!.Pose);
                                obj.EnsureCurrent();
                            }
                        }
                    }
                }
                Need(budget.UsedBytes==before,"resource leak "+ordinal);
            }
        }
        finally
        {
            Console.WriteLine($"BUDGET reads={charged} peak={budget.PeakBytes} end={budget.UsedBytes} seconds={watch.Elapsed.TotalSeconds:F2}");
            Need(budget.UsedBytes==0,"budget leak");
        }
    }

    private static IDisposable Guard()=>AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>throw new Exception("read on seek"));
    private static void Same(CinematicMaterialBindings set,ModelAnimationFrame a,ModelAnimationFrame b)
    {
        set.EnsureCurrent();
        Need(a.Primitives.Count==set.TotalParts&&b.Primitives.Count==set.TotalParts,"actor part count");
        foreach(var (key,p) in a.Primitives)
            Need(ReferenceEquals(set.ForPrimitive(p),set.ForPrimitive(b.Primitives[key])),"material rebound on seek");
    }
    private static void Check(int ordinal,string role,CinematicMaterialBindings bindings,IEnumerable<MeshPrimitive> parts,CancellationToken token)
    {
        bindings.EnsureCurrent();
        var primitives=parts.ToArray();
        var surfaces=primitives.Select(bindings.ForPrimitive).ToArray();
        Need(primitives.Length==bindings.TotalParts&&bindings.PreparedParts>0,"empty bindings");
        int compiled=0;
        foreach(var pair in surfaces.Zip(primitives))
        {
            var x=pair.First;var part=pair.Second;
            if(x.Material==null){Need(x.Refusal!=null&&x.Coverage==CinematicCoverage.Unavailable,"unexplained omission");continue;}
            var asset=x.Material.Asset;
            Need(asset.Identity==x.Shader&&asset.Revision==bindings.Revision&&
                asset.Identity.Ordinal==x.Mesh.Ordinal&&asset.SurfaceGraph!=null,"source");
            var graph=asset.SurfaceGraph!;
            foreach(var (i,t) in x.Material.TexturesBySlot)
            {
                Need(t.Surface.Identity==t.NativeIdentity&&t.CatalogIdentity==bindings.Catalog&&
                    t.NativeIdentity.MemberPath!.EndsWith("/2137/"+asset.References[i].Id,StringComparison.Ordinal)&&
                    t.Surface.Revision==bindings.Revision&&t.SourceIdentity!=null,"texture provenance");
            }
            var inputs=new HashSet<MaterialInput>{MaterialInput.WorldPosition,MaterialInput.WorldNormal,
                MaterialInput.ViewDirection,MaterialInput.ViewNormal,MaterialInput.ViewDepth,MaterialInput.ViewSpaceEyeDirection,
                MaterialInput.WorldEyeDirection};
            for(int j=0;j<Math.Min(4,part.TextureCoordinates?.Count??0);j++)
                if(part.TextureCoordinates![j].Count==part.Positions.Count)inputs.Add(MaterialInput.Uv0+j);
            if(part.Colors?.Count==part.Positions.Count)inputs.Add(MaterialInput.VertexColor);
            if(part.Normals?.Count==part.Positions.Count&&part.Tangents?.Count==part.Positions.Count)
            {
                inputs.Add(MaterialInput.ViewTangent);inputs.Add(MaterialInput.ViewBinormal);
                if(asset.Bindings.Any(b=>b.Role==MaterialTextureRole.Normal&&inputs.Contains(MaterialInput.Uv0+b.TextureCoordinateSet)))
                {inputs.Add(MaterialInput.ViewShadingNormal);inputs.Add(MaterialInput.WorldShadingNormal);}
            }
            var samplers=graph.TextureSlots.GroupBy(i=>x.Material.TexturesBySlot[i].Sampling!.RawWord)
                .SelectMany((g,index)=>g.Select(slot=>(slot,index))).ToDictionary(p=>p.slot,p=>p.index);
            var emit=MaterialGraphCompiler.Compile(graph,inputs,token,samplers);
            Need(emit.HasBaseColor&&emit.HasOpacity==(graph.Opacity!=null)&&emit.HasAlphaCutoff==(graph.AlphaCutoff!=null)&&
                emit.TextureSlots.All(x.Material.TexturesBySlot.ContainsKey),"graph coverage emission");
            compiled++;
        }
        var count=surfaces.Where(x=>x.Material!=null).SelectMany(x=>x.Material!.TexturesBySlot.Values).Select(t=>t.NativeIdentity).Distinct().Count();
        Console.WriteLine($"PASS {ordinal} {role} cat={bindings.Catalog.Ordinal} prepared={compiled}/{surfaces.Length} color={bindings.ColorTextureParts} maps={count} "+
            string.Join(" ",surfaces.GroupBy(s=>s.Refusal??s.Coverage.ToString()).Select(g=>$"{g.Key}={g.Count()}")));
        if(role=="scene")Need(compiled==surfaces.Length&&bindings.ColorTextureParts>0,"scene material regression");
        int witness=Array.FindIndex(surfaces,x=>x.ColorTexture);
        Need(witness>=0,"no verified color texture");
        var hit=surfaces[witness];
        var source=hit.Material!;
        var slot=source.Asset.SurfaceGraph!.TextureSlots.First();
        var changed=source.TexturesBySlot.ToDictionary();
        CinematicSurface Recheck()=>(CinematicSurface)Inspect.Invoke(null,[bindings.Revision,bindings.Catalog,
            primitives[witness],hit.Mesh,hit.Group,hit.Part,hit.Entity,hit.Shader,source with{TexturesBySlot=changed},token])!;
        changed.Remove(slot);
        Need(Recheck().Material==null,"missing native texture accepted");
        changed[slot]=source.TexturesBySlot[slot] with{CatalogIdentity=bindings.Catalog with{Ordinal=-1}};
        try{Recheck();throw new Exception("foreign catalog accepted");}
        catch(TargetInvocationException e)when(e.InnerException is InvalidDataException){}
        Need(ReferenceEquals(hit,bindings.ForPrimitive(primitives[witness])),"test mutation reached original");
        try{bindings.ForPrimitive(primitives[0] with{Indices=primitives[0].Indices.ToArray()});throw new Exception("substituted primitive");}
        catch(InvalidDataException){}
    }
}

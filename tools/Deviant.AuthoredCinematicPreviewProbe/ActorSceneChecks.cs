using System.Numerics;
using System.Reflection;
using System.Diagnostics;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Browser.ActorSceneProof;
using Deviant.Core;
using Deviant.Formats.Scenes;

// Opt-in pinned retail exercise. No desktop, game process, cache writes or raw export.
internal static class ActorSceneChecks
{
    private static void Need(bool ok,string why)
    {
        if(!ok)throw new InvalidDataException(why);
    }

    public static async Task Run(string input)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var token=timeout.Token;
        string path=ArchiveReader.ResolveIndex(input);
        using var idx=SourceIdentity.OpenPinned(path);
        using var dep=SourceIdentity.OpenPinned(Path.ChangeExtension(path,".dep"));
        Need(RandomAccess.GetLength(idx)==10465049&&RandomAccess.GetLength(dep)==26030856,"index sizes");
        var budget=new AssetMemoryBudget(768L<<20);
        var watch=Stopwatch.StartNew();
        long charged=2*10465049L+(128L<<20);
        using var limit=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,bytes)=>
        {
            token.ThrowIfCancellationRequested();
            if(bytes<=0||Interlocked.Add(ref charged,bytes)>(1280L<<20))throw new InvalidOperationException("Read cap.");
        });
        try
        {
            var source=await new ArchiveReader().OpenAsync(path,cancellationToken:token);
            Need(source.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4"&&
                source.ReliableVolumeStamps,"revision");
            using var index=await MovieCinematicBulkIndex.ReadAsync(source,budget,token:token);
            using var registry=await CinematicRegistryRoleIndex.ReadAsync(source,index,budget,token);
            using var compatibility=await CinematicRigCompatibilityIndex.ReadAsync(source,index,registry,budget,token);
            Need(index.CompleteCandidateScope&&!registry.AuthoredPathsPartial,"partial input");
            Console.WriteLine($"BASE {charged} retained {budget.UsedBytes}");
            var candidates=index.Cutscenes.Where(e=>CinematicActorScenePlan.TryPlan(e,registry,compatibility)!=null).ToArray();
            Console.WriteLine($"METADATA {candidates.Length} possible pairs across {candidates.Select(c=>c.Script).Distinct().Count()} scripts. Not sampled coverage.");
            foreach(bool chair in new[]{false,true})
            {
                int ordinal=chair?292428:304568,offset=chair?732:427;
                var entry=candidates.Single(e=>e.Script.Ordinal==ordinal&&e.ListStart==offset);
                var plan=CinematicActorScenePlan.TryPlan(entry,registry,compatibility)!;
                Need(plan.Actor.ExactRow!.ActionStart==(chair?796:498)&&plan.SceneObject.ExactRow!.ActionStart==(chair?1159:861)&&
                    entry.ScriptSha256==(chair?"2b0670c77833e39795101f5d19ee3bda0a858cb197a884a8f005a4a6ede4aecf":
                    "173134fd44e7f59363bc03a5f1f2187fd5523923080dd21496f04f453c30d3ca")&&
                    plan.Start==0&&plan.End==(chair?5.36666650390625:2.233333251953125)&&
                    entry.ExactIndexedAnimations.All(a=>a.StoredItems.Count==0)&&
                    CinematicMixedPreviewPlanner.TryPlanGroup(entry,registry,compatibility,token)==null,"pair identity or item substitution");
                void Reject(CinematicCutsceneEntry changed)
                {
                    Need(CinematicActorScenePlan.TryPlan(changed,registry,compatibility)==null,"invalid candidate accepted");
                }
                var activity=entry.Activity!;
                Reject(entry with{Complete=false});
                Reject(entry with{ExactIndexedAnimations=[plan.Actor.ExactRow]});
                Reject(entry with{ScriptSha256=new string('0',64)});
                Reject(entry with{Activity=activity with{Actions=[plan.Actor,plan.SceneObject,plan.SceneObject]}});
                Reject(entry with{Activity=activity with{Actions=[plan.Actor,plan.SceneObject with{Start=.1}]}});
                Reject(entry with{Activity=activity with{Actions=[plan.Actor,plan.SceneObject with{End=0}]}});
                Reject(entry with{Activity=activity with{Actions=[plan.Actor,plan.SceneObject with{RoleKey=plan.Actor.RoleKey}]}});
                Reject(entry with{Activity=activity with{Actions=[plan.Actor,plan.SceneObject with{ExactRow=plan.SceneObject.ExactRow! with{}}]}});
                long before=budget.UsedBytes;
                await using(var refs=new CatalogReferenceProvider(source,budget))
                await using(var catalog=new TextureCatalogSession(source,entry.Revision,referenceProvider:refs))
                using(var pause=catalog.PauseBackgroundDiscovery())
                await using(var texture=new NativeTextureSession(catalog))
                {
                    var models=new NativeModelSession(texture,budget);
                    // The texture catalog can finish an already queued workspace index check.
                    // Only admission itself must issue zero reads. All work remains globally charged.
                    using(AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>throw new Exception("Admission read")))
                    {
                        try{using var bad=await CinematicActorSceneSession.OpenAsync(source,index,registry,compatibility,entry with{},refs,models,budget,token);throw new Exception("Foreign list");}
                        catch(InvalidDataException){}
                        try{using var bad=await CinematicActorSceneSession.OpenAsync(source,index,registry,compatibility,entry,refs,models,budget,new CancellationToken(true));throw new Exception("Cancelled admission");}
                        catch(OperationCanceledException){}
                    }
                    using var session=await CinematicActorSceneSession.OpenAsync(source,index,registry,compatibility,entry,refs,models,budget,token);
                    Need(session.UsesAbsoluteObject==chair&&session.Occurrence.Scene.Ordinal==(chair?96070:42847)&&
                        session.Occurrence.Terminal.Ordinal==(chair?97618:43157)&&
                        session.Occurrence.ChildGuid==(chair?0x78B63DB99F141439UL:0xA302AC5B106A142EUL)&&
                        session.SceneGeometry.Primitives.Sum(p=>p.Positions.Count)==(chair?4569:30070),"wrong occurrence");
                    await VerifyFrames(source,session,budget,chair,token);
                }
                Need(budget.UsedBytes==before,"pair memory leak");
            }
            foreach(var (ordinal,offset,reason) in new[]{(240469,8856,"2 child tracks"),(55241,2016,"moving"),(292428,1159,"rest pose")})
            {
                var row=index.Rows.Single(a=>a.Script.Ordinal==ordinal&&a.ActionStart==offset);
                Need(EnvironmentRolePreview.CanInspect(row,registry),"control absent");
                try{using var bad=await EnvironmentRolePreview.OpenAsync(source,index,registry,row,budget,token);throw new Exception("Strict control accepted");}
                catch(InvalidDataException ex)when(ex.Message.Contains(reason,StringComparison.Ordinal))
                {Console.WriteLine($"PASS strict refusal {ordinal}/{offset} {ex.Message}");}
            }
            index.EnsureCurrent(source);registry.EnsureCurrent(source);
        }
        finally
        {
            Console.WriteLine($"BUDGET {charged} peak={budget.PeakBytes} end={budget.UsedBytes} elapsed={watch.Elapsed.TotalSeconds:F2}");
            Need(budget.UsedBytes==0,"unreleased reservation");
        }
    }

    private static async Task VerifyFrames(ArchiveSnapshot source,CinematicActorSceneSession session,AssetMemoryBudget budget,
        bool chair,CancellationToken token)
    {
        var plan=session.Plan;var obj=plan.SceneObject.ExactRow!;var actor=plan.Actor.ExactRow!;
        using var workspace=budget.Reserve(6L<<20,"independent actor-scene comparison");
        var role=(CinematicSequenceSession.Actor)typeof(CinematicActorSceneSession).GetField("actor",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(session)!;
        Need(role.Request.SourceRig==role.Clip.Binding.SkeletonIdentity&&role.Request.Evidence.Pair.RigId==(chair?642:502),"actor rig");
        using var raw=await NativeInlineAnimationClipSession.OpenAsync(source,obj.Clip!,obj.RawClip.Id,budget,
            chair?"d7af18b5f4eeb5262251f4cddac7301e1b2526acfddcbcff7b0f2446a3e37b3c":"348636cf0a4dccf54303b4e186944d5c193ba2b6a87976ba5a50390a15b2edb4",token);
        using var actorRaw=await NativeInlineAnimationClipSession.OpenAsync(source,actor.Clip!,actor.RawClip.Id,budget,
            chair?"b16819b6fa73ce7cdb07362998d2b95c5fc40e7bb4dc9f82e65d838295de45ba":"1def7f1c91f46ec208d72102d0b9c825046623ce6ff81649cab91eded560facf",token);
        var bytes=await new ArchiveResourceResolver(source).ReadAsync(obj.Clip!,0,(int)raw.Extent.Length,token);
        var independent=new IndependentDirectTracks(bytes,raw,token);
        var joints=session.SceneGeometry.Nodes.ToDictionary(n=>n.Key);
        var chains=new Dictionary<string,List<(Matrix4x4 Local,uint? Key)>>();
        var keys=chair?new Dictionary<string,uint>{{"460640",0x9dfdb207},{"295540",0x10372d9f}}:
            new Dictionary<string,uint>{{"425420",0x4b4baa6f},{"425422",0x20ee66b2}};
        foreach(var part in session.SceneGeometry.Primitives)
        {
            var n=joints.Values.Single(n=>n.PrimitiveKeys.Contains(part.Key));
            var chain=new List<(Matrix4x4,uint?)>();
            while(true)
            {
                Need(SceneTransformMath.TryRead(n.Transform!,out var local),"rest matrix");
                chain.Add((local,n.ParentKey==null?0u:keys.TryGetValue(n.Source.Id,out var key)?key:null));
                if(n.ParentKey==null)break;
                n=joints[n.ParentKey];
            }
            chains.Add(part.Key,chain);
        }
        // The armoured door repeats outside its selected subtree. Reject duplicates
        // inside the actual binding method, not via an alternate test-only lookup.
        CheckAmbiguous(raw,source.IndexContentId);
        float directError=0;
        for(int i=0;i<independent.FrameCount*2-1;i++)
        {
            float time=Math.Min(raw.Samples.Timing.Duration,i*raw.Samples.Timing.Period*.5f);
            foreach(var (t,j) in raw.Samples.Tracks.Select((t,j)=>(t,j)))
            {
                var decoded=independent.Read(t.Key,time);
                var native=raw.Samples.Sample(time,j);
                directError=Math.Max(directError,Vector3.Distance(decoded.Translation,new(native.Translation.X,native.Translation.Y,native.Translation.Z)));
                var actual=new Quaternion(native.Rotation.X,native.Rotation.Y,native.Rotation.Z,native.Rotation.W);
                foreach(var axis in new[]{Vector3.UnitX,Vector3.UnitY,Vector3.UnitZ})
                    directError=Math.Max(directError,Vector3.Distance(Vector3.Transform(axis,decoded.Rotation),Vector3.Transform(axis,actual)));
            }
        }
        Need(directError<.00001f,"native channel comparison");
        using var noReads=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>throw new Exception("seek re-read"));
        long retained=budget.UsedBytes;
        foreach(double t in new[]{Math.BitDecrement(plan.Start),plan.End,double.NaN})
            try{using var bad=session.SampleAt(t,token);throw new Exception("outside interval");}catch(ArgumentOutOfRangeException){}
        try{using var bad=session.SampleAt(plan.Start,new CancellationToken(true));throw new Exception("cancelled frame");}catch(OperationCanceledException){}
        using(var pressure=budget.Reserve(budget.MaximumBytes-budget.UsedBytes-32768,"controlled pressure"))
            try{using var bad=session.SampleAt(plan.Start,token);throw new Exception("budget denial");}
            catch(ArchiveException error)when(error.Code=="AssetMemoryLimit"){}
        Need(budget.UsedBytes==retained,"failed frame leaked");
        var times=new[]{0d,.13,.25,.5,.81}.Select(x=>plan.Start+x*(plan.End-plan.Start)).Append(Math.BitDecrement(plan.End)).ToArray();
        float actorError=0,sceneError=0,wrong=0,sceneMotion=0,actorMotion=0;
        long actorCount=0,objectCount=0;
        var actorInitial=new Dictionary<string,Vector3[]>();
        var objectInitial=new Dictionary<string,Matrix4x4>();
        var history=new Dictionary<double,Matrix4x4[]>();
        foreach(var t in times.Concat(times.Reverse()))
        {
            using var frame=session.SampleAt(t,token);
            Need(frame.Plan==plan&&frame.TimelineSeconds==t&&frame.ActorSeconds==frame.ObjectSeconds&&
                Math.Abs(frame.ActorSeconds-t-(chair?0:40/30d))<.00001,"independent trim");
            using var isolated=role.Clip.CreateFrame(frame.ActorSeconds,true,token);
            var owner=actorRaw.Samples.Sample(frame.ActorSeconds,0);
            var q=owner.Rotation;var v=owner.Translation;
            foreach(var (key,part) in isolated.Primitives)
            {
                var full=frame.ActorPose.Primitives[key];
                if(!actorInitial.TryGetValue(key,out var initial))actorInitial.Add(key,initial=full.Positions.ToArray());
                for(int i=0;i<part.Positions.Count;i++)
                {
                    var p=Vector3.Transform(part.Positions[i],new Quaternion(q.X,q.Y,q.Z,q.W))+new Vector3(v.X,v.Y,v.Z);
                    actorError=Math.Max(actorError,Vector3.Distance(p,full.Positions[i]));
                    actorMotion=Math.Max(actorMotion,Vector3.Distance(initial[i],full.Positions[i]));
                    if(t==plan.Start)Need(initial[i]==full.Positions[i],"actor reverse drift");
                    actorCount++;
                }
            }
            var direct=raw.Samples.Tracks.ToDictionary(a=>a.Key,a=>independent.Read(a.Key,frame.ObjectSeconds));
            foreach(var part in session.SceneGeometry.Primitives)
            {
                var matrix=frame.ObjectTransforms[part.Key];
                objectInitial.TryAdd(part.Key,matrix);
                foreach(var point in part.Positions)
                {
                    Vector3 expected=point,extra=point;
                    foreach(var joint in chains[part.Key])
                    {
                        if(joint.Key is uint channel)
                        {
                            var (rotation,translation)=direct[channel];
                            expected=Vector3.Transform(expected,rotation)+translation;
                            extra=Vector3.Transform(extra,rotation)+translation;
                            if(channel!=0)extra=Vector3.Transform(extra,joint.Local);
                        }
                        else{expected=Vector3.Transform(expected,joint.Local);extra=Vector3.Transform(extra,joint.Local);}
                    }
                    var actual=Vector3.Transform(point,matrix);
                    sceneError=Math.Max(sceneError,Vector3.Distance(actual,expected));
                    wrong=Math.Max(wrong,Vector3.Distance(actual,extra));
                    sceneMotion=Math.Max(sceneMotion,Vector3.Distance(actual,Vector3.Transform(point,objectInitial[part.Key])));
                    objectCount++;
                }
            }
            var pose=frame.ObjectTransforms.Values.ToArray();
            if(!history.TryAdd(t,pose))Need(history[t].SequenceEqual(pose),"object reverse drift");
            session.EnsureCurrent();
        }
        Need(budget.UsedBytes==retained&&actorCount>0&&objectCount>0&&sceneError<.0001f&&actorError<.0001f&&
            wrong>.1f&&actorMotion>.001f&&(chair?sceneMotion>.001f:sceneMotion==0),"invalid actor or object motion");
        Console.WriteLine($"PASS {plan.Entry.Script.Ordinal}/{plan.Entry.ListStart} checks={actorCount}/{objectCount} peak={actorError:R}/{sceneError:R} "+
            $"motion={actorMotion:R}/{sceneMotion:R} extraRest={wrong:R} samples={independent.FrameCount*2-1} error={directError:R} seeks={times.Length*2}");
    }

    private static void CheckAmbiguous(NativeInlineAnimationClipSession clip,string index)
    {
        ResourceIdentity Id(int n)=>new(index,5,$"dc-object/{n}/2002/{n}");
        var identity=SceneTransformMath.ToSource(Matrix4x4.Identity);
        SceneHierarchyNode Node(int n,int? parent,uint key,params int[] children)
        {
            var record=new SceneNodeRecord(Id(n),clip.Revision,(uint)n,0,Vector3.Zero,identity,identity,null,null,null,-1,key,key,
                new(new(index,5),0,180),new Dictionary<string,DecodedExtent>(),ReadOnlyMemory<byte>.Empty);
            return new(record,null,null,null,parent is {} p?Id(p):null,children.Select(Id).ToArray(),identity,identity,SceneTransformStatus.Available);
        }
        var root=Node(1,null,0,2,3,4);
        var map=new[]{root,Node(2,1,clip.Samples.Tracks[1].Key),Node(3,1,clip.Samples.Tracks[2].Key),
            Node(4,1,clip.Samples.Tracks[2].Key)}.ToDictionary(n=>n.Identity);
        var binder=typeof(EnvironmentRolePreview).GetMethod("Bind",BindingFlags.Static|BindingFlags.NonPublic)!;
        try{binder.Invoke(null,[root,map,clip,CancellationToken.None,true]);throw new Exception("duplicate allowed");}
        catch(TargetInvocationException e)when(e.InnerException is InvalidDataException error&&error.Message.Contains("Duplicate")){}
    }
}

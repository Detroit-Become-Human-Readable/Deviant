using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;

internal static class SequentialPreviewChecks
{
    public static void TestDiscovery()
    {
        var script=new ResourceIdentity("sample",1);
        var rig=new CinematicOverlapCensus.Binding(12,script,script,script,script,true);
        CinematicActionReference Row(int index)=>new(script,"script",10+index,11+index,"action","clip",new(9,0),
            new(2033,(uint)(index+2)),new ResourceIdentity("sample",index+2),new(true,14,""),MovieAliasResolutionStatus.Unique,
            null,null,null,null,100,"trailer");
        CinematicCutsceneActionClock Clock(int i,double start,double end)=>new(i,9,start,end,true,Row(i))
            {OverlapProfile=CinematicOverlapCensus.Profile.Candidate};
        CinematicCutsceneEntry List(params CinematicCutsceneActionClock[] clocks)=>new(new("sample","stamp"),script,"script",100,
            "trailer",0,90,"list","fixture",clocks.Length,clocks.Length,true,clocks.Length,clocks.Select(a=>a.ExactRow!).ToArray())
            {SingleRoleOverlapActivity=new(0,80,clocks)};
        var later=Clock(0,3,5);var first=Clock(1,0,3);
        var entry=List(later,first);
        CinematicActionReference? Find(CinematicCutsceneEntry e)=>CinematicSequenceDiscovery.FindSequentialAnchor(e,_=>rig);
        if(!ReferenceEquals(Find(entry),first.ExactRow)||!ReferenceEquals(Find(List(first,later with{Start=4})),first.ExactRow)||
            CinematicOverlapCensus.FindSingleActorAnchor(entry,_=>rig) is not null||CinematicSequenceDiscovery.Describe(entry,_=>12) is not null)
            throw new InvalidOperationException("Chronological selection, touching/gapped actions or independent overlap ranking failed.");
        var repeated=later with{ExactRow=later.ExactRow! with{Clip=first.ExactRow!.Clip,RawClip=first.ExactRow.RawClip}};
        if(!ReferenceEquals(Find(List(first,repeated)),first.ExactRow))throw new InvalidOperationException("Exact repeated occurrence refused.");
        CinematicCutsceneEntry[] refused=[
            entry with{Complete=false},entry with{DeclaredActions=3},entry with{SingleRoleOverlapActivity=null},
            entry with{ExactIndexedAnimations=[first.ExactRow,later.ExactRow! with{}]},
            List(first,later with{Start=2}),List(first,later with{End=null}),List(first,later with{Start=double.NaN}),
            List(first,later with{End=double.PositiveInfinity}),List(first,later with{End=3}),
            List(first,later with{ActionIndex=1}),List(first,later with{DirectSegmentCandidate=false}),
            List(first,later with{RoleKey=0}),List(first,later with{RoleKey=8,ExactRow=later.ExactRow! with{Keys=new(8,0)}}),
            List(first,later with{ExactRow=later.ExactRow! with{ScriptSha256="stale"}}),
            List(first,later with{ExactRow=later.ExactRow! with{AuxiliaryGraph=script}}),
            List(first,later with{OverlapProfile=CinematicOverlapCensus.Profile.Transition}),
            List(first,later with{OverlapProfile=CinematicOverlapCensus.Profile.Unsupported}),
            List(first,later with{OverlapProfile=CinematicOverlapCensus.Profile.Unknown}),
            List(Enumerable.Range(0,17).Select(i=>Clock(i,i*2,i*2+1)).ToArray()),
            List(Enumerable.Range(0,5).Select(i=>Clock(i,i,i+1) with{ExactRow=Row(i) with{Clip=first.ExactRow.Clip,RawClip=first.ExactRow.RawClip}}).ToArray())];
        if(refused.Any(e=>Find(e) is not null))throw new InvalidOperationException("Unqualified single actor admitted.");
        foreach(var wrong in new CinematicOverlapCensus.Binding?[]{null,rig with{StrictAnchor=false},rig with{ObjectGuid=13},rig with{Skeleton=new("sample",8)}})
            if(CinematicSequenceDiscovery.FindSequentialAnchor(entry,r=>ReferenceEquals(r,first.ExactRow)?rig:wrong) is not null)
                throw new InvalidOperationException("Inconsistent actor/rig admitted.");
        try{CinematicSequenceDiscovery.FindSequentialAnchor(entry,_=>rig,new CancellationToken(true));throw new InvalidOperationException("Cancellation ignored.");}
        catch(OperationCanceledException){}
        Console.WriteLine("PASS sequential selection, gaps, repeats, independent ranking, refusals, bounds and cancellation.");
        StoredClockChecks.Run().GetAwaiter().GetResult();
        MixedPreviewPlannerChecks.Run();
        MixedPreviewAdmissionChecks.Run();
    }

    public static CinematicSequenceRequest[] Select(ArchiveSnapshot source,MovieCinematicBulkIndex cinematic,
        CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility,Func<ResourceIdentity,ResourceIdentity,bool> within,
        Func<ResourceIdentity,long> size,CancellationToken token)
    {
        CinematicOverlapCensus.Binding? Bind(CinematicActionReference a)=>CinematicOverlapCensus.FromRetained(a,registry,compatibility);
        var singles=cinematic.Cutscenes.Where(e=>e.SingleRoleOverlapActivity is not null&&e.ExactIndexedAnimations.Count==e.QualifiedAnimationActions).ToArray();
        var eligible=singles.Select(e=>(Entry:e,Anchor:CinematicSequenceDiscovery.FindSequentialAnchor(e,Bind,token)))
            .Where(x=>x.Anchor is not null).Select(x=>(x.Entry,Target:Bind(x.Anchor!)!,Distinct:x.Entry.ExactIndexedAnimations.Select(a=>a.Clip).Distinct().Count())).ToArray();
        var bounded=eligible.Where(x=>x.Entry.QualifiedAnimationActions<=5&&x.Entry.ExactIndexedAnimations.All(a=>within(x.Target.Container,a.Clip!)))
            .OrderBy(x=>size(x.Target.Container)+x.Entry.ExactIndexedAnimations.Sum(a=>size(a.Clip!)))
            .ThenBy(x=>x.Entry.Script.Ordinal).ThenBy(x=>x.Entry.ListStart).ToArray();
        var selected=bounded.Where(x=>x.Distinct>=2).DistinctBy(x=>x.Target.Catalog).Take(5)
            .Concat(bounded.Where(x=>x.Distinct==1).Take(1)).ToArray();
        Console.WriteLine($"SEQUENTIAL indexed {singles.Length}, eligible {eligible.Length}, switching {eligible.Count(x=>x.Distinct>=2)}, bounded {bounded.Length}, selected {selected.Length}");
        if(selected.Count(x=>x.Distinct>=2)<2)throw new InvalidDataException("Insufficient independent clip switches.");
        foreach(var (entry,_,_) in selected)
            if(CinematicOverlapCensus.FindSingleActorAnchor(entry,Bind,token) is not null||
                !CinematicSequenceRequest.CanAttempt(entry,registry,compatibility))throw new InvalidDataException("Unexpected overlap or unavailable preview.");
        return selected.Select(x=>CinematicSequenceRequest.Create(source,cinematic,registry,compatibility,x.Entry)).ToArray();
    }

    public static async Task<(int Samples,long Vertices,double VerifiedSeconds)> VerifyAsync(ArchiveSnapshot source,CinematicSequenceRequest request,AssetMemoryBudget budget,CancellationToken token)
    {
        var clocks=request.Entry.SingleRoleOverlapActivity!.Actions.OrderBy(a=>a.Start).ToArray();
        await using var refs=new CatalogReferenceProvider(source,budget);
        await using var catalog=new TextureCatalogSession(source,request.Entry.Revision,referenceProvider:refs);
        using var pause=catalog.PauseBackgroundDiscovery();
        await using var texture=new NativeTextureSession(catalog);
        using var sequence=await CinematicSequenceSession.OpenAsync(source,request,refs,new NativeModelSession(texture,budget),budget,token);
        var actor=sequence.Actors.Single();
        if(!sequence.HasStoredClock||sequence.HasExperimentalOverlapCandidate||sequence.OmittedStoredRoles!=0||
            sequence.Start!=clocks[0].Start||sequence.End!=clocks[0].End||!ReferenceEquals(actor.Request.Action,clocks[0].ExactRow))
            throw new InvalidDataException("Unexpected single actor, overlap or initial interval.");
        int samples=0;long vertices=0;
        async Task Sample(CinematicCutsceneActionClock clock,double time)
        {
            var clip=request.Candidates.Single(c=>ReferenceEquals(c.Action,clock.ExactRow));
            var spec=await clip.RevalidateAsync(source,budget,token)??throw new InvalidDataException("Action lost its exact clock.");
            using var frame=await ((ICutscenePreviewSource)sequence).SamplePreviewAsync(time-sequence.KnownStart,false,true,token);
            var slot=frame.Slots.Single()??throw new InvalidDataException(frame.UnavailableReasons.Single());
            bool anchor=clip.Clip==actor.Request.Clip;
            var session=anchor?actor.Clip:actor.FindAdmittedAlternate(clock.ActionIndex,clip.Clip)??throw new InvalidDataException("Alternate missing.");
            var segment=spec.Bind(session.Binding.Timing)??throw new InvalidDataException("Independent action trim refused.");
            float local=segment.SourceSeconds(time-segment.TimelineStart);
            if(slot.ActionIndex!=clock.ActionIndex||slot.Clip!=clip.Clip||slot.SourceSeconds!=local||frame.TimelineSeconds!=time||
                actor.RetainedAlternateClipCount!=(anchor?0:1)||slot.Pose.StoredRootMotionSource is not null)
                throw new InvalidDataException("Exact action clock, clip, owner or retention mismatch.");
            using var expected=session.CreateFrame(local,true,token);
            if(expected.Primitives.Count!=slot.Pose.Primitives.Count)throw new InvalidDataException("Mesh extent changed.");
            foreach(var (key,primitive) in expected.Primitives)
            {
                token.ThrowIfCancellationRequested();
                if(!slot.Pose.Primitives[key].Positions.SequenceEqual(primitive.Positions))throw new InvalidDataException("Vertices differ from isolated clip.");
                vertices+=primitive.Positions.Count;
            }
            samples++;
        }
        foreach(var clock in clocks)await Sample(clock,clock.Start!.Value);
        try{using var cancelled=await sequence.SampleStoredClockAsync(0,new CancellationToken(true));throw new InvalidDataException("Cancelled seek published.");}
        catch(OperationCanceledException)when(!token.IsCancellationRequested){}
        await Sample(clocks[0],(sequence.Start+sequence.End)/2);
        using(var last=await sequence.SampleStoredClockAsync(sequence.KnownDuration,token))
            if(last.Slots.Single() is not null)throw new InvalidDataException("Terminal action leaked past exclusive end.");
        using var coverage=await sequence.CheckCoverageAsync(token:token);
        double expectedSeconds=clocks.Sum(c=>c.End!.Value-c.Start!.Value);
        if(!coverage.Complete||coverage.RejectedSlots!=0||coverage.VerifiedActorSeconds!=expectedSeconds||vertices==0||
            sequence.VerifiedAlternateActionCount!=clocks.Count(c=>c.ExactRow!.Clip!=actor.Request.Clip))
            throw new InvalidDataException("Strict action coverage mismatch.");
        Console.WriteLine($"PASS script {request.Entry.Script.Ordinal}@{request.Entry.ListStart}, clips {string.Join(',',clocks.Select(a=>a.ExactRow!.Clip!.Ordinal))}, {samples} seeks, {vertices} vertices, {coverage.VerifiedActorSeconds:0.###} verified seconds, {coverage.UnboundSlots} gaps");
        return (samples,vertices,coverage.VerifiedActorSeconds);
    }
}

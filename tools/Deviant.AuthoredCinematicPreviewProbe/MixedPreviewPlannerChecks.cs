using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Narrative;
using Profile=Deviant.Browser.CinematicOverlapCensus.Profile;

internal static class MixedPreviewPlannerChecks
{
    private static readonly string Hash=new('a',64);
    private static readonly SourceRevision Revision=new("fixture","stamp");
    private static readonly ResourceIdentity Script=new("fixture",1);
    private static ResourceIdentity Id(long ordinal,string? member=null)=>new("fixture",ordinal,member);

    internal static void Run()
    {
        void Check(bool ok,string label)
        {
            if(!ok)throw new InvalidOperationException(label);
            Console.WriteLine("PASS mixed preview: "+label);
        }
        var root=new CinematicStoredNode(Id(20,"dc-object/0/2002/1"),0,0,Hash);
        var child=new CinematicStoredNode(Id(20,"dc-object/1/2002/2"),7,7,Hash);
        var model=new CinematicStoredCatalogSource(Id(19),Hash,Id(20),0,2,0,0,1,[root,child],"fixture");
        var target=new MovieStoredObjectTarget(22,MovieStoredObjectTargetKind.Direct,202,"Item",
            new(MovieAliasTargetContextStatus.Text,0,"",100),19,101,102,103,104);
        var item=new CinematicStoredItemLink(target,model,new(Hash,2,[0u,7u],"fixture"),[child]);
        var actorBinding=new CinematicOverlapCensus.Binding(101,Id(5),Id(6),Id(6,"dc-object/0/2013/1"),Id(6,"dc-object/1/2138/1"),true);
        CinematicOverlapCensus.Binding? Bind(CinematicActionReference row)=>row.Keys.Primary==11?actorBinding:null;
        CinematicCutsceneActionClock Clock(int index,ulong role,double? begin,double? end,CinematicStoredItemLink? link=null)
        {
            var row=new CinematicActionReference(Script,Hash,100+index*20,110+index*20,Hash,"action",new(role,0),
                new(2033,(uint)(1000+index)),Id(200+index),new(true,14,"fixture"),MovieAliasResolutionStatus.Unique,
                new MovieAliasEntry(role,"role",0),null,null,null,100000,Hash)
                {StoredItems=link is null?[]:[link]};
            return new(index,role,begin,end,true,row){OverlapProfile=Profile.Candidate};
        }
        CinematicCutsceneEntry Entry(params CinematicCutsceneActionClock[] rows)=>
            new(Revision,Script,Hash,100000,Hash,90,99999,Hash,"fixture",rows.Length,rows.Length,true,rows.Length,
                rows.Select(r=>r.ExactRow!).ToArray()){Activity=new(0,10,rows)};
        CinematicMixedPreviewPlan? Find(CinematicCutsceneEntry entry)=>CinematicMixedPreviewPlanner.TryPlan(entry,Bind);
        Check(typeof(CinematicActionReference).GetProperty("LocalCharacter")!=null&&
            typeof(CinematicMixedPreviewGroupPlan).GetProperty("OmittedRoles")!=null,
            "script-local character declarations and explicit partial group coverage");
        var actor=Clock(0,11,1,4);
        var rigid=Clock(1,22,2,5,item);
        var entry=Entry(actor,rigid);
        var singleOwner=item with{Target=target with{Kind=MovieStoredObjectTargetKind.Fallback},
            Tracks=new CinematicItemTrackMetadata(Hash,1,[0u],"single"){SingleOwnerFlags=0x17},MatchingTrackNodes=[]};
        var ownerList=Entry(actor,Clock(1,22,2,5,singleOwner));
        Check(NativeRigidItemAnimationSession.CanAttempt(singleOwner)&&Find(ownerList)==null&&
            CinematicMixedPreviewPlanner.TryPlanGroup(ownerList,Bind)==null,
            "an isolated owner-only item cannot imply mixed placement or admission");
        Check(typeof(CinematicMixedPreviewGroupPlan).GetProperty("TimingOnly")!=null,
            "synchronized owner-only groups expose the timing-only restriction");
        var clockReceipt=new CinematicOwnerTiming(true,new(new(1,4,3,0),new(1,1,38,128)));
        var direct=new MovieAliasEntry(11,"actor",5){NestedKey=new(MovieAliasNestedKeyStatus.Unique,101,9)
            {Context=new(MovieAliasTargetContextStatus.Numeric,0,ValueOffset:15)}};
        var syncedActor=actor with{OverlapProfile=Profile.Unsupported,ExactRow=actor.ExactRow! with
            {PrimaryRole=direct,OwnerTiming=clockReceipt}};
        var tick=Clock(1,22,1,4,singleOwner);
        var syncedItem=tick with{OverlapProfile=Profile.Unsupported,ExactRow=tick.ExactRow! with{OwnerTiming=clockReceipt}};
        CinematicMixedPreviewGroupPlan? Timing(params CinematicCutsceneActionClock[] rows)=>
            CinematicMixedPreviewPlanner.TryPlanGroup(Entry(rows),Bind);
        Check(Timing(syncedActor,syncedItem) is {TimingOnly:false,Start:1,End:4,ActorCount:1,Items.Count:1}&&
            Find(Entry(syncedActor,syncedItem))==null,"plain zero-reference absolute roots may request independent spatial qualification");
        var shifted=clockReceipt with{Segment=clockReceipt.Segment with{Animation=new(1,1,39,129)}};
        Check(Timing(syncedActor,syncedItem with{ExactRow=syncedItem.ExactRow! with{OwnerTiming=shifted}})==null&&
            Timing(syncedActor,syncedItem with{End=5})==null&&
            Timing(syncedActor,syncedItem,Clock(2,11,1.5,2))==null&&
            Timing(syncedActor,syncedItem with{ExactRow=syncedItem.ExactRow! with{Keys=new(22,11)}})==null,
            "different trim, shifted end, competing layer or unexpected relative key refused");
        var relativeClock=clockReceipt with{Absolute=false};
        var linkedActor=actor with{ExactRow=actor.ExactRow! with{PrimaryRole=direct,OwnerTiming=relativeClock,
            Keys=new(11,44),RelativeRole=new(44,"reference",18)}};
        var linkedItem=tick with{ExactRow=tick.ExactRow! with{OwnerTiming=relativeClock,Keys=new(22,11),RelativeRole=direct}};
        Check(Timing(linkedActor,linkedItem) is {TimingOnly:true,AbsoluteCandidate:false}&&
            Timing(linkedActor,linkedItem with{ExactRow=linkedItem.ExactRow! with{RelativeRole=null}})==null&&
            Timing(linkedActor,linkedItem with{ExactRow=linkedItem.ExactRow! with{Keys=new(22,11,88)}})==null,
            "entity-relative timing needs the exact linked actor alias and no parent");
        var duplicateRole=Clock(2,33,1,4);
        duplicateRole=duplicateRole with{OverlapProfile=Profile.Unsupported,ExactRow=duplicateRole.ExactRow! with
            {OwnerTiming=clockReceipt,PrimaryRole=direct with{Key=33,NestedKey=direct.NestedKey with{Key=303}}}};
        Check(CinematicMixedPreviewPlanner.TryPlanGroup(Entry(syncedActor,syncedItem,duplicateRole),
            row=>row.Keys.Primary==11?actorBinding:row.Keys.Primary==33?actorBinding with{ObjectGuid=303}:null)==null,
            "two independently qualified clocks without an exact unique character remain ambiguous");
        Check(typeof(CinematicMixedActorPlan).GetProperty("MaskActions")!=null,
            "second absolute actor has a partition of timed masked actions");
        CinematicCutsceneActionClock Layer(int index,double start,double end)
        {
            var layer=Clock(index,33,start,end);
            return layer with{ExactRow=layer.ExactRow! with{PrimaryRole=duplicateRole.ExactRow!.PrimaryRole,Clip=Id(499),
                RawClip=new(2033,888),MaskTiming=new(new(start,end,end-start,0),new(1,1,0,(float)(30*(end-start))))}};
        }
        CinematicMixedPreviewGroupPlan? WithMasks(params CinematicCutsceneActionClock[] overlays)=>
            CinematicMixedPreviewPlanner.TryPlanGroup(Entry([syncedActor,syncedItem,duplicateRole,..overlays]),
                row=>row.Keys.Primary==11?actorBinding:row.Keys.Primary==33?actorBinding with{ObjectGuid=303}:null);
        var early=Layer(3,1,2);var late=Layer(4,2,4);
        var cast=WithMasks(late,early);
        Check(cast is {ActorCount:2,AbsoluteCandidate:true,SecondActor.MaskActions.Count:2,OmittedRoles.Count:0}&&
            cast.SecondActor.ActiveMask(1)==early&&cast.SecondActor.ActiveMask(Math.BitDecrement(2d))==early&&
            cast.SecondActor.ActiveMask(2)==late&&cast.SecondActor.ActiveMask(4)==null,
            "ordered masks partition the body exactly, including the exclusive endpoint");
        foreach(var invalid in new[]{Layer(4,2.1,4),Layer(4,1.9,4),Layer(4,2,3.9),
            late with{ExactRow=late.ExactRow! with{Clip=Id(500)}},late with{ExactRow=late.ExactRow! with{MaskTiming=null}},
            late with{ExactRow=late.ExactRow! with{Keys=new(33,1)}},late with{OverlapProfile=Profile.Transition}})
            Check(WithMasks(early,invalid) is {ActorCount:1,OmittedRoles.Count:1},
                "gap, overlap, different clip/reference or unsupported mask leaves the existing verified pair alone");
        Check(Timing(syncedActor,syncedItem,Clock(2,22,1.5,2.5))==null&&
            Timing(syncedActor with{OverlapProfile=Profile.Transition},syncedItem)==null&&
            Timing(syncedActor,syncedItem with{ExactRow=syncedItem.ExactRow! with{AuxiliaryGraph=Id(88)}})==null,
            "competing item action, transition and graph remain refused");
        var plan=Find(entry);
        Check(plan is {Start:2,End:4}&&ReferenceEquals(plan.Entry,entry)&&ReferenceEquals(plan.Actor.ExactRow,actor.ExactRow)&&
            ReferenceEquals(plan.Item.ExactRow,rigid.ExactRow)&&ReferenceEquals(plan.ItemLink,item)&&plan.ActorBinding==actorBinding,
            "exact one actor and one direct rigid occurrence, common half-open interval");
        var censusBudget=new AssetMemoryBudget(16L*1024*1024);
        using(var noRead=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,_)=>throw new InvalidOperationException("Unexpected archive read "+stage)))
        {
            var negative=Entry(actor,rigid with{Start=4,End=5});
            var partial=entry with{Complete=false};
            var census=CinematicMixedPreviewCensus.Scan([negative,entry,partial],Bind,censusBudget);
            Check(census.Complete&&census.Visited==3&&census.Matches==3&&census.Candidates.Count==1&&ReferenceEquals(census.Candidates[0],entry),
                "bounded mixed census uses exact planner positives, excludes negative and partial lists");
            census=CinematicMixedPreviewCensus.Scan([entry,negative,partial],Bind,censusBudget,maximumLists:1);
            Check(!census.Complete&&census.Visited==1&&census.Matches==3&&census.Candidates.Count==1,"list cap retains exact observed positive and reports partial count");
            int calls=0;
            census=CinematicMixedPreviewCensus.Scan([entry,negative],r=>{calls++;return Bind(r);},censusBudget,maximumWork:3);
            Check(!census.Complete&&census.Visited==0&&census.Matches==2&&census.Candidates.Count==0&&calls==0,"work cap stops before unchecked expensive planner invocation");
            using var cancelled=new CancellationTokenSource();
            try{CinematicMixedPreviewCensus.Scan([entry],r=>{cancelled.Cancel();return Bind(r);},censusBudget,cancelled.Token);throw new InvalidOperationException("census cancellation ignored");}
            catch(OperationCanceledException){Check(true,"census cancellation reaches actual planner");}
            Check(censusBudget.UsedBytes==0,"bounded census scratch released on cap and cancellation");
        }
        Check(plan!.Contains(2)&&plan.Contains(Math.BitDecrement(4d))&&!plan.Contains(4)&&!plan.Contains(Math.BitDecrement(2d))&&!plan.Contains(double.NaN),
            "half-open bounds and nonfinite refusal");
        double Native(int n)=>MoviePhysicalTiming.FromRaw(n*MoviePhysicalTiming.GridMilliseconds,0,n*MoviePhysicalTiming.GridMilliseconds).StartSeconds!.Value;
        var native=Find(Entry(actor with{Start=Native(1),End=Native(3)},rigid with{Start=Native(2),End=Native(4)}));
        Check(native is not null&&native.Start==Native(2)&&native.End==Native(3)&&native.Contains(Math.BitDecrement(Native(3)))&&!native.Contains(Native(3)),
            "native 30Hz predecessor retained without elapsed reconstruction");

        Check(Find(Entry(actor,rigid with{Start=4,End=5})) is null&&Find(Entry(actor,rigid with{Start=5,End=6})) is null,
            "touching or separated roles never overlap");
        var unrelated=Clock(2,33,2.5,3.5) with{DirectSegmentCandidate=false};
        Check(Find(Entry(actor,rigid,unrelated)) is {Start:2,End:4},"unrelated boundaries merge only identical exact pair");
        var conflict=Clock(2,11,2,4);
        Check(Find(Entry(actor,rigid,conflict)) is null,"ambiguous overlapping same actor role refused");
        Check(Find(Entry(actor,rigid,conflict with{Start=3,End=3.5})) is {Start:2,End:3},"first contiguous qualified interval never bridges ambiguity");
        var itemConflict=Clock(2,22,2,6,item);
        Check(Find(Entry(actor,rigid,itemConflict)) is null,"overlapping same item role refused");
        var laterActor=Clock(2,11,5,8);var laterItem=Clock(3,22,6,9,item);
        Check(Find(Entry(laterItem,actor,laterActor,rigid)) is {Start:2,End:4},"earliest exact pair deterministic across later occurrences");
        Check(Find(Entry(actor,rigid,unrelated with{Start=null})) is null&&Find(Entry(actor,rigid,unrelated with{RoleKey=0})) is null,
            "unknown role or timing never silently dropped");

        CinematicCutsceneActionClock WithItem(CinematicStoredItemLink value)=>rigid with{ExactRow=rigid.ExactRow! with{StoredItems=[value]}};
        // A unique, exact same-script fallback declaration is a valid isolated source, not a live performer claim.
        var fallback=item with{Target=target with{Kind=MovieStoredObjectTargetKind.Fallback}};
        var fallbackEntry=Entry(actor,WithItem(fallback));
        Check(Find(fallbackEntry) is {} fallbackPlan&&ReferenceEquals(fallbackPlan.ItemLink,fallback)&&
            fallbackPlan.ItemLink.Target.Kind==MovieStoredObjectTargetKind.Fallback&&fallbackPlan.Start==2&&fallbackPlan.End==4,
            "unique stored fallback preserves the exact isolated item source and clock");
        Check(Find(Entry(actor,rigid with{ExactRow=rigid.ExactRow! with{StoredItems=[item,fallback]}})) is null,
            "multiple direct and fallback declarations remain ambiguous");
        CinematicCutsceneEntry[] refused=[
            entry with{Complete=false},entry with{DeclaredActions=3},entry with{Activity=null},entry with{QualifiedActions=513,DeclaredActions=513},
            entry with{ExactIndexedAnimations=[actor.ExactRow!,rigid.ExactRow! with{}]},
            entry with{ScriptSha256=new string('z',64)},entry with{ListEnd=100001},
            Entry(actor,rigid with{ActionIndex=0}),Entry(actor,rigid with{End=double.NaN}),Entry(actor,rigid with{End=double.PositiveInfinity}),
            Entry(actor,rigid with{Start=6,End=5}),Entry(actor,rigid with{DirectSegmentCandidate=false}),
            Entry(actor,rigid with{OverlapProfile=Profile.Unsupported}),Entry(actor,rigid with{OverlapProfile=Profile.Unknown}),Entry(actor,rigid with{OverlapProfile=Profile.Transition}),
            Entry(actor,rigid with{ExactRow=rigid.ExactRow! with{ScriptSha256=new string('b',64)}}),
            Entry(actor,rigid with{ExactRow=rigid.ExactRow! with{ActionStart=105,ActionEnd=115}}),
            Entry(actor,rigid with{ExactRow=rigid.ExactRow! with{Keys=new(22,0,1)}}),
            Entry(actor,rigid with{ExactRow=rigid.ExactRow! with{AuxiliaryGraph=Id(33)}}),
            Entry(actor,rigid with{ExactRow=rigid.ExactRow! with{Clip=Id(200,"member")}}),
            Entry(actor,rigid with{ExactRow=rigid.ExactRow! with{ClipFrame=new(true,15,"fixture")}}),
            Entry(actor,rigid with{ExactRow=rigid.ExactRow! with{StoredItems=[item,item]}}),
            Entry(actor,WithItem(item with{Target=target with{Kind=(MovieStoredObjectTargetKind)99}})),
            Entry(actor,WithItem(item with{Target=target with{AliasKey=999}})),
            Entry(actor,WithItem(item with{Target=target with{ObjectGuid=101}})),
            Entry(actor,WithItem(item with{Target=target with{Context=new(MovieAliasTargetContextStatus.Text,0,"remote",100)}})),
            Entry(actor,WithItem(item with{Model=model with{CatalogSha256=null}})),
            Entry(actor,WithItem(item with{Tracks=item.Tracks with{ClipSha256=null}})),
            Entry(actor,WithItem(item with{Tracks=item.Tracks with{Keys=[0,0]}})),
            Entry(actor,WithItem(item with{MatchingTrackNodes=[child with{}]})),
            Entry(actor,WithItem(item with{Model=model with{Nodes=[root,child with{Identity=Id(21,"foreign")} ]}})),
            Entry(actor,WithItem(item with{Model=model with{SkeletonCount=1}}))
        ];
        foreach(var bad in refused)if(Find(bad) is not null)throw new InvalidOperationException("Unqualified mixed metadata admitted.");
        Check(true,$"{refused.Length} partial, malformed, unknown-kind, ambiguous, foreign, graph/parent/profile/source refusals");
        Check(CinematicMixedPreviewPlanner.TryPlan(entry,_=>null) is null&&
            CinematicMixedPreviewPlanner.TryPlan(entry,row=>row.Keys.Primary==11?actorBinding with{StrictAnchor=false}:null) is null&&
            CinematicMixedPreviewPlanner.TryPlan(entry,row=>row.Keys.Primary==11?actorBinding with{Skeleton=Id(7,"wrong")}:null) is null,
            "character binding must be strict and member-owned");
        Check(CinematicMixedPreviewPlanner.TryPlan(Entry(actor,rigid,Clock(2,33,1,4)),
            row=>row.Keys.Primary==11?actorBinding:row.Keys.Primary==33?actorBinding with{ObjectGuid=303}:null) is null,
            "multiple qualified actor roles require explicit future selection");
        var extraTarget=target with{AliasKey=33,ObjectGuid=303};
        Check(Find(Entry(actor,rigid,Clock(2,33,1,4,item with{Target=extraTarget}))) is null,"multiple qualified item roles require explicit future selection");

        var thirdTarget=target with{AliasKey=44,ObjectGuid=404};
        var second=Clock(2,33,1,4,item with{Target=extraTarget});
        var third=Clock(3,44,2.5,4,item with{Target=thirdTarget});
        CinematicMixedPreviewGroupPlan? Group(CinematicCutsceneEntry e)=>CinematicMixedPreviewPlanner.TryPlanGroup(e,Bind);
        var reference=new MovieAliasEntry(77,"address",1203);
        MovieAddressNumber Scalar(double value)=>new(value,QdPropertyNumberEncoding.Float32,0,42);
        var anchor=new MovieStoredAddress(505,1100,1140,1170,new(Scalar(1),Scalar(2),Scalar(3),Scalar(1),1180),
            new(Scalar(0),Scalar(0),Scalar(0),1220),new(null,null,null,null,1260)){LiteralTransformOnly=true};
        var local=new MovieLocalCharacter(11,77,101,"first",new(Script,510,8),new(350,101,390,target.Context),
            new(5,new(Script,680,1),new(Script,688,2)),anchor);
        CinematicCutsceneActionClock LocalClock(CinematicCutsceneActionClock c,MovieLocalCharacter? character=null)=>
            c with{Start=1,End=4,ExactRow=c.ExactRow! with{Keys=new(c.RoleKey,77),PlainStoredOffset=true,RelativeRole=reference,
                LocalCharacter=character,StoredItems=c.ExactRow.StoredItems.Select(i=>i with{
                    Target=i.Target with{Kind=MovieStoredObjectTargetKind.Fallback}}).ToArray()}};
        var primary=LocalClock(actor,local);
        var alternate=LocalClock(Clock(2,33,1,4),local with{AliasKey=33,ObjectGuid=303,Label="second"});
        var absent=LocalClock(Clock(1,22,1,4,item with{Tracks=new(Hash,3,[0,7,8],"missing"),MatchingTrackNodes=[]}));
        var visible=LocalClock(third);
        CinematicOverlapCensus.Binding? MixedBind(CinematicActionReference row)=>row.LocalCharacter is {} a?
            actorBinding with{ObjectGuid=a.ObjectGuid}:null;
        CinematicMixedPreviewGroupPlan? LocalPlan(params CinematicCutsceneActionClock[] clocks)=>
            CinematicMixedPreviewPlanner.TryPlanGroup(Entry(clocks),MixedBind);
        var subset=LocalPlan(alternate,visible,absent,primary);
        Check(subset is {Items.Count:1,Actor.ActionIndex:0,SecondActor.Clock.ActionIndex:2,OmittedRoles.Count:1}&&subset.Items[0].Item==visible&&
            subset.OmittedRoles[0].Contains("00000008")&&subset.CoverageLabel=="Partial roles · 3 of 4",
            "partial fallback retains both characters and the matched item with only the missing key omitted");
        var extraActor=LocalClock(Clock(1,88,1,4),local with{AliasKey=88,ObjectGuid=808,Label="third"});
        Check(LocalPlan(primary,alternate,visible,extraActor)==null&&
            LocalPlan(primary,visible,alternate with{ExactRow=alternate.ExactRow! with{
                LocalCharacter=alternate.ExactRow.LocalCharacter! with{ObjectGuid=local.ObjectGuid}}})==null,
            "a third character or repeated character GUID cannot be silently omitted");
        Check(CinematicMixedPreviewPlanner.TryPlan(Entry(primary,visible,absent,alternate),MixedBind)==null&&
            LocalPlan(primary,absent)==null,"no implicit legacy subset and no preview without a matched prop");
        Check(LocalPlan(primary,visible,alternate with{ExactRow=alternate.ExactRow! with{
            LocalCharacter=alternate.ExactRow.LocalCharacter! with{Address=anchor with{ObjectGuid=77}}}})==null&&
            LocalPlan(primary,visible with{Start=1.5})==null&&
            LocalPlan(primary,visible with{ExactRow=visible.ExactRow! with{PlainStoredOffset=false}})==null&&
            LocalPlan(primary,visible with{ExactRow=visible.ExactRow! with{RelativeRole=null}})==null,
            "different address, timing, altered offset profile or missing alias cannot be omitted");
        var stale=absent.ExactRow!.StoredItems.Single();
        Check(LocalPlan(primary,visible,absent with{ExactRow=absent.ExactRow with{StoredItems=[stale with{
            Model=model with{CatalogSha256=null}}]}})==null&&
            LocalPlan(primary,visible,absent with{ExactRow=absent.ExactRow with{StoredItems=[stale with{
                Tracks=new(Hash,3,[0u,7u,7u],"duplicate")}]}})==null,
            "partial admission cannot hide stale or duplicate item proofs");
        var two=Group(Entry(actor,rigid,second));
        Check(two is {Start:2,End:4,Items.Count:2}&&two.Items.Select(p=>p.Item.ActionIndex).SequenceEqual([1,2]),
            "explicit group retains two unique rigid roles instead of selecting the first");
        var three=Group(Entry(third,actor,second,rigid));
        Check(three is {Start:2.5,End:4,Items.Count:3}&&three.Items.Select(p=>p.Item.ActionIndex).SequenceEqual([1,2,3])&&
            three.Items.Select(p=>p.ItemLink.Target.ObjectGuid).Distinct().Count()==3&&
            three.Items.Select(p=>p.ItemLink.Model.Catalog).Distinct().Count()==1&&three.Contains(Math.BitDecrement(4d))&&!three.Contains(4),
            "three distinct stored objects may share one exact catalog and retain common clock");
        Check(Group(Entry(actor,rigid)) is {Start:2,End:4,Items.Count:1}&&Find(Entry(actor,rigid,second,third)) is null,
            "single-item legacy admission unchanged; group path is explicit");
        Check(Group(Entry(actor,rigid,second with{Start=4,End=5})) is null,"group refuses partial time overlap instead of dropping a role");
        var duplicateGuid=Clock(2,33,1,4,item with{Target=extraTarget with{ObjectGuid=target.ObjectGuid}});
        Check(Group(Entry(actor,rigid,duplicateGuid)) is null,"different aliases may not double-count the same object GUID");
        var contradictoryCatalog=Clock(2,33,1,4,item with{Target=extraTarget,Model=model with{CatalogSha256=new string('b',64)}});
        Check(Group(Entry(actor,rigid,contradictoryCatalog)) is null,"shared catalog proof must agree across roles");
        var secondConflict=Clock(4,33,3,3.5,item with{Target=extraTarget});
        Check(Group(Entry(actor,rigid,second,third,secondConflict)) is {Start:2.5,End:3,Items.Count:3},
            "group ends before any selected same-role ambiguity without bridging");
        var tooMany=Clock(4,55,1,4,item with{Target=target with{AliasKey=55,ObjectGuid=505}});
        Check(Group(Entry(actor,rigid,second,third,tooMany)) is null,"bounded group refuses more than three roles");
        var groupEntry=Entry(actor,rigid,second,third);
        var groupCensus=CinematicMixedPreviewCensus.Scan([groupEntry,entry],Bind,censusBudget,includeGroups:true);
        Check(groupCensus.Complete&&groupCensus.Candidates.SequenceEqual([groupEntry,entry])&&groupCensus.GroupPlans.Count==2&&
            ReferenceEquals(groupCensus.GroupPlans[0].Entry,groupEntry)&&groupCensus.GroupPlans[0].Items.Count==3&&
            ReferenceEquals(groupCensus.GroupPlans[1].Entry,entry)&&groupCensus.GroupPlans[1].Items.Count==1,
            "explicit group census retains all selected roles in candidate order");
        var legacyCensus=CinematicMixedPreviewCensus.Scan([groupEntry,entry],Bind,censusBudget);
        Check(legacyCensus.Candidates.SequenceEqual([entry])&&legacyCensus.GroupPlans.Count==0&&censusBudget.UsedBytes==0,
            "legacy census remains single item and scratch is released");
        var cappedGroup=CinematicMixedPreviewCensus.Scan([groupEntry,entry],Bind,censusBudget,maximumLists:1,includeGroups:true);
        Check(!cappedGroup.Complete&&cappedGroup.GroupPlans.Count==1&&cappedGroup.GroupPlans[0].Items.Count==3,
            "group census cap preserves complete observed groups");
        Check(Group(Entry(actor,rigid,second) with{Complete=false}) is null&&Group(Entry(actor,rigid,second with{End=double.NaN})) is null,
            "group retains complete clock/provenance gate");
        Check(CinematicMixedPreviewPlanner.TryPlan(entry,_=>actorBinding) is null,"same row cannot be both a character and item source");
        var contradicted=item with{Model=model with{CatalogSha256=new string('b',64)}};
        Check(Find(Entry(actor,rigid,Clock(2,22,5,6,contradicted))) is null,"same item declaration cannot carry contradictory catalog digest");
        Check(CinematicMixedPreviewPlanner.TryPlan(entry,row=>row.Keys.Primary==11?actorBinding with{Catalog=model.Catalog}:null) is null,
            "one catalog cannot simultaneously certify skinned and standalone sources");

        // A known secondary alias is retained as unresolved context, never used to derive placement.
        var relative=rigid with{ExactRow=rigid.ExactRow! with{Keys=new(22,99)}};
        Check(Find(Entry(actor,relative)) is {} relativePlan&&relativePlan.Item.ExactRow!.Keys.Secondary==99,
            "secondary alias retained on exact row without any parent or composition claim");

        var many=Enumerable.Range(0,4096).Select(i=>new CinematicStoredNode(Id(20,$"node-{i}"),i==1?7u:0u,i==1?7u:0u,Hash)).ToArray();
        var large=item with{Model=model with{NodeCount=many.Length,Nodes=many},MatchingTrackNodes=[many[1]]};
        var capped=Entry([actor,..Enumerable.Range(1,17).Select(i=>Clock(i,22,2,5,large))]);
        Check(Find(capped) is null&&CinematicMixedPreviewPlanner.MaximumItemCandidateNodes==65536,"aggregate item node inspection cap");
        try{CinematicMixedPreviewPlanner.TryPlan(entry,Bind,new CancellationToken(true));throw new InvalidOperationException("cancel ignored");}
        catch(OperationCanceledException){Check(true,"cancellation honored");}
    }
}

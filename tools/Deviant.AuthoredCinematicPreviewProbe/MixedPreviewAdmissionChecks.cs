using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Animation;
using Deviant.Formats.Narrative;

internal static class MixedPreviewAdmissionChecks
{
    const BindingFlags Private=BindingFlags.NonPublic|BindingFlags.Instance;
    static string Hash(ReadOnlySpan<byte> value)=>Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    private static readonly SourceRevision Revision=new("fixture","stamp");
    static ResourceIdentity Id(long ordinal,string? path=null)=>new("fixture",ordinal,path);
    static object Invoke(MethodInfo method,object? owner,params object?[] args)
    {try{return method.Invoke(owner,args)!;}catch(TargetInvocationException error)when(error.InnerException is not null){System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error.InnerException).Throw();throw;}}
    static byte[] Action(ulong role,uint clip,float start,float end,uint mask=0,byte body=0,byte offset=0,byte attach=0)
    {
        using var m=new System.IO.MemoryStream();using var w=new System.IO.BinaryWriter(m);
        void T(ReadOnlySpan<byte> name,uint version){w.Write(name);w.Write(version);}
        w.Write(0xfbau);w.Write(6u);T("COM_CONT"u8,6);w.Write(0u);T("LOADCONT"u8,2);
        T("SCRIPT  "u8,5);w.Write(0u);w.Write(new byte[5]);
        T("SC_FRM_W"u8,0);w.Write(new byte[12]);T("MOVIEABC"u8,6);
        w.Write(start);w.Write(0f);w.Write(end);w.Write(new byte[44]);w.Write(0u);
        T("MPAA_CHK"u8,18);w.Write(role);w.Write(0ul);w.Write(0ul);w.Write(0xAABBCCDDu);w.Write((byte)0x80);w.Write((byte)0x81);
        w.Write(0xfa2u);w.Write(0xfa2u);w.Write(1u);
        T("ANIM_CHK"u8,15);w.Write(2033u);w.Write(clip);w.Write((byte)0);w.Write((byte)0);
        w.Write(1u);w.Write(1f);w.Write(0f);w.Write(90f);
        byte[] options=new byte[25];options[1]=body;options[20]=offset;
        BinaryPrimitives.WriteUInt32LittleEndian(options.AsSpan(12),0xFEED1234);
        BinaryPrimitives.WriteUInt32LittleEndian(options.AsSpan(16),mask);
        BinaryPrimitives.WriteUInt32LittleEndian(options.AsSpan(21),mask);
        w.Write(options);w.Write(0u);w.Write(new byte[6]);w.Write(0u);w.Write(0u);w.Write(0u);w.Write((byte)0);w.Write(0u);
        byte[] tail=new byte[16];tail[12]=attach;w.Write(tail);w.Write(0u);
        w.Flush();return m.ToArray();
    }
    private static (byte[] Bytes,MovieTimelineDocument Document,CinematicMixedPreviewPlan Plan) Fixture(uint mask=0,byte body=0,byte offset=0)
    {
        using var m=new System.IO.MemoryStream();using var w=new System.IO.BinaryWriter(m);
        w.Write("MOV_MISC"u8);w.Write(7u);w.Write(0u);w.Write(new byte[29]);
        w.Write("MOV_ELEM"u8);w.Write(1u);w.Write(2u);
        w.Write(Action(11,111,1000,3000));w.Write(Action(22,222,2000,4000,mask,body,offset));w.Flush();
        var bytes=m.ToArray();var doc=new MovieTimelineReader().Decode(4288,bytes,0);var script=Id(1);
        string sha=Hash(bytes),empty=Hash([]);
        var root=new CinematicStoredNode(Id(20,"node-0"),0,0,sha);var child=new CinematicStoredNode(Id(20,"node-1"),7,7,sha);
        var model=new CinematicStoredCatalogSource(Id(19),sha,Id(20),0,2,0,0,1,[root,child],"fixture");
        var target=new MovieStoredObjectTarget(22,MovieStoredObjectTargetKind.Direct,202,"item",new(MovieAliasTargetContextStatus.Numeric,0,ValueOffset:2),19,2,3,4,5);
        var link=new CinematicStoredItemLink(target,model,new(sha,2,[0u,7u],"fixture"),[child]);
        var clocks=doc.Actions.Select(a=>
        {
            var row=new CinematicActionReference(script,sha,a.StartOffset,a.EndOffset,Hash(a.EncodedAction.Span),"clip",a.StoredAliasKeys!.Value,
                a.AnimationReference!.Value,Id(200+a.Index),new(true,14,"fixture"),MovieAliasResolutionStatus.Unique,
                new MovieAliasEntry(a.StoredAliasKeys.Value.Primary,"role",0),null,null,null,bytes.Length,empty)
                {StoredItems=a.Index==1?[link]:[]};
            return new CinematicCutsceneActionClock(a.Index,row.Keys.Primary,a.PhysicalTiming.StartSeconds,a.PhysicalTiming.EndSeconds,
                AuthoredCinematicSegmentSpec.FromAction(a)!=null,row){OverlapProfile=CinematicOverlapCensus.ClassifyProfile(a.AnimationPlaybackProfile)};
        }).ToArray();
        var entry=new CinematicCutsceneEntry(Revision,script,sha,bytes.Length,empty,0,doc.ListEnd,doc.ListSha256,"fixture",
            2,2,true,2,clocks.Select(c=>c.ExactRow!).ToArray())
            {Activity=new(clocks.Min(c=>c.Start!.Value),clocks.Max(c=>c.End!.Value),clocks)};
        var actor=new CinematicOverlapCensus.Binding(101,Id(5),Id(6),Id(6,"rig"),Id(6,"node-array"),true);
        return(bytes,doc,CinematicMixedPreviewPlanner.TryPlan(entry,row=>row.Keys.Primary==11?actor:null)??throw new InvalidOperationException("Synthetic mixed plan unavailable."));
    }

    internal static void Run()
    {
        void Check(bool ok,string label){if(!ok)throw new InvalidOperationException(label);Console.WriteLine("PASS mixed admission: "+label);}
        var proofMethod=typeof(CinematicMixedPreviewSession).GetMethod("RevalidateStoredList",BindingFlags.NonPublic|BindingFlags.Static)!;
        object Proof(CinematicMixedPreviewPlan plan,byte[] bytes,CancellationToken ct=default)=>Invoke(proofMethod,null,plan,bytes,ct);
        var fixture=Fixture();var plan=fixture.Plan;
        Check(Proof(plan,fixture.Bytes)!=null&&fixture.Document.Actions[1].AnimationPlaybackProfile is {UnknownScalarBits:0xFEED1234,RawMpaaMode:0xAABBCCDD},"fresh actual list/action/clock proof; harmless opaque fields retained");
        static bool Refuse(Action operation)
        {
            try{operation();return false;}catch(InvalidDataException){return true;}catch(ArchiveException error)when(error.Code=="SourceChanged"){return true;}
        }
        byte[] corrupt=fixture.Bytes.ToArray();corrupt[^1]^=1;
        Check(Refuse(()=>Proof(plan,corrupt)),"stale source digest refusal");
        var badClock=plan.Item with{Start=plan.Item.Start!.Value+.1};
        var wrong=plan with{Item=badClock,Entry=plan.Entry with{Activity=plan.Entry.Activity! with{Actions=[plan.Actor,badClock]}}};
        Check(Refuse(()=>Proof(wrong,fixture.Bytes))&&Refuse(()=>Proof(plan with{Start=plan.Start+.1},fixture.Bytes)),
            "fresh clock and exact interval boundaries refuse altered retained values");
        var masked=Fixture(mask:2);
        Check(Refuse(()=>Proof(masked.Plan,masked.Bytes)),"fresh rigid mask refused rather than inferred");
        foreach(var stored in new[]{Fixture(body:1),Fixture(offset:1),Fixture(body:1,offset:1)})
            Check(Proof(stored.Plan,stored.Bytes)!=null,"known retarget/offset flag preserves isolated source clip; no runtime transform inferred");
        var profile=fixture.Document.Actions[1].AnimationPlaybackProfile!;
        var layout=typeof(CinematicMixedPreviewGroupSession).Assembly.GetType("Deviant.Browser.CinematicMixedStoredLayout");
        Check(layout!=null&&typeof(CinematicMixedPreviewGroupSession).GetMethod("GetStoredLayoutAsync")!=null,
            "optional stored-address estimate available on mixed groups");
        var place=layout!.GetMethod("Place",BindingFlags.Static|BindingFlags.NonPublic)!;
        var allowed=layout.GetMethod("Supported",BindingFlags.Static|BindingFlags.NonPublic)!;
        var plain=profile with{BodyRetarget=1,UseAnimOffset=1,RawMpaaFlag1=1,RawMpaaFlag2=1,LayerPriority=-1,UnknownScalarBits=0x3f800000};
        bool Candidate(MovieAnimationPlaybackProfile p)=>(bool)Invoke(allowed,null,p);
        Check(Candidate(plain)&&new[]{plain with{UseAnimOffset=0},plain with{BodyRetarget=0},plain with{AnimMask=2,SecondaryMaskRaw=2},
            plain with{AttachAtStart=1},plain with{DetachAtEnd=1},plain with{Absolute=1},plain with{StartBlendEnabled=1},
            plain with{RawMpaaFlag1=0},plain with{Mirror=1},plain with{SecondaryMaskRaw=8}}.All(p=>!Candidate(p)),
            "strict placement requires plain relative animation and rejects masks, attachment, offsets disabled or blending");
        Matrix4x4 Place(Matrix4x4 m,Matrix4x4 a)=>(Matrix4x4)Invoke(place,null,m,a);
        var anchor=Matrix4x4.CreateRotationZ(MathF.PI/2)*Matrix4x4.CreateTranslation(10,20,0);
        var ownerMatrix=Matrix4x4.CreateTranslation(2,0,0);
        var point=new Vector3(1,2,0);
        Check(Vector3.Distance(Vector3.Transform(point,Place(ownerMatrix,anchor)),new(8,23,0))<1e-5f&&
            Vector3.Distance(Vector3.Transform(point,Place(anchor,ownerMatrix)),new(10,21,0))<1e-5f&&
            Vector3.Distance(Vector3.Transform(point,Place(ownerMatrix*ownerMatrix,anchor)),new(8,25,0))<1e-5f,
            "noncommuting owner then address exactly once");
        Check(new[]{Matrix4x4.CreateScale(-1,1,1),Matrix4x4.CreateScale(2,.5f,1),ownerMatrix with{M12=.2f},
            ownerMatrix with{M41=float.NaN},ownerMatrix with{M14=.01f},ownerMatrix with{M22=float.PositiveInfinity}}.All(m=>
            Refuse(()=>Place(m,anchor))&&Refuse(()=>Place(ownerMatrix,m))),"non-rigid, non-finite and non-affine inputs rejected on either side");
        var rigidProfile=typeof(CinematicMixedPreviewSession).GetMethod("StrictRigidProfile",BindingFlags.NonPublic|BindingFlags.Static)!;
        bool Strict(MovieAnimationPlaybackProfile p)=>(bool)Invoke(rigidProfile,null,p);
        Check(Strict(profile)&&new[]{profile with{AttachAtStart=1},profile with{DetachAtStart=1},profile with{AttachAtEnd=1},
            profile with{DetachAtEnd=1},profile with{Absolute=1},profile with{Mirror=1},profile with{StartBlendEnabled=1},profile with{BodyRetarget=2},profile with{UseAnimOffset=2}}
            .All(p=>!Strict(p)),"all stored attach/detach, absolute, mirror and transition requests refused");
        try{Proof(plan,fixture.Bytes,new CancellationToken(true));throw new InvalidOperationException("cancel ignored");}
        catch(OperationCanceledException){Check(true,"fresh list proof cancellation");}

        var actorSpec=AuthoredCinematicSegmentSpec.FromAction(fixture.Document.Actions[0])!;
        var itemSpec=AuthoredCinematicSegmentSpec.FromAction(fixture.Document.Actions[1])!;
        var timing=new AnimationVersion14Timing(121,1f/30f,4f);
        var actorSegment=actorSpec.Bind(timing)!;var itemSegment=itemSpec.Bind(timing)!;
        var budget=new AssetMemoryBudget(2L*1024*1024);
        var part=new MeshPrimitive("actor",PrimitiveTopology.Triangles,[Vector3.Zero,Vector3.UnitX,Vector3.UnitY],[0u,1u,2u],
            IndexElementFormat.UInt32,[]);
        var frameCtor=typeof(ModelAnimationFrame).GetConstructors(Private).Single();
        var samplerType=typeof(CinematicMixedPreviewSession).Assembly.GetType("Deviant.Browser.MixedPreviewFrameSampler")!;
        var ctor=samplerType.GetConstructors(Private).Single();var sampleMethod=samplerType.GetMethod("SampleAt",Private)!;
        int actorCalls=0,itemCalls=0,currentCalls=0,disposed=0;
        bool staleBefore=false,staleAfter=false,failItem=false,wrongItem=false,nonfinite=false,nonAffine=false,foreignActor=false;
        CancellationTokenSource? cancelAfterActor=null;
        var fault=new InvalidDataException("synthetic item decoder failure");
        Action ensure=()=>{
            currentCalls++;
            if(staleBefore||staleAfter&&currentCalls==2)throw new ArchiveException("SourceChanged","fixture stale");
        };
        Func<float,CancellationToken,ModelAnimationFrame> makeActor=(seconds,ct)=>{
            ct.ThrowIfCancellationRequested();actorCalls++;
            var result=(ModelAnimationFrame)frameCtor.Invoke([foreignActor?new SourceRevision("foreign","stamp"):Revision,
                new Dictionary<string,MeshPrimitive>{{"actor",part}},budget.Reserve(1024,"fixture actor frame")]);
            cancelAfterActor?.Cancel();return result;
        };
        Func<float,CancellationToken,IReadOnlyDictionary<string,Matrix4x4>> makeItem=(seconds,ct)=>{
            ct.ThrowIfCancellationRequested();itemCalls++;if(failItem)throw fault;
            return new Dictionary<string,Matrix4x4>{{wrongItem?"wrong":"item",nonfinite?Matrix4x4.Identity with{M41=float.NaN}:nonAffine?Matrix4x4.Identity with{M14=.5f}:Matrix4x4.CreateTranslation(seconds,0,0)}};
        };
        var owner=new CountDispose(()=>disposed++);
        var sampler=(IDisposable)ctor.Invoke([plan,actorSegment,itemSegment,new[]{"item"},2,budget,ensure,makeActor,makeItem,
            new IDisposable[]{budget.Reserve(512,"fixture owner"),owner}]);
        CinematicMixedPreviewFrame Sample(double time,CancellationToken ct=default)=>(CinematicMixedPreviewFrame)Invoke(sampleMethod,sampler,time,ct);
        long held=budget.UsedBytes;
        using(var frame=Sample(plan.Start))
        {
            Check(frame.TimelineSeconds==plan.Start&&frame.ActorSourceSeconds==actorSegment.SourceSeconds(plan.Start-actorSegment.TimelineStart)&&
                frame.ItemSourceSeconds==itemSegment.SourceSeconds(plan.Start-itemSegment.TimelineStart)&&
                frame.ActorClip==plan.Actor.ExactRow!.Clip&&frame.ItemClip==plan.Item.ExactRow!.Clip&&
                frame.ItemPrimitiveTransforms["item"].M41==frame.ItemSourceSeconds&&frame.ActorPose.Primitives.Count==1,
                "one absolute stored time with two exact independent source clocks and identities");
            Check(currentCalls==2&&actorCalls==1&&itemCalls==1&&budget.UsedBytes>held,"both sources checked before and after atomic pair");
        }
        Check(budget.UsedBytes==held,"atomic frame releases actor and item memory");
        using(var last=Sample(Math.BitDecrement(plan.End)))Check(last.TimelineSeconds==Math.BitDecrement(plan.End),"predecessor remains exact absolute frame");
        try{using var invalid=Sample(plan.End);throw new InvalidOperationException("exclusive end admitted");}
        catch(ArgumentOutOfRangeException){Check(true,"exclusive end never publishes either tile");}

        void NoLeak(string label){Check(budget.UsedBytes==held,label);}
        currentCalls=0;int beforeActor=actorCalls;staleBefore=true;
        Check(Refuse(()=>Sample(plan.Start))&&actorCalls==beforeActor,"stale source before preparation publishes nothing");
        staleBefore=false;NoLeak("stale preflight leaves ledger unchanged");
        currentCalls=0;staleAfter=true;
        Check(Refuse(()=>Sample(plan.Start)),"stale source after both preparations refuses pair");
        staleAfter=false;NoLeak("late stale refusal disposes actor and item frame reservations");
        failItem=true;
        try{using var invalid=Sample(plan.Start);throw new InvalidOperationException("item fault hidden");}
        catch(InvalidDataException error)when(ReferenceEquals(error,fault)){Check(true,"exact item error propagates; no partial actor receipt");}
        failItem=false;NoLeak("item fault releases previously prepared actor");
        wrongItem=true;Check(Refuse(()=>Sample(plan.Start)),"wrong rigid primitive key refused");wrongItem=false;
        nonfinite=true;Check(Refuse(()=>Sample(plan.Start)),"nonfinite rigid matrix refused");nonfinite=false;
        nonAffine=true;Check(Refuse(()=>Sample(plan.Start)),"non-affine rigid matrix refused");nonAffine=false;
        foreignActor=true;Check(Refuse(()=>Sample(plan.Start)),"foreign actor revision refused");foreignActor=false;NoLeak("invalid pair receipts release all frame memory");
        try{using var invalid=Sample(plan.Start,new CancellationToken(true));throw new InvalidOperationException("cancel ignored");}
        catch(OperationCanceledException){Check(true,"pre-cancel publishes nothing");}
        using(var cancellation=new CancellationTokenSource())
        {
            cancelAfterActor=cancellation;int beforeItem=itemCalls;
            try{using var invalid=Sample(plan.Start,cancellation.Token);throw new InvalidOperationException("late cancel ignored");}
            catch(OperationCanceledException){Check(itemCalls==beforeItem,"cancel after actor preparation never samples item");}
            finally{cancelAfterActor=null;}
        }
        NoLeak("cancellation releases prepared actor and reserved item");
        var retained=Sample(plan.Start);retained.Dispose();retained.Dispose();
        try{_=retained.ItemPrimitiveTransforms;throw new InvalidOperationException("disposed frame readable");}
        catch(ObjectDisposedException){Check(true,"disposed atomic frame cannot expose item data");}
        sampler.Dispose();sampler.Dispose();
        Check(disposed==1&&budget.UsedBytes==0,"session source owners released once, zero ledger");
        try{using var invalid=Sample(plan.Start);throw new InvalidOperationException("disposed sampler admitted frame");}
        catch(ObjectDisposedException){Check(true,"disposed session refuses any new frame");}

        // The same sampler contract used by the real group session. Each
        // item has an independent stored clock and may reuse primitive keys.
        var groupSamplerType=typeof(CinematicMixedPreviewSession).Assembly.GetType("Deviant.Browser.MixedGroupFrameSampler")!;
        var groupCtor=groupSamplerType.GetConstructors(Private).Single();
        var sampleGroup=groupSamplerType.GetMethod("SampleAt",Private)!;
        var segCtor=typeof(AuthoredCinematicSegment).GetConstructors(Private).Single();
        foreach(bool twoActors in new[]{false,true})
        for(int count=1;count<=3;count++)
        {
            var itemPlans=Enumerable.Range(0,count).Select(i=>
            {
                ulong role=22UL+(ulong)i;
                var link=plan.ItemLink with{Target=plan.ItemLink.Target with{AliasKey=role,ObjectGuid=202UL+(ulong)i}};
                var clock=plan.Item with{ActionIndex=i+1,RoleKey=role,Start=plan.Item.Start!.Value-i*.375,
                    ExactRow=plan.Item.ExactRow! with{Keys=new(role,0),Clip=Id(201+i),StoredItems=[link]}};
                return new CinematicMixedItemPlan(clock,link);
            }).ToArray();
            var groupPlan=new CinematicMixedPreviewGroupPlan(plan.Entry,plan.Actor,plan.ActorBinding,itemPlans,plan.Start,plan.End);
            var otherClock=plan.Actor with{RoleKey=99,ActionIndex=5,ExactRow=plan.Actor.ExactRow! with{Keys=new(99,0),Clip=Id(501)}};
            if(twoActors)groupPlan=groupPlan with{SecondActor=new(otherClock,plan.ActorBinding with{ObjectGuid=909})};
            var segments=itemPlans.Select(i=>(AuthoredCinematicSegment)segCtor.Invoke([i.Item.Start!.Value,i.Item.End!.Value,0f,1f,0f,4f,0d])).ToArray();
            int sourceChecks=0,actorSamples=0,ownerReleases=0;var itemSamples=new int[count];
            bool failLast=false,staleLate=false,badKey=false,badMatrix=false,nonAffineLast=false,foreign=false;
            CancellationTokenSource? cancel=null;
            var itemFunctions=Enumerable.Range(0,count).Select(i=>(Func<float,CancellationToken,IReadOnlyDictionary<string,Matrix4x4>>)((seconds,ct)=>{
                ct.ThrowIfCancellationRequested();itemSamples[i]++;
                if(i==count-1&&failLast)throw fault;
                if(i==0)cancel?.Cancel();
                return new Dictionary<string,Matrix4x4>{{i==count-1&&badKey?"foreign":"item",
                    i==count-1&&badMatrix?Matrix4x4.Identity with{M41=float.NaN}:
                    i==count-1&&nonAffineLast?Matrix4x4.Identity with{M14=.5f}:Matrix4x4.CreateTranslation(seconds,i,0)}};
            })).ToArray();
            Func<float,CancellationToken,ModelAnimationFrame> groupActor=(seconds,ct)=>{
                ct.ThrowIfCancellationRequested();actorSamples++;
                return (ModelAnimationFrame)frameCtor.Invoke([foreign?new SourceRevision("foreign","stamp"):Revision,
                    new Dictionary<string,MeshPrimitive>{{"actor",part}},budget.Reserve(1024,"fixture group actor")]);
            };
            bool rejectSecond=false;int secondSamples=0;
            Func<float,CancellationToken,ModelAnimationFrame> sampleSecond=(seconds,ct)=>
            {
                secondSamples++;ct.ThrowIfCancellationRequested();
                if(rejectSecond)throw fault;
                return (ModelAnimationFrame)frameCtor.Invoke([Revision,
                    new Dictionary<string,MeshPrimitive>{{"actor",part}},budget.Reserve(1024,"second group actor")]);
            };
            var groupOwners=new IDisposable[]{budget.Reserve(512,"fixture group owner"),new CountDispose(()=>ownerReleases++)};
            Action? volumeCheck=null;
            using var groupSampler=(IDisposable)groupCtor.Invoke([groupPlan,actorSegment,segments,
                Enumerable.Range(0,count).Select(_=>new[]{"item"}).ToArray(),Enumerable.Repeat(2,count).ToArray(),
                budget,(Action)(()=>{sourceChecks++;volumeCheck?.Invoke();if(staleLate&&sourceChecks==2)throw new ArchiveException("SourceChanged","fixture late stale");}),
                groupActor,itemFunctions,groupOwners,twoActors?actorSegment:null,twoActors?sampleSecond:null]);
            CinematicMixedPreviewGroupFrame? Group(double seconds,CancellationToken ct=default)=>
                (CinematicMixedPreviewGroupFrame?)Invoke(sampleGroup,groupSampler,seconds,ct);
            long groupHeld=budget.UsedBytes;
            using(var all=Group(groupPlan.Start))
            {
                Check(all is not null&&all.TimelineSeconds==groupPlan.Start&&all.ActorClip==plan.Actor.ExactRow!.Clip&&
                    all.ActorPose.Revision==Revision&&all.Items.Count==count&&all.Items.Select(i=>i.Plan.Item.ActionIndex).SequenceEqual(Enumerable.Range(1,count)),
                    $"group {count}: exact actor and every selected item published together");
                Check(twoActors?all!.SecondActor is {} other&&ReferenceEquals(other.Plan,groupPlan.SecondActor)&&
                    other.Clip==Id(501)&&!ReferenceEquals(other.Pose,all.ActorPose)&&other.SourceSeconds==all.ActorSourceSeconds&&secondSamples==1:
                    all!.SecondActor==null&&secondSamples==0,"independent character frame and clip identity");
                Check(all!.Items.Select((i,j)=>i.Clip==itemPlans[j].Item.ExactRow!.Clip&&
                    i.SourceSeconds==segments[j].SourceSeconds(groupPlan.Start-segments[j].TimelineStart)&&
                    i.PrimitiveTransforms["item"]==Matrix4x4.CreateTranslation(i.SourceSeconds,j,0)).All(x=>x)&&
                    sourceChecks==2&&actorSamples==1&&itemSamples.All(n=>n==1),$"group {count}: independent clocks, same primitive key and source checks");
            }
            Check(budget.UsedBytes==groupHeld,$"group {count}: whole frame memory released");
            if(twoActors)
            {
                rejectSecond=true;
                try{using var invalid=Group(groupPlan.Start);throw new InvalidOperationException("second failure hidden");}
                catch(InvalidDataException error)when(ReferenceEquals(error,fault))
                {Check(budget.UsedBytes==groupHeld&&itemSamples.All(n=>n==1),"second actor failure releases first and samples no props");}
                rejectSecond=false;
            }
            using(var last=Group(Math.BitDecrement(groupPlan.End)))Check(last!.TimelineSeconds==Math.BitDecrement(groupPlan.End),$"group {count}: exact terminal predecessor");
            try{using var invalid=Group(groupPlan.End);throw new InvalidOperationException("group endpoint admitted");}
            catch(ArgumentOutOfRangeException){Check(true,$"group {count}: exclusive endpoint publishes nothing");}
            failLast=true;
            try{using var invalid=Group(groupPlan.Start);throw new InvalidOperationException("last item error hidden");}
            catch(InvalidDataException error)when(ReferenceEquals(error,fault)){Check(budget.UsedBytes==groupHeld,$"group {count}: last-item failure releases actor and prior items");}
            failLast=false;sourceChecks=0;staleLate=true;
            Check(Refuse(()=>Group(groupPlan.Start))&&budget.UsedBytes==groupHeld,$"group {count}: late stale source rejects complete prepared frame");staleLate=false;
            badKey=true;Check(Refuse(()=>Group(groupPlan.Start)), $"group {count}: missing exact primitive refused");badKey=false;
            badMatrix=true;Check(Refuse(()=>Group(groupPlan.Start)), $"group {count}: nonfinite matrix refused");badMatrix=false;
            nonAffineLast=true;Check(Refuse(()=>Group(groupPlan.Start)), $"group {count}: non-affine matrix refused");nonAffineLast=false;
            foreign=true;Check(Refuse(()=>Group(groupPlan.Start))&&budget.UsedBytes==groupHeld,$"group {count}: foreign actor refused without leak");foreign=false;
            using(var ct=new CancellationTokenSource())
            {
                cancel=ct;var previousCalls=itemSamples.ToArray();
                try{using var invalid=Group(groupPlan.Start,ct.Token);throw new InvalidOperationException("late cancellation ignored");}
                catch(OperationCanceledException){Check(itemSamples.Skip(1).SequenceEqual(previousCalls.Skip(1))&&budget.UsedBytes==groupHeld,$"group {count}: mid-item cancellation stops remaining sources and frees memory");}
                finally{cancel=null;}
            }
            if(twoActors&&count==1)MixedVolumeChecks.Run(Check,verify=>
            {
                // Each source boundary joins both actors' volume checks. A cancellation
                // there must suppress publication and release any partially made pose.
                foreach(int stop in new[]{0,1,2})
                {
                    using var ct=new CancellationTokenSource();
                    int barriers=0,initialActors=actorSamples;
                    volumeCheck=()=>{verify();if(++barriers==stop)ct.Cancel();};
                    if(stop==0)ct.Cancel();
                    try{using var invalid=Group(groupPlan.Start,ct.Token);throw new InvalidOperationException("cancelled group published");}
                    catch(OperationCanceledException error)when(error.CancellationToken==ct.Token)
                    {
                        Check(barriers==stop&&actorSamples==initialActors+(stop==2?1:0)&&budget.UsedBytes==groupHeld,
                            $"cancel at volume boundary {stop} releases the frame");
                    }
                }
                volumeCheck=verify;
                using(var again=Group(groupPlan.Start))Check(again?.SecondActor!=null,"actor checks recover after cancellation");
                volumeCheck=null;
            });
            var done=Group(groupPlan.Start)!;done.Dispose();done.Dispose();
            try{_=done.Items;throw new InvalidOperationException("disposed group readable");}
            catch(ObjectDisposedException){Check(true,$"group {count}: disposed group cannot expose items");}
            groupSampler.Dispose();groupSampler.Dispose();
            Check(ownerReleases==1&&budget.UsedBytes==0,$"group {count}: all retained owners released once");
            try{using var invalid=Group(groupPlan.Start);throw new InvalidOperationException("disposed group sampler accepted frame");}
            catch(ObjectDisposedException){Check(true,$"group {count}: disposed sampler refuses new frame");}
        }

    }
    private sealed class CountDispose(Action done):IDisposable{public void Dispose()=>done();}
}

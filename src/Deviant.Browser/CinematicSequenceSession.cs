using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>One exact retained cutscene selection. Candidate eligibility is not actual pose qualification.</summary>
public sealed class CinematicSequenceRequest
{
    public CinematicCutsceneEntry Entry { get; }
    public IReadOnlyList<AuthoredCinematicClipRequest> Candidates { get; }
    internal IReadOnlyList<AuthoredCinematicClipRequest> ExperimentalCandidates {get;}
    internal AuthoredCinematicClipRequest? SingleActorAnchor {get;}
    internal bool Sequential {get;private init;}
    private CinematicSequenceRequest(CinematicCutsceneEntry entry,IReadOnlyList<AuthoredCinematicClipRequest> candidates,IReadOnlyList<AuthoredCinematicClipRequest> experimental,AuthoredCinematicClipRequest? singleAnchor){Entry=entry;Candidates=candidates;ExperimentalCandidates=experimental;SingleActorAnchor=singleAnchor;}
    public static ulong? CandidateObjectGuid(CinematicActionReference action,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility)
    {var role=registry.ForAction(action);return AuthoredCinematicClipRequest.CanAttempt(role,compatibility.ForAction(action,registry))?role!.ObjectGuid:null;}
    public static bool CanAttempt(CinematicCutsceneEntry entry,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility)
    {
        if(entry.Activity is not null||entry.SingleRoleOverlapActivity is not null)
        {
            try{return CinematicSequenceDiscovery.Describe(entry,a=>CandidateObjectGuid(a,registry,compatibility)) is not null||ChooseSingle(entry,registry,compatibility).Anchor is not null;}
            catch(InvalidDataException){return false;}
        }
        // Optional summary unavailable: preserve the existing exact on-demand admission path.
        return entry.Complete&&entry.QualifiedActions<=512&&entry.ExactIndexedAnimations.Count==entry.QualifiedAnimationActions&&entry.ExactIndexedAnimations.Where(a=>CandidateObjectGuid(a,registry,compatibility) is not null).Select(a=>a.Keys.Primary).Distinct().Take(2).Count()==2;
    }
    public static CinematicActionReference? FindIsolatedAnchor(CinematicCutsceneEntry entry,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility)=>
        CinematicSequenceDiscovery.Describe(entry,a=>CandidateObjectGuid(a,registry,compatibility)) is not null?null:ChooseSingle(entry,registry,compatibility).Anchor;
    private static (CinematicActionReference? Anchor,bool Sequential) ChooseSingle(CinematicCutsceneEntry entry,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility)
    {
        CinematicOverlapCensus.Binding? Bind(CinematicActionReference a)=>CinematicOverlapCensus.FromRetained(a,registry,compatibility);
        if(CinematicSequenceDiscovery.FindSequentialAnchor(entry,Bind) is {} first)return (first,true);
        return (CinematicOverlapCensus.FindSingleActorAnchor(entry,Bind),false);
    }
    public static CinematicSequenceRequest Create(ArchiveSnapshot source,MovieCinematicBulkIndex cinematic,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility,CinematicCutsceneEntry entry)
    {
        if(!cinematic.Cutscenes.Any(e=>ReferenceEquals(e,entry))||!CanAttempt(entry,registry,compatibility))throw new InvalidDataException("No eligible stored actor sequence is available in this cutscene.");
        var (anchor,sequential)=CinematicSequenceDiscovery.Describe(entry,a=>CandidateObjectGuid(a,registry,compatibility)) is not null
            ?(null,false):ChooseSingle(entry,registry,compatibility);
        var candidates=entry.ExactIndexedAnimations.Where(a=>AuthoredCinematicClipRequest.CanAttempt(registry.ForAction(a),compatibility.ForAction(a,registry)))
            .Select(a=>AuthoredCinematicClipRequest.Create(source,cinematic,registry,compatibility,a,true,entry)).ToArray();
        var experimental=!sequential&&entry.ExactIndexedAnimations.Count<=512?entry.ExactIndexedAnimations.Select(a=>AuthoredCinematicClipRequest.TryCreateExperimental(source,cinematic,registry,compatibility,a,entry)).OfType<AuthoredCinematicClipRequest>().ToArray():[];
        var selectedAnchor=anchor is null?null:candidates.SingleOrDefault(c=>ReferenceEquals(c.Action,anchor));
        if(anchor is not null&&selectedAnchor is null)throw new InvalidDataException("Single actor exact source anchor unavailable.");
        return new(entry,Array.AsReadOnly(candidates),Array.AsReadOnly(experimental),selectedAnchor){Sequential=sequential};
    }
}

/// <summary>Borrowed model for one isolated preview tile. The source outlives the window.</summary>
public sealed record CutscenePreviewActor(string Label,RenderAssetSnapshot Model);

public interface ICutscenePreviewFrame : IDisposable
{
    double TimelineSeconds {get;}
    IReadOnlyList<float> SourceSeconds {get;}
    IReadOnlyList<CinematicSequenceSession.SlotFrame?> Slots {get;}
    IReadOnlyList<string?> UnavailableReasons {get;}
    CinematicTimelinePreview.StoredFrame? Stored {get;}
}

/// <summary>One shared clock with fixed actors. Each caller-owned frame has one slot per actor.</summary>
public interface ICutscenePreviewSource
{
    string Name {get;}
    IReadOnlyList<CutscenePreviewActor> PreviewActors {get;}
    double Start {get;}
    double End {get;}
    double KnownStart {get;}
    double KnownEnd {get;}
    double KnownDuration=>KnownEnd-KnownStart;
    bool HasStoredClock {get;}
    int UnspecifiedEnds {get;}
    int OmittedStoredRoles {get;}
    bool HasExperimentalOverlapCandidate {get;}
    CinematicSequenceSession.SharedMotionSpan? InitialSharedMotion=>null;
    Task<ICutscenePreviewFrame> SamplePreviewAsync(double elapsed,bool experimental,bool inPlace,CancellationToken token);
}

/// <summary>Isolated authored character poses within one exact common action interval.</summary>
public sealed partial class CinematicSequenceSession : IDisposable,ICutscenePreviewSource
{
    public sealed class Actor : IDisposable
    {
        public AuthoredCinematicClipRequest Request {get;}
        public RenderAssetSnapshot Model {get;}
        public CompatibleArchiveClipSession Clip {get;}
        public AuthoredCinematicSegment Segment {get;}
        private readonly CharacterModelBindingResult modelBinding;
        private readonly RenderMesh mesh;
        private readonly IDisposable bindingRetention;
        private sealed record AlternateAdmission(CompatibleArchiveClipSession Clip,AuthoredCinematicSegment Segment):IDisposable{public void Dispose()=>Clip.Dispose();}
        private BoundedAlternateClipCache<int,AlternateAdmission> alternate=new();
        internal void ReleaseAlternate(){if(alternate.Count==0)return;alternate.Dispose();alternate=new();}
        private readonly HashSet<int> refused=[];
        internal Actor(AuthoredCinematicClipRequest request,RenderAssetSnapshot model,CompatibleArchiveClipSession clip,AuthoredCinematicSegment segment,CharacterModelBindingResult modelBinding,RenderMesh mesh,IDisposable bindingRetention)
        {Request=request;Model=model;Clip=clip;Segment=segment;this.modelBinding=modelBinding;this.mesh=mesh;this.bindingRetention=bindingRetention;}
        public int RetainedAlternateClipCount=>alternate.Count;
        public CompatibleArchiveClipSession? FindAdmittedAlternate(int action,ResourceIdentity clip)=>alternate.Find(action) is {} current&&current.Clip.Descriptor.Identity==clip?current.Clip:null;
        internal async Task<(CompatibleArchiveClipSession Clip,AuthoredCinematicSegment Segment)?> TryAlternateAsync(ArchiveSnapshot source,AuthoredCinematicClipRequest next,int action,AssetMemoryBudget budget,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();if(!SameActor(Request,next)||next.Clip==Request.Clip||refused.Contains(action))return null;
            try
            {
                var admitted=await alternate.AdmitAsync(action,async ct=>{
                    var spec=await next.RevalidateAsync(source,budget,ct).ConfigureAwait(false)??throw new InvalidDataException("Alternate action trim unavailable.");
                    CompatibleArchiveClipSelector selector;
                    using(var inline=await NativeInlineAnimationClipSession.OpenAsync(source,next.Clip,next.Action.RawClip.Id,budget,token:ct).ConfigureAwait(false))selector=next.Selector with{InlineSha256=inline.Extent.PayloadSha256};
                    Clip.EnsureUnchanged();CompatibleArchiveClipSession? motion=null;
                    try
                    {
                        motion=await CompatibleArchiveClipSession.OpenAsync(source,modelBinding,mesh,selector,budget,ct).ConfigureAwait(false);
                        if(motion.Descriptor.Identity!=next.Clip||motion.Binding.SkeletonIdentity!=Request.SourceRig||motion.Selector!=selector)throw new InvalidDataException("Alternate exact clip/rig identity changed.");
                        var segment=spec.Bind(motion.Binding.Timing)??throw new InvalidDataException("Alternate exact motion trim unavailable.");
                        foreach(double elapsed in new[]{0d,segment.Duration*.5,Math.BitDecrement(segment.Duration)}){using var proof=motion.CreateFrame(segment.SourceSeconds(elapsed),true,ct);}
                        ct.ThrowIfCancellationRequested();var result=new AlternateAdmission(motion,segment);motion=null;return result;
                    }
                    finally{motion?.Dispose();}
                },token).ConfigureAwait(false);
                admitted.Clip.EnsureUnchanged();return(admitted.Clip,admitted.Segment);
            }
            catch(Exception e) when(e is not ArchiveException {Code:"SourceChanged"}&&(e is InvalidDataException or IOException))
            {refused.Add(action);return null;}
        }
        public string Label=>Request.Role.DeclarationLabel??Request.Action.RoleName;
        public void Dispose(){try{alternate.Dispose();}finally{try{Clip.Dispose();}finally{try{Model.Dispose();}finally{bindingRetention.Dispose();}}}}
    }
    public sealed record SlotFrame(int ActionIndex,float SourceSeconds,ModelAnimationFrame Pose,ResourceIdentity Clip)
    {public IReadOnlyList<NativeAnimationRigBinding.ExperimentalSourceReceipt>? ExperimentalSources {get;init;}}
    public sealed class Frame : ICutscenePreviewFrame
    {
        public double TimelineSeconds {get;}
        public IReadOnlyList<float> SourceSeconds {get;}
        public IReadOnlyList<ModelAnimationFrame> Poses {get;}
        public IReadOnlyList<SlotFrame?> Slots {get;}
        public IReadOnlyList<string?> UnavailableReasons {get;}
        public CinematicTimelinePreview.Frame? Timeline {get;}
        public CinematicTimelinePreview.StoredFrame? Stored {get;}
        public bool HasQualifiedActors=>Slots.All(s=>s is not null);
        internal Frame(double time,SlotFrame?[] slots,string?[] reasons,CinematicTimelinePreview.Frame? timeline,CinematicTimelinePreview.StoredFrame? stored)
        {TimelineSeconds=time;Slots=Array.AsReadOnly(slots);UnavailableReasons=Array.AsReadOnly(reasons);SourceSeconds=Array.AsReadOnly(slots.OfType<SlotFrame>().Select(s=>s.SourceSeconds).ToArray());Poses=Array.AsReadOnly(slots.OfType<SlotFrame>().Select(s=>s.Pose).ToArray());Timeline=timeline;Stored=stored;}
        private bool ownsPoses=true;
        internal SlotFrame?[] DetachSlots(){if(!ownsPoses)throw new InvalidOperationException("Frame no longer owns poses.");var slots=Slots.ToArray();ownsPoses=false;return slots;}
        public void Dispose(){if(!ownsPoses)return;ownsPoses=false;foreach(var pose in Poses)pose.Dispose();}
    }
    public sealed record CoverageInterval(double Start,double End,int FirstAction,int SecondAction);
    public sealed record RoleCoverageInterval(double Start,double End,int? FirstAction,int? SecondAction,string? FirstUnavailable,string? SecondUnavailable,int? ThirdAction=null,string? ThirdUnavailable=null);
    private sealed record Candidate(AuthoredCinematicClipRequest Request,AuthoredCinematicSegmentSpec Spec,int Index,bool FullClear);
    private sealed record Occurrence(Actor Actor,AuthoredCinematicSegment Segment,int Index);
    private sealed record Span(double Start,double End,Occurrence? First,Occurrence? Second,string? FirstUnavailable=null,string? SecondUnavailable=null,Occurrence? Third=null,string? ThirdUnavailable=null);
    private readonly ArchiveSnapshot sessionSource;
    private readonly AssetMemoryBudget sessionBudget;
    private readonly Span primary;
    public SharedMotionSpan? InitialSharedMotion=>primary.First is {} a&&primary.Second is {} b&&
        (Actors.Count==2||primary.Third is not null)
        ?new(primary.Start,primary.End,a.Index,b.Index,primary.Third?.Index):null;
    private readonly IReadOnlyList<Span> spans;
    private sealed record LazySpan(double Start,double End,Candidate?[] Candidates);
    public sealed record VerifiedAlternateInterval(double Start,double End,int ActorIndex,int ActionIndex,ResourceIdentity Clip);
    private IReadOnlyList<LazySpan> lazySpans=[];
    private readonly HashSet<(int Actor,int Action)> verifiedAlternates=[];
    private ArchiveSnapshot? lazySource;private AssetMemoryBudget? lazyBudget;private IDisposable? lazyRetention;private int sampling;
    public int VerifiedAlternateActionCount=>verifiedAlternates.Count;
    public IReadOnlyList<VerifiedAlternateInterval> VerifiedAlternateCoverage=>lazySpans.SelectMany(s=>s.Candidates.Select((c,i)=>(c,i)).Where(x=>x.c is not null&&verifiedAlternates.Contains((x.i,x.c.Index))).Select(x=>new VerifiedAlternateInterval(s.Start,s.End,x.i,x.c!.Index,x.c.Request.Clip))).ToArray();
    public IReadOnlyList<CoverageInterval> Coverage {get;}
    public IReadOnlyList<RoleCoverageInterval> RoleCoverage {get;}
    public IReadOnlyList<Actor> Actors {get;}
    IReadOnlyList<CutscenePreviewActor> ICutscenePreviewSource.PreviewActors=>
        Array.AsReadOnly(Actors.Select(a=>new CutscenePreviewActor(a.Label,a.Model)).ToArray());
    async Task<ICutscenePreviewFrame> ICutscenePreviewSource.SamplePreviewAsync(double elapsed,bool experimental,bool inPlace,CancellationToken token)=>
        experimental?await SampleExperimentalStoredClockAsync(elapsed,token,inPlace:inPlace).ConfigureAwait(false)
                    :await SampleStoredClockAsync(elapsed,token,inPlace).ConfigureAwait(false);
    public string Name {get;}
    public int OmittedStoredRoles {get;private set;}
    public double Start {get;}
    public double End {get;}
    public double Duration=>End-Start;
    public double KnownStart=>timeline?.KnownStart??Start;
    public double KnownEnd=>timeline?.KnownEnd??End;
    public double KnownDuration=>KnownEnd-KnownStart;
    public bool HasStoredClock=>timeline is not null;
    public int UnspecifiedEnds=>timeline?.UnspecifiedEnds??0;
    private readonly CinematicTimelinePreview? timeline;
    private IDisposable? retention;
    private CinematicSequenceSession(ArchiveSnapshot source,AssetMemoryBudget budget,string name,Actor[] actors,Span primary,IReadOnlyList<Span> spans,CinematicTimelinePreview? timeline,IDisposable retention)
    {sessionSource=source;sessionBudget=budget;Name=name;Actors=Array.AsReadOnly(actors);Start=primary.Start;End=primary.End;this.primary=primary;this.spans=spans;Coverage=Array.AsReadOnly(spans.Where(s=>s.First is not null&&s.Second is not null).Select(s=>new CoverageInterval(s.Start,s.End,s.First!.Index,s.Second!.Index)).ToArray());RoleCoverage=Array.AsReadOnly(spans.Select(s=>new RoleCoverageInterval(s.Start,s.End,s.First?.Index,s.Second?.Index,s.FirstUnavailable,s.SecondUnavailable,s.Third?.Index,s.ThirdUnavailable)).ToArray());this.timeline=timeline;this.retention=retention;}

    public static async Task<CinematicSequenceSession> OpenAsync(ArchiveSnapshot source,CinematicSequenceRequest request,ICatalogReferenceProvider provider,NativeModelSession models,AssetMemoryBudget budget,CancellationToken token=default,int maximumActors=3)
    {
        token.ThrowIfCancellationRequested();if(maximumActors is <2 or >3)throw new ArgumentOutOfRangeException(nameof(maximumActors));var entry=request.Entry;var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        if(entry.Revision!=revision||!ReferenceEquals(provider.SharedMemoryBudget,budget)||!ReferenceEquals(models.MemoryBudget,budget)||provider.Revision!=revision||models.Revision!=revision||entry.ExactIndexedAnimations.Count!=entry.QualifiedAnimationActions)
            throw new InvalidDataException("Sequence source or budget mismatch.");
        var row=source.Records[(int)entry.Script.Ordinal];if(row.Type!=4288||row.StoredSize>MovieTimelineReader.MaximumBulkInputBytes||entry.TrailerStart>row.StoredSize||entry.ListEnd>entry.TrailerStart)throw new InvalidDataException("Selected sequence extent unavailable.");
        Candidate[] candidates;IReadOnlyList<CinematicIntervalSweep.Interval> plan;ExperimentalCandidate[] experimental;
        using(var pin=ArchiveSourceSession.Acquire(source,(size,category)=>budget.Reserve(size,category)))
        using(var scratch=budget.Reserve(checked(row.StoredSize*4+16L*1024*1024),"sequence exact list proof"))
        {
            var bytes=await new ArchiveResourceResolver(source).ReadAsync(entry.Script,0,checked((int)row.StoredSize),token).ConfigureAwait(false);
            if(Hash(bytes)!=entry.ScriptSha256||Hash(bytes.AsSpan(entry.TrailerStart))!=entry.TrailerSha256)throw new InvalidDataException("Sequence script proof changed.");
            var doc=new MovieTimelineReader().DecodePrefix(row.Type,bytes,entry.ListStart,entry.ListEnd,token);
            if(!doc.Complete||doc.ListSha256!=entry.ListSha256||doc.ListEnd!=entry.ListEnd||doc.Actions.Count!=entry.QualifiedActions)throw new InvalidDataException("Sequence list proof changed.");
            var selected=new List<Candidate>();
            foreach(var candidate in request.Candidates)
            {
                token.ThrowIfCancellationRequested();var action=doc.Actions.SingleOrDefault(a=>a.StartOffset==candidate.Action.ActionStart&&a.EndOffset==candidate.Action.ActionEnd&&a.AnimationReference==candidate.Action.RawClip&&a.StoredAliasKeys==candidate.Action.Keys&&Hash(a.EncodedAction.Span)==candidate.Action.ActionSha256);
                if(action is null||AuthoredCinematicSegmentSpec.FromAction(action) is not {} spec)continue;
                // An overlapping other animation on this same primary role is not a uniquely resolved performer state.
                var conflicts=doc.Actions.Where(a=>a.Index!=action.Index&&a.AnimationReference is not null&&a.StoredAliasKeys?.Primary==candidate.Action.Keys.Primary)
                    .Any(a=>a.PhysicalTiming.StartSeconds is not double start||a.PhysicalTiming.EndSeconds is not double end||start<spec.Clock.EndSeconds&&end>spec.Clock.StartSeconds);
                selected.Add(new(candidate,spec,action.Index,!conflicts));
            }
            candidates=selected.OrderBy(c=>c.Spec.Clock.StartSeconds).ThenBy(c=>c.Request.Action.ActionStart).ToArray();
            var finite=doc.Actions.Select(a=>a.PhysicalTiming).Where(c=>c.StartSeconds is not null&&c.EndSeconds is not null&&c.EndSeconds>=c.StartSeconds).ToArray();
            if(finite.Length==0)throw new InvalidDataException("Known finite action extent unavailable.");
            plan=CinematicIntervalSweep.Plan(doc.Actions.Where(a=>a.AnimationReference is not null).Select(a=>new CinematicIntervalSweep.Action(a.Index,a.StoredAliasKeys?.Primary??0,a.PhysicalTiming.StartSeconds,a.PhysicalTiming.EndSeconds){Playback=a.AnimationPlaybackProfile}).ToArray(),finite.Min(c=>c.StartSeconds!.Value),finite.Max(c=>c.EndSeconds!.Value),token);
            if(request.Sequential)
            {
                var retained=entry.SingleRoleOverlapActivity!;
                if(candidates.Length!=retained.Actions.Count||doc.Actions.Count(a=>a.AnimationReference is not null)!=candidates.Length||
                    plan.Count>CinematicSequenceDiscovery.MaximumSingleActorSpans||!ReferenceEquals(candidates[0].Request,request.SingleActorAnchor)||
                    candidates.Any(c=>!c.FullClear||!SameActor(candidates[0].Request,c.Request)||
                        CinematicOverlapCensus.ClassifyProfile(doc.Actions[c.Index].AnimationPlaybackProfile)!=CinematicOverlapCensus.Profile.Candidate||
                        !retained.Actions.Any(a=>a.ActionIndex==c.Index&&ReferenceEquals(a.ExactRow,c.Request.Action)&&
                            a.Start==c.Spec.Clock.StartSeconds&&a.End==c.Spec.Clock.EndSeconds)))
                    throw new InvalidDataException("Stored single-actor sequence no longer matches its exact actions.");
                experimental=[];
            }
            else experimental=FindExperimentalCandidates(request,doc,plan,token);
        }
        using var planning=budget.Reserve(checked(16384+plan.Sum(i=>(long)(i.UniqueActions.Count+i.AmbiguousRoles.Count)*160+256)+candidates.Length*1024L),"bounded interval sweep plan");
        if(request.SingleActorAnchor is {} oneAnchor)return await OpenSingleAsync(source,request,oneAnchor,candidates,plan,experimental,provider,models,budget,token).ConfigureAwait(false);
        var pairs=(from a in candidates from b in candidates where a.FullClear&&b.FullClear&&a.Request.Action.ActionStart<b.Request.Action.ActionStart&&a.Request.Action.Keys.Primary!=b.Request.Action.Keys.Primary&&a.Request.Role.ObjectGuid!=b.Request.Role.ObjectGuid
            let start=Math.Max(a.Spec.Clock.StartSeconds!.Value,b.Spec.Clock.StartSeconds!.Value)
            let end=Math.Min(a.Spec.Clock.EndSeconds!.Value,b.Spec.Clock.EndSeconds!.Value)
            where end>start select (a,b,start,end)).Take(8192).Where(p=>{token.ThrowIfCancellationRequested();return plan.Where(i=>i.Start<p.end&&i.End>p.start).All(i=>i.UniqueActions.GetValueOrDefault(p.a.Request.Action.Keys.Primary,-1)==p.a.Index&&i.UniqueActions.GetValueOrDefault(p.b.Request.Action.Keys.Primary,-1)==p.b.Index);}).OrderBy(p=>p.start).ThenBy(p=>p.a.Request.Action.ActionStart).ThenBy(p=>p.b.Request.Action.ActionStart).Take(4).ToArray();
        if(pairs.Length==0)
        {
            var byIndex=candidates.ToDictionary(c=>c.Index);
            pairs=(from interval in plan from a in interval.UniqueActions.Values where byIndex.ContainsKey(a) from b in interval.UniqueActions.Values where a<b&&byIndex.ContainsKey(b)&&byIndex[a].Request.Role.ObjectGuid!=byIndex[b].Request.Role.ObjectGuid select (a:byIndex[a],b:byIndex[b],start:interval.Start,end:interval.End)).Take(4).ToArray();
        }
        if(pairs.Length==0)throw new InvalidDataException("No two distinct exact character roles have an unambiguous common stored interval.");
        var retention=budget.Reserve(64*1024,"two-actor cutscene session metadata");
        try
        {
            string? failure=null;
            foreach(var pair in pairs)
            {
                Actor? first=null,second=null,third=null;CinematicTimelinePreview? timeline=null;
                try
                {
                    first=await OpenActorAsync(source,pair.a.Request,provider,models,budget,token).ConfigureAwait(false);
                    second=await OpenActorAsync(source,pair.b.Request,provider,models,budget,token).ConfigureAwait(false);
                    var start=pair.start;var end=pair.end;
                    if(start<Math.Max(first.Segment.TimelineStart,second.Segment.TimelineStart)||end>Math.Min(first.Segment.TimelineEnd,second.Segment.TimelineEnd))throw new InvalidDataException("Qualified occurrence clocks changed.");

                    timeline=await CinematicTimelinePreview.TryOpenAsync(source,entry,first.Request.Action,budget,token).ConfigureAwait(false);
                    var primary=new Span(start,end,new(first,first.Segment,pair.a.Index),new(second,second.Segment,pair.b.Index));
                    // At most one additional exact role, active unambiguously on the full primary interval.
                    if(maximumActors==3&&timeline is not null)
                    {
                        var extra=candidates.Where(c=>c.Request.Action.Keys.Primary!=pair.a.Request.Action.Keys.Primary&&c.Request.Action.Keys.Primary!=pair.b.Request.Action.Keys.Primary&&c.Request.Role.ObjectGuid!=pair.a.Request.Role.ObjectGuid&&c.Request.Role.ObjectGuid!=pair.b.Request.Role.ObjectGuid&&plan.Where(i=>i.Start<end&&i.End>start).All(i=>i.UniqueActions.GetValueOrDefault(c.Request.Action.Keys.Primary,-1)==c.Index)).Take(2).ToArray();
                        foreach(var candidate in extra)
                        {
                            token.ThrowIfCancellationRequested();
                            try
                            {
                                third=await OpenActorAsync(source,candidate.Request,provider,models,budget,token).ConfigureAwait(false);
                                if(start<third.Segment.TimelineStart||end>third.Segment.TimelineEnd)throw new InvalidDataException("Additional actor occurrence clock changed.");
                                // Prove concurrent frame retention within the live budget before adding the optional slot.
                                foreach(double time in new[]{start,(start+end)*.5})
                                {
                                    using var a=first.Clip.CreateFrame(first.Segment.SourceSeconds(time-first.Segment.TimelineStart),true,token);
                                    using var b=second.Clip.CreateFrame(second.Segment.SourceSeconds(time-second.Segment.TimelineStart),true,token);
                                    using var c=third.Clip.CreateFrame(third.Segment.SourceSeconds(time-third.Segment.TimelineStart),true,token);
                                }
                                primary=primary with{Third=new(third,third.Segment,candidate.Index)};break;
                            }
                            catch(Exception e) when(e is InvalidDataException or IOException||e is ArchiveException {Code:"AssetMemoryLimit"}){third?.Dispose();third=null;}
                        }
                    }
                    var expanded=timeline is null?new[]{primary}:await ExpandAsync(source,candidates,plan,primary,budget,token).ConfigureAwait(false);
                    var owned=new CinematicSequenceSession(source,budget,entry.DisplayName,third is null?[first,second]:[first,second,third],primary,expanded,timeline,retention);
                    // Prove all admitted actual pose frames before returning any session to the renderer.
                    using(var frame=owned.Sample(0,token)){}using(var frame=owned.Sample(owned.Duration*.5,token)){}
                    if(timeline is not null){owned.PrepareLazyPlan(source,candidates,plan,budget,token);owned.PrepareExperimental(experimental);}
                    first=null;second=null;third=null;timeline=null;return owned;
                }
                catch(Exception e) when(e is InvalidDataException or IOException){failure=e.Message;}
                finally{timeline?.Dispose();third?.Dispose();second?.Dispose();first?.Dispose();}
            }
            throw new InvalidDataException("No two compatible overlapping actor poses qualified in the bounded candidates. "+failure);
        }
        catch{retention.Dispose();throw;}
    }
    // One-role fallback is restricted to an exact candidate selected by the retained metadata census.
    // The shared strict anchor is private during overlaps; opening it never makes those spans strict coverage.
    private static async Task<CinematicSequenceSession> OpenSingleAsync(ArchiveSnapshot source,CinematicSequenceRequest request,AuthoredCinematicClipRequest anchor,
        Candidate[] candidates,IReadOnlyList<CinematicIntervalSweep.Interval> plan,ExperimentalCandidate[] experimental,ICatalogReferenceProvider provider,NativeModelSession models,AssetMemoryBudget budget,CancellationToken token)
    {
        var planned=experimental.Where(c=>SameActor(anchor,c.First)&&SameActor(anchor,c.Second)&&(anchor.Clip==c.First.Clip||anchor.Clip==c.Second.Clip)).OrderBy(c=>c.Start).ToArray();
        if(!request.Sequential&&planned.Length==0)throw new InvalidDataException("No exact single-actor overlap candidate shares the strict source anchor.");
        Actor? actor=null;CinematicTimelinePreview? timeline=null;CinematicSequenceSession? owned=null;IDisposable? retention=budget.Reserve(64*1024,"single-actor cutscene session metadata");
        try
        {
            actor=await OpenActorAsync(source,anchor,provider,models,budget,token).ConfigureAwait(false);
            using(var first=actor.Clip.CreateFrame(actor.Segment.SourceSeconds(0),true,token)){}using(var middle=actor.Clip.CreateFrame(actor.Segment.SourceSeconds(actor.Segment.Duration*.5),true,token)){}
            timeline=await CinematicTimelinePreview.OpenAsync(source,request.Entry,anchor.Action,budget,token).ConfigureAwait(false);
            // Keep the anchor only at exact uniquely active actions of the same source. Distinct clips use the existing lazy strict path.
            var byIndex=candidates.ToDictionary(c=>c.Index);var retained=new Dictionary<int,Occurrence?>();var anchorAction=candidates.Single(c=>ReferenceEquals(c.Request,anchor));
            var initialOccurrence=new Occurrence(actor,actor.Segment,anchorAction.Index);
            var primary=request.Sequential?new Span(actor.Segment.TimelineStart,actor.Segment.TimelineEnd,initialOccurrence,null)
                :new Span(planned[0].Start,planned[0].End,null,null,"Overlapping stored actions; experimental joint-only preview is optional.");
            retained.Add(anchorAction.Index,initialOccurrence);var spans=new List<Span>();
            foreach(var interval in plan)
            {
                token.ThrowIfCancellationRequested();if(spans.Count>=CinematicSequenceDiscovery.MaximumSingleActorSpans)break;Occurrence? occurrence=null;string? reason=null;
                ulong role=anchor.Action.Keys.Primary;
                if(interval.UnknownRoleActive||interval.AmbiguousRoles.Contains(role))reason=CinematicIntervalSweep.DescribeOverlap(interval.UnknownRoleActive?CinematicIntervalSweep.OverlapKind.UncertainInterval:interval.OverlapReasons.GetValueOrDefault(role,CinematicIntervalSweep.OverlapKind.UnknownProperties));
                else if(interval.UniqueActions.TryGetValue(role,out int index)&&byIndex.TryGetValue(index,out var candidate)&&SameActor(anchor,candidate.Request)&&candidate.Request.Clip==anchor.Clip)
                {
                    if(!retained.TryGetValue(index,out occurrence)&&retained.Count<CinematicSequenceDiscovery.MaximumAnchorOccurrences)
                    {
                        retained[index]=null;
                        try{var spec=await candidate.Request.RevalidateAsync(source,budget,token).ConfigureAwait(false);if(spec?.Bind(actor.Clip.Binding.Timing) is {} segment){using var initial=actor.Clip.CreateFrame(segment.SourceSeconds(0),true,token);using var mid=actor.Clip.CreateFrame(segment.SourceSeconds(segment.Duration*.5),true,token);retained[index]=occurrence=new(actor,segment,index);}}
                        catch(Exception e)when(e is InvalidDataException or IOException||e is ArchiveException {Code:"AssetMemoryLimit"}){}
                    }
                    if(occurrence is null||interval.Start<occurrence.Segment.TimelineStart||interval.End>occurrence.Segment.TimelineEnd){occurrence=null;reason="Exact actor pose unavailable.";}
                }
                else reason="No active qualified stored animation.";
                if(spans.LastOrDefault() is {} last&&last.End==interval.Start&&last.First?.Index==occurrence?.Index&&last.FirstUnavailable==reason)spans[^1]=last with{End=interval.End};else spans.Add(new(interval.Start,interval.End,occurrence,null,reason));
            }
            owned=new(source,budget,request.Entry.DisplayName,[actor],primary,spans.AsReadOnly(),timeline,retention);actor=null;timeline=null;retention=null;
            owned.OmittedStoredRoles=Math.Max(0,(request.Entry.Activity??request.Entry.SingleRoleOverlapActivity)?.Actions.Where(a=>a.RoleKey!=0).Select(a=>a.RoleKey).Distinct().Count()-1??0);
            owned.PrepareLazyPlan(source,candidates,plan,budget,token);
            if(request.Sequential)
            {
                if(owned.lazySpans.Count!=candidates.Count(c=>c.Request.Clip!=anchor.Clip))
                    throw new InvalidDataException("Could not prepare all alternate actions within the preview budget.");
            }
            else
            {
                owned.PrepareExperimental(planned);
                if(!owned.HasExperimentalOverlapCandidate)throw new InvalidDataException("Single-actor overlap preparation exceeds available memory.");
            }
            token.ThrowIfCancellationRequested();var result=owned;owned=null;return result;
        }
        finally{owned?.Dispose();timeline?.Dispose();actor?.Dispose();retention?.Dispose();}
    }
    // Retain exact repeated occurrences only when their full source rig/model/clip already matches a live qualified actor session.
    // No new source clip/model read, no source substitution, no runtime blend inference.
    private static async Task<Span[]> ExpandAsync(ArchiveSnapshot source,Candidate[] candidates,IReadOnlyList<CinematicIntervalSweep.Interval> plan,Span primary,AssetMemoryBudget budget,CancellationToken token)
    {
        const int maximumOccurrencesPerRole=4,maximumSpans=32;
        var candidatesByIndex=candidates.ToDictionary(c=>c.Index);
        var first=new Dictionary<int,Occurrence?>{{primary.First!.Index,primary.First}};var second=new Dictionary<int,Occurrence?>{{primary.Second!.Index,primary.Second}};
        var third=new Dictionary<int,Occurrence?>();if(primary.Third is {} extra)third.Add(extra.Index,extra);var result=new List<Span>();ulong firstKey=primary.First.Actor.Request.Action.Keys.Primary,secondKey=primary.Second.Actor.Request.Action.Keys.Primary;
        foreach(var interval in plan)
        {
            token.ThrowIfCancellationRequested();if(result.Count>=maximumSpans)break;
            var (one,oneReason)=await ResolveSlot(interval,firstKey,primary.First.Actor,first).ConfigureAwait(false);
            var (two,twoReason)=await ResolveSlot(interval,secondKey,primary.Second.Actor,second).ConfigureAwait(false);
            var (three,threeReason)=primary.Third is {} thirdActor?await ResolveSlot(interval,thirdActor.Actor.Request.Action.Keys.Primary,thirdActor.Actor,third).ConfigureAwait(false):(null,null);
            if(result.LastOrDefault() is {} last&&last.End==interval.Start&&last.First?.Index==one?.Index&&last.Second?.Index==two?.Index&&last.FirstUnavailable==oneReason&&last.SecondUnavailable==twoReason&&last.Third?.Index==three?.Index&&last.ThirdUnavailable==threeReason)result[^1]=last with{End=interval.End};
            else result.Add(new(interval.Start,interval.End,one,two,oneReason,twoReason,three,threeReason));
        }
        if(!result.Any(s=>s.Start<=primary.Start&&s.End>=primary.End&&s.First?.Index==primary.First.Index&&s.Second?.Index==primary.Second.Index&&s.Third?.Index==primary.Third?.Index)){result.RemoveAll(s=>s.Start<primary.End&&s.End>primary.Start);if(result.Count==maximumSpans)result.RemoveAt(result.Count-1);result.Add(primary);}
        return result.OrderBy(s=>s.Start).ThenBy(s=>s.End).ToArray();
        async Task<(Occurrence? Occurrence,string? Unavailable)> ResolveSlot(CinematicIntervalSweep.Interval interval,ulong role,Actor actor,Dictionary<int,Occurrence?> retained)
        {
            if(interval.UnknownRoleActive||interval.AmbiguousRoles.Contains(role))return(null,CinematicIntervalSweep.DescribeOverlap(interval.UnknownRoleActive?CinematicIntervalSweep.OverlapKind.UncertainInterval:interval.OverlapReasons.GetValueOrDefault(role,CinematicIntervalSweep.OverlapKind.UnknownProperties)));
            if(!interval.UniqueActions.TryGetValue(role,out int index))return(null,"No active stored animation.");
            if(await Resolve(index,actor,retained).ConfigureAwait(false) is not {} occurrence||interval.Start<occurrence.Segment.TimelineStart||interval.End>occurrence.Segment.TimelineEnd)return(null,"Exact actor pose unavailable.");
            return(occurrence,null);
        }
        async Task<Occurrence?> Resolve(int index,Actor actor,Dictionary<int,Occurrence?> retained)
        {
            if(retained.TryGetValue(index,out var found))return found;
            if(retained.Count>=maximumOccurrencesPerRole||!candidatesByIndex.TryGetValue(index,out var candidate))return null;
            var next=candidate.Request;var current=actor.Request;
            if(next.Revision!=current.Revision||next.Role.ObjectGuid!=current.Role.ObjectGuid||next.Role.Group!=current.Role.Group||next.Role.Collection!=current.Role.Collection||next.Catalog!=current.Catalog||next.SourceRig!=current.SourceRig||next.Clip!=current.Clip||next.Selector!=current.Selector)return null;
            retained[index]=null;
            try
            {
                var spec=await next.RevalidateAsync(source,budget,token).ConfigureAwait(false);var segment=spec?.Bind(actor.Clip.Binding.Timing);
                if(segment is null)return null;
                actor.Clip.EnsureUnchanged();using(var initial=actor.Clip.CreateFrame(segment.SourceSeconds(0),true,token)){}using(var middle=actor.Clip.CreateFrame(segment.SourceSeconds(segment.Duration*.5),true,token)){}
                return retained[index]=new(actor,segment,index);
            }
            catch(Exception e) when(e is InvalidDataException or IOException||e is ArchiveException {Code:"AssetMemoryLimit"}){return null;}
        }
    }
    internal static async Task<Actor> OpenActorAsync(ArchiveSnapshot source,AuthoredCinematicClipRequest request,ICatalogReferenceProvider provider,NativeModelSession models,AssetMemoryBudget budget,CancellationToken token)
    {
        var spec=await request.RevalidateAsync(source,budget,token).ConfigureAwait(false)??throw new InvalidDataException("Stored actor interval unavailable.");
        CompatibleArchiveClipSelector selector;
        using(var inline=await NativeInlineAnimationClipSession.OpenAsync(source,request.Clip,request.Action.RawClip.Id,budget,token:token).ConfigureAwait(false))selector=request.Selector with{InlineSha256=inline.Extent.PayloadSha256};
        using var container=await NativeContainerLease.OpenMetadataAsync(source,request.Evidence.Pair.Container,budget,token).ConfigureAwait(false);
        if(Hash(container.Directory.RawDirectory)!=request.Role.Model!.DirectorySha256)throw new InvalidDataException("Exact actor rig directory changed.");
        var frame=container.Directory.FindNative(2013,request.Evidence.Pair.RigId).SingleOrDefault()??throw new InvalidDataException("Exact actor rig unavailable.");
        if(frame.Identity!=request.SourceRig)throw new InvalidDataException("Selected actor rig differs.");
        using var refs=await provider.ReadAsync(request.Catalog,token).ConfigureAwait(false);
        var descriptor=new AssetDescriptor(frame.Identity,request.Revision,"Characters",request.DisplayName,null,AssetAvailability.Available,AssetCompleteness.Partial,AssetCapabilities.Preview,[],container.SourceExtents);
        var binding=new CharacterModelBindingReader().Read(container,descriptor,request.Catalog,refs.Result,new(),token);
        if(binding.Diagnostic is not null||binding.SelectedIdentity!=request.SourceRig||binding.CatalogIdentity!=request.Catalog)throw new InvalidDataException(binding.Diagnostic??"Actor model binding changed.");
        var detail=binding.Lods.FirstOrDefault(l=>l.Selection is not null&&l.Diagnostic is null)??throw new InvalidDataException("Actor mesh detail unavailable.");
        using var rigSession=await NativeSkeletonBindingSession.FromContainerAsync(container,binding,request.Revision,token).ConfigureAwait(false);using var rig=rigSession.AcquireLease();
        RenderAssetSnapshot? model=null;CompatibleArchiveClipSession? clip=null;
        try
        {
            model=await models.LoadSnapshotAsync(container,request.Catalog,[detail.Selection!],token:token,maximumPreviewDimension:128,bindRig:rig).ConfigureAwait(false);
            var mesh=model.Meshes.Values.Single(m=>m.Identity==detail.MeshDataIdentity&&m.GroupIndex==detail.GroupIndex);
            clip=await CompatibleArchiveClipSession.OpenAsync(source,binding,mesh,selector,budget,token).ConfigureAwait(false);
            if(clip.Descriptor.Identity!=request.Clip||clip.Binding.SkeletonIdentity!=request.SourceRig||clip.Selector!=selector)throw new InvalidDataException("Actor motion source differs.");
            var segment=spec.Bind(clip.Binding.Timing)??throw new InvalidDataException("Actor direct motion could not bind its exact occurrence.");
            var bindingRetention=budget.Reserve(64*1024,"retained cinematic actor model binding");
            var result=new Actor(request,model,clip,segment,binding,mesh,bindingRetention);model=null;clip=null;return result;
        }
        finally{clip?.Dispose();model?.Dispose();}
    }
    public Frame Sample(double elapsed,CancellationToken token=default,bool inPlace=true)
    {
        ObjectDisposedException.ThrowIf(retention is null,this);token.ThrowIfCancellationRequested();
        if(!double.IsFinite(elapsed)||elapsed<0||elapsed>Duration)throw new ArgumentOutOfRangeException(nameof(elapsed));
        return SampleAt(Math.Min(Start+elapsed,Math.BitDecrement(End)),primary,token,inPlace);
    }
    /// <summary>Whole known stored clock; outside the proven actor interval publish no poses.</summary>
    public Frame SampleStoredClock(double elapsed,CancellationToken token=default,bool inPlace=true)
    {
        ObjectDisposedException.ThrowIf(retention is null,this);token.ThrowIfCancellationRequested();
        if(!double.IsFinite(elapsed)||elapsed<0||elapsed>KnownDuration)throw new ArgumentOutOfRangeException(nameof(elapsed));
        double time=elapsed==KnownDuration?KnownEnd:Math.Clamp(KnownStart+elapsed,KnownStart,KnownEnd);
        foreach(var span in spans)
        {
            double start=span.Start-KnownStart,end=span.End-KnownStart;
            if(elapsed>=start&&elapsed<end)return SampleAt(elapsed==start?span.Start:Math.Clamp(time,span.Start,Math.BitDecrement(span.End)),span,token,inPlace);
            if(elapsed==end)time=span.End;
        }

        return SampleNoQualifiedActor(time,token);
    }

    // Strict coverage already owns exact absolute times. Converting them to elapsed and
    // back can round a predecessor across an exclusive end on the native float clock.
    private Frame SampleStoredClockAt(double timelineSeconds,CancellationToken token,bool inPlace)
    {
        ObjectDisposedException.ThrowIf(retention is null,this);token.ThrowIfCancellationRequested();
        if(!double.IsFinite(timelineSeconds)||timelineSeconds<KnownStart||timelineSeconds>KnownEnd)
            throw new ArgumentOutOfRangeException(nameof(timelineSeconds));
        foreach(var span in spans)
            if(span.Start<=timelineSeconds&&timelineSeconds<span.End)return SampleAt(timelineSeconds,span,token,inPlace);
        return SampleNoQualifiedActor(timelineSeconds,token);
    }

    private Frame SampleNoQualifiedActor(double time,CancellationToken token)
    {
        foreach(var actor in Actors){token.ThrowIfCancellationRequested();actor.Clip.EnsureUnchanged();}
        var stored=timeline?.SampleStored(time);token.ThrowIfCancellationRequested();
        return new(time,new SlotFrame?[Actors.Count],Enumerable.Repeat<string?>("No qualified actor pose at this time.",Actors.Count).ToArray(),null,stored);
    }
    private Frame SampleAt(double time,Span span,CancellationToken token,bool inPlace)
    {
        var slots=new SlotFrame?[Actors.Count];var occurrences=new[]{span.First,span.Second,span.Third};
        try
        {
            for(int i=0;i<Actors.Count;i++)
            {
                token.ThrowIfCancellationRequested();if(occurrences[i] is not {} occurrence)continue;
                var actor=occurrence.Actor;actor.Clip.EnsureUnchanged();var local=occurrence.Segment.SourceSeconds(time-occurrence.Segment.TimelineStart);
                slots[i]=new(occurrence.Index,local,actor.Clip.CreateIsolatedFrame(local,token,inPlace),actor.Request.Clip);
            }
            token.ThrowIfCancellationRequested();foreach(var actor in Actors)actor.Clip.EnsureUnchanged();
            var stored=timeline?.SampleStored(time);var first=slots.FirstOrDefault(s=>s is not null);
            var actorFrame=stored is null||first is null?null:new CinematicTimelinePreview.Frame(time,first.SourceSeconds,first.ActionIndex,stored.Shot,stored.Markers,stored.Camera);
            return new(time,slots,new[]{span.FirstUnavailable,span.SecondUnavailable,span.ThirdUnavailable}.Take(Actors.Count).ToArray(),actorFrame,stored);
        }
        catch{foreach(var slot in slots)slot?.Pose.Dispose();throw;}
    }
    private static bool SameActor(AuthoredCinematicClipRequest a,AuthoredCinematicClipRequest b)=>
        a.Revision==b.Revision&&a.Action.Keys.Primary==b.Action.Keys.Primary&&a.Role.ObjectGuid==b.Role.ObjectGuid&&a.Role.ObjectGuid is not null&&
        a.Role.Group==b.Role.Group&&a.Role.Collection==b.Role.Collection&&a.Role.GuidExtent==b.Role.GuidExtent&&
        a.Catalog==b.Catalog&&a.SourceRig==b.SourceRig&&a.Role.Model?.DirectorySha256==b.Role.Model?.DirectorySha256&&a.Role.Model?.DirectorySha256 is not null;
    private void PrepareLazyPlan(ArchiveSnapshot source,Candidate[] candidates,IReadOnlyList<CinematicIntervalSweep.Interval> plan,AssetMemoryBudget budget,CancellationToken token)
    {
        // The exact decoded interval sweep is already available. Retain only candidate references, not any new source or geometry.
        var byIndex=candidates.ToDictionary(c=>c.Index);var pending=new List<LazySpan>();
        foreach(var interval in plan)
        {
            token.ThrowIfCancellationRequested();if(interval.UnknownRoleActive)continue;
            var slots=new Candidate?[Actors.Count];
            for(int i=0;i<Actors.Count;i++)
            {
                var current=Actors[i].Request;
                if(interval.UniqueActions.TryGetValue(current.Action.Keys.Primary,out int index)&&byIndex.TryGetValue(index,out var next)&&
                    SameActor(current,next.Request)&&next.Request.Clip!=current.Clip&&
                    next.Spec.Clock.StartSeconds<=interval.Start&&next.Spec.Clock.EndSeconds>=interval.End)slots[i]=next;
            }
            if(slots.Any(a=>a is not null))pending.Add(new(interval.Start,interval.End,slots));
        }
        if(pending.Count==0)return;
        try{lazyRetention=budget.Reserve(checked(4096L+pending.Count*512L+candidates.Length*128L),"bounded lazy cinematic clip plan");}
        catch(ArchiveException error) when(error.Code=="AssetMemoryLimit"){return;}
        lazySpans=pending.AsReadOnly();lazySource=source;lazyBudget=budget;
    }
    /// <summary>Sample an exact stored interval, admitting distinct clips only on demand. Caller serializes the preview clock.</summary>
    public async Task<Frame> SampleStoredClockAsync(double elapsed,CancellationToken token=default,bool inPlace=true)
    {
        token.ThrowIfCancellationRequested();ObjectDisposedException.ThrowIf(retention is null,this);
        if(Interlocked.CompareExchange(ref sampling,1,0)!=0)throw new InvalidOperationException("Stored cutscene sampling must be serialized.");
        try{ReleaseExperimentalAdmission();return await SampleStoredClockCoreAsync(elapsed,token,true,inPlace).ConfigureAwait(false);}
        finally{Volatile.Write(ref sampling,0);}
    }
    private Task<Frame> SampleStoredClockCoreAsync(double elapsed,CancellationToken token,bool recordCoverage,bool inPlace=true)=>
        CompleteStoredClockFrameAsync(SampleStoredClock(elapsed,token,inPlace),token,recordCoverage,inPlace);

    private Task<Frame> SampleStoredClockAtCoreAsync(double timelineSeconds,CancellationToken token,bool recordCoverage,bool inPlace=true)=>
        CompleteStoredClockFrameAsync(SampleStoredClockAt(timelineSeconds,token,inPlace),token,recordCoverage,inPlace);

    private async Task<Frame> CompleteStoredClockFrameAsync(Frame baseline,CancellationToken token,bool recordCoverage,bool inPlace)
    {
            var interval=lazySpans.FirstOrDefault(s=>s.Start<=baseline.TimelineSeconds&&baseline.TimelineSeconds<s.End);
            if(interval is null||lazySource is not {} source||lazyBudget is not {} budget){if(Actors.Count==1)Actors[0].ReleaseAlternate();return baseline;}
            var slots=baseline.DetachSlots();baseline.Dispose();var reasons=baseline.UnavailableReasons.ToArray();var qualified=new List<(int Actor,int Action)>();var sampledAlternates=new CompatibleArchiveClipSession?[slots.Length];
            try
            {
                double time=baseline.TimelineSeconds;
                for(int i=0;i<slots.Length;i++)
                {
                    token.ThrowIfCancellationRequested();if(slots[i] is not null||interval.Candidates[i] is not {} candidate)continue;
                    try
                    {
                        if(await Actors[i].TryAlternateAsync(source,candidate.Request,candidate.Index,budget,token).ConfigureAwait(false) is not {} admitted||
                            time<admitted.Segment.TimelineStart||time>=admitted.Segment.TimelineEnd)
                        {reasons[i]="Exact alternate clip unavailable.";continue;}
                        float local=admitted.Segment.SourceSeconds(time-admitted.Segment.TimelineStart);
                        slots[i]=new(candidate.Index,local,admitted.Clip.CreateIsolatedFrame(local,token,inPlace),candidate.Request.Clip);
                        reasons[i]=null;sampledAlternates[i]=admitted.Clip;qualified.Add((i,candidate.Index));
                    }
                    catch(Exception e) when(e is not ArchiveException {Code:"SourceChanged"}&&(e is InvalidDataException or IOException))
                    {reasons[i]="Exact alternate pose unavailable.";}
                }
                token.ThrowIfCancellationRequested();foreach(var actor in Actors)actor.Clip.EnsureUnchanged();foreach(var clip in sampledAlternates)clip?.EnsureUnchanged();token.ThrowIfCancellationRequested();
                if(recordCoverage)foreach(var member in qualified)verifiedAlternates.Add(member);
                var first=slots.FirstOrDefault(s=>s is not null);var stored=baseline.Stored;
                var actorFrame=stored is null||first is null?null:new CinematicTimelinePreview.Frame(time,first.SourceSeconds,first.ActionIndex,stored.Shot,stored.Markers,stored.Camera);
                return new(time,slots,reasons,actorFrame,stored);
            }
            catch{foreach(var slot in slots)slot?.Pose.Dispose();throw;}
    }
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public void Dispose(){if(Interlocked.Exchange(ref retention,null) is not {} lease)return;try{ReleaseRigLayout();DisposeExperimental();timeline?.Dispose();foreach(var actor in Actors)actor.Dispose();}finally{lazyRetention?.Dispose();lazyRetention=null;lazySpans=[];verifiedAlternates.Clear();lease.Dispose();}}
}

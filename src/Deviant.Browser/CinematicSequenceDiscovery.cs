using Deviant.Assets;

namespace Deviant.Browser;

/// <summary>Retained exact stored role activity from an already-decoded complete list. No source read, pose or placement claim.</summary>
public readonly record struct CinematicCutsceneActionClock(int ActionIndex,ulong RoleKey,double? Start,double? End,bool DirectSegmentCandidate,CinematicActionReference? ExactRow)
{
    public CinematicOverlapCensus.Profile OverlapProfile {get;init;}
    public bool UnknownRole=>RoleKey==0;
    public bool UnknownTiming=>Start is null||End is null;
}
public sealed record CinematicCutsceneActivity(double Start,double End,IReadOnlyList<CinematicCutsceneActionClock> Actions);
public sealed record CinematicSequenceOpportunity(CinematicCutsceneEntry Entry,int MaximumRoles,double OverlapSeconds,double RoleSeconds,double PreviewRoleSeconds);
public sealed record CinematicSequenceDiscoveryResult(IReadOnlyList<CinematicSequenceOpportunity> Ranked,int Visited,int WithActivity,int Qualified,int BoundedOmissions);

/// <summary>Metadata-only candidate ranking. Independent exact model and motion admission is still required on preview.</summary>
public static class CinematicSequenceDiscovery
{
    public const int MaximumResults=128;
    internal const int MaximumSingleActorSpans=32,MaximumAnchorOccurrences=4;

    /// <summary>First direct action on a complete single-role clock. Gaps stay empty.
    /// The session must still verify the source list, model, rig and each clip's exact trim.</summary>
    public static CinematicActionReference? FindSequentialAnchor(CinematicCutsceneEntry entry,
        Func<CinematicActionReference,CinematicOverlapCensus.Binding?> bind,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(!entry.Complete||entry.Activity is not null||entry.SingleRoleOverlapActivity is not {} activity||
            entry.QualifiedActions!=entry.DeclaredActions||entry.QualifiedActions>CinematicIntervalSweep.MaximumActions||
            activity.Actions.Count is <2 or >MaximumSingleActorSpans||activity.Actions.Count!=entry.QualifiedAnimationActions||
            entry.ExactIndexedAnimations.Count!=activity.Actions.Count||!double.IsFinite(activity.Start)||activity.Start<0||
            !double.IsFinite(activity.End)||activity.End<=activity.Start)return null;

        CinematicActionReference? first=null;
        CinematicOverlapCensus.Binding? target=null;
        var indices=new HashSet<int>();var offsets=new HashSet<int>();
        double previous=activity.Start;int spans=0,occurrences=0;
        foreach(var clock in activity.Actions.OrderBy(a=>a.Start))
        {
            token.ThrowIfCancellationRequested();
            if(clock.ActionIndex<0||clock.ActionIndex>=entry.QualifiedActions||!indices.Add(clock.ActionIndex)||
                clock.Start is not double start||clock.End is not double end||!double.IsFinite(start)||!double.IsFinite(end)||
                start<previous||end<=start||end>activity.End||!clock.DirectSegmentCandidate||
                clock.OverlapProfile!=CinematicOverlapCensus.Profile.Candidate||clock.RoleKey==0||
                clock.ExactRow is not {Clip:not null,RawClip.Type:2033,ClipFrame.Qualified:true,AuxiliaryGraph:null} row||
                row.Keys.Primary!=clock.RoleKey||row.Script!=entry.Script||row.ScriptSha256!=entry.ScriptSha256||
                row.TrailerStart!=entry.TrailerStart||row.TrailerSha256!=entry.TrailerSha256||
                !offsets.Add(row.ActionStart)||!entry.ExactIndexedAnimations.Any(r=>ReferenceEquals(r,row))||
                bind(row) is not {StrictAnchor:true,ObjectGuid:not 0} binding)return null;
            first??=row;target??=binding;
            if(row.Keys.Primary!=first.Keys.Primary||binding!=target)return null;
            if(row.Clip==first.Clip&&++occurrences>MaximumAnchorOccurrences)return null;
            spans+=start>previous?2:1;
            previous=end;
        }
        return spans+(activity.End>previous?1:0)<=MaximumSingleActorSpans?first:null;
    }

    public static CinematicSequenceOpportunity? Describe(CinematicCutsceneEntry entry,Func<CinematicActionReference,ulong?> objectGuid,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(!entry.Complete||entry.QualifiedActions>CinematicIntervalSweep.MaximumActions||entry.Activity is not {} activity||activity.Actions.Count!=entry.QualifiedAnimationActions||
            entry.ExactIndexedAnimations.Count!=entry.QualifiedAnimationActions||activity.Actions.Count>CinematicIntervalSweep.MaximumActions)return null;
        var byIndex=new Dictionary<int,ulong>();
        foreach(var action in activity.Actions)
        {
            token.ThrowIfCancellationRequested();
            if(action.DirectSegmentCandidate&&action.RoleKey!=0&&action.ExactRow is {} row&&row.Keys.Primary==action.RoleKey&&entry.ExactIndexedAnimations.Any(r=>ReferenceEquals(r,row))&&objectGuid(row) is {} guid&&guid!=0)
                byIndex.TryAdd(action.ActionIndex,guid);
        }
        if(byIndex.Values.Distinct().Take(2).Count()<2)return null;
        var intervals=CinematicIntervalSweep.Plan(activity.Actions.Select(a=>new CinematicIntervalSweep.Action(a.ActionIndex,a.RoleKey,a.Start,a.End)).ToArray(),activity.Start,activity.End,token);
        int max=0;double overlap=0,roleSeconds=0,previewRoleSeconds=0;
        foreach(var interval in intervals)
        {
            token.ThrowIfCancellationRequested();int count=interval.UniqueActions.Values.Where(byIndex.ContainsKey).Select(i=>byIndex[i]).Distinct().Count();
            max=Math.Max(max,count);if(count>=2){overlap+=interval.End-interval.Start;roleSeconds+=(interval.End-interval.Start)*count;previewRoleSeconds+=(interval.End-interval.Start)*Math.Min(count,3);}
        }
        return max>=2&&overlap>0?new(entry,max,overlap,roleSeconds,previewRoleSeconds):null;
    }
    public static CinematicSequenceDiscoveryResult Rank(IReadOnlyList<CinematicCutsceneEntry> entries,Func<CinematicActionReference,ulong?> objectGuid,AssetMemoryBudget memory,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();if(entries.Count>CinematicCutsceneCatalog.MaximumLists)throw new InvalidDataException("Cutscene discovery scope exceeds retained list cap.");
        using var scratch=memory.Reserve(4L*1024*1024,"bounded retained cutscene overlap discovery");
        var ranked=new List<CinematicSequenceOpportunity>();int visited=0,withActivity=0,qualified=0,omissions=0;
        foreach(var entry in entries)
        {
            token.ThrowIfCancellationRequested();visited++;if(entry.Activity is null)continue;withActivity++;
            try
            {
                if(Describe(entry,objectGuid,token) is not {} candidate)continue;qualified++;ranked.Add(candidate);
                if(ranked.Count>MaximumResults){ranked.Sort(Compare);ranked.RemoveAt(ranked.Count-1);}
            }
            catch(InvalidDataException){omissions++;}
        }
        ranked.Sort(Compare);return new(ranked.AsReadOnly(),visited,withActivity,qualified,omissions);
    }
    private static int Compare(CinematicSequenceOpportunity a,CinematicSequenceOpportunity b)
    {
        // Long usable spans rank above one-frame crowd actions. The actual viewer supports at most three roles.
        int c=b.PreviewRoleSeconds.CompareTo(a.PreviewRoleSeconds);if(c!=0)return c;
        c=b.OverlapSeconds.CompareTo(a.OverlapSeconds);if(c!=0)return c;
        c=Math.Min(b.MaximumRoles,3).CompareTo(Math.Min(a.MaximumRoles,3));if(c!=0)return c;
        c=a.Entry.Script.Ordinal.CompareTo(b.Entry.Script.Ordinal);return c!=0?c:a.Entry.ListStart.CompareTo(b.Entry.ListStart);
    }
}

/// <summary>Retained-list metadata census only: no clip/rig payload read, pose or runtime blending claim.</summary>
public static class CinematicOverlapCensus
{
    public enum Profile { Unknown,Transition,Unsupported,Candidate }
    public enum Outcome { UnknownRoleOrTiming,MoreThanTwoActions,MissingExactRow,RepeatedClip,UnknownProfile,Transition,UnsupportedProfileOrClock,MissingOrAmbiguousBinding,NoStrictAnchor,ExactMetadataCandidate }
    public sealed record Binding(ulong ObjectGuid,ResourceIdentity Catalog,ResourceIdentity Container,ResourceIdentity Skeleton,ResourceIdentity NodeArray,bool StrictAnchor);
    public sealed record Candidate(CinematicCutsceneEntry Entry,ulong Role,Binding Target,int FirstAction,int SecondAction,CinematicActionReference First,CinematicActionReference Second,double Start,double End);
    public const int MaximumRankedLists=512;
    /// <summary>One exact stored list, aggregated only from potential same-role pair spans.</summary>
    public sealed record ListCandidate(CinematicCutsceneEntry Entry,int Roles,int Actions,int Spans,double ActorSeconds,string? SingleStoredRoleLabel);
    public sealed record Result(int Lists,int CompleteLists,int KnownNoPairLists,int MissingActivityLists,int BoundedOmissions,int AnalyzedLists,int CandidateLists,int CandidateRoles,int CandidateActions,int DistinctObjects,int MultiCandidateRoleLists,int UnknownRoleIntervals,IReadOnlyDictionary<Outcome,int> Spans,IReadOnlyDictionary<Outcome,double> RoleSeconds,IReadOnlyList<Candidate> Ranked)
    {public IReadOnlyList<ListCandidate> RankedLists {get;init;}=[];public int RankedEligibleSpans {get;init;}}
    public static Profile ClassifyProfile(Deviant.Formats.Narrative.MovieAnimationPlaybackProfile? profile)
    {
        if(profile is not {MetadataQualified:true})return Profile.Unknown;
        if(profile.HasStoredTransition)return Profile.Transition;
        return profile.Absolute!=0||profile.HasAdditiveReference||profile.HasGraphReference||profile.EnableBlendMask!=0||profile.BlendToMotionGraph!=0||profile.Mirror!=0||profile.DisableEyes!=0||profile.ResetToStartAtEnd!=0||profile.AttachAtStart!=0||profile.DetachAtStart!=0||profile.AttachAtEnd!=0||profile.DetachAtEnd!=0||profile.AnimMask is not (0 or 2 or 8)||profile.SecondaryMaskRaw!=profile.AnimMask?Profile.Unsupported:Profile.Candidate;
    }
    public static Binding? FromRetained(CinematicActionReference row,CinematicRegistryRoleIndex registry,CinematicRigCompatibilityIndex compatibility)
    {
        if(registry.ForAction(row) is not {HasStoredCharacterCatalog:true,Model.HasUniqueRigDirectoryCandidate:true,ObjectGuid:ulong guid} role||guid==0||
            compatibility.ForAction(row,registry) is not {TrackFlagsQualified:true,RootRelativeFlag:false,ExternalReference:null,SkeletonIdentity:{} skeleton,NodeArrayIdentity:{} nodes,AmbiguousKeys:0} evidence||
            evidence.Status is not (CinematicRigKeyStatus.PrimaryKeysMatch or CinematicRigKeyStatus.MissingOrAmbiguousRigKeys)||role.Model!.Catalog!=evidence.Pair.Catalog||role.Model.Container!=evidence.Pair.Container||evidence.Pair.Clip!=row.Clip||row.AuxiliaryGraph is not null)return null;
        return new(guid,evidence.Pair.Catalog,evidence.Pair.Container,skeleton,nodes,AuthoredCinematicClipRequest.CanAttempt(role,evidence));
    }
    public static Result Analyze(IReadOnlyList<CinematicCutsceneEntry> entries,Func<CinematicActionReference,Binding?> bind,AssetMemoryBudget memory,CancellationToken token=default,Func<Candidate,bool>? rankEligible=null)
    {
        token.ThrowIfCancellationRequested();if(entries.Count>CinematicCutsceneCatalog.MaximumLists)throw new InvalidDataException("Cinematic overlap census list cap.");
        using var scratch=memory.Reserve(8L*1024*1024,"bounded retained same-role overlap census");
        return AnalyzeCore(entries,bind,token,rankEligible);
    }
    // One selected list uses the same exact census rules, independently bounded to 512 actions.
    public static CinematicActionReference? FindSingleActorAnchor(CinematicCutsceneEntry entry,Func<CinematicActionReference,Binding?> bind,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();if((entry.Activity??entry.SingleRoleOverlapActivity) is not {} activity||!entry.Complete||entry.QualifiedActions>CinematicIntervalSweep.MaximumActions||entry.ExactIndexedAnimations.Count!=entry.QualifiedAnimationActions||activity.Actions.Count!=entry.QualifiedAnimationActions)return null;
        var census=AnalyzeCore([entry],bind,token);
        // Never choose between multiple eligible typed actors implicitly. Other stored roles remain omitted.
        if(census.CandidateRoles!=1||census.DistinctObjects!=1)return null;
        // Prefer the strict-capable exact clip shared by the largest sum of nonoverlapping candidate spans.
        return census.Ranked.SelectMany(c=>new[]{(Row:c.First,Seconds:c.End-c.Start),(Row:c.Second,Seconds:c.End-c.Start)})
            .Where(x=>bind(x.Row)?.StrictAnchor==true).GroupBy(x=>x.Row.Clip).Select(g=>(Row:g.OrderBy(x=>x.Row.ActionStart).First().Row,Seconds:g.Sum(x=>x.Seconds)))
            .OrderByDescending(x=>x.Seconds).ThenBy(x=>x.Row.ActionStart).FirstOrDefault().Row;
    }
    private static Result AnalyzeCore(IReadOnlyList<CinematicCutsceneEntry> entries,Func<CinematicActionReference,Binding?> bind,CancellationToken token,Func<Candidate,bool>? rankEligible=null)
    {
        var counts=Enum.GetValues<Outcome>().ToDictionary(x=>x,_=>0);var seconds=Enum.GetValues<Outcome>().ToDictionary(x=>x,_=>0d);
        var ranked=new List<Candidate>();var rankedLists=new List<ListCandidate>();var objects=new HashSet<ulong>();int complete=0,noPair=0,missing=0,omissions=0,analyzed=0,candidateLists=0,candidateRoles=0,candidateActions=0,multi=0,unknownRoleIntervals=0,rankedEligibleSpans=0;
        foreach(var entry in entries)
        {
            token.ThrowIfCancellationRequested();if(!entry.Complete){missing++;continue;}complete++;
            if(entry.QualifiedAnimationActions<2){noPair++;continue;}
            var activity=entry.Activity??entry.SingleRoleOverlapActivity;
            if(activity is null||activity.Actions.Count!=entry.QualifiedAnimationActions||activity.Actions.Count>CinematicIntervalSweep.MaximumActions){missing++;continue;}
            IReadOnlyList<CinematicIntervalSweep.Interval> plan;
            try{plan=CinematicIntervalSweep.Plan(activity.Actions.Select(a=>new CinematicIntervalSweep.Action(a.ActionIndex,a.RoleKey,a.Start,a.End)).ToArray(),activity.Start,activity.End,token);}
            catch(InvalidDataException){omissions++;continue;}
            analyzed++;
            var bindings=new Dictionary<int,Binding>();var exact=new HashSet<int>();
            foreach(var a in activity.Actions)
            {
                if(a.ExactRow is not {} row||row.Keys.Primary!=a.RoleKey||row.Script!=entry.Script||row.ScriptSha256!=entry.ScriptSha256||row.TrailerStart!=entry.TrailerStart||row.TrailerSha256!=entry.TrailerSha256||row.Clip is null||row.RawClip.Type!=2033||!row.ClipFrame.Qualified||!entry.ExactIndexedAnimations.Any(r=>ReferenceEquals(r,row)))continue;
                exact.Add(a.ActionIndex);if(bind(row) is {} evidence)bindings[a.ActionIndex]=evidence;
            }
            var aliasCollisions=activity.Actions.Where(a=>bindings.ContainsKey(a.ActionIndex)).GroupBy(a=>bindings[a.ActionIndex].ObjectGuid).Where(g=>g.Select(a=>a.RoleKey).Distinct().Take(2).Count()>1).Select(g=>g.Key).ToHashSet();
            var roleSet=new HashSet<ulong>();var actionSet=new HashSet<int>();int listSpans=0;double listSeconds=0;string? singleLabel=null;bool labelAmbiguous=false;
            foreach(var interval in plan)
            {
                token.ThrowIfCancellationRequested();if(interval.UnknownRoleActive)unknownRoleIntervals++;
                foreach(ulong role in interval.AmbiguousRoles)
                {
                    Outcome outcome;Candidate? candidate=null;
                    if(interval.UnknownRoleActive||interval.OverlapReasons.GetValueOrDefault(role)==CinematicIntervalSweep.OverlapKind.UncertainInterval)outcome=Outcome.UnknownRoleOrTiming;
                    else
                    {
                        var members=activity.Actions.Where(a=>a.RoleKey==role&&a.Start<=interval.Start&&a.End>=interval.End).OrderBy(a=>a.ActionIndex).ToArray();
                        if(members.Length!=2)outcome=Outcome.MoreThanTwoActions;
                        else if(members.Any(a=>!exact.Contains(a.ActionIndex)))outcome=Outcome.MissingExactRow;
                        else if(members[0].ExactRow!.Clip==members[1].ExactRow!.Clip)outcome=Outcome.RepeatedClip;
                        else if(members.Any(a=>a.OverlapProfile==Profile.Unknown))outcome=Outcome.UnknownProfile;
                        else if(members.Any(a=>a.OverlapProfile==Profile.Transition))outcome=Outcome.Transition;
                        else if(members.Any(a=>a.OverlapProfile!=Profile.Candidate||!a.DirectSegmentCandidate))outcome=Outcome.UnsupportedProfileOrClock;
                        else if(!bindings.TryGetValue(members[0].ActionIndex,out var a)||!bindings.TryGetValue(members[1].ActionIndex,out var b)||a.ObjectGuid==0||aliasCollisions.Contains(a.ObjectGuid)||(a with{StrictAnchor=false})!=(b with{StrictAnchor=false}))outcome=Outcome.MissingOrAmbiguousBinding;
                        else if(!a.StrictAnchor&&!b.StrictAnchor)outcome=Outcome.NoStrictAnchor;
                        else{outcome=Outcome.ExactMetadataCandidate;candidate=new(entry,role,a,members[0].ActionIndex,members[1].ActionIndex,members[0].ExactRow!,members[1].ExactRow!,interval.Start,interval.End);roleSet.Add(role);actionSet.Add(members[0].ActionIndex);actionSet.Add(members[1].ActionIndex);objects.Add(a.ObjectGuid);}
                    }
                    counts[outcome]++;seconds[outcome]+=interval.End-interval.Start;
                    if(candidate is not null)
                    {
                        listSpans++;listSeconds+=interval.End-interval.Start;
                        if(listSpans==1)singleLabel=candidate.First.RoleName;
                        if(singleLabel!=candidate.First.RoleName||singleLabel!=candidate.Second.RoleName)labelAmbiguous=true;
                        if(rankEligible is null||rankEligible(candidate)){rankedEligibleSpans++;ranked.Add(candidate);if(ranked.Count>128){ranked.Sort(Compare);ranked.RemoveAt(ranked.Count-1);}}
                    }
                }
            }
            if(roleSet.Count!=0)
            {
                candidateLists++;candidateRoles+=roleSet.Count;candidateActions+=actionSet.Count;if(roleSet.Count>1)multi++;
                if(roleSet.Count!=1||labelAmbiguous||string.IsNullOrWhiteSpace(singleLabel)||singleLabel=="Unknown role"||singleLabel.Length>512||singleLabel.Any(char.IsControl))singleLabel=null;
                rankedLists.Add(new(entry,roleSet.Count,actionSet.Count,listSpans,listSeconds,singleLabel));
                if(rankedLists.Count>MaximumRankedLists){rankedLists.Sort(CompareList);rankedLists.RemoveAt(rankedLists.Count-1);}
            }
        }
        ranked.Sort(Compare);rankedLists.Sort(CompareList);return new(entries.Count,complete,noPair,missing,omissions,analyzed,candidateLists,candidateRoles,candidateActions,objects.Count,multi,unknownRoleIntervals,counts,seconds,ranked.AsReadOnly()){RankedLists=rankedLists.AsReadOnly(),RankedEligibleSpans=rankedEligibleSpans};
    }
    private static int CompareList(ListCandidate a,ListCandidate b)
    {int c=b.ActorSeconds.CompareTo(a.ActorSeconds);if(c!=0)return c;c=a.Entry.Script.Ordinal.CompareTo(b.Entry.Script.Ordinal);return c!=0?c:a.Entry.ListStart.CompareTo(b.Entry.ListStart);}
    private static int Compare(Candidate a,Candidate b)
    {
        int c=(b.End-b.Start).CompareTo(a.End-a.Start);if(c!=0)return c;c=a.Entry.Script.Ordinal.CompareTo(b.Entry.Script.Ordinal);if(c!=0)return c;c=a.Entry.ListStart.CompareTo(b.Entry.ListStart);if(c!=0)return c;c=a.Role.CompareTo(b.Role);return c!=0?c:a.FirstAction.CompareTo(b.FirstAction);
    }
}

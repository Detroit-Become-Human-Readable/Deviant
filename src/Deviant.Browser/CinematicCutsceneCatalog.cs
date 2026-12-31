using System.Diagnostics;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>One exact independently framed named stored list and its already-indexed animation references.
/// Completeness is decoder/declared-list coverage, not runtime reachability, rig compatibility or playback.</summary>
public sealed record CinematicCutsceneEntry(SourceRevision Revision,ResourceIdentity Script,string ScriptSha256,
    int TrailerStart,string TrailerSha256,int ListStart,int ListEnd,string ListSha256,string? StoredName,
    int DeclaredActions,int QualifiedActions,bool Complete,int QualifiedAnimationActions,
    IReadOnlyList<CinematicActionReference> ExactIndexedAnimations)
{
    public string DisplayName=>string.IsNullOrWhiteSpace(StoredName)||StoredName.Any(char.IsControl)?"Unnamed cutscene":StoredName.Length<=512?StoredName:StoredName[..512]+"…";
    public int UnmatchedAnimationActions=>QualifiedAnimationActions-ExactIndexedAnimations.Count;
    public CinematicCameraTrackSummary? CameraTracks {get;init;}
    public CinematicCutsceneActivity? Activity {get;init;}
    // Separate optional single-role census; does not displace the existing multi-role ranking.
    public CinematicCutsceneActivity? SingleRoleOverlapActivity {get;init;}
}

/// <summary>Exact immutable bridge from a selected scene-linked list to the already-retained
/// global cutscene projection. Display names are deliberately not part of the identity.</summary>
public sealed record CinematicCutsceneLocator(SourceRevision Revision,ResourceIdentity Script,string ScriptSha256,
    int TrailerStart,string TrailerSha256,int ListStart,int ListEnd,string ListSha256,int DeclaredActions,int QualifiedActions,bool Complete)
{
    public SceneLinkedCutsceneContext? SceneContext { get; init; }
    public static CinematicCutsceneLocator Create(SceneLinkedTimelineResult result,SceneLinkedTimelineEntry entry,SceneLinkedCutsceneContext? context=null)
    {
        if(!result.Timelines.Any(t=>ReferenceEquals(t,entry)))throw new InvalidDataException("Selected cutscene no longer belongs to the active linked script.");
        var link=result.Link;
        if(context is not null&&(context.Revision!=link.Revision||context.SceneOwner!=link.Root?.Scene))throw new InvalidDataException("Linked scene context does not match the exact script owner.");
        return new(link.Revision,link.Script,link.ScriptSha256,link.TrailerStart,link.TrailerSha256,entry.Offset,entry.End,entry.Sha256,entry.DeclaredCount,entry.Actions.Count,entry.Complete){SceneContext=context};
    }
    public bool Matches(CinematicCutsceneEntry entry)=>entry.Revision==Revision&&entry.Script==Script&&entry.ScriptSha256==ScriptSha256&&
        entry.TrailerStart==TrailerStart&&entry.TrailerSha256==TrailerSha256&&entry.ListStart==ListStart&&entry.ListEnd==ListEnd&&
        entry.ListSha256==ListSha256&&entry.DeclaredActions==DeclaredActions&&entry.QualifiedActions==QualifiedActions&&entry.Complete==Complete;
    public CinematicCutsceneEntry? ResolveUnique(IEnumerable<CinematicCutsceneEntry> entries)
    {
        var exact=entries.Where(Matches).Take(2).ToArray();return exact.Length==1?exact[0]:null;
    }
}

/// <summary>Optional compact side projection of scripts already read for the animation index. No I/O.
/// A skipped script or cap does not revoke essential animation rows.</summary>
public sealed class CinematicCutsceneCatalog:IDisposable
{
    public const long MaximumRetainedBytes=16L*1024*1024;
    public const int MaximumLists=32768;
    public const long MaximumActivityBytes=4L*1024*1024,MaximumSingleRoleActivityBytes=4L*1024*1024,MaximumTotalRetainedBytes=MaximumRetainedBytes+MaximumActivityBytes+MaximumSingleRoleActivityBytes;
    private static readonly TimeSpan MaximumWork=TimeSpan.FromSeconds(20),MaximumScriptWork=TimeSpan.FromMilliseconds(250);
    private readonly List<CinematicCutsceneEntry> rows=[];
    private readonly List<IDisposable> reservations=[];
    private readonly AssetMemoryBudget budget;
    private readonly long retainedLimit;
    private bool disposed,stopped;
    public CinematicCutsceneCatalog(AssetMemoryBudget budget,long retainedLimit=MaximumRetainedBytes)
    {this.budget=budget??throw new ArgumentNullException(nameof(budget));if(retainedLimit<0||retainedLimit>MaximumRetainedBytes)throw new ArgumentOutOfRangeException(nameof(retainedLimit));this.retainedLimit=retainedLimit;}
    public IReadOnlyList<CinematicCutsceneEntry> Rows=>rows.AsReadOnly();
    public int IndexedScripts{get;private set;}
    public int OmittedScripts{get;private set;}
    public int RejectedHeaders{get;private set;}
    public long RetainedBytes{get;private set;}
    public long ActivityBytes{get;private set;}
    public long SingleRoleActivityBytes{get;private set;}
    public TimeSpan Elapsed{get;private set;}
    public string? CoverageDiagnostic{get;private set;}
    private void Omit(string reason,bool stop=false){OmittedScripts++;CoverageDiagnostic??=reason;stopped|=stop;}
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public void CollectScript(SourceRevision revision,ResourceIdentity script,string scriptHash,int body,int trailer,string trailerHash,
        byte[] bytes,IReadOnlyList<CinematicActionReference> exactAnimationRows,long essentialHeadroom,CancellationToken token=default)
    {
        ObjectDisposedException.ThrowIf(disposed,this);token.ThrowIfCancellationRequested();
        if(stopped){Omit("Optional cutscene indexing stopped at its independent bound.");return;}
        if(Elapsed>=MaximumWork){Omit("Optional cutscene time bound reached.",true);return;}
        if(essentialHeadroom<0)throw new ArgumentOutOfRangeException(nameof(essentialHeadroom));
        var watch=Stopwatch.StartNew();
        try
        {
            if(script.IndexContentId!=revision.IndexContentId||script.MemberPath is not null||body<0||trailer<body||trailer>bytes.Length||bytes.Length>MovieTimelineReader.MaximumBulkInputBytes||exactAnimationRows.Count>MovieCinematicBulkIndex.MaximumActionsPerScript||Hash(bytes)!=scriptHash||Hash(bytes.AsSpan(trailer))!=trailerHash)
            {Omit("Optional cutscene script identity or extent unavailable.");return;}
            long work=checked(16L*1024*1024+4L*bytes.Length+128L*exactAnimationRows.Count);
            // Reserve only from surplus over the maximum remaining essential index retention
            // and future working headroom supplied by the owner. No optional budget increase.
            if(work>budget.MaximumBytes-budget.UsedBytes-essentialHeadroom){Omit("Insufficient spare memory for optional cutscene metadata.");return;}
            using var scratch=budget.Reserve(work,"optional cinematic cutscene script metadata");
            using var own=CancellationTokenSource.CreateLinkedTokenSource(token);
            TimeSpan left=MaximumWork-Elapsed-watch.Elapsed;
            if(left<=TimeSpan.Zero){Omit("Optional cutscene time bound reached.",true);return;}
            own.CancelAfter(left<MaximumScriptWork?left:MaximumScriptWork);
            var byOffset=exactAnimationRows.ToLookup(r=>r.ActionStart);
            var pending=new List<CinematicCutsceneEntry>();long retained=0,activityRetained=0,singleRetained=0;
            int rejected=SceneLinkedTimelineReader.VisitFramedLists(bytes,body,trailer,document=>{
                own.Token.ThrowIfCancellationRequested();int count=0;var matched=new List<CinematicActionReference>();
                var clocks=document.Complete&&document.Actions.Count<=CinematicIntervalSweep.MaximumActions?new List<CinematicCutsceneActionClock>():null;
                foreach(var action in document.Actions)
                {
                    own.Token.ThrowIfCancellationRequested();if(action.AnimationReference is null)continue;count++;
                    var row=MatchExact(script,scriptHash,trailer,trailerHash,action,byOffset[action.StartOffset]);
                    if(row is not null)matched.Add(row);
                    if(clocks is not null)clocks.Add(new(action.Index,action.StoredAliasKeys?.Primary??0,action.PhysicalTiming.StartSeconds,action.PhysicalTiming.EndSeconds,AuthoredCinematicSegmentSpec.FromAction(action) is not null,row){OverlapProfile=CinematicOverlapCensus.ClassifyProfile(action.AnimationPlaybackProfile)});
                }
                // Charge conservative record/string/reference/list overhead; the action rows themselves are shared.
                long charge=checked(528L+2L*(document.StoredMovieName?.Length??0)+16L*matched.Count);
                retained=checked(retained+charge);
                if(rows.Count+pending.Count>=MaximumLists||retained>retainedLimit-(RetainedBytes-ActivityBytes-SingleRoleActivityBytes))throw new CutsceneLimitException();
                CinematicCutsceneActivity? activity=null,singleActivity=null;
                if(clocks is not null&&clocks.Count>=2)
                {
                    var finite=document.Actions.Select(a=>a.PhysicalTiming).Where(t=>t.StartSeconds is not null&&t.EndSeconds is not null&&t.EndSeconds>=t.StartSeconds).ToArray();
                    long cost=checked(128L+64L*clocks.Count);
                    bool multi=clocks.Select(a=>a.RoleKey).Where(k=>k!=0).Distinct().Take(2).Count()==2;
                    long remaining=multi?MaximumActivityBytes-ActivityBytes-activityRetained:MaximumSingleRoleActivityBytes-SingleRoleActivityBytes-singleRetained;
                    if(finite.Length>0&&cost<=remaining&&cost<=budget.MaximumBytes-budget.UsedBytes-essentialHeadroom-retained-activityRetained-singleRetained)
                    {
                        double start=finite.Min(t=>t.StartSeconds!.Value),end=finite.Max(t=>t.EndSeconds!.Value);
                        if(double.IsFinite(start)&&double.IsFinite(end)&&start>=0&&end>start)
                        {var value=new CinematicCutsceneActivity(start,end,Array.AsReadOnly(clocks.ToArray()));if(multi){activity=value;activityRetained+=cost;}else{singleActivity=value;singleRetained+=cost;}}
                    }
                }
                pending.Add(new CinematicCutsceneEntry(revision,script,scriptHash,trailer,trailerHash,document.MovieOffset,document.ListEnd,document.ListSha256,
                    document.StoredMovieName,document.DeclaredActionCount,document.Actions.Count,document.Complete,count,matched.AsReadOnly())
                {Activity=activity,SingleRoleOverlapActivity=singleActivity,CameraTracks=CinematicCameraTrackSummary.Inspect(document,own.Token)});
            },own.Token);
            own.Token.ThrowIfCancellationRequested();
            if(retained>budget.MaximumBytes-budget.UsedBytes-essentialHeadroom){Omit("Insufficient spare memory to retain optional cutscenes.");return;}
            if(activityRetained>budget.MaximumBytes-budget.UsedBytes-essentialHeadroom-retained){pending=pending.Select(e=>e with{Activity=null}).ToList();activityRetained=0;}
            if(singleRetained>budget.MaximumBytes-budget.UsedBytes-essentialHeadroom-retained-activityRetained){pending=pending.Select(e=>e with{SingleRoleOverlapActivity=null}).ToList();singleRetained=0;}
            var keep=budget.Reserve(retained+activityRetained+singleRetained,"optional compact cinematic cutscene metadata");
            try{own.Token.ThrowIfCancellationRequested();rows.AddRange(pending);reservations.Add(keep);RetainedBytes+=retained+activityRetained+singleRetained;ActivityBytes+=activityRetained;SingleRoleActivityBytes+=singleRetained;IndexedScripts++;RejectedHeaders+=rejected;}
            catch{keep.Dispose();throw;}
        }
        catch(OperationCanceledException){token.ThrowIfCancellationRequested();Omit("Optional cutscene script time bound reached.");}
        catch(CutsceneLimitException){Omit("Optional cutscene retained metadata/list bound reached.",true);}
        catch(Exception error) when(error is InvalidDataException or OverflowException||error is ArchiveException {Code:"AssetMemoryLimit"})
        {Omit("Optional cutscene metadata unavailable: "+error.Message);}
        finally{Elapsed+=watch.Elapsed;}
    }
    // The only admissible bridge is a unique exact row owned by the same script/index/source proof.
    // Names, clip ID alone and containing ranges are deliberately insufficient.
    private static CinematicActionReference? MatchExact(ResourceIdentity script,string scriptHash,int trailer,string trailerHash,
        MovieTimelineAction action,IEnumerable<CinematicActionReference> candidates)
    {
        var rows=candidates.Take(2).ToArray();if(rows.Length!=1)return null;var r=rows[0];
        return r.Script==script&&r.ScriptSha256==scriptHash&&r.TrailerStart==trailer&&r.TrailerSha256==trailerHash&&
            r.ActionStart==action.StartOffset&&r.ActionEnd==action.EndOffset&&r.ActionSha256==Hash(action.EncodedAction.Span)&&
            r.RawClip==action.AnimationReference&&r.Keys==action.StoredAliasKeys?r:null;
    }
    public void Dispose(){if(disposed)return;disposed=true;foreach(var reservation in reservations)reservation.Dispose();reservations.Clear();rows.Clear();RetainedBytes=0;ActivityBytes=0;SingleRoleActivityBytes=0;}
    private sealed class CutsceneLimitException:Exception {}
}

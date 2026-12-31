using System.Security.Cryptography;
using System.Globalization;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

/// <summary>A bounded, exact stored list's nominal timeline, not runtime scene placement or playback.</summary>
public sealed class CinematicTimelinePreview : IDisposable
{
    public sealed record Track(int Index, string Label, double Start, double End, bool IsShot,bool IsMarker,StoredCameraProfile? Camera=null)
    {
        internal MovieCameraTrack? Primary { get; init; }
        internal bool CameraModifier { get; init; }
    }
    public sealed record Frame(double TimelineSeconds, float SourceSeconds, int ActorOccurrence, string Shot, string Markers,StoredCameraSample? Camera);
    public sealed record StoredFrame(double TimelineSeconds,string Shot,string Markers,StoredCameraSample? Camera)
    {
        public MovieCameraFrame? CameraPose { get; internal init; }
        public string? CameraIssue { get; internal init; }
    }
    private bool unknownCameraClock;
    private readonly IReadOnlyList<Track> tracks;
    private IDisposable? retention;
    private IDisposable? cameraRetention;
    private readonly MoviePhysicalTiming actorClock;
    public string Name { get; }
    public int ActorOccurrence { get; }
    public double KnownStart {get;}
    public double KnownEnd {get;}
    public int UnspecifiedEnds {get;}
    private CinematicTimelinePreview(string name,int occurrence,MoviePhysicalTiming actorClock,IReadOnlyList<Track> tracks,IDisposable retained,IDisposable? cameraRetained,double knownStart,double knownEnd,int unspecifiedEnds)
    {Name=name;ActorOccurrence=occurrence;this.actorClock=actorClock;this.tracks=tracks;retention=retained;cameraRetention=cameraRetained;KnownStart=knownStart;KnownEnd=knownEnd;UnspecifiedEnds=unspecifiedEnds;}
    public static async Task<CinematicTimelinePreview?> TryOpenAsync(ArchiveSnapshot source,CinematicCutsceneEntry entry,CinematicActionReference actor,AssetMemoryBudget budget,CancellationToken token=default)
    {
        try{return await OpenAsync(source,entry,actor,budget,token).ConfigureAwait(false);}
        catch(Exception error) when(error is InvalidDataException or IOException||error is ArchiveException {Code:"AssetMemoryLimit"}){return null;}
    }
    public static async Task<CinematicTimelinePreview> OpenAsync(ArchiveSnapshot source,CinematicCutsceneEntry entry,CinematicActionReference actor,AssetMemoryBudget budget,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        if(entry.Revision!=revision||entry.Script!=actor.Script||entry.ScriptSha256!=actor.ScriptSha256||entry.TrailerStart!=actor.TrailerStart||entry.TrailerSha256!=actor.TrailerSha256||
            !entry.ExactIndexedAnimations.Any(a=>ReferenceEquals(a,actor))||entry.ListStart<0||entry.ListEnd<=entry.ListStart||entry.ListEnd>entry.TrailerStart||
            !entry.Complete||entry.QualifiedActions>512)throw new InvalidDataException("Selected stored timeline unavailable.");
        var row=source.Records.Single(r=>r.Ordinal==entry.Script.Ordinal);
        if(row.Type!=MovieTimelineReader.ScriptResourceType||row.Validity!=ResourceValidity.Valid||row.StoredSize>MovieTimelineReader.MaximumBulkInputBytes||entry.ListEnd>row.StoredSize)
            throw new InvalidDataException("Selected script unavailable.");
        using var pin=ArchiveSourceSession.Acquire(source,(size,category)=>budget.Reserve(size,category));
        using var scratch=budget.Reserve(checked(row.StoredSize*4+16L*1024*1024),"exact cutscene timeline decode");
        var bytes=await new ArchiveResourceResolver(source).ReadAsync(entry.Script,0,checked((int)row.StoredSize),token).ConfigureAwait(false);
        if(Hash(bytes)!=entry.ScriptSha256||Hash(bytes.AsSpan(entry.TrailerStart))!=entry.TrailerSha256)throw new InvalidDataException("Stored script proof changed.");
        var doc=new MovieTimelineReader().DecodePrefix(row.Type,bytes,entry.ListStart,entry.ListEnd,token);
        if(!doc.Complete||doc.ListEnd!=entry.ListEnd||doc.ListSha256!=entry.ListSha256||doc.DeclaredActionCount!=entry.DeclaredActions||doc.Actions.Count!=entry.QualifiedActions)
            throw new InvalidDataException("Stored list proof changed.");
        var exact=doc.Actions.SingleOrDefault(a=>a.StartOffset==actor.ActionStart&&a.EndOffset==actor.ActionEnd&&Hash(a.EncodedAction.Span)==actor.ActionSha256)??throw new InvalidDataException("Exact actor action unavailable.");
        return Project(doc, exact, entry.DisplayName, budget, token);
    }

    private static CinematicTimelinePreview Project(MovieTimelineDocument doc, MovieTimelineAction exact, string name,
        AssetMemoryBudget budget, CancellationToken token)
    {
        if(!doc.Complete || doc.Actions.Count > 512) throw new InvalidDataException("Incomplete camera timeline.");
        static bool Modifier(MovieTimelineAction a) => a.CameraQuake is not null || a.CameraSmoothing is not null ||
            a.CameraSystemEvent is not null || a.TimeControl is not null;
        static bool Timed(MovieTimelineAction a) => a.PhysicalTiming is {StartSeconds: { } start, EndSeconds: { } end} && end>=start;
        var tracks=doc.Actions.Where(Timed)
            .Select(a=>new Track(a.Index,Label(a),a.PhysicalTiming.StartSeconds!.Value,a.PhysicalTiming.EndSeconds!.Value,a.Shot is not null,a.InvokeFxEvent is not null||a.CameraSystemEvent is not null||a.ScriptTop is not null||a.ScriptCondition is not null||a.TimeControl is not null||a.SoundControl is not null)
            {CameraModifier=Modifier(a)}).ToArray();
        token.ThrowIfCancellationRequested();
        var retained=budget.Reserve(checked(4096+tracks.Length*1024L),"compact shared cutscene timeline");
        IDisposable? cameraRetained=null;
        try
        {
            // Optional, aggregate-bounded primary curve projection; no encoded script/list buffers retained.
            const int maximumCameraKeys=16384;
            var eligible=doc.Actions.Where(a=>a.Shot is {Shots.Count:1}).ToArray();
            int keys=0;
            foreach(var action in eligible){token.ThrowIfCancellationRequested();keys=checked(keys+StoredCameraProfile.CountKeys(action));if(keys>maximumCameraKeys)break;}
            if(keys<=maximumCameraKeys&&keys>0)
            {
                // The inspector can show partial channels. Playback independently requires a complete primary track.
                try{cameraRetained=budget.Reserve(checked(4096L+eligible.Length*8192L+keys*128L),"optional stored camera curves");}
                catch(ArchiveException error) when(error.Code=="AssetMemoryLimit"){ }
                if(cameraRetained is not null)
                {
                    var actions=eligible.ToDictionary(a=>a.Index);
                    for(int i=0;i<tracks.Length;i++)
                        if(actions.TryGetValue(tracks[i].Index,out var action))
                            tracks[i]=tracks[i] with
                            {
                                Camera=StoredCameraProfile.Create(action,maximumCameraKeys,token),
                                Primary=MovieCameraTrack.Create(action,token)
                            };
                }
            }
            token.ThrowIfCancellationRequested();
            var clocks=doc.Actions.Select(a=>a.PhysicalTiming).ToArray();
            // Known finite authored extents only, not a proof of total runtime movie duration.
            var bounds=tracks.SelectMany(t=>new[]{t.Start,t.End}).ToArray();
            if(bounds.Length==0)throw new InvalidDataException("Known stored timeline extent unavailable.");
            return new(name,exact.Index,exact.PhysicalTiming,Array.AsReadOnly(tracks),retained,cameraRetained,bounds.Min(),bounds.Max(),clocks.Count(c=>c.EndSeconds is null))
            {
                unknownCameraClock=doc.Actions.Any(a=>(a.Shot is not null || Modifier(a)) && !Timed(a))
            };
        }
        catch{cameraRetained?.Dispose();retained.Dispose();throw;}

    }
    public Frame Sample(AuthoredCinematicSegment segment,double elapsed)
    {
        ObjectDisposedException.ThrowIf(retention is null,this);
        if(segment.TimelineStart!=actorClock.StartSeconds||segment.TimelineEnd!=actorClock.EndSeconds)
            throw new InvalidDataException("Selected occurrence clock changed.");
        double t=segment.TimelineStart+elapsed;
        float source=segment.SourceSeconds(elapsed);
        var stored=SampleStored(t);
        return new(t,source,ActorOccurrence,stored.Shot,stored.Markers,stored.Camera);
    }
    public StoredFrame SampleStored(double t)
    {
        ObjectDisposedException.ThrowIf(retention is null,this);
        if(!double.IsFinite(t)||t<KnownStart||t>KnownEnd)throw new ArgumentOutOfRangeException(nameof(t));
        // Stored action intervals (not the curve key envelope); no selection guessed at overlap.
        var shots=tracks.Where(a=>a.IsShot&&a.Start<=t&&t<a.End).Take(2).ToArray();
        var markers=tracks.Where(a=>a.IsMarker&&a.Index!=ActorOccurrence&&a.Start<=t&&(t<a.End||a.Start==a.End&&a.Start==t)).Take(8)
            .Select(a=>$"{a.Label} ({a.Start:0.###}-{a.End:0.###} s)");
        string? issue=unknownCameraClock ? "Unresolved shot or modifier timing." :
            shots.Length==0 ? "No active shot." :
            shots.Length!=1 ? "Overlapping shots." :
            shots[0].Primary is null ? "No complete supported primary shot." :
            shots[0].Primary!.RelativeTargetKey!=0 ? "Unresolved camera target." :
            tracks.Any(a=>a.CameraModifier && a.Start<=t && (t<a.End || a.Start==a.End && t==a.Start))
                ? "Unsupported camera or time modifier." : null;
        var pose=issue is null ? shots[0].Primary!.Sample(t) : null;
        if(pose is null) issue??="Invalid camera sample.";
        return new(t,shots.Length==1?shots[0].Label:shots.Length==0?"No stored shot at this time":"Overlapping shots; runtime choice unresolved",string.Join("; ",markers),shots.Length==1?shots[0].Camera?.Sample(t):null)
            {CameraPose=pose,CameraIssue=issue};
    }
    private static string Safe(string? s,string fallback)=>string.IsNullOrWhiteSpace(s)||s.Any(char.IsControl)?fallback:s.Length>128?s[..128]:s;
    private static string Label(MovieTimelineAction a)=>a.Shot is {} shot
        ?shot.Shots.Count==1?Safe(shot.Shots[0].Primary.Name,"Unnamed shot"):"Multiple shot entries; runtime choice unresolved"
        :Safe(a.InvokeFxEvent?.FXEventName??a.CameraSystemEvent?.TagExpressionText??a.ScriptTop?.StringId??a.StoredScriptName,a.NativeClass);
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    public void Dispose(){Interlocked.Exchange(ref cameraRetention,null)?.Dispose();Interlocked.Exchange(ref retention,null)?.Dispose();}
}

/// <summary>One qualified stored primary shot, mathematical nominal forward values only.</summary>
public sealed class StoredCameraProfile
{
    private static readonly string[] Names=["Pos X","Pos Y","Pos Z","Rot X","Rot Y","Rot Z","Fov"];
    private readonly MoviePhysicalTiming timing;
    private readonly MovieShotCurveSampler?[] channels;
    private readonly bool relative;
    private StoredCameraProfile(MoviePhysicalTiming timing,MovieShotCurveSampler?[] channels,bool relative)
    {this.timing=timing;this.channels=channels;this.relative=relative;}
    public static int CountKeys(MovieTimelineAction action)=>action.Shot is {Shots.Count:1} shot
        ?shot.Shots[0].Primary.Curves.Where(c=>c.Name is not null&&Names.Contains(c.Name,StringComparer.Ordinal)).Sum(c=>c.Keys.Count):0;
    public static StoredCameraProfile? Create(MovieTimelineAction action,int maximumKeys,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();var timing=action.PhysicalTiming;
        if(action.Shot is not {Shots.Count:1} shot||timing is not {StartSeconds:>=0,EndSeconds:not null,DurationSeconds:>0,LocalOffsetSeconds:not null}||CountKeys(action)>maximumKeys)return null;
        var entry=shot.Shots[0];if(entry.Primary.PresentRaw!=1)return null;
        var channels=new MovieShotCurveSampler?[Names.Length];
        for(int i=0;i<Names.Length;i++)
        {
            token.ThrowIfCancellationRequested();var matching=entry.Primary.Curves.Where(c=>c.Name==Names[i]).Take(2).ToArray();
            if(matching.Length==1)channels[i]=MovieShotCurveSampler.Create(matching[0],token);
        }
        return channels.All(c=>c is null)?null:new(timing,channels,entry.RawKey!=0);
    }
    public StoredCameraSample? Sample(double timelineSeconds)
    {
        if(!double.IsFinite(timelineSeconds)||!(timelineSeconds>=timing.StartSeconds&&timelineSeconds<timing.EndSeconds))return null;
        double local=timelineSeconds-timing.StartSeconds!.Value+timing.LocalOffsetSeconds!.Value;
        if(!double.IsFinite(local))return null;
        var values=new StoredCameraValue[Names.Length];
        for(int i=0;i<values.Length;i++)
        {
            var s=channels[i];values[i]=s is null?new(Names[i],null,false):new(Names[i],s.Sample(local),s.Start!=s.End&&(local<s.Start||local>s.End));
        }
        return new(local,relative,Array.AsReadOnly(values));
    }
}

public sealed record StoredCameraValue(string Channel,double? Value,bool EndpointHeld);
public sealed record StoredCameraSample(double LocalSeconds,bool RelativeTarget,IReadOnlyList<StoredCameraValue> Values)
{
    public string Describe(bool applied=false)
    {
        string Value(int i)=>Values[i].Value is {} v?v.ToString("0.###",CultureInfo.InvariantCulture)+(Values[i].EndpointHeld?" (endpoint held)":""):"unavailable";
        return $"Stored camera time: {LocalSeconds:0.###} s\nPosition XYZ (raw units): {Value(0)}, {Value(1)}, {Value(2)}\nRotation XYZ (degrees): {Value(3)}, {Value(4)}, {Value(5)}\nFOV (degrees): {Value(6)}\n"+
            (RelativeTarget?"Target-relative camera; target unresolved. ":"No stored relative target. ")+
            (applied?"Nominal primary shot in script space. In-game camera and placement are unverified.":
                "Scene placement, runtime choices and reverse/loop are unresolved; viewport unchanged.");
    }
}

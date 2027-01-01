using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Animation;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

public sealed record CinematicCandidateScope(int ScriptRoots,IReadOnlyList<long> Candidates,int TypedClipIds,long ScriptBytes,string DependencySha256,FileStamp DependencyStamp);
public sealed record CinematicIndexProgress(int Visited,int Total,int CompleteActions,int NamedRoles,long ScriptBytes,long ClipHeaderBytes);
public sealed record CinematicScriptDiagnostic(long Ordinal,string Message,int RejectedActions=0);
public sealed record CinematicClipFrame(bool Qualified,uint? AnimationVersion,string Diagnostic);
public sealed record CinematicActionReference(ResourceIdentity Script,string ScriptSha256,int ActionStart,int ActionEnd,string ActionSha256,
    string? StoredActionName,MovieAnimationAliasKeys Keys,MovieTypedReference RawClip,ResourceIdentity? Clip,
    CinematicClipFrame ClipFrame,MovieAliasResolutionStatus PrimaryRoleStatus,MovieAliasEntry? PrimaryRole,
    MovieAliasEntry? RelativeRole,MovieAliasEntry? ParentRole,ResourceIdentity? AuxiliaryGraph,int? TrailerStart,string? TrailerSha256)
{
    public bool PlainStoredOffset {get;init;}
    public AuthoredCinematicSegmentSpec? MaskTiming {get;init;}
    public CinematicOwnerTiming? OwnerTiming {get;init;}
    public MovieLocalCharacter? LocalCharacter {get;init;}
    public string RoleName=>PrimaryRole?.StoredName??"Unknown role";
    public bool CharacterModelIdentityVerified=>false;
    public IReadOnlyList<CinematicStoredItemLink> StoredItems {get;init;}=[];
}

/// <summary>Opt-in candidate census over exact type4288 dependency roots. Each stored action is independently
/// framed and resolved against its own outer COM_CONT and exact index identity. Only exact stored item links read bounded catalog/track metadata; no eager rig, geometry, or
/// actual playback claim. One bounded script snapshot at a time; only compact metadata survives.</summary>
public sealed partial class MovieCinematicBulkIndex : IDisposable
{
    public const int MaximumScripts=8192,MaximumActions=200_000,MaximumActionsPerScript=20_000,MaximumTypedClipIds=100_000;
    public const long MaximumScriptBytes=512L*1024*1024,MaximumClipHeaderBytes=32L*1024*1024,MaximumRetainedBytes=128L*1024*1024;
    private const int MaximumDependencyBytes=64*1024*1024;
    private const long AliasRetainedBytes=96L*1024*1024;
    private static readonly byte[] ActionSignature=[0xba,0x0f,0,0,6,0,0,0,.. "COM_CONT"u8.ToArray()];
    private readonly ArchiveSnapshot source;
    private readonly List<IDisposable> held=[];
    private readonly List<CinematicActionReference> rows=[];
    private readonly List<CinematicScriptDiagnostic> diagnostics=[];
    private readonly HashSet<uint> packages=[];
    private bool disposed;
    private CinematicCutsceneCatalog? cutsceneCatalog;
    private MovieCinematicBulkIndex(ArchiveSnapshot source,CinematicCandidateScope scope)
    {this.source=source;Scope=scope;Revision=new(source.IndexContentId,source.PhysicalSourceStamp);}
    public SourceRevision Revision{get;}
    public CinematicCandidateScope Scope{get;}
    public IReadOnlyList<CinematicActionReference> Rows=>rows;
    public IReadOnlyList<CinematicCutsceneEntry> Cutscenes=>cutsceneCatalog?.Rows??[];
    public int CutsceneScriptsIndexed=>cutsceneCatalog?.IndexedScripts??0;
    public int CutsceneScriptsOmitted=>Math.Max(0,VisitedScripts-CutsceneScriptsIndexed);
    public int CutsceneRejectedHeaders=>cutsceneCatalog?.RejectedHeaders??0;
    public long CutsceneRetainedBytes=>cutsceneCatalog?.RetainedBytes??0;
    public long CutsceneActivityBytes=>cutsceneCatalog?.ActivityBytes??0;
    public string? CutsceneCoverageDiagnostic=>cutsceneCatalog?.CoverageDiagnostic;
    /// <summary>All animation-dependent candidate scripts visited by the optional list collector, not all game cutscenes or all actions decoded.</summary>
    public bool CompleteCutsceneCandidateCoverage=>cutsceneCatalog is not null&&CompleteCandidateScope&&CutsceneScriptsOmitted==0&&CutsceneRejectedHeaders==0&&CutsceneCoverageDiagnostic is null;
    public IReadOnlyList<CinematicScriptDiagnostic> Diagnostics=>diagnostics;
    public int VisitedScripts{get;private set;}
    public int QualifiedScripts{get;private set;}
    public int RejectedActions{get;private set;}
    public int ActionCandidates{get;private set;}
    public int KnownRoleRows{get;private set;}
    public int ExactClipRows{get;private set;}
    public int FramedClipRows{get;private set;}
    public int DistinctExactClips{get;private set;}
    public long ScriptBytesRead{get;private set;}
    public long ClipHeaderBytesRead{get;private set;}
    public long RetainedBytes{get;private set;}
    public string? LimitDiagnostic{get;private set;}
    public bool CompleteCandidateScope=>VisitedScripts==Scope.Candidates.Count&&LimitDiagnostic is null;
    public IReadOnlyList<CinematicObservedStart> ObservedStarts(CinematicActionReference row)=>MovieCinematicObservedEvidence.Match(Revision,Scope.DependencySha256,row);

    public static async Task<CinematicCandidateScope> DiscoverAsync(ArchiveSnapshot source,AssetMemoryBudget budget,CancellationToken token=default)
    {
        var path=Path.ChangeExtension(source.IndexPath,".dep");var rp=new FileRevisionProvider();var stamp=rp.Capture(path);
        if(!stamp.Exists||stamp.Length<28||stamp.Length>MaximumDependencyBytes)throw new InvalidDataException("No bounded movie dependency candidate table.");
        using var reservation=budget.Reserve(stamp.Length+6*1024*1024,"cinematic dependency candidates");
        var raw=new byte[checked((int)stamp.Length)];
        await using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true))
        {if(input.Length!=stamp.Length)throw new ArchiveException("SourceChanged","Movie dependency extent changed.");await input.ReadExactlyAsync(raw,token).ConfigureAwait(false);}
        if(rp.Capture(path)!=stamp||rp.Capture(source.IndexPath)!=source.IndexStamp)throw new ArchiveException("SourceChanged","Movie dependency/index changed.");
        return ParseScope(source,raw,stamp,token);
    }
    public static CinematicCandidateScope ParseScope(ArchiveSnapshot source,byte[] raw,FileStamp stamp,CancellationToken token=default)
    {
        if(raw.Length<28||raw.Length>MaximumDependencyBytes||!raw.AsSpan(0,20).SequenceEqual("QUANTICDREAMTABINDEX"u8)||BE(raw,20)!=18||BE(raw,24)!=(uint)source.Records.Count)
            throw new InvalidDataException("Unsupported movie dependency candidate header/count.");
        int at=28,scriptRoots=0;long scriptBytes=0;var candidates=new List<long>();var ids=new HashSet<uint>();
        foreach(var r in source.Records)
        {
            token.ThrowIfCancellationRequested();
            if(at>raw.Length-16||BE(raw,at)!=r.Type||BE(raw,at+4)!=r.Flags||BE(raw,at+8)!=r.Id)
                throw new InvalidDataException($"Dependency row does not match exact index identity {r.Ordinal}.");
            uint n=BE(raw,at+12);at+=16;if(n>(raw.Length-at)/20)throw new InvalidDataException("Truncated dependency candidate entries.");
            if(r.Type==MovieTimelineReader.ScriptResourceType)
            {
                scriptRoots++;bool candidate=false;
                for(int j=0;j<n;j++)if(BE(raw,at+j*20)==AnimationDataReader.ResourceType){candidate=true;ids.Add(BE(raw,at+j*20+4));if(ids.Count>MaximumTypedClipIds)throw new InvalidDataException("Dependency typed clip candidate cap exceeded.");}
                if(candidate)
                {
                    if(candidates.Count==MaximumScripts)throw new InvalidDataException("Cinematic dependency scope exceeds script cap.");
                    candidates.Add(r.Ordinal);scriptBytes=checked(scriptBytes+r.StoredSize);
                }
            }
            at=checked(at+(int)n*20);
        }
        if(at!=raw.Length)throw new InvalidDataException("Dependency table did not consume exact extent.");
        return new(scriptRoots,candidates.AsReadOnly(),ids.Count,scriptBytes,Hash(raw),stamp);
    }
    public static async Task<MovieCinematicBulkIndex> ReadAsync(ArchiveSnapshot source,AssetMemoryBudget budget,IProgress<CinematicIndexProgress>? progress=null,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(source);ArgumentNullException.ThrowIfNull(budget);token.ThrowIfCancellationRequested();
        var scope=await DiscoverAsync(source,budget,token).ConfigureAwait(false);var index=new MovieCinematicBulkIndex(source,scope);
        var watch=Stopwatch.StartNew();index.cutsceneCatalog=new CinematicCutsceneCatalog(budget);
        foreach(var ordinal in scope.Candidates)index.packages.Add(source.Records[(int)ordinal].Package);
        try
        {
            using var session=ArchiveSourceSession.Acquire(source,(size,category)=>budget.Reserve(size,category));
            using var lookupMemory=budget.Reserve(16L*1024*1024,"cinematic typed target lookup");
            var lookup=source.Records.Where(r=>r.Type is 3 or 29 or 2033 or 15000).GroupBy(r=>(r.Type,r.Id)).ToDictionary(g=>g.Key,g=>g.Take(2).ToArray());
            var clipFrames=new Dictionary<long,CinematicClipFrame>();
            var itemCatalogs=new Dictionary<long,CinematicStoredCatalogSource>();var itemTracks=new Dictionary<long,CinematicItemTrackMetadata>();
            var resolver=new ArchiveResourceResolver(source);var timeline=new MovieTimelineReader();
            foreach(var ordinal in scope.Candidates)
            {
                token.ThrowIfCancellationRequested();
                if(watch.Elapsed-index.cutsceneCatalog.Elapsed>TimeSpan.FromMinutes(5)){index.LimitDiagnostic="Five-minute cinematic indexing bound reached.";break;}
                if(index.ActionCandidates>=MaximumActions||index.RetainedBytes>=MaximumRetainedBytes){index.LimitDiagnostic="Cinematic action/metadata budget reached.";break;}
                var r=source.Records[(int)ordinal];index.packages.Add(r.Package);
                if(r.Ordinal!=ordinal||r.Type!=4288||r.Validity!=ResourceValidity.Valid||r.StoredSize<20||r.StoredSize>MovieTimelineReader.MaximumBulkInputBytes)
                {index.diagnostics.Add(new(ordinal,"Unavailable or outside 8 MiB script profile."));index.VisitedScripts++;continue;}
                if(r.StoredSize>MaximumScriptBytes-index.ScriptBytesRead){index.LimitDiagnostic="Total cinematic script read budget reached.";break;}
                try
                {
                    using var scratch=budget.Reserve(checked(r.StoredSize*2+AliasRetainedBytes+32L*1024*1024),"one cinematic script and alias parse");
                    var id=new ResourceIdentity(source.IndexContentId,ordinal);var bytes=await resolver.ReadAsync(id,0,(int)r.StoredSize,token).ConfigureAwait(false);
                    index.ScriptBytesRead+=bytes.Length;index.packages.Add(r.Package);
                    var table=ParseOuterReferences(bytes,out int bodyStart);
                    var trailer=FindTrailer(bytes,bodyStart,token);
                    if(trailer is null)throw new InvalidDataException("No unique exact editor alias trailer boundary; action scope unresolved.");
                    var scriptHash=Hash(bytes);var sourceExtent=new SourceExtent(r.VolumeName,r.Offset,r.StoredSize,scriptHash);
                    var alias=MovieAliasEvidenceReader.ReadTrailer(bytes.AsMemory(trailer.Value),id,index.Revision,trailer.Value,[sourceExtent],token,
                        MovieTimelineReader.MaximumBulkInputBytes,new(MaximumPayloadBytes:MovieTimelineReader.MaximumBulkInputBytes,MaximumNodes:200_000,
                        MaximumEdges:500_000,MaximumRetainedBytes:AliasRetainedBytes),includeStoredObjects:table.Keys.Any(k=>k.Item1==3));
                    var aliases=alias.Entries.ToLookup(a=>a.Key);var objectTargets=alias.StoredObjectTargets.ToLookup(t=>t.AliasKey);
                    var trailerHash=Hash(bytes.AsSpan(trailer.Value));
                    var found=FindActions(timeline,bytes,bodyStart,trailer.Value,token,out int candidates,out int rejected);
                    index.ActionCandidates+=candidates;index.RejectedActions+=rejected;
                    if(index.ActionCandidates>MaximumActions){index.LimitDiagnostic="Cinematic action candidate cap reached.";break;}
                    var compact=new List<CinematicActionReference>(found.Count);
                    foreach(var action in found)
                    {
                        token.ThrowIfCancellationRequested();var raw=action.AnimationReference!.Value;var keys=action.StoredAliasKeys!.Value;
                        var clipRecord=Resolve(raw,2033,table,lookup);
                        var clip=clipRecord is null?null:new ResourceIdentity(source.IndexContentId,clipRecord.Ordinal);
                        CinematicClipFrame frame;
                        if(clipRecord is null)frame=new(false,null,"Exact outer/index clip reference unresolved.");
                        else if(!clipFrames.TryGetValue(clipRecord.Ordinal,out frame!))
                        {
                            frame=await index.ReadClipFrameAsync(resolver,clipRecord,clip!,token).ConfigureAwait(false);
                            clipFrames.Add(clipRecord.Ordinal,frame);
                        }
                        var graph=action.MotionGraphSource is {} pair?Resolve(pair,15000,table,lookup):null;
                        if(graph is not null)index.packages.Add(graph.Package);
                        var primary=ResolveAlias(keys.Primary);var relative=ResolveAlias(keys.Secondary);var parent=ResolveAlias(keys.ParentEntity);
                        List<CinematicStoredItemLink>? items=null;
                        if(frame.Qualified&&clipRecord is not null&&primary.Status==MovieAliasResolutionStatus.Unique)
                        {
                            foreach(var target in objectTargets[keys.Primary])
                            {
                                var catalog=Resolve(new MovieTypedReference(3,target.CatalogId),3,table,lookup);
                                if(catalog is null)continue;
                                if(!itemCatalogs.TryGetValue(catalog.Ordinal,out var model))
                                {
                                    model=await index.ReadStoredCatalogAsync(resolver,catalog,lookup,budget,token).ConfigureAwait(false);
                                    itemCatalogs.Add(catalog.Ordinal,model);
                                }
                                if(!itemTracks.TryGetValue(clipRecord.Ordinal,out var tracks))
                                {
                                    tracks=await index.ReadItemTracksAsync(resolver,clipRecord,budget,token).ConfigureAwait(false);
                                    itemTracks.Add(clipRecord.Ordinal,tracks);
                                }
                                (items??=[]).Add(new(target,model,tracks,CinematicStoredItemLink.MatchStandaloneNodes(model,tracks)));
                            }
                        }
                        compact.Add(new(id,scriptHash,action.StartOffset,action.EndOffset,Hash(action.EncodedAction.Span),action.StoredScriptName,keys,raw,clip,frame,
                            primary.Status,primary.Entry,relative.Entry,parent.Entry,graph is null?null:new(source.IndexContentId,graph.Ordinal),trailer,trailerHash)
                            {PlainStoredOffset=CinematicMixedStoredLayout.Supported(action.AnimationPlaybackProfile)&&
                                action.AnimationTiming is {StartFrame:0,Speed:1,Loops:1}&&action.PhysicalTiming.LocalOffsetSeconds==0,
                             StoredItems=items?.AsReadOnly()??(IReadOnlyList<CinematicStoredItemLink>)Array.Empty<CinematicStoredItemLink>()});
                    }
                    // Retain timing metadata only on scripts with a qualified single-owner
                    // item. No change to normal actor blending or shared placement rules.
                    if(compact.Any(a=>a.StoredItems.Any(i=>i.Tracks.OwnerOnly)))
                    {
                        for(int j=0;j<compact.Count;j++)
                        {
                            token.ThrowIfCancellationRequested();
                            if(CinematicOwnerTiming.From(found[j]) is {} timing)
                                compact[j]=compact[j] with{OwnerTiming=timing};
                            else if(CinematicOwnerTiming.MaskTiming(found[j]) is {} mask)
                                compact[j]=compact[j] with{MaskTiming=mask};
                        }
                    }
                    // Existing mixed-item scripts only. Reuse this exact buffer and never
                    // replace the primary registry role with a local fallback.
                    if(compact.Count<=MovieAddressEvidenceReader.MaximumLocalRoles&&
                        compact.Any(a=>a.StoredItems.Any(NativeRigidItemAnimationSession.CanAttempt)))
                    {
                        var requests=compact.Where(a=>a.Keys is {ParentEntity:0,Secondary:>0}&&
                            a.PrimaryRoleStatus==MovieAliasResolutionStatus.Unique&&a.PrimaryRole!=null&&a.RelativeRole!=null&&
                            a.StoredItems.Count==0).Select(a=>(a.Keys.Primary,a.Keys.Secondary)).Distinct().ToArray();
                        if(requests.Length!=0)
                        {
                            try
                            {
                                var local=MovieAddressEvidenceReader.ReadLocalCharacters(bytes,r,id,index.Revision,sourceExtent,requests,[],token);
                                for(int j=0;j<compact.Count;j++)
                                {
                                    var action=compact[j];
                                    if(local.TryGetValue((action.Keys.Primary,action.Keys.Secondary),out var actor)&&
                                        Resolve(new(3,actor.Catalog.CatalogId),3,table,lookup)!=null)
                                        compact[j]=action with{LocalCharacter=actor};
                                }
                            }
                            catch(InvalidDataException){ /* Optional fallback unavailable. Preserve isolated evidence. */ }
                        }
                    }
                    long retained=checked(1024L+compact.Sum(a=>512L+(a.OwnerTiming==null&&a.MaskTiming==null?0:256L)+(a.LocalCharacter==null?0:4096L)+TextBytes(a.StoredActionName)+TextBytes(a.PrimaryRole?.StoredName)+TextBytes(a.RelativeRole?.StoredName)+TextBytes(a.ParentRole?.StoredName)+TextBytes(a.PrimaryRole?.NestedKey.Context.StoredText)+a.StoredItems.Sum(i=>1024L+TextBytes(i.Target.StoredObjectLabel)+i.Model.Nodes.Count*160L+i.Tracks.Keys.Count*8L)));
                    if(retained>MaximumRetainedBytes-index.RetainedBytes){index.LimitDiagnostic="Retained cinematic metadata bound reached.";break;}
                    var keep=budget.Reserve(retained,"compact cinematic action metadata");
                    try{index.rows.AddRange(compact);index.held.Add(keep);index.RetainedBytes+=retained;}
                    catch{keep.Dispose();throw;}
                    // Optional side metadata uses only the already-owned immutable script and
                    // rows just admitted to the essential index. Preserve all future essential
                    // 128 MiB retained allowance plus conservative ordinary later indexing
                    // headroom (registry retention/decode, role and rig metadata). The current
                    // essential scratch lease is released before the next stage; do not double charge it.
                    index.cutsceneCatalog.CollectScript(index.Revision,id,scriptHash,bodyStart,trailer.Value,trailerHash,bytes,compact,
                        checked(MaximumRetainedBytes-index.RetainedBytes+416L*1024*1024-scratch.Bytes),token);
                    if(compact.Count>0)index.QualifiedScripts++;
                    index.KnownRoleRows+=compact.Count(a=>a.PrimaryRole is not null);
                    index.ExactClipRows+=compact.Count(a=>a.Clip is not null);
                    index.FramedClipRows+=compact.Count(a=>a.ClipFrame.Qualified);
                    if(rejected>0||!alias.Qualified||compact.Count==0)index.diagnostics.Add(new(ordinal,
                        (alias.Qualified?"":alias.Diagnostic+" ")+(compact.Count==0?"No complete play-animation actions. ":"")+(rejected>0?$"{rejected} malformed or overlapping action candidates.":""),rejected));
                    (MovieAliasResolutionStatus Status,MovieAliasEntry? Entry) ResolveAlias(ulong key)
                    {
                        if(key==0)return(MovieAliasResolutionStatus.NotApplicable,null);
                        if(!alias.Qualified)return(MovieAliasResolutionStatus.Unavailable,null);
                        var matches=aliases[key].Take(2).ToArray();
                        return matches.Length switch {0=>(MovieAliasResolutionStatus.Missing,null),1=>(MovieAliasResolutionStatus.Unique,matches[0]),_=>(MovieAliasResolutionStatus.Ambiguous,null)};
                    }
                }
                catch(OperationCanceledException){throw;}
                catch(ArchiveException e)when(e.Code=="SourceChanged"){throw;}
                catch(Exception e)when(e is InvalidDataException or ArchiveException or IOException or OverflowException)
                {index.diagnostics.Add(new(ordinal,e.Message));}
                index.VisitedScripts++;
                if(index.VisitedScripts%16==0)progress?.Report(new(index.VisitedScripts,scope.Candidates.Count,index.rows.Count,index.KnownRoleRows,index.ScriptBytesRead,index.ClipHeaderBytesRead));
            }
            index.DistinctExactClips=index.rows.Where(a=>a.Clip is not null).Select(a=>a.Clip).Distinct().Count();
            index.EnsureCurrent(source);token.ThrowIfCancellationRequested();
            progress?.Report(new(index.VisitedScripts,scope.Candidates.Count,index.rows.Count,index.KnownRoleRows,index.ScriptBytesRead,index.ClipHeaderBytesRead));
            return index;
        }
        catch{index.Dispose();throw;}
    }
    public static Dictionary<(uint,uint),int> ParseOuterReferences(byte[] bytes,out int bodyStart)
    {
        if(bytes.Length<20||!bytes.AsSpan(0,8).SequenceEqual("COM_CONT"u8)||U32(bytes,8)!=6)throw new InvalidDataException("No qualified outer COM_CONT v6.");
        uint length=U32(bytes,12),count=U32(bytes,16);
        if(count>4096||length<4+count*9||length>bytes.Length-16)throw new InvalidDataException("Outer COM_CONT reference extent invalid.");
        bodyStart=checked(20+(int)count*9);if(bodyStart>bytes.Length)throw new InvalidDataException("Outer reference table truncated.");
        var table=new Dictionary<(uint,uint),int>();
        for(int i=0;i<count;i++){var key=(U32(bytes,20+i*9),U32(bytes,24+i*9));table[key]=table.GetValueOrDefault(key)+1;}
        // The complete COM_CONT body, not only its reference rows, precedes following movie data.
        bodyStart=checked(16+(int)length);
        return table;
    }
    private static ResourceRecord? Resolve(MovieTypedReference pair,uint expected,Dictionary<(uint,uint),int> table,Dictionary<(uint,uint),ResourceRecord[]> lookup)
    {
        if(pair.Type!=expected||table.GetValueOrDefault((pair.Type,pair.Id))!=1||!lookup.TryGetValue((pair.Type,pair.Id),out var matches)||matches.Length!=1||matches[0].Validity!=ResourceValidity.Valid)return null;
        return matches[0];
    }
    public static int? FindTrailer(byte[] bytes,int start,CancellationToken token=default)
    {
        if(bytes.Length<9||start<0||start>bytes.Length-9||bytes[^3]!=0||bytes[^2]!=0||bytes[^1]!=0)return null;
        int? candidate=null;
        for(int p=start;p<bytes.Length-9;p++)
        {
            if((p&4095)==0)token.ThrowIfCancellationRequested();
            if(bytes[p]!=0||bytes[p+1]!=0||U32(bytes,p+2)!=bytes.Length-p-9)continue;
            if(candidate is not null)return null;candidate=p;
        }
        return candidate;
    }
    public static IReadOnlyList<MovieTimelineAction> FindActions(MovieTimelineReader timeline,byte[] bytes,int start,int end,CancellationToken token,out int candidates,out int rejected)
    {
        if(start<0||end<start||end>bytes.Length||bytes.Length>MovieTimelineReader.MaximumBulkInputBytes)throw new InvalidDataException("Invalid bounded action search extent.");
        var actions=new List<MovieTimelineAction>();candidates=0;rejected=0;int pos=start;
        while(pos<=end-ActionSignature.Length)
        {
            token.ThrowIfCancellationRequested();int rel=bytes.AsSpan(pos,end-pos).IndexOf(ActionSignature);if(rel<0)break;int at=pos+rel;pos=at+1;
            if(++candidates>MaximumActionsPerScript)throw new InvalidDataException("Too many play-animation signature candidates in one script.");
            try
            {
                var action=timeline.DecodeActionFromSnapshot(4288,bytes,at,token);
                if(action.ClassId!=0xfba||action.AnimationReference is null||action.StoredAliasKeys is null||action.EndOffset>end)throw new InvalidDataException("Incomplete action crosses proven script boundary.");
                actions.Add(action);
            }
            catch(InvalidDataException){rejected++;}
        }
        var overlaps=new bool[actions.Count];int longest=-1,maxEnd=-1;
        for(int i=0;i<actions.Count;i++)
        {
            if(actions[i].StartOffset<maxEnd){overlaps[i]=true;overlaps[longest]=true;}
            if(actions[i].EndOffset>maxEnd){maxEnd=actions[i].EndOffset;longest=i;}
        }
        rejected+=overlaps.Count(z=>z);return actions.Where((a,i)=>!overlaps[i]).ToArray();
    }
    private async Task<CinematicClipFrame> ReadClipFrameAsync(ArchiveResourceResolver resolver,ResourceRecord clip,ResourceIdentity id,CancellationToken token)
    {
        packages.Add(clip.Package);
        if(clip.StoredSize<48||clip.StoredSize>AnimationDataReader.MaximumResourceBytes)return new(false,null,"Clip extent outside supported frame profile.");
        if(ClipHeaderBytesRead>MaximumClipHeaderBytes-304)return new(false,null,"Clip header read budget reached.");
        int prefixLen=(int)Math.Min(256,clip.StoredSize);
        var prefix=await resolver.ReadAsync(id,0,prefixLen,token).ConfigureAwait(false);ClipHeaderBytesRead+=prefixLen;
        long pos=0;uint version=0;
        foreach(var tag in new[]{"COM_CONT","LOADCONT","ANIMDATA"})
        {
            token.ThrowIfCancellationRequested();if(pos>clip.StoredSize-16)return new(false,null,"Truncated clip frame header.");
            byte[] header;if(pos<=prefix.Length-16)header=prefix.AsSpan((int)pos,16).ToArray();
            else{header=await resolver.ReadAsync(id,pos,16,token).ConfigureAwait(false);ClipHeaderBytesRead+=16;}
            if(!header.AsSpan(0,8).SequenceEqual(System.Text.Encoding.ASCII.GetBytes(tag)))return new(false,null,$"Expected {tag} frame.");
            version=U32(header,8);uint length=U32(header,12);
            if(length>clip.StoredSize-pos-16)return new(false,null,"Clip frame body exceeds exact resource extent.");
            pos=checked(pos+16+length);
        }
        return pos==clip.StoredSize?new(true,version,"Exact framed record extents; encoded clip body not decoded."):new(false,null,"Bytes follow ANIMDATA frame.");
    }
    public void EnsureCurrent(ArchiveSnapshot expected)
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        if(expected.IndexContentId!=Revision.IndexContentId||expected.PhysicalSourceStamp!=Revision.PhysicalSourceStamp)throw new ArchiveException("SourceChanged","Cinematic index belongs to another archive revision.");
        var rp=new FileRevisionProvider();
        if(rp.Capture(source.IndexPath)!=source.IndexStamp||rp.Capture(Path.ChangeExtension(source.IndexPath,".dep"))!=Scope.DependencyStamp)throw new ArchiveException("SourceChanged","Cinematic source index/dependency changed.");
        foreach(var v in source.Volumes.Where(v=>packages.Contains(v.Package)))if(rp.Capture(v.FilePath)!=v.Stamp)throw new ArchiveException("SourceChanged","Cinematic source volume changed.");
    }
    public void Dispose(){if(disposed)return;disposed=true;cutsceneCatalog?.Dispose();cutsceneCatalog=null;foreach(var lease in held)lease.Dispose();held.Clear();rows.Clear();diagnostics.Clear();}
    private static long TextBytes(string? s)=>2L*(s?.Length??0);
    private static uint U32(byte[] b,int at)=>BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(at,4));
    private static uint BE(byte[] b,int at)=>BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at,4));
    private static string Hash(ReadOnlySpan<byte> data)=>Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}

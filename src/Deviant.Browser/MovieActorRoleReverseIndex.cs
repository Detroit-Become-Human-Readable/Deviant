using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

public sealed record MovieScriptRoleIdentity(ResourceIdentity Script,ulong AliasKey);
public sealed record MovieActorRoleUse(MovieScriptRoleIdentity Role,string StoredRoleName,ResourceIdentity Clip,uint ClipNativeId,
    int ActionStart,int ActionEnd,string ActionSha256,MovieAliasNestedKeyEvidence NestedTarget,
    ulong RelativeToKey,string? StoredRelativeTo,ResourceIdentity? MotionGraphSource)
{
    public bool CharacterModelIdentityVerified=>false;
    public CinematicPlacementRequest? Placement {get;init;}
}
public sealed class MovieActorRoleReverseIndex
{
    public SourceRevision Revision {get;}
    public IReadOnlyList<MovieActorRoleUse> Uses {get;}
    public int DuplicateActions {get;}
    public int UnqualifiedActions {get;}
    public int ConflictingActions {get;}
    private readonly ILookup<ResourceIdentity,MovieActorRoleUse> byClip;
    private readonly ILookup<MovieScriptRoleIdentity,MovieActorRoleUse> byRole;
    private MovieActorRoleReverseIndex(SourceRevision revision,MovieActorRoleUse[] uses,int duplicates,int unqualified,int conflicts)
    {Revision=revision;Uses=Array.AsReadOnly(uses);DuplicateActions=duplicates;UnqualifiedActions=unqualified;ConflictingActions=conflicts;byClip=uses.ToLookup(x=>x.Clip);byRole=uses.ToLookup(x=>x.Role);}
    public IReadOnlyList<MovieActorRoleUse> ForClip(ResourceIdentity clip)=>Array.AsReadOnly(byClip[clip].ToArray());
    public IReadOnlyList<MovieActorRoleUse> ForRole(MovieScriptRoleIdentity role)=>Array.AsReadOnly(byRole[role].ToArray());
    public IReadOnlyList<MovieActorRoleUse> SearchRoleName(string text)=>Array.AsReadOnly(Uses.Where(x=>x.StoredRoleName.Contains(text,StringComparison.OrdinalIgnoreCase)).ToArray());
    public static MovieActorRoleReverseIndex Build(SourceRevision revision,IEnumerable<MovieActorRoleInspection> inspections)
    {
        ArgumentNullException.ThrowIfNull(revision);ArgumentNullException.ThrowIfNull(inspections);
        var uses=new Dictionary<(ResourceIdentity Script,int Start,int End),MovieActorRoleUse>();var conflicts=new HashSet<(ResourceIdentity,int,int)>();int duplicate=0,unknown=0;
        foreach(var i in inspections)
        {
            if(i.Revision!=revision||i.Source.IndexContentId!=revision.IndexContentId)throw new ArgumentException("Movie evidence from another archive revision.");
            if(!i.RoleReferenceQualified||i.PrimaryRole.Candidates.Count!=1||i.ClipResolution.Status!=ReferenceStatus.Unique||i.ClipResolution.Candidates.Count!=1||
                i.Action.AnimationReference is not {Type:2033} pair||i.Action.StoredAliasKeys is not {} keys||i.ActionExtent.Container!=i.Source||
                i.ActionExtent.Offset!=i.Action.StartOffset||i.ActionExtent.Length!=i.Action.EndOffset-i.Action.StartOffset||i.Action.StartOffset<0||i.Action.EndOffset<=i.Action.StartOffset)
            {unknown++;continue;}
            var role=i.PrimaryRole.Candidates[0];var clip=i.ClipResolution.Candidates[0];
            if(i.PrimaryRole.Key!=keys.Primary||role.Key!=keys.Primary||keys.Primary==0||clip.IndexContentId!=revision.IndexContentId||clip.MemberPath is not null||string.IsNullOrWhiteSpace(role.StoredName))
            {unknown++;continue;}
            var relative=i.SecondaryRole.Status==MovieAliasResolutionStatus.Unique&&i.SecondaryRole.Key==keys.Secondary&&i.SecondaryRole.Candidates.Count==1&&i.SecondaryRole.Candidates[0].Key==keys.Secondary ?i.SecondaryRole.Candidates[0].StoredName:null;
            var use=new MovieActorRoleUse(new(i.Source,keys.Primary),role.StoredName,clip,pair.Id,i.Action.StartOffset,i.Action.EndOffset,i.ActionSha256,role.NestedKey,keys.Secondary,relative,
                i.MotionGraphQualified&&i.MotionGraphResolution.Status==ReferenceStatus.Unique&&i.MotionGraphResolution.Candidates.Count==1?i.MotionGraphResolution.Candidates[0]:null)
            {
                Placement=i.TrailerExtent is {Offset:>=0 and <=int.MaxValue} trailer&&trailer.Container==i.Source&&
                    i.SourceExtent.PayloadSha256 is {} sha&&i.TrailerSha256 is {} tail
                    ?new(revision,i.Source,sha,(int)trailer.Offset,tail,i.Action.StartOffset,i.Action.EndOffset,i.ActionSha256,keys,pair)
                    :null
            };
            var identity=(i.Source,use.ActionStart,use.ActionEnd);
            if(conflicts.Contains(identity))continue;
            if(uses.TryGetValue(identity,out var old)){if(old==use){duplicate++;continue;}uses.Remove(identity);conflicts.Add(identity);continue;}
            uses.Add(identity,use);
        }
        var valid=uses.Values.OrderBy(x=>x.Role.Script.Ordinal).ThenBy(x=>x.ActionStart).ToArray();
        return new(revision,valid,duplicate,unknown,conflicts.Count);
    }
}

public sealed record MovieActorRoleCandidateScope(int TotalCandidates,IReadOnlyList<long> EligibleOrdinals,int OversizeCandidates,int LimitExcluded,string DependencySha256);
public sealed record MovieActorRoleDiagnostic(long ScriptOrdinal,int? ActionStart,string Message);
public sealed record MovieActorRoleIndexReadResult(MovieActorRoleReverseIndex Index,int RequestedScripts,int CandidateActions,IReadOnlyList<MovieActorRoleDiagnostic> Diagnostics);

/// <summary>Explicit bounded movie-script scope only. Sidecar rows discover candidates; each resulting claim independently requires exact action, alias and outer COM_CONT proof.</summary>
public sealed class MovieActorRoleIndexReader
{
    public const int MaximumScripts=64,MaximumScriptBytes=64*1024,MaximumActions=512,MaximumDependencyBytes=64*1024*1024;
    public async Task<MovieActorRoleCandidateScope> FindCandidateScriptsAsync(ArchiveSnapshot snapshot,IReadOnlyList<ResourceIdentity> clips,AssetMemoryBudget budget,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentNullException.ThrowIfNull(clips);ArgumentNullException.ThrowIfNull(budget);
        if(clips.Count==0||clips.Count>64)throw new ArgumentException("Choose one to 64 exact top-level archive clips.");
        var pairs=new HashSet<(uint,uint)>();foreach(var clip in clips)
        {
            if(clip.IndexContentId!=snapshot.IndexContentId||clip.MemberPath is not null||clip.Ordinal<0||clip.Ordinal>=snapshot.Records.Count||
                snapshot.Records[(int)clip.Ordinal] is not {Type:2033,Validity:ResourceValidity.Valid} row||row.Ordinal!=clip.Ordinal)
                throw new ArgumentException("Choose exact top-level archive clip identities.");
            if(snapshot.Records.Count(r=>r.Type==row.Type&&r.Id==row.Id)!=1)throw new InvalidDataException("Selected clip's typed archive reference is ambiguous.");
            pairs.Add((row.Type,row.Id));
        }
        var path=Path.ChangeExtension(snapshot.IndexPath,".dep");var revisions=new FileRevisionProvider();var stamp=revisions.Capture(path);
        if(!stamp.Exists||stamp.Length<28||stamp.Length>MaximumDependencyBytes)throw new InvalidDataException("No bounded companion dependency candidate table.");
        using var memory=budget.Reserve(stamp.Length+65536,"movie dependency candidate table");
        var bytes=new byte[checked((int)stamp.Length)];
        await using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true)){if(input.Length!=stamp.Length)throw new ArchiveException("SourceChanged","Dependency candidate file changed.");await input.ReadExactlyAsync(bytes,token).ConfigureAwait(false);}
        if(bytes.LongLength!=stamp.Length||revisions.Capture(path)!=stamp||revisions.Capture(snapshot.IndexPath)!=snapshot.IndexStamp)
            throw new ArchiveException("SourceChanged","Candidate table or archive index changed during lookup.");
        return ParseCandidates(bytes,snapshot,pairs,token);
    }
    private static MovieActorRoleCandidateScope ParseCandidates(byte[] bytes,ArchiveSnapshot snapshot,HashSet<(uint,uint)> pairs,CancellationToken token)
    {
        if(bytes.Length<28||!bytes.AsSpan(0,20).SequenceEqual("QUANTICDREAMTABINDEX"u8)||Read(20)!=18||Read(24)!=(uint)snapshot.Records.Count)
            throw new InvalidDataException("Unsupported dependency candidate table header/count.");
        int at=28,total=0,oversize=0,excluded=0;var eligible=new List<long>();
        foreach(var expected in snapshot.Records)
        {
            token.ThrowIfCancellationRequested();if(at>bytes.Length-16)throw new InvalidDataException("Truncated dependency candidate row.");
            if(Read(at)!=expected.Type||Read(at+4)!=expected.Flags||Read(at+8)!=expected.Id)throw new InvalidDataException($"Dependency row does not match exact index identity {expected.Ordinal}.");
            uint count=Read(at+12);at+=16;if(count>(bytes.Length-at)/20)throw new InvalidDataException("Truncated dependency candidate entries.");
            bool match=false;if(expected.Type==MovieTimelineReader.ScriptResourceType)for(int j=0;j<count;j++)if(pairs.Contains((Read(at+j*20),Read(at+j*20+4)))){match=true;break;}
            at=checked(at+(int)count*20);if(!match)continue;total++;
            if(expected.StoredSize<0||expected.StoredSize>MaximumScriptBytes||expected.Validity!=ResourceValidity.Valid){oversize++;continue;}
            if(eligible.Count==MaximumScripts){excluded++;continue;}eligible.Add(expected.Ordinal);
        }
        if(at!=bytes.Length)throw new InvalidDataException("Dependency candidate table did not consume exact file extent.");
        return new(total,eligible.AsReadOnly(),oversize,excluded,Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        uint Read(int offset)=>BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset,4));
    }
    public async Task<MovieActorRoleIndexReadResult> ReadAsync(ArchiveSnapshot snapshot,IReadOnlyList<long> ordinals,AssetMemoryBudget budget,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);ArgumentNullException.ThrowIfNull(ordinals);ArgumentNullException.ThrowIfNull(budget);
        if(ordinals.Count>MaximumScripts)throw new ArgumentException("Explicit movie script scope exceeds limit.");
        var revision=new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp);var diagnostics=new List<MovieActorRoleDiagnostic>();var inspections=new List<MovieActorRoleInspection>();int count=0;
        using var shared=ArchiveSourceSession.Acquire(snapshot,(size,category)=>budget.Reserve(size,category));
        var resolver=new ArchiveResourceResolver(snapshot);var reader=new MovieTimelineReader();var inspector=new MovieActorRoleInspector();
        var held=new List<AssetMemoryBudget.Reservation>();
        try
        {
        foreach(var ordinal in ordinals.Distinct())
        {
            token.ThrowIfCancellationRequested();if(ordinal<0||ordinal>=snapshot.Records.Count||snapshot.Records[(int)ordinal] is not {Type:4288,Validity:ResourceValidity.Valid} row||row.Ordinal!=ordinal||row.StoredSize<9||row.StoredSize>MaximumScriptBytes)
            {diagnostics.Add(new(ordinal,null,"Unavailable or outside bounded type4288 script profile."));continue;}
            var identity=new ResourceIdentity(snapshot.IndexContentId,ordinal);using var scratch=budget.Reserve(row.StoredSize*6+65536,"bounded movie role script");
            var bytes=await resolver.ReadAsync(identity,0,(int)row.StoredSize,token).ConfigureAwait(false);
            var trailers=new List<int>();for(int p=0;p<bytes.Length-9;p++)if(bytes[p]==0&&bytes[p+1]==0&&BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p+2))==bytes.Length-p-9&&bytes[^1]==0&&bytes[^2]==0&&bytes[^3]==0)trailers.Add(p);
            if(trailers.Count!=1){diagnostics.Add(new(ordinal,null,"No unique exact editor-property trailer candidate."));continue;}int trailer=trailers[0];
            var actions=new List<(int StartOffset,int EndOffset)>();for(int p=0;p+28<trailer;p++)
            {
                if(BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p))!=0xfba||BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p+4))!=6||!bytes.AsSpan(p+8,8).SequenceEqual("COM_CONT"u8))continue;
                if(count==MaximumActions)throw new InvalidDataException("Bounded movie action candidate limit exceeded; choose fewer scripts.");count++;token.ThrowIfCancellationRequested();
                try{var action=reader.DecodeAction(row.Type,bytes,p,token);if(action.EndOffset>trailer)throw new InvalidDataException("Action crosses editor trailer.");actions.Add((action.StartOffset,action.EndOffset));}
                catch(InvalidDataException error){diagnostics.Add(new(ordinal,p,error.Message));}
            }
            if(actions.Count==0){diagnostics.Add(new(ordinal,null,"No qualified play-animation action frames."));continue;}
            foreach(var action in actions)
            {
                token.ThrowIfCancellationRequested();if(actions.Any(x=>x!=action&&x.StartOffset<action.EndOffset&&action.StartOffset<x.EndOffset)){diagnostics.Add(new(ordinal,action.StartOffset,"Overlapping action candidates remain unqualified."));continue;}
                AssetMemoryBudget.Reservation? retention=budget.Reserve(checked(row.StoredSize*3+65536),"bounded movie-role action evidence");
                try{var result=await inspector.ReadAsync(snapshot,identity,action.StartOffset,action.EndOffset,trailer,token).ConfigureAwait(false);inspections.Add(result);held.Add(retention);retention=null;if(!result.RoleReferenceQualified)diagnostics.Add(new(ordinal,action.StartOffset,"Exact actor-role or clip target unresolved."));}
                catch(InvalidDataException error){diagnostics.Add(new(ordinal,action.StartOffset,error.Message));}
                finally{retention?.Dispose();}
            }
        }
        return new(MovieActorRoleReverseIndex.Build(revision,inspections),ordinals.Distinct().Count(),count,diagnostics.AsReadOnly());
        }finally{foreach(var reservation in held)reservation.Dispose();}
    }
}

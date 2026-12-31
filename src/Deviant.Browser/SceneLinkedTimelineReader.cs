using System.Buffers.Binary;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Browser;

public sealed record SceneConditionSite(int StartOffset,int EndOffset,MovieScriptCondition Keys);
public sealed record SceneLinkedTimelineAction(string Kind,string? Name,float StoredStart,float StoredEnd)
{
    public float StoredLocalOffset { get; init; }
    public MoviePhysicalTiming PhysicalTiming=>MoviePhysicalTiming.FromRaw(StoredStart,StoredLocalOffset,StoredEnd);
    public MovieAnimationTiming? AnimationTiming { get; init; }
    public SceneConditionSite? Condition { get; init; }
}
public sealed record SceneLinkedTimelineEntry(int Offset,int End,string? Name,string Sha256,int DeclaredCount,
    IReadOnlyList<SceneLinkedTimelineAction> Actions,bool Complete)
{
    public string DisplayName=>string.IsNullOrWhiteSpace(Name)?"Unnamed cutscene":Name;
}
public sealed class SceneLinkedTimelineResult:IDisposable
{
    private IDisposable? lease;
    internal SceneLinkedTimelineResult(SceneScriptGameObjectLink link,IReadOnlyList<SceneLinkedTimelineEntry> timelines,
        int rejected,int duplicateNames,IDisposable retained)
    {Link=link;Timelines=timelines;RejectedHeaders=rejected;DuplicateNames=duplicateNames;lease=retained;}
    public SceneScriptGameObjectLink Link{get;}
    public IReadOnlyList<SceneLinkedTimelineEntry> Timelines{get;}
    public int RejectedHeaders{get;}
    public int DuplicateNames{get;}
    public void Dispose()=>Interlocked.Exchange(ref lease,null)?.Dispose();
}

/// <summary>On-demand only. Independent framed list headers inside one exact scene-referencing script,
/// not proof of parent traversal, placement, actor synchronization or runtime reachability.</summary>
public static class SceneLinkedTimelineReader
{
    public const int MaximumLists=256,MaximumActions=20_000,MaximumInputBytes=MovieTimelineReader.MaximumBulkInputBytes;
    private static uint U32(byte[] bytes,int p)=>BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(p,4));
    private static string Hash(ReadOnlySpan<byte> bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public static async Task<SceneLinkedTimelineResult> ReadAsync(ArchiveSnapshot source,SceneGameObjectRegistryIndex index,
        SceneSectionDocument scene,SceneScriptGameObjectLink link,AssetMemoryBudget budget,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        if(link.Revision!=revision||scene.Revision!=revision||link.Script.IndexContentId!=revision.IndexContentId||
            link.Script.MemberPath is not null||!index.LinksForDecodedScene(scene).Contains(link))
            throw new InvalidDataException("The selected script does not have an exact current stored reference to this scene.");
        var row=source.Records.SingleOrDefault(r=>r.Ordinal==link.Script.Ordinal);
        if(row is null||row.Type!=MovieTimelineReader.ScriptResourceType||row.Validity!=ResourceValidity.Valid||
           row.StoredSize<20||row.StoredSize>MaximumInputBytes)
            throw new InvalidDataException("The selected script is outside the bounded timeline input profile.");
        using var scratch=budget.Reserve(checked(row.StoredSize*4+32L*1024*1024),"selected script timeline read and decode");
        var raw=await new ArchiveResourceResolver(source).ReadAsync(link.Script,0,checked((int)row.StoredSize),token).ConfigureAwait(false);
        if(Hash(raw)!=link.ScriptSha256)throw new InvalidDataException("Selected script revision changed; rebuild the scene links.");
        _=MovieCinematicBulkIndex.ParseOuterReferences(raw,out int body);
        int? trailer=MovieCinematicBulkIndex.FindTrailer(raw,body,token);
        if(trailer!=link.TrailerStart||trailer is not int end||Hash(raw.AsSpan(end))!=link.TrailerSha256)
            throw new InvalidDataException("Selected script alias trailer changed; rebuild the scene links.");
        var retained=budget.Reserve(checked(16L*1024*1024+raw.Length*2L),"selected script compact timeline summaries");
        try
        {
            var (lists,rejected)=DiscoverFramedLists(raw,body,end,token);
            token.ThrowIfCancellationRequested();
            if(!index.LinksForDecodedScene(scene).Contains(link))
                throw new InvalidDataException("The selected script reference is no longer current.");
            int duplicateNames=lists.Where(l=>!string.IsNullOrWhiteSpace(l.Name)).GroupBy(l=>l.Name,StringComparer.Ordinal)
                .Where(g=>g.Count()>1).Sum(g=>g.Count());
            return new(link,lists,rejected,duplicateNames,retained);
        }
        catch{retained.Dispose();throw;}
    }

    /// <summary>Pure bounded header discovery within an explicitly qualified body. For tests and callers with
    /// independently established outer extent; no archive identity claim is made by this method itself.</summary>
    public static (IReadOnlyList<SceneLinkedTimelineEntry> Lists,int Rejected) DiscoverFramedLists(
        byte[] bytes,int body,int end,CancellationToken token=default)
    {
        var lists=new List<SceneLinkedTimelineEntry>();
        int rejected=VisitFramedLists(bytes,body,end,document=>{
            int p=document.MovieOffset;
            var summaries=document.Actions.Select(a=>new SceneLinkedTimelineAction(FriendlyKind(a.ClassId),
                ShotDisplay(a.Shot)??ClothDisplay(a.ClothState)??SafeText(a.InvokeFxEvent?.FXEventName,512)??SafeText(a.InvokeFxEvent?.FXFullPath,512)??SafeText(a.CameraSystemEvent?.TagExpressionText??a.ScriptTop?.StringId??a.StoredScriptName,512),a.StoredStart,a.StoredEnd)
                {
                    StoredLocalOffset=a.StoredMiddleUnknown,AnimationTiming=a.AnimationTiming,
                    Condition=a.ScriptCondition is {} keys?new(a.StartOffset,a.EndOffset,keys):null
                }).ToArray();
            lists.Add(new(p,document.ListEnd,SafeText(document.StoredMovieName,65536),document.ListSha256,
                document.DeclaredActionCount,summaries,document.Complete));
        },token);
        return(lists.AsReadOnly(),rejected);
    }
    // Same exact framing and caps, visitor consumes one qualified prefix before next parse.
    internal static int VisitFramedLists(byte[] bytes,int body,int end,Action<MovieTimelineDocument> visit,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(bytes);token.ThrowIfCancellationRequested();
        if(bytes.Length>MaximumInputBytes||body<0||end<body||end>bytes.Length)throw new InvalidDataException("Invalid script body extent.");
        int scan=body,rejected=0,qualifiedHeaders=0,actions=0;
        var reader=new MovieTimelineReader();
        while(scan<=end-16)
        {
            token.ThrowIfCancellationRequested();
            int relative=bytes.AsSpan(scan,end-scan).IndexOf("MOV_MISC"u8);
            if(relative<0)break;
            int p=scan+relative;scan=p+8;
            if(end-p<16||U32(bytes,p+8)!=7)continue;
            uint length=U32(bytes,p+12);
            if(length>65536||end-p<61L+length)continue;
            int n=(int)length,start=p-45-n;
            if(start<body||!bytes.AsSpan(start,8).SequenceEqual("SCRIPT  "u8)||U32(bytes,start+8)!=5||
               U32(bytes,start+12)!=length||!bytes.AsSpan(start+16,n).SequenceEqual(bytes.AsSpan(p+16,n))||
               bytes.AsSpan(start+16+n,5).IndexOfAnyExcept((byte)0)>=0)continue;
            int sc=p-24,list=p+45+n;
            if(!bytes.AsSpan(sc,8).SequenceEqual("SC_FRM_W"u8)||U32(bytes,sc+8)!=0||U32(bytes,sc+12)!=0||
               !bytes.AsSpan(list,8).SequenceEqual("MOV_ELEM"u8)||U32(bytes,list+8)!=1)continue;
            if(++qualifiedHeaders>MaximumLists)throw new InvalidDataException("Selected script exceeds the named timeline list cap.");
            MovieTimelineDocument document;
            try{document=reader.DecodePrefix(MovieTimelineReader.ScriptResourceType,bytes,p,end,token);}
            catch(InvalidDataException){rejected++;continue;}
            if(document.ListEnd<=p||document.ListEnd>end){rejected++;continue;}
            // Do not promote a nested candidate inside an already qualified contiguous prefix.
            scan=Math.Max(scan,document.ListEnd);
            actions=checked(actions+document.Actions.Count);
            if(actions>MaximumActions)throw new InvalidDataException("Selected script exceeds the timeline action summary cap.");
            visit(document);
        }
        token.ThrowIfCancellationRequested();return rejected;
    }
    private static string? ShotDisplay(MovieShotAction? value)
    {
        if(value is null)return null;
        if(value.Shots.Count==0)return "No stored shot entries";
        var shot=value.Shots[0];string name=SafeText(shot.Primary.Name,256)??"Unnamed shot";
        int keys=shot.Primary.Curves.Sum(c=>c.Keys.Count);
        return $"{name} ({shot.Primary.Curves.Count} channels, {keys} keys; {shot.Secondary.Count} secondary groups)"+
            (value.Shots.Count>1?$" + {value.Shots.Count-1} other entries":"");
    }
    private static string? ClothDisplay(MovieClothState? value)
    {
        if(value is null)return null;
        var setup=SafeText(value.Setup,256);var state=SafeText(value.State,256);
        return setup is null?state:state is null?setup:setup+" / "+state;
    }
    private static string? SafeText(string? text,int cap)
    {
        if(string.IsNullOrWhiteSpace(text)||text.Any(char.IsControl))return null;
        return text.Length<=cap?text:text[..cap]+"…";
    }
    private static string FriendlyKind(uint id)=>id switch
    {
        0xfba=>"Animation",0x10bf=>"Go to movie condition",0xfd8=>"Time control",
        0xfbd=>"Sound",0x1195=>"Script marker",0x10f7=>"Script condition",0x1250=>"Parameter control",0xff7=>"Camera system event",0x1240=>"FX event",0x1030=>"Cloth state",0xfbc=>"Shot",0x1034=>"Camera shake",0x1045=>"Camera smoothing",
        _=>"Stored action"
    };
}

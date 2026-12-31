using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Deviant.Formats.Narrative;

public readonly record struct MovieTypedReference(uint Type,uint Id);
public readonly record struct MovieArchiveTarget(string IndexContentId,long Ordinal,uint Type,uint Id);
public enum MovieReferenceStatus { Missing, Unique, Ambiguous }
public sealed record MovieReferenceResolution(MovieTypedReference Reference,MovieReferenceStatus Status,
    IReadOnlyList<MovieArchiveTarget> Candidates);

public readonly record struct MovieAnimationAliasKeys(ulong Primary,ulong Secondary,ulong ParentEntity=0);

public sealed record MovieTimeControl(float StoredDuration,float FadeInTime,float FadeOutTime,float RatioTarget,byte UseSystemTimeRaw,ulong RatioVariableKey1,ulong RatioVariableKey2,int PayloadOffset);
public sealed record MovieSoundParameter(byte StoredFlag,string? StoredParameterName,uint? NestedCurveCount,uint RawValue,string? StoredLabel);
public sealed record MovieSoundControl(MovieTypedReference SourceReference,ReadOnlyMemory<byte> RawFixedFields,IReadOnlyList<MovieSoundParameter> Parameters,int PayloadOffset);
public sealed record MovieScriptTop(string? StringId,int PayloadOffset);
public sealed record MovieScriptCondition(ulong RawConditionKey1,ulong RawConditionKey2,int PayloadOffset);
public sealed record MovieCurveKey(float PositionTime,float PositionValue,float TanInTime,float TanInValue,float TanOutTime,float TanOutValue);
public sealed record MovieParameterControl(int StoredDurationRaw,uint UnknownWord,MovieTypedReference SoundRtpc,MovieTypedReference EntityAsSoundComponent,ulong EntityKey,byte UseCurrentValueRaw,byte UnknownByte,byte CurveFlagRaw,string? CurveName,IReadOnlyList<MovieCurveKey> CurveKeys,int PayloadOffset);
public sealed record MovieCameraSystemEvent(ReadOnlyMemory<byte> TagExpression,string? TagExpressionText,
    byte CamSysInterpolationRaw,byte UseZoningRaw,byte HelperVersion,uint Mode,float AngleYaw,float AnglePitch,
    IReadOnlyList<float> GlobalPosComponents,byte SnapToQuarterRaw,float QuarterAngleOffset,int PayloadOffset);
public sealed record MovieInvokeFxEvent(ulong TargetKey,ReadOnlyMemory<byte> FXEventNameBytes,string? FXEventName,
    MovieTypedReference StoredPair,ReadOnlyMemory<byte> UnknownTextBytes,string? UnknownText,
    ReadOnlyMemory<byte> FXFullPathBytes,string? FXFullPath,int PayloadOffset);
public sealed record MovieClothState(ulong EntityKey,int StoredDurationRaw,uint FadeInDurationRaw,
    ReadOnlyMemory<byte> SetupBytes,string? Setup,ReadOnlyMemory<byte> StateBytes,string? State,
    uint ExecutionRaw,float FadeInDistance,int PayloadOffset);
public sealed record MovieShotCurve(byte PresentRaw,ReadOnlyMemory<byte> NameBytes,string? Name,IReadOnlyList<MovieCurveKey> Keys);
public sealed record MovieShotCurveBlock(byte PresentRaw,ReadOnlyMemory<byte> IdentifierBytes,string? Identifier,
    ReadOnlyMemory<byte> NameBytes,string? Name,IReadOnlyList<MovieShotCurve> Curves);
public sealed record MovieShotSecondary(MovieShotCurveBlock CurveBlock,byte HelperVersion,IReadOnlyList<ulong> RawThreeKeys,
    byte RawFlag,uint RawWord,IReadOnlyList<ulong> RawKeys,IReadOnlyList<float> RawFirstSixFloats,byte RawMiddleFlag,
    IReadOnlyList<float> RawNextNineFloats,byte RawFinalFlag1,byte RawFinalFlag2,ulong RawFinalKey);
public sealed record MovieShotEntry(ulong RawKey1,ulong RawKey2,MovieShotCurveBlock Primary,byte HelperVersion,
    byte RawFlag1,byte RawFlag2,IReadOnlyList<MovieShotSecondary> Secondary,IReadOnlyList<uint> RawFourWords,
    ulong RawKey,uint RawWord,IReadOnlyList<ulong> RawKeys);
public sealed record MovieShotAction(byte OptionalShotRaw,IReadOnlyList<MovieShotEntry> Shots,int PayloadOffset);
public sealed record MovieCameraNoiseRow(float RawFirst,float RawSecond,uint RawMode,float RawThird);
public sealed record MovieCameraQuake(ReadOnlyMemory<byte> ModifierNameBytes,string? ModifierName,uint RawBaseWord,byte RawBaseFlag,
    byte BaseHelper,ulong BaseKey1,ulong BaseKey2,IReadOnlyList<MovieCameraNoiseRow> NoiseRows,uint RawNoiseWord,
    ReadOnlyMemory<byte> NoiseTextBytes,string? NoiseText,byte NoiseHelper,ulong NoiseKey,ReadOnlyMemory<byte> NoiseReferenceBytes,string? NoiseReference,
    IReadOnlyList<float> RawNoiseVectors,IReadOnlyList<float> RawNoiseTail,byte RawNoiseFlag,IReadOnlyList<float> RawOuterFloats,
    byte RawOuterFlag,ReadOnlyMemory<byte> IdentifierBytes,string? Identifier,int PayloadOffset);
public sealed record MovieCameraSmoothing(uint RawScriptWord1,uint RawScriptWord2,byte ModifierPresent,
    ReadOnlyMemory<byte> ModifierNameBytes,string? ModifierName,uint RawBaseWord,byte RawBaseFlag,byte BaseHelper,ulong BaseKey1,ulong BaseKey2,
    float RawSmoothValue,ReadOnlyMemory<byte> RawSmoothFlags,IReadOnlyList<float> RawModifierFloats,IReadOnlyList<float> RawOuterFloats,
    ReadOnlyMemory<byte> IdentifierBytes,string? Identifier,int PayloadOffset);
public sealed record MovieTimelineBlock(int Index,int Offset,uint? ClassId,uint? Sections,string Diagnostic);
// Native MOVIEABC v6 reader rounds the three finite f32 millisecond fields
// with DIVSS, ROUNDSS nearest-even, MULSS (0x140820B15..B99).
// Keep negative stored endpoints unspecified even if rounding yields negative zero.
public enum MovieCurveIntervalRelation { Before, Within, After }
public readonly record struct MovieCurveTimelineReference(double TimelineSeconds,MovieCurveIntervalRelation Relation);
public readonly record struct MoviePhysicalTiming(double? StartSeconds,double? EndSeconds,double? DurationSeconds,double? LocalOffsetSeconds)
{
    public const float GridMilliseconds=33.33333206176758f;
    // The proven forward clock relation is local seconds = timeline seconds
    // minus start plus offset. This is a reference, not runtime shot choice,
    // looping/reverse, placement or an instruction to move the viewport.
    public MovieCurveTimelineReference? NominalForwardReference(double curveSeconds)
    {
        if(DurationSeconds is not {} duration||StartSeconds is not {} start||
           EndSeconds is not {} end||LocalOffsetSeconds is not {} offset||
           !double.IsFinite(duration)||duration<0||!double.IsFinite(start)||
           !double.IsFinite(end)||start<0||end<start||!double.IsFinite(offset)||
           !double.IsFinite(curveSeconds))return null;
        double timeline=start-offset+curveSeconds;
        if(!double.IsFinite(timeline))return null;
        return new(timeline,timeline<start?MovieCurveIntervalRelation.Before:
            timeline>end?MovieCurveIntervalRelation.After:MovieCurveIntervalRelation.Within);
    }
    public static MoviePhysicalTiming FromRaw(float start,float offset,float end)
    {
        static float? Round(float value)
        {
            if(!float.IsFinite(value))return null;
            float rounded=MathF.Round(value/GridMilliseconds,MidpointRounding.ToEven)*GridMilliseconds;
            return float.IsFinite(rounded)?rounded:null;
        }
        float? a=start>=0?Round(start):null,b=end>=0?Round(end):null,o=Round(offset);
        return new(a/1000d,b/1000d,start>=0&&end>=start&&a is {} x&&b is {} y&&y>=x?((double)y-x)/1000d:null,o/1000d);
    }
}
// ANIM_CHK v15 serialized fixed prefix; these are authored parameters, not
// a source-frame mapping or proof that a clip can be played against a model.
public sealed record MovieAnimationTiming(uint Loops,float Speed,float StartFrame,float EndFrame)
{
    public bool Qualified=>Loops<=int.MaxValue&&float.IsFinite(Speed)&&Speed!=0&&float.IsFinite(StartFrame)&&
        StartFrame>=0&&float.IsFinite(EndFrame)&&(EndFrame==-1||EndFrame>=StartFrame);
}

public sealed record MovieTimelineAction(int Index,int StartOffset,int EndOffset,uint ClassId,string NativeClass,
    uint SectionCount,float StoredStart,float StoredMiddleUnknown,float StoredEnd,
    float? StoredDuration,MovieTypedReference? AnimationReference,ReadOnlyMemory<byte> EncodedAction)
{
    public MoviePhysicalTiming PhysicalTiming=>MoviePhysicalTiming.FromRaw(StoredStart,StoredMiddleUnknown,StoredEnd);
    public MovieAnimationTiming? AnimationTiming { get; init; }
    public MovieAnimationPlaybackProfile? AnimationPlaybackProfile { get; init; }
    public string? StoredScriptName { get; init; }
    public MovieTimeControl? TimeControl { get; init; }
    public MovieSoundControl? SoundControl { get; init; }
    public MovieScriptTop? ScriptTop { get; init; }
    public MovieScriptCondition? ScriptCondition { get; init; }
    public MovieParameterControl? ParameterControl { get; init; }
    public MovieCameraSystemEvent? CameraSystemEvent { get; init; }
    public MovieInvokeFxEvent? InvokeFxEvent { get; init; }
    public MovieClothState? ClothState { get; init; }
    public MovieShotAction? Shot { get; init; }
    public MovieCameraQuake? CameraQuake { get; init; }
    public MovieCameraSmoothing? CameraSmoothing { get; init; }
    // The role of the second alias varies; preserve both values without assuming scene or attachment semantics.
    public MovieAnimationAliasKeys? StoredAliasKeys { get; init; }
    public int? StoredAliasKeysOffset { get; init; }
    // ANIM v15 runtime+0x118, named MotionGraphSource by the native property writer.
    public MovieTypedReference? MotionGraphSource { get; init; }
    public int? MotionGraphSourceOffset { get; init; }
}

public sealed record MovieTimelineDocument(int MovieOffset,int ListOffset,int ListEnd,
    IReadOnlyList<MovieTimelineAction> Actions,ReadOnlyMemory<byte> EncodedMovieList,string ListSha256)
{
    public int DeclaredActionCount { get; init; }
    public string? StoredMovieName { get; init; }
    public MovieTimelineBlock? BlockedAction { get; init; }
    public bool Complete=>BlockedAction is null&&Actions.Count==DeclaredActionCount;
}

/// <summary>
/// Exact contiguous MOV_MISC v7/MOV_ELEM v1 subset, no tag scans.
/// Qualified native classes: MOVIE_PLAY_ANIM_ACTION, MOVIE_GO_TO_MOVIE_CONDITION, TIME_CONTROL_ACTION,
/// PLAY_SCRIPT_TOP, MOVIE_SCRIPT_CONDITION, PLAY_PARAMETER_CONTROL_ACTION, MOVIE_EVENT_CAMERA_SYSTEM helper3, TYPE_INVOKE_FX_EVENT_ACTION v4, CLOTH_STATE_ACTION v3, MOVIE_PLAY_SHOT_ACTION helper7/11, and the qualified empty nested-curve subset of MOVIE_PLAY_SOUND_ACTION.
/// Common v6 timeline clock and local offset qualified by native callbacks; raw
/// negative endpoints remain unspecified. No playback or unknown-class skipping.
/// </summary>
public sealed class MovieTimelineReader
{
    public const uint ScriptResourceType=4288;
    public const int MaximumInputBytes=1024*1024;
    public const int MaximumEntries=10000;
    public const int MaximumBulkInputBytes=8*1024*1024;

    public MovieTimelineDocument Decode(uint type,ReadOnlySpan<byte> input,int movieOffset,
        CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(type!=ScriptResourceType)throw new ArgumentException("Expected script type 4288.",nameof(type));
        if(input.Length>MaximumInputBytes||movieOffset<0||movieOffset>input.Length)
            throw new InvalidDataException("Invalid bounded movie source extent.");
        return ReadList(input.ToArray(),movieOffset,input.Length,false,token);
    }
    /// <summary>Explicit bounded prefix inspection: stops at the first unqualified action without resynchronizing.</summary>
    public MovieTimelineDocument DecodePrefix(uint type,byte[] input,int movieOffset,CancellationToken token=default)
    {
        return DecodePrefix(type,input,movieOffset,input?.Length??0,token);
    }
    public MovieTimelineDocument DecodePrefix(uint type,byte[] input,int movieOffset,int sourceEnd,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(input);token.ThrowIfCancellationRequested();
        if(type!=ScriptResourceType)throw new ArgumentException("Expected script type 4288.",nameof(type));
        if(input.Length>MaximumBulkInputBytes||movieOffset<0||sourceEnd<movieOffset||sourceEnd>input.Length)throw new InvalidDataException("Invalid bounded movie source extent.");
        return ReadList(input,movieOffset,sourceEnd,true,token);
    }
    private static MovieTimelineDocument ReadList(byte[] data,int movieOffset,int sourceEnd,bool partial,CancellationToken token)
    {
        var c=new Cursor(data,movieOffset,sourceEnd);
        c.Tag("MOV_MISC"u8,7);var movieName=OptionalText(c.String());c.Take(29);
        var listOffset=c.Position;c.Tag("MOV_ELEM"u8,1);
        var count=c.Count("Movie element");
        var list=new List<MovieTimelineAction>(count);
        MovieTimelineBlock? blocked=null;var prefixEnd=c.Position;
        for(var index=0;index<count;index++)
        {
            var start=c.Position;
            try{list.Add(ReadAction(data,c,index,token));prefixEnd=c.Position;}
            catch(InvalidDataException error) when(partial)
            {
                uint? cls=sourceEnd-start>=4?BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start)):null;
                uint? sections=sourceEnd-start>=8?BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(start+4)):null;
                blocked=new(index,start,cls,sections,error.Message);break;
            }
        }
        token.ThrowIfCancellationRequested();
        var encoded=data.AsMemory(movieOffset,prefixEnd-movieOffset);
        return new(movieOffset,listOffset,prefixEnd,list.AsReadOnly(),encoded,
            Convert.ToHexString(SHA256.HashData(encoded.Span)).ToLowerInvariant()){DeclaredActionCount=count,BlockedAction=blocked,StoredMovieName=movieName};
    }
    /// <summary>Read exactly one explicitly located movie action, without assuming an enclosing movie list layout.</summary>
    public MovieTimelineAction DecodeAction(uint type,ReadOnlySpan<byte> input,int actionOffset,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        if(type!=ScriptResourceType)throw new ArgumentException("Expected script type 4288.",nameof(type));
        if(input.Length>MaximumInputBytes||actionOffset<0||actionOffset>=input.Length)
            throw new InvalidDataException("Invalid bounded movie action extent.");
        var data=input.ToArray();return ReadAction(data,new Cursor(data,actionOffset),0,token);
    }
    /// <summary>Bulk inspector owns one immutable script snapshot; do not clone it for every
    /// explicitly framed action. Consume the returned encoded slice immediately, before dropping the snapshot.</summary>
    public MovieTimelineAction DecodeActionFromSnapshot(uint type,byte[] input,int actionOffset,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(input);token.ThrowIfCancellationRequested();
        if(type!=ScriptResourceType)throw new ArgumentException("Expected script type 4288.",nameof(type));
        if(input.Length>MaximumBulkInputBytes||actionOffset<0||actionOffset>=input.Length)
            throw new InvalidDataException("Invalid bounded bulk movie action extent.");
        return ReadAction(input,new Cursor(input,actionOffset),0,token);
    }
    private static MovieTimelineAction ReadAction(byte[] data,Cursor c,int index,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var start=c.Position;var cls=c.Word();var sections=c.Word();
        var label=cls switch{
                0xfba when sections==6=>"MOVIE_PLAY_ANIM_ACTION",
                0x10bf when sections==5=>"MOVIE_GO_TO_MOVIE_CONDITION",
                0xfd8 when sections==6=>"TIME_CONTROL_ACTION",
                0xfbd when sections==6=>"MOVIE_PLAY_SOUND_ACTION",
                0x1195 when sections==6=>"PLAY_SCRIPT_TOP",
                0x10f7 when sections==6=>"MOVIE_SCRIPT_CONDITION",
                0x1250 when sections==6=>"PLAY_PARAMETER_CONTROL_ACTION",
                0xff7 when sections==6=>"MOVIE_EVENT_CAMERA_SYSTEM",
                0x1240 when sections==6=>"TYPE_INVOKE_FX_EVENT_ACTION",
                0x1030 when sections==6=>"CLOTH_STATE_ACTION",
                0xfbc when sections==6=>"MOVIE_PLAY_SHOT_ACTION",
                0x1034 when sections==6=>"MOVIE_CAMERA_QUAKE_FX_ACTION",
                0x1045 when sections==6=>"CAMERA_MODIFIER_FX_SMOOTH",
                _=>throw new InvalidDataException($"Unsupported movie action class 0x{cls:X} / {sections} sections at byte {start}.")
        };
        c.Tag("COM_CONT"u8,6);c.Zero(4,"nested COM_CONT references");
        c.Tag("LOADCONT"u8,2);
        c.Tag("SCRIPT  "u8,5);var scriptName=OptionalText(c.String());c.Zero(4,"SCRIPT data");c.Zero(1,"SCRIPT properties");
        c.Tag("SC_FRM_W"u8,0);c.Zero(4,"SC_FRM_W nested objects");c.Take(8);
        c.Tag("MOVIEABC"u8,6);
        var from=c.Finite();var middle=c.Finite();var to=c.Finite();
        c.Take(44);
        var optional=c.Count("MOVIEABC optional");
        for(var i=0;i<optional;i++){token.ThrowIfCancellationRequested();c.Take(28);c.String();}
        int? keysOffset=cls==0xfba?c.Position+12:null; // MPAA_CHK v18 tag + version
        (MovieTypedReference Reference,MovieAnimationAliasKeys Keys,MovieTypedReference? Graph,int? GraphOffset,MovieAnimationTiming Timing,MovieAnimationPlaybackProfile Profile)? animation=cls==0xfba?ReadAnimation(c):null;
        var timeControl=cls==0xfd8?ReadTimeControl(c):null;
        var soundControl=cls==0xfbd?ReadSoundControl(c,token):null;
        var scriptTop=cls==0x1195?ReadScriptTop(c):null;
        var scriptCondition=cls==0x10f7?ReadScriptCondition(c):null;
        var parameterControl=cls==0x1250?ReadParameterControl(c,token):null;
        var cameraEvent=cls==0xff7?ReadCameraSystemEvent(c):null;
        var fxEvent=cls==0x1240?ReadInvokeFxEvent(c):null;
        var clothState=cls==0x1030?ReadClothState(c):null;
        var shot=cls==0xfbc?ReadShot(c,token):null;
        var quake=cls==0x1034?ReadCameraQuake(c,token):null;
        var smoothing=cls==0x1045?ReadCameraSmoothing(c,token):null;
        var dur=to-from;
        float? duration=from>=0&&to>=from&&float.IsFinite(dur)?dur:null;
        return new(index,start,c.Position,cls,label,sections,from,middle,to,duration,animation?.Reference,
                data.AsMemory(start,c.Position-start))
                {StoredAliasKeysOffset=keysOffset,StoredScriptName=scriptName,AnimationTiming=animation?.Timing,AnimationPlaybackProfile=animation?.Profile,StoredAliasKeys=animation?.Keys,MotionGraphSource=animation?.Graph,MotionGraphSourceOffset=animation?.GraphOffset,TimeControl=timeControl,SoundControl=soundControl,ScriptTop=scriptTop,ScriptCondition=scriptCondition,ParameterControl=parameterControl,CameraSystemEvent=cameraEvent,InvokeFxEvent=fxEvent,ClothState=clothState,Shot=shot,CameraQuake=quake,CameraSmoothing=smoothing};

    }
    private static MovieCameraSmoothing ReadCameraSmoothing(Cursor c,CancellationToken token)
    {
        // CMODFXCK v4 reader/writer 0x140B96410/0x140B964D0. Exact observed
        // camera modifier FX object and smooth subclass only; no polymorphic guessing.
        c.Tag("CMODFXCK"u8,4);int offset=c.Position;
        if(c.Word()!=0x10a5||c.Word()!=2)throw new InvalidDataException("Unsupported camera smoothing FX class/sections.");
        c.Tag("SCPT_FX_"u8,2);uint script1=c.Word(),script2=c.Word(); // 0x1406FCFF0 / 0x1406FD020
        c.Tag("CAMMODFX"u8,7);byte present=c.Take(1)[0];
        if(present!=1||c.Word()!=0x103d||c.Word()!=2)throw new InvalidDataException("Unsupported camera smoothing modifier presence/class/sections.");
        c.Tag("CMABC___"u8,3);var name=c.String().ToArray();uint baseWord=c.Word();byte baseFlag=c.Take(1)[0],baseHelper=c.Take(1)[0];
        if(baseHelper!=0)throw new InvalidDataException("Unsupported camera smoothing base helper marker.");
        ulong k1=BinaryPrimitives.ReadUInt64LittleEndian(c.Take(8)),k2=BinaryPrimitives.ReadUInt64LittleEndian(c.Take(8));
        c.Tag("CMST_CK_"u8,2);float value=c.Finite();var flags=c.Take(14).ToArray(); // 0x140B0CE30 / 0x140B0CF50
        IReadOnlyList<float> Floats(int n){var values=new float[n];for(int i=0;i<n;i++){token.ThrowIfCancellationRequested();values[i]=c.Finite();}return Array.AsReadOnly(values);}
        var modifier=Floats(4);var outer=Floats(3);var identifier=c.String().ToArray();
        return new(script1,script2,present,name,OptionalText(name),baseWord,baseFlag,baseHelper,k1,k2,value,flags,modifier,outer,identifier,OptionalText(identifier),offset);
    }
    private static MovieCameraQuake ReadCameraQuake(Cursor c,CancellationToken token)
    {
        // CQFX_CHK v7 reader/writer 0x140813950/0x140813A20; the observed
        // typed inline CAMERA_MODIFIER_MULTI_NOISE subclass has exactly two sections.
        c.Tag("CQFX_CHK"u8,7);int offset=c.Position;
        if(c.Word()!=0xfd6||c.Word()!=2)throw new InvalidDataException("Unsupported camera quake inline modifier class/sections.");
        c.Tag("CMABC___"u8,3);
        var name=c.String().ToArray();uint baseWord=c.Word();byte baseFlag=c.Take(1)[0];byte baseHelper=c.Take(1)[0];
        // Base reader 0x1409D3710 delegates to 0x1405939A0. Only marker0 verified.
        if(baseHelper!=0)throw new InvalidDataException("Unsupported camera quake base helper marker.");
        ulong U64()=>BinaryPrimitives.ReadUInt64LittleEndian(c.Take(8));
        IReadOnlyList<float> Floats(int n){var values=new float[n];for(int i=0;i<n;i++){token.ThrowIfCancellationRequested();values[i]=c.Finite();}return Array.AsReadOnly(values);}
        ulong k1=U64(),k2=U64();
        c.Tag("CMMUNOIZ"u8,2); // native 0x1409E61D0 / 0x1409E63B0
        var rows=new MovieCameraNoiseRow[6];
        for(int i=0;i<rows.Length;i++){token.ThrowIfCancellationRequested();rows[i]=new(c.Finite(),c.Finite(),c.Word(),c.Finite());}
        uint noiseWord=c.Word();var noiseText=c.String().ToArray();byte noiseHelper=c.Take(1)[0];
        if(noiseHelper!=0)throw new InvalidDataException("Unsupported camera quake noise helper marker.");
        ulong noiseKey=U64();var noiseReference=c.String().ToArray();var vectors=Floats(8);var tail=Floats(4);byte noiseFlag=c.Take(1)[0];
        var outer=Floats(3);byte outerFlag=c.Take(1)[0];var identifier=c.String().ToArray();
        return new(name,OptionalText(name),baseWord,baseFlag,baseHelper,k1,k2,Array.AsReadOnly(rows),noiseWord,noiseText,OptionalText(noiseText),
            noiseHelper,noiseKey,noiseReference,OptionalText(noiseReference),vectors,tail,noiseFlag,outer,outerFlag,identifier,OptionalText(identifier),offset);
    }
    private static MovieShotAction ReadShot(Cursor c,CancellationToken token)
    {
        // Native MOV_SHOT v3 reader 0x140ADB490. Only actual observed
        // optional-shot flag0, helper7 and secondary helper11 qualify here.
        // Primary/secondary blocks use native 0x1405E7B60 counted curves;
        // 0x140601490/0x1405E7030 six finite f32 per exact stored key.
        c.Tag("MOV_SHOT"u8,3);int offset=c.Position;byte optional=c.Take(1)[0];
        if(optional!=0)throw new InvalidDataException($"Unsupported optional shot profile {optional} (expected 0).");
        const int maxShots=128,maxSecondary=128,maxCurves=4096,maxKeys=50_000,maxRawKeys=16_384;
        int shotCount=BinaryPrimitives.ReadUInt16LittleEndian(c.Take(2));
        if(shotCount>maxShots)throw new InvalidDataException("Shot entry count exceeds bound.");
        int curveTotal=0,keyTotal=0,rawKeyTotal=0,secondaryTotal=0;
        ulong U64()=>BinaryPrimitives.ReadUInt64LittleEndian(c.Take(8));
        int Bounded(int maximum,string field)
        {
            uint n=c.Word();if(n>(uint)maximum)throw new InvalidDataException($"{field} count exceeds bound.");
            return (int)n;
        }
        IReadOnlyList<ulong> RawKeys()
        {
            int n=Bounded(maxRawKeys-rawKeyTotal,"Shot raw key");rawKeyTotal+=n;
            var keys=new ulong[n];
            for(int i=0;i<n;i++){token.ThrowIfCancellationRequested();keys[i]=U64();}
            return Array.AsReadOnly(keys);
        }
        IReadOnlyList<float> Floats(int n)
        {var values=new float[n];for(int i=0;i<n;i++)values[i]=c.Finite();return Array.AsReadOnly(values);}
        MovieShotCurveBlock CurveBlock()
        {
            token.ThrowIfCancellationRequested();byte present=c.Take(1)[0];
            // Native helper consumes no extra body unless flag == 1.
            if(present!=1)return new(present,ReadOnlyMemory<byte>.Empty,null,ReadOnlyMemory<byte>.Empty,null,[]);
            var identifier=c.String().ToArray();var name=c.String().ToArray();
            int n=Bounded(maxCurves-curveTotal,"Shot curve");curveTotal+=n;
            var curves=new MovieShotCurve[n];
            for(int i=0;i<n;i++)
            {
                token.ThrowIfCancellationRequested();byte curvePresent=c.Take(1)[0];
                if(curvePresent!=1){curves[i]=new(curvePresent,ReadOnlyMemory<byte>.Empty,null,[]);continue;}
                var channel=c.String().ToArray();int k=Bounded(Math.Min(MaximumEntries,maxKeys-keyTotal),"Shot curve key");keyTotal+=k;
                var keys=new MovieCurveKey[k];
                for(int j=0;j<k;j++)
                {token.ThrowIfCancellationRequested();keys[j]=new(c.Finite(),c.Finite(),c.Finite(),c.Finite(),c.Finite(),c.Finite());}
                curves[i]=new(curvePresent,channel,OptionalText(channel),Array.AsReadOnly(keys));
            }
            return new(present,identifier,OptionalText(identifier),name,OptionalText(name),Array.AsReadOnly(curves));
        }
        MovieShotSecondary Secondary()
        {
            var block=CurveBlock();byte helper=c.Take(1)[0];
            if(helper!=11)throw new InvalidDataException($"Unsupported shot secondary helper {helper} (expected 11).");
            // Native helper0x14073A1A0, subtype11 at0x14073A637; all
            // unqualified parameter semantics retain their exact raw fields.
            var three=Array.AsReadOnly(new[]{U64(),U64(),U64()});byte flag=c.Take(1)[0];uint word=c.Word();
            var keys=RawKeys();var first=Floats(6);byte middle=c.Take(1)[0];var next=Floats(9);
            byte end1=c.Take(1)[0],end2=c.Take(1)[0];ulong final=U64();
            return new(block,helper,three,flag,word,keys,first,middle,next,end1,end2,final);
        }
        var shots=new MovieShotEntry[shotCount];
        for(int i=0;i<shotCount;i++)
        {
            token.ThrowIfCancellationRequested();ulong key1=U64(),key2=U64();var primary=CurveBlock();byte helper=c.Take(1)[0];
            if(helper!=7)throw new InvalidDataException($"Unsupported shot helper {helper} (expected 7).");
            // Native helper0x14083A0A0, version7 at0x14083A5A8.
            byte flag1=c.Take(1)[0],flag2=c.Take(1)[0];int n=Bounded(maxSecondary-secondaryTotal,"Shot secondary");secondaryTotal+=n;
            var secondary=new MovieShotSecondary[n];for(int j=0;j<n;j++)secondary[j]=Secondary();
            var four=Array.AsReadOnly(new[]{c.Word(),c.Word(),c.Word(),c.Word()});ulong raw=U64();uint word=c.Word();var keys=RawKeys();
            shots[i]=new(key1,key2,primary,helper,flag1,flag2,Array.AsReadOnly(secondary),four,raw,word,keys);
        }
        token.ThrowIfCancellationRequested();return new(optional,Array.AsReadOnly(shots),offset);
    }
    private static MovieClothState ReadClothState(Cursor c)
    {
        c.Tag("CLO_ST_A"u8,3);var offset=c.Position;
        // Native reader 0x140AAA920/writer 0x140AAAA30; property path
        // 0x140AAB400 names Entity, FadeInDuration, FadeInDistance, Setup,
        // State, Execution. Stored duration is native truncated end-start.
        // Preserve values without inferring units, model ownership, or execution.
        var entity=BinaryPrimitives.ReadUInt64LittleEndian(c.Take(8));
        int duration=unchecked((int)c.Word());uint fadeDuration=c.Word();
        var setup=c.String().ToArray();var state=c.String().ToArray();
        uint execution=c.Word();float fadeDistance=c.Finite();
        return new(entity,duration,fadeDuration,setup,OptionalText(setup),state,OptionalText(state),execution,fadeDistance,offset);
    }
    private static MovieInvokeFxEvent ReadInvokeFxEvent(Cursor c)
    {
        c.Tag("INVK_CHK"u8,4);var offset=c.Position;
        // Native v4 reader 0x140AB7270/writer 0x140AB7300:
        // Target key, FXEventName, stored typed pair, unknown text, FXFullPath.
        // Native property names are proven for Target/FXEventName/FXFullPath.
        // No archive/alias/node or runtime target resolution inferred here.
        var target=BinaryPrimitives.ReadUInt64LittleEndian(c.Take(8));var name=c.String().ToArray();
        var pair=new MovieTypedReference(c.Word(),c.Word());var unknown=c.String().ToArray();var path=c.String().ToArray();
        return new(target,name,OptionalText(name),pair,unknown,OptionalText(unknown),path,OptionalText(path),offset);
    }
    private static MovieCameraSystemEvent ReadCameraSystemEvent(Cursor c)
    {
        c.Tag("MOVCAMSY"u8,1);var offset=c.Position;
        // Native v1 reader 0x14080DDE0 and writer 0x14080DE60. Counted expression,
        // two bytes, then native helper 0x1409BFAD0. Only discriminator3 is
        // qualified in actual source; its 33-byte body matches the existing v5
        // settings helper. This stores controls, not camera poses/keyframes.
        var expression=c.String().ToArray();var interpolation=c.Take(1)[0];var zoning=c.Take(1)[0];
        var helper=c.Take(1)[0];if(helper!=3)throw new InvalidDataException($"Unsupported camera event helper {helper} (expected 3).");
        var mode=c.Word();var yaw=c.Finite();var pitch=c.Finite();
        var global=new[]{c.Finite(),c.Finite(),c.Finite(),c.Finite()};
        var snap=c.Take(1)[0];var quarter=c.Finite();
        return new(expression,OptionalText(expression),interpolation,zoning,helper,mode,yaw,pitch,
            Array.AsReadOnly(global),snap,quarter,offset);
    }
    private static string? OptionalText(ReadOnlySpan<byte> bytes)
    {
        try{return new System.Text.UTF8Encoding(false,true).GetString(bytes);}
        catch(System.Text.DecoderFallbackException){return null;}
    }
    private static MovieScriptTop ReadScriptTop(Cursor c)
    {
        c.Tag("MPST_CHK"u8,2);var offset=c.Position;
        // Native reader 0x140AD9950 / writer 0x140AD9970, property StringID at +0x2A8.
        return new(OptionalText(c.String()),offset);
    }
    private static MovieScriptCondition ReadScriptCondition(Cursor c)
    {
        c.Tag("SCPTCOND"u8,2);var offset=c.Position;
        // Native v2 reader 0x140B94A30; the stored pair is not a typed archive reference.
        return new(BinaryPrimitives.ReadUInt64LittleEndian(c.Take(8)),BinaryPrimitives.ReadUInt64LittleEndian(c.Take(8)),offset);
    }
    private static MovieParameterControl ReadParameterControl(Cursor c,CancellationToken token)
    {
        c.Tag("PPCA_CHK"u8,6);var offset=c.Position;
        // Native v6 reader 0x140AD83A0: fixed fields and two distinct typed holders.
        var duration=unchecked((int)c.Word());var unknown=c.Word();
        var rtpc=new MovieTypedReference(c.Word(),c.Word());var component=new MovieTypedReference(c.Word(),c.Word());
        var entity=BinaryPrimitives.ReadUInt64LittleEndian(c.Take(8));
        var current=c.Take(1)[0];var raw=c.Take(1)[0];var flag=c.Take(1)[0];
        string? name=null;IReadOnlyList<MovieCurveKey> keys=[];
        if(flag==1)
        {
            name=OptionalText(c.String());var count=c.Count("PPCA_CHK curve keys");
            // Native counted collection 0x140601490 calls 0x1405E7030 for six floats per key.
            // Native property writer 0x1405E6CD0 labels Pos, TanIn, TanOut (Time, Value).
            var list=new List<MovieCurveKey>(count);
            for(var i=0;i<count;i++)
            {
                token.ThrowIfCancellationRequested();list.Add(new(c.Finite(),c.Finite(),c.Finite(),c.Finite(),c.Finite(),c.Finite()));
            }
            keys=list.AsReadOnly();
        }
        return new(duration,unknown,rtpc,component,entity,current,raw,flag,name,keys,offset);
    }
    private static MovieTimeControl ReadTimeControl(Cursor c)
    {
        c.Tag("MTICOA__"u8,1);var offset=c.Position;
        return new(c.Finite(),c.Finite(),c.Finite(),c.Finite(),c.Take(1)[0],
            BinaryPrimitives.ReadUInt64LittleEndian(c.Take(8)),BinaryPrimitives.ReadUInt64LittleEndian(c.Take(8)),offset);
    }
    private static MovieSoundControl ReadSoundControl(Cursor c,CancellationToken token)
    {
        c.Tag("MSA_CHK_"u8,19);var offset=c.Position;
        // Native reader 0x140ADD2A0: typed pair, 67 fixed-width bytes (semantics unqualified), count.
        var reference=new MovieTypedReference(c.Word(),c.Word());var raw=c.Take(67).ToArray();
        var count=c.Count("MSA_CHK parameters");var parameters=new List<MovieSoundParameter>(count);
        for(var i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();var flag=c.Take(1)[0];string? name=null;uint? nested=null;
            if(flag==1)
            {
                name=OptionalText(c.String());nested=c.Word();
                if(nested!=0)throw new InvalidDataException("Unqualified populated MSA_CHK nested curve collection.");
            }
            // Native flag!=1 takes no nested data; keep the raw flag, do not interpret it.
            var value=c.Word();var label=OptionalText(c.String());parameters.Add(new(flag,name,nested,value,label));
        }
        return new(reference,raw,parameters.AsReadOnly(),offset);
    }
    private static (MovieTypedReference Reference,MovieAnimationAliasKeys Keys,MovieTypedReference? Graph,int? GraphOffset,MovieAnimationTiming Timing,MovieAnimationPlaybackProfile Profile) ReadAnimation(Cursor c)
    {
        c.Tag("MPAA_CHK"u8,18);var raw=c.Take(30);
        var keys=new MovieAnimationAliasKeys(BinaryPrimitives.ReadUInt64LittleEndian(raw),BinaryPrimitives.ReadUInt64LittleEndian(raw[8..]),BinaryPrimitives.ReadUInt64LittleEndian(raw[16..]));
        var preclass=c.Word();
        if(preclass!=0xfa2||c.Word()!=preclass||c.Word()!=1)
            throw new InvalidDataException("Unqualified cinematic nested animation class.");
        c.Tag("ANIM_CHK"u8,15);
        var result=new MovieTypedReference(c.Word(),c.Word());
        // Native property reader 0x140A358F0 names Loops/Speed/AnimStartFrame/AnimEndFrame.
        // Optional unusual values retain exact bits and never block the baseline framed action.
        var initial=c.Take(2);
        var timing=new MovieAnimationTiming(c.Word(),BitConverter.UInt32BitsToSingle(c.Word()),
            BitConverter.UInt32BitsToSingle(c.Word()),BitConverter.UInt32BitsToSingle(c.Word()));
        // Native ANIM v15 0x140A34100 reader and 0x140A358F0 property dispatch:
        // retained exact values, not layer precedence, mask channel weights or blend execution.
        var options=c.Take(25);
        var layer=MovieAnimationStoredText.Read(c.String());var layerOptions=c.Take(6);
        var graphOffset=c.Position;var graph=new MovieTypedReference(c.Word(),c.Word());
        var maskName=MovieAnimationStoredText.Read(c.String());var graphBlend=c.Take(1)[0];
        c.Zero(4,"ANIM_CHK embedded object");var tail=c.Take(16);
        c.Zero(4,"MPAA_CHK optional array");
        var profile=new MovieAnimationPlaybackProfile(initial[0],initial[1],options[0],options[1],options[2],options[3],
            BinaryPrimitives.ReadUInt32LittleEndian(options[4..]),BinaryPrimitives.ReadUInt32LittleEndian(options[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(options[12..]),BinaryPrimitives.ReadUInt32LittleEndian(options[16..]),options[20],
            BinaryPrimitives.ReadUInt32LittleEndian(options[21..]),layer,BinaryPrimitives.ReadInt32LittleEndian(layerOptions),
            layerOptions[4],layerOptions[5],graph,maskName,graphBlend,BinaryPrimitives.ReadUInt32LittleEndian(tail),
            new(BinaryPrimitives.ReadUInt32LittleEndian(tail[4..]),BinaryPrimitives.ReadUInt32LittleEndian(tail[8..])),
            tail[12],tail[13],tail[14],tail[15],BinaryPrimitives.ReadUInt32LittleEndian(raw[24..]),raw[28],raw[29]);
        return graph.Type==0&&graph.Id==0?(result,keys,null,null,timing,profile):(result,keys,graph,graphOffset,timing,profile);
    }
    public static MovieReferenceResolution ResolveAnimation(MovieTypedReference reference,string indexContentId,
        IEnumerable<MovieArchiveTarget> candidates)
    {
        if(reference.Type!=2033)throw new ArgumentException("Reference does not name animation type 2033.",nameof(reference));
        var matches=candidates.Where(x=>x.IndexContentId==indexContentId&&x.Type==reference.Type&&x.Id==reference.Id).ToArray();
        var status=matches.Length switch{0=>MovieReferenceStatus.Missing,1=>MovieReferenceStatus.Unique,_=>MovieReferenceStatus.Ambiguous};
        return new(reference,status,Array.AsReadOnly(matches));
    }
    private sealed class Cursor(byte[] data,int offset,int? limit=null)
    {
        public int Position {get;private set;}=offset;
        public ReadOnlySpan<byte> Take(int n)
        {
            if(n<0||n>(limit??data.Length)-Position)throw new InvalidDataException($"Truncated movie record at byte {Position}.");
            var b=data.AsSpan(Position,n);Position+=n;return b;
        }
        public uint Word()=>BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public float Finite(){var f=BinaryPrimitives.ReadSingleLittleEndian(Take(4));if(!float.IsFinite(f))throw new InvalidDataException("Nonfinite timeline field.");return f;}
        public void Tag(ReadOnlySpan<byte> tag,uint version)
        {
            var at=Position;if(!Take(8).SequenceEqual(tag)||Word()!=version)
                throw new InvalidDataException($"Expected {System.Text.Encoding.ASCII.GetString(tag)} version {version} at byte {at}.");
        }
        public int Count(string field)
        {var value=Word();if(value>MaximumEntries)throw new InvalidDataException($"{field} count exceeds bound.");return (int)value;}
        public ReadOnlySpan<byte> String(){var n=Word();if(n>65536)throw new InvalidDataException("Movie string byte length exceeds bound.");return Take((int)n);}
        public void Zero(int n,string label)
        {foreach(var b in Take(n))if(b!=0)throw new InvalidDataException($"Unsupported populated {label}.");}
    }
}

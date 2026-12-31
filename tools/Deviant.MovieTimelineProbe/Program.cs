using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Formats.Narrative;
using Deviant.Assets;
const string IndexSha="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
var reader=new MovieTimelineReader();
var passed=0;
void Check(bool v,string name){if(!v)throw new InvalidOperationException(name);Console.WriteLine($"PASS {name}");passed++;}
void Reject(Action a,string name){try{a();}catch(InvalidDataException){Check(true,name);return;}throw new InvalidOperationException(name);}
byte[] Fixture(uint cls=0x10bf,float end=3,bool optional=false,uint graphType=0,uint graphId=0,uint soundNestedCount=0,bool unknownTopName=false,byte curveFlag=1,uint curveCount=2,bool curveNonfinite=false,byte cameraHelper=3,uint cameraVersion=1,bool cameraInvalidText=false,bool cameraNonfinite=false,uint fxVersion=4,bool fxAdditions=false,bool fxInvalidText=false,uint clothVersion=3,bool clothInvalidText=false,bool clothNonfinite=false,uint shotVersion=3,byte shotOptional=0,ushort shotCount=1,byte shotHelper=7,byte secondaryHelper=11,bool shotNonfinite=false,bool shotInvalidLabel=false,uint shotCurveCount=2,uint shotKeyCount=2,uint shotSecondaryCount=1,uint shotRawKeyCount=1,uint quakeVersion=7,uint quakeBaseVersion=3,uint quakeNoiseVersion=2,uint quakeClass=0xfd6,uint quakeSections=2,byte quakeBaseHelper=0,byte quakeNoiseHelper=0,bool quakeNonfinite=false,bool quakeAdditions=false,uint smoothVersion=4,uint smoothFxClass=0x10a5,uint smoothFxSections=2,uint smoothScriptVersion=2,uint smoothModVersion=7,byte smoothPresent=1,uint smoothClass=0x103d,uint smoothSections=2,uint smoothBaseVersion=3,byte smoothHelper=0,uint smoothBodyVersion=2,bool smoothNonfinite=false,bool smoothAdditions=false)
{
 using var m=new MemoryStream();using var w=new BinaryWriter(m);
 void T(ReadOnlySpan<byte> t,uint v){w.Write(t);w.Write(v);}
 T("MOV_MISC"u8,7);w.Write(0u);w.Write(new byte[29]);
 T("MOV_ELEM"u8,1);w.Write(1u);w.Write(cls);w.Write(cls is 0xfba or 0xfd8 or 0xfbd or 0x1195 or 0x10f7 or 0x1250 or 0xff7 or 0x1240 or 0x1030 or 0xfbc or 0x1034 or 0x1045?6u:5u);
 T("COM_CONT"u8,6);w.Write(0u);T("LOADCONT"u8,2);
 T("SCRIPT  "u8,5);w.Write(1u);w.Write((byte)255);w.Write(new byte[5]);
 T("SC_FRM_W"u8,0);w.Write(new byte[12]);T("MOVIEABC"u8,6);
 w.Write(1f);w.Write(2f);w.Write(end);w.Write(new byte[44]);w.Write(optional?1u:0u);
 if(optional){w.Write(new byte[28]);w.Write(2u);w.Write(new byte[]{255,0});}
 if(cls==0xfba)
 {
  T("MPAA_CHK"u8,18);w.Write(123ul);w.Write(456ul);w.Write(new byte[14]);w.Write(0xfa2u);w.Write(0xfa2u);w.Write(1u);
  T("ANIM_CHK"u8,15);w.Write(2033u);w.Write(42u);w.Write(new byte[43]);w.Write(0u);
  w.Write(new byte[6]);w.Write(graphType);w.Write(graphId);w.Write(0u);w.Write((byte)0);w.Write(0u);w.Write(new byte[16]);w.Write(0u);
 }
 if(cls==0xfd8){T("MTICOA__"u8,1);w.Write(33333.332f);w.Write(0f);w.Write(0f);w.Write(.2f);w.Write((byte)0);w.Write(0xAABBCCDDEEFF0011ul);w.Write(0x123456789ABCDEF0ul);}
 if(cls==0xfbd){T("MSA_CHK_"u8,19);w.Write(1023u);w.Write(15137u);w.Write(new byte[67]);w.Write(1u);w.Write((byte)1);w.Write(12u);w.Write("BRICK_VOLUME"u8);w.Write(soundNestedCount);w.Write(0xA388D5F5u);w.Write(12u);w.Write("BRICK_VOLUME"u8);}
 if(cls==0x1195){T("MPST_CHK"u8,2);if(unknownTopName){w.Write(2u);w.Write(new byte[]{0xff,0xfe});}else{w.Write(12u);w.Write("TopOverThere"u8);}}
 if(cls==0x10f7){T("SCPTCOND"u8,2);w.Write(0x20664C1F33DD2617ul);w.Write(0x8B274BDE352E90D5ul);}
 if(cls==0x1250){T("PPCA_CHK"u8,6);w.Write(35133);w.Write(1u);w.Write(1025u);w.Write(170u);w.Write(0u);w.Write(0u);w.Write(0x52A71CF706209D89ul);w.Write((byte)0);w.Write((byte)1);w.Write(curveFlag);if(curveFlag==1){w.Write(5u);w.Write("Value"u8);w.Write(curveCount);for(var i=0;i<Math.Min(curveCount,3);i++){w.Write(i==0&&curveNonfinite?float.NaN:i*10f);w.Write(60f+i*20f);w.Write(-5f);w.Write(-6f);w.Write(5f);w.Write(6f);}}}
 if(cls==0xff7)
 {
  T("MOVCAMSY"u8,cameraVersion);
  if(cameraInvalidText){w.Write(2u);w.Write(new byte[]{0xff,0xfe});}
  else{w.Write(9u);w.Write("introparc"u8);}
  w.Write((byte)0x80);w.Write((byte)1);w.Write(cameraHelper);w.Write(7u);
  w.Write(cameraNonfinite?float.NaN:10f);w.Write(20f);w.Write(1f);w.Write(2f);w.Write(3f);w.Write(4f);w.Write((byte)2);w.Write(90f);
 }
 if(cls==0x1240)
 {
  T("INVK_CHK"u8,fxVersion);w.Write(0x66C13C05F53E1BD0ul);
  void Bytes(byte[] text){w.Write((uint)text.Length);w.Write(text);}
  Bytes(fxInvalidText?[0xff,0xfe]:"HOOD_OFF"u8.ToArray());
  w.Write(fxAdditions?777u:0u);w.Write(fxAdditions?123456u:0u);
  Bytes(fxAdditions?"unknown-extra"u8.ToArray():[]);
  Bytes(fxAdditions?"_SCENE_:qdInstance1|Evt_TEST"u8.ToArray():[]);
 }
 if(cls==0x1030)
 {
  T("CLO_ST_A"u8,clothVersion);w.Write(0xE24E912719812319ul);w.Write(-5);w.Write(3333u);
  void Bytes(byte[] text){w.Write((uint)text.Length);w.Write(text);}
  Bytes(clothInvalidText?[0xff,0xfe]:"BAG"u8.ToArray());Bytes("dynamic"u8.ToArray());
  w.Write(0xffffffffu);w.Write(clothNonfinite?float.NaN:0.25f);
 }
 if(cls==0x1045)
 {
  void Bytes(byte[] b){w.Write((uint)b.Length);w.Write(b);}
  T("CMODFXCK"u8,smoothVersion);w.Write(smoothFxClass);w.Write(smoothFxSections);T("SCPT_FX_"u8,smoothScriptVersion);w.Write(0u);w.Write(1u);
  T("CAMMODFX"u8,smoothModVersion);w.Write(smoothPresent);w.Write(smoothClass);w.Write(smoothSections);T("CMABC___"u8,smoothBaseVersion);
  Bytes("DYNAMIC_OBJECT_10"u8.ToArray());w.Write(99u);w.Write(smoothAdditions?(byte)0x80:(byte)0);w.Write(smoothHelper);w.Write(smoothAdditions?9ul:0ul);w.Write(0ul);
  T("CMST_CK_"u8,smoothBodyVersion);w.Write(smoothNonfinite?float.NaN:.01f);for(int i=0;i<14;i++)w.Write(i<7?(byte)1:i==13&&smoothAdditions?(byte)0x82:(byte)0);
  w.Write(0f);w.Write(0f);w.Write(0f);w.Write(1f);w.Write(49600f);w.Write(0f);w.Write(0f);Bytes(smoothAdditions?[0xff,0xfe]:"{734b8b88-3675-432a-b315-6bde45642889}"u8.ToArray());
 }
 if(cls==0x1034)
 {
  void Bytes(byte[] b){w.Write((uint)b.Length);w.Write(b);}
  T("CQFX_CHK"u8,quakeVersion);w.Write(quakeClass);w.Write(quakeSections);T("CMABC___"u8,quakeBaseVersion);
  Bytes("DYNAMIC_OBJECT_54"u8.ToArray());w.Write(100u);w.Write(quakeAdditions?(byte)0x80:(byte)0);w.Write(quakeBaseHelper);w.Write(quakeAdditions?9ul:0ul);w.Write(0ul);
  T("CMMUNOIZ"u8,quakeNoiseVersion);
  for(int i=0;i<6;i++){w.Write(quakeNonfinite?float.NaN:i+.1f);w.Write(i+.2f);w.Write((uint)i);w.Write(i+.3f);}
  w.Write(123u);Bytes(quakeAdditions?[0xff,0xfe]:[]);w.Write(quakeNoiseHelper);w.Write(0xFEDCBA9876543210ul);Bytes(quakeAdditions?"extra optional"u8.ToArray():[]);
  for(int i=0;i<8;i++)w.Write((float)i);for(int i=0;i<4;i++)w.Write(i+.5f);w.Write((byte)2);
  w.Write(72400f);w.Write(0f);w.Write(0f);w.Write((byte)3);Bytes("{77b5e8df-3935-44c0-ba21-adb0e401c5ec}"u8.ToArray());
 }
 if(cls==0xfbc)
 {
  T("MOV_SHOT"u8,shotVersion);w.Write(shotOptional);w.Write(shotCount);
  if(shotCount==1)
  {
   void Bytes(byte[] text){w.Write((uint)text.Length);w.Write(text);}
   void CurveBlock(bool secondary)
   {
    w.Write((byte)1);Bytes("{00000000-0000-0000-0000-000000000000}"u8.ToArray());
    Bytes(secondary?"RIM"u8.ToArray():shotInvalidLabel?[0xff,0xfe]:"MARCHE2"u8.ToArray());
    w.Write(secondary?1u:shotCurveCount);
    if(!secondary&&shotCurveCount>2)return;
    w.Write((byte)1);Bytes(secondary?"ColorR"u8.ToArray():"Pos X"u8.ToArray());
    uint keyCount=secondary?1u:shotKeyCount;w.Write(keyCount);
    if(keyCount<=2)for(int n=0;n<keyCount;n++){w.Write((float)n);w.Write(shotNonfinite&&!secondary?float.NaN:n+1f);w.Write(-.25f);w.Write(-.5f);w.Write(.25f);w.Write(.5f);}
    if(!secondary&&shotCurveCount==2)w.Write((byte)2);
   }
   w.Write(7ul);w.Write(8ul);CurveBlock(false);w.Write(shotHelper);
   w.Write((byte)0x80);w.Write((byte)1);w.Write(shotSecondaryCount);CurveBlock(true);w.Write(secondaryHelper);
   w.Write(9ul);w.Write(10ul);w.Write(11ul);w.Write((byte)0x81);w.Write(12u);w.Write(shotRawKeyCount);w.Write(13ul);
   for(int n=0;n<6;n++)w.Write((float)n);w.Write((byte)2);
   for(int n=0;n<9;n++)w.Write(n+.5f);w.Write((byte)3);w.Write((byte)4);w.Write(14ul);
   for(int n=0;n<3;n++)w.Write(n+.25f);w.Write(0x7fc00001u);w.Write(15ul);w.Write(16u);w.Write(1u);w.Write(17ul);
  }
 }
 w.Flush();return m.ToArray();
}
var sample=Fixture();var doc=reader.Decode(4288,sample,0);
Check(doc.ListEnd==sample.Length&&doc.Actions.Count==1&&doc.Actions[0].StoredDuration==2,"contiguous movie list and finite duration");
Check(reader.Decode(4288,Fixture(end:-1),0).Actions[0].StoredDuration is null,"negative sentinel not a duration");
var timing=MoviePhysicalTiming.FromRaw(3566.6665f,7199.9995f,6899.9995f);
Check(timing.StartSeconds==3566.66650390625/1000&&timing.EndSeconds==6899.99951171875/1000&&timing.LocalOffsetSeconds==7199.99951171875/1000&&Math.Abs(timing.DurationSeconds!.Value-3.3333330078125)<1e-12,"native exact f32 grid seconds and local offset");
Check(MoviePhysicalTiming.FromRaw(0,0,-1).EndSeconds is null&&MoviePhysicalTiming.FromRaw(0,0,-1).DurationSeconds is null,"raw negative endpoint unspecified, never rounded to false zero");
var shotClock=MoviePhysicalTiming.FromRaw(1000,500,2000);
Check(shotClock.NominalForwardReference(.5) is {TimelineSeconds:>0.999 and <1.001,Relation:MovieCurveIntervalRelation.Within}&&
    shotClock.NominalForwardReference(-.1) is {Relation:MovieCurveIntervalRelation.Before}&&
    shotClock.NominalForwardReference(2) is {Relation:MovieCurveIntervalRelation.After},"nominal seconds account for local offset and distinguish pre/postroll");
Check(MoviePhysicalTiming.FromRaw(0,0,-1).NominalForwardReference(1) is null&&
    MoviePhysicalTiming.FromRaw(100,0,99).NominalForwardReference(0) is null&&
    shotClock.NominalForwardReference(double.NaN) is null&&
    new MoviePhysicalTiming(1,2,1,double.PositiveInfinity).NominalForwardReference(1) is null,"nominal mapping unavailable for sentinel/reversed/nonfinite intervals or clock");
Check(MoviePhysicalTiming.FromRaw(0,0,0).NominalForwardReference(0) is {Relation:MovieCurveIntervalRelation.Within}&&
    MoviePhysicalTiming.FromRaw(0,0,0).NominalForwardReference(-1) is {Relation:MovieCurveIntervalRelation.Before},"exact inclusive endpoint and negative pre-roll");
Check(MoviePhysicalTiming.FromRaw(100,-33.333332f,99).DurationSeconds is null&&MoviePhysicalTiming.FromRaw(100,-33.333332f,99).LocalOffsetSeconds<0,"reversed raw interval rejected even when rounded equal; signed offset retained");
Check(MoviePhysicalTiming.FromRaw(float.NaN,float.PositiveInfinity,float.MaxValue).StartSeconds is null&&MoviePhysicalTiming.FromRaw(0,float.PositiveInfinity,0).LocalOffsetSeconds is null,"nonfinite derived timing never published");
var special=Fixture(cls:0xfba);int animTag=System.Text.Encoding.ASCII.GetString(special).IndexOf("ANIM_CHK",StringComparison.Ordinal);
BinaryPrimitives.WriteUInt32LittleEndian(special.AsSpan(animTag+22),2);
BinaryPrimitives.WriteSingleLittleEndian(special.AsSpan(animTag+26),.75f);
BinaryPrimitives.WriteSingleLittleEndian(special.AsSpan(animTag+30),12f);
BinaryPrimitives.WriteSingleLittleEndian(special.AsSpan(animTag+34),-1f);
Check(reader.Decode(4288,special,0).Actions[0].AnimationTiming is {Qualified:true,Loops:2,Speed:.75f,StartFrame:12,EndFrame:-1},"exact optional ANIM_CHK speed/trim/loop profile");
BinaryPrimitives.WriteSingleLittleEndian(special.AsSpan(animTag+26),float.NaN);
Check(reader.Decode(4288,special,0).Actions[0] is {AnimationReference:{Type:2033,Id:42},AnimationTiming:{Qualified:false}},"optional nonfinite speed does not invalidate baseline clip framing");
byte[] PlaybackFixture(byte[] layer,byte[] mask)
{
    var b=Fixture(cls:0xfba,graphType:15000,graphId:93);int at=System.Text.Encoding.ASCII.GetString(b).IndexOf("ANIM_CHK",StringComparison.Ordinal)+12;
    int mpaa=System.Text.Encoding.ASCII.GetString(b).IndexOf("MPAA_CHK",StringComparison.Ordinal)+12;
    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(mpaa+24),0xAABBCCDD);b[mpaa+28]=0x91;b[mpaa+29]=0x72;
    b[at+8]=1;b[at+9]=1;b[at+26]=1;b[at+27]=0;b[at+28]=1;b[at+29]=1;
    BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(at+30),6);BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(at+34),12);
    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at+38),0xDEADBEEF);BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at+42),8);
    b[at+46]=1;BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at+47),9);
    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at+51),(uint)layer.Length);
    BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(at+55),-17);b[at+59]=1;b[at+60]=1;
    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at+69),(uint)mask.Length);
    b[at+73]=1;BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(at+78),.75f);
    BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at+82),2033);BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at+86),18);
    b[at+90]=1;b[at+91]=0;b[at+92]=1;b[at+93]=0;
    return [..b[..(at+55)],..layer,..b[(at+55)..(at+73)],..mask,..b[(at+73)..]];
}
var playbackBytes=PlaybackFixture("LayerA"u8.ToArray(),"ExactMask"u8.ToArray());
var playbackAction=reader.Decode(4288,playbackBytes,0).Actions.Single();
Check(playbackAction.AnimationPlaybackProfile is {MetadataQualified:true,Absolute:1,StartBlendEnabled:1,Mirror:1,BodyRetarget:0,ResetToStartAtEnd:1,EndBlendEnabled:1,
    StartBlendFrames:6f,EndBlendFrames:12f,UnknownScalarBits:0xDEADBEEF,AnimMask:8,UseAnimOffset:1,SecondaryMaskRaw:9,
    LayerName.Text:"LayerA",LayerPriority:-17,DisableEyes:1,EnableBlendMask:1,RawMotionGraph:{Type:15000,Id:93},BlendMaskName.Text:"ExactMask",
    BlendToMotionGraph:1,RefPoseFraction:.75f,RefAnimData:{Type:2033,Id:18},AttachAtStart:1,DetachAtStart:0,AttachAtEnd:1,DetachAtEnd:0,
    RawMpaaMode:0xAABBCCDD,RawMpaaFlag1:0x91,RawMpaaFlag2:0x72}&&playbackAction.EncodedAction.Length>0&&playbackAction.MotionGraphSource==new MovieTypedReference(15000,93),
    "exact ANIM v15 stored layers, masks, blend frames, flags, additive, graph and unknown raw fields");
var invalidText=reader.Decode(4288,PlaybackFixture([0xff,0xfe],[]),0).Actions.Single();
Check(invalidText.AnimationPlaybackProfile is {MetadataQualified:false,LayerName:{Qualified:false,ByteLength:2}}&&invalidText.AnimationReference==new MovieTypedReference(2033,42),"invalid optional UTF8 remains raw/unknown without rejecting baseline");
var largeText=reader.Decode(4288,PlaybackFixture(new byte[513],[]),0).Actions.Single();
Check(largeText.AnimationPlaybackProfile is {MetadataQualified:false,LayerName:{Qualified:false,ByteLength:513}},"optional animation name retention cap does not change frame");
var odd=PlaybackFixture([],[]);int oddAt=System.Text.Encoding.ASCII.GetString(odd).IndexOf("ANIM_CHK",StringComparison.Ordinal)+12;
odd[oddAt+9]=7;BinaryPrimitives.WriteUInt32LittleEndian(odd.AsSpan(oddAt+30),0x7FC00001);
var oddAction=reader.Decode(4288,odd,0).Actions.Single();
Check(oddAction.AnimationReference==new MovieTypedReference(2033,42)&&oddAction.AnimationPlaybackProfile is {MetadataQualified:false,StartBlendEnabled:7,StartBlendFrameBits:0x7FC00001},"unfamiliar optional flags and nonfinite bits retained without interpreting");
Check(!new MovieAnimationTiming(uint.MaxValue,1,0,2).Qualified&&!new MovieAnimationTiming(1,0,0,2).Qualified&&!new MovieAnimationTiming(1,1,3,2).Qualified,"unknown loops, zero speed and reversed trim are unqualified");
sample=Fixture(optional:true);Check(reader.Decode(4288,sample,0).EncodedMovieList.Span.SequenceEqual(sample),"optional unknown bytes preserved");
sample=Fixture(cls:0xfba);var action=reader.Decode(4288,sample,0).Actions[0];
Check(action.AnimationReference==new MovieTypedReference(2033,42)&&action.NativeClass=="MOVIE_PLAY_ANIM_ACTION","embedded typed animation reference");
Check(action.MotionGraphSource is null,"zero MotionGraphSource is absent, not a fabricated graph");
var withGraph=Fixture(cls:0xfba,graphType:15000,graphId:17);
var namedAction=reader.Decode(4288,withGraph,0).Actions.Single();
Check(namedAction.MotionGraphSource==new MovieTypedReference(15000,17)&&namedAction.MotionGraphSourceOffset is int graphOffset&&BinaryPrimitives.ReadUInt32LittleEndian(withGraph.AsSpan(graphOffset+4))==17,"stored MotionGraphSource typed pair and exact offset");
var one=reader.DecodeAction(4288,withGraph,namedAction.StartOffset);
Check(one.EndOffset==namedAction.EndOffset&&one.MotionGraphSource==namedAction.MotionGraphSource&&one.EncodedAction.Span.SequenceEqual(namedAction.EncodedAction.Span),"explicit single movie action shares exact native parser");
Check(reader.Decode(4288,Fixture(cls:0xfba,graphType:2033,graphId:19),0).Actions.Single().MotionGraphSource==new MovieTypedReference(2033,19),"unknown typed graph source is preserved, not cast into graph namespace");
Reject(()=>reader.DecodeAction(4288,withGraph[..^1],namedAction.StartOffset),"truncated explicit action rejected");
var tc=Fixture(cls:0xfd8);Check(reader.Decode(4288,tc,0).Actions.Single().NativeClass=="TIME_CONTROL_ACTION","exact native TIME_CONTROL_ACTION v1 frame");
var timeControl=reader.Decode(4288,tc,0).Actions.Single();
Check(timeControl.TimeControl is {StoredDuration:33333.332f,FadeInTime:0,FadeOutTime:0,RatioTarget:.2f,UseSystemTimeRaw:0,RatioVariableKey1:0xAABBCCDDEEFF0011,RatioVariableKey2:0x123456789ABCDEF0}&&timeControl.TimeControl.PayloadOffset==tc.Length-33&&timeControl.EndOffset==tc.Length&&timeControl.AnimationReference is null,"time-control body exact 33 bytes, full raw keys/ratio/duration and no fabricated typed archive link");
Reject(()=>reader.Decode(4288,tc[..^1],0),"truncated time-control key rejected");
var wrongVersion=(byte[])tc.Clone();BinaryPrimitives.WriteUInt32LittleEndian(wrongVersion.AsSpan(tc.Length-37),2);Reject(()=>reader.Decode(4288,wrongVersion,0),"unqualified time-control version rejected");
var nonFinite=(byte[])tc.Clone();BinaryPrimitives.WriteSingleLittleEndian(nonFinite.AsSpan(tc.Length-21),float.NaN);Reject(()=>reader.Decode(4288,nonFinite,0),"nonfinite time-control ratio rejected");
var prefixBytes=tc.Concat(Fixture(cls:0xdead)[61..]).Concat(Fixture(cls:0xfba)[61..]).ToArray();BinaryPrimitives.WriteUInt32LittleEndian(prefixBytes.AsSpan(57),3);
var prefix=reader.DecodePrefix(4288,prefixBytes,0);
Check(!prefix.Complete&&prefix.DeclaredActionCount==3&&prefix.Actions.Count==1&&prefix.ListEnd==tc.Length&&prefix.BlockedAction is {Index:1,ClassId:0xdead}&&prefix.BlockedAction.Offset==tc.Length&&prefix.EncodedMovieList.Length==tc.Length,"partial list retains exact prefix and stops before unsupported action, never resynchronizes to later clip");
Reject(()=>reader.Decode(4288,prefixBytes,0),"strict decode continues rejecting unknown list member");
var truncatedPrefix=reader.DecodePrefix(4288,tc[..^1],0);Check(!truncatedPrefix.Complete&&truncatedPrefix.Actions.Count==0&&truncatedPrefix.BlockedAction is {Index:0,ClassId:0xfd8,Offset:61}&&truncatedPrefix.ListEnd==61,"partial malformed known action preserves only header and no incomplete fields");
Check(reader.DecodePrefix(4288,tc,0).Complete,"complete prefix API agrees with strict parser");
var soundFixture=Fixture(cls:0xfbd);Check(reader.Decode(4288,soundFixture,0).Actions.Single().NativeClass=="MOVIE_PLAY_SOUND_ACTION","exact MSA_CHK v19 zero nested curve action");
var sound=reader.Decode(4288,soundFixture,0).Actions.Single();
Check(sound.SoundControl is {SourceReference:{Type:1023,Id:15137},RawFixedFields.Length:67}&&sound.SoundControl.Parameters.Single() is {StoredFlag:1,StoredParameterName:"BRICK_VOLUME",NestedCurveCount:0,RawValue:0xA388D5F5,StoredLabel:"BRICK_VOLUME"}&&sound.EndOffset==soundFixture.Length,"sound typed reference, raw fields, exact zero-curve parameter extent");
Reject(()=>reader.Decode(4288,Fixture(cls:0xfbd,soundNestedCount:1),0),"unqualified populated sound nested curves rejected rather than skipped");
Reject(()=>reader.Decode(4288,soundFixture[..^1],0),"truncated sound parameter label rejected");
Check(reader.DecodePrefix(4288,Fixture(cls:0xfbd,soundNestedCount:1),0).BlockedAction is {ClassId:0xfbd,Index:0},"partial known sound class with unsupported curve stops at its exact boundary");
var bounded=reader.DecodePrefix(4288,tc,0,tc.Length-1);
Check(!bounded.Complete&&bounded.BlockedAction?.ClassId==0xfd8&&bounded.Actions.Count==0,"explicit source end prevents consuming subsequent script data even when snapshot contains bytes");
var badSoundVersion=(byte[])soundFixture.Clone();int soundTag=soundFixture.AsSpan().IndexOf("MSA_CHK_"u8);BinaryPrimitives.WriteUInt32LittleEndian(badSoundVersion.AsSpan(soundTag+8),18);Reject(()=>reader.Decode(4288,badSoundVersion,0),"unqualified sound version rejected");
var topFixture=Fixture(cls:0x1195);Check(reader.Decode(4288,topFixture,0).Actions.Single().NativeClass=="PLAY_SCRIPT_TOP","native counted StringID marker action");
var conditionFixture=Fixture(cls:0x10f7);Check(reader.Decode(4288,conditionFixture,0).Actions.Single().NativeClass=="MOVIE_SCRIPT_CONDITION","native v2 condition action framing");
var topAction=reader.Decode(4288,topFixture,0).Actions.Single();Check(topAction.ScriptTop is {StringId:"TopOverThere"}&&topAction.ScriptTop.PayloadOffset==topFixture.Length-16&&topAction.EndOffset==topFixture.Length&&topAction.AnimationReference is null,"top StringID exact extent, no typed reference inference");
var malformedTop=Fixture(cls:0x1195,unknownTopName:true);var rawTop=reader.Decode(4288,malformedTop,0).Actions.Single();Check(rawTop.ScriptTop is {StringId:null}&&rawTop.EncodedAction.Span.SequenceEqual(malformedTop.AsSpan(61)),"malformed optional StringID text preserves exact frame and original bytes");
var cond=reader.Decode(4288,conditionFixture,0).Actions.Single();Check(cond.ScriptCondition is {RawConditionKey1:0x20664C1F33DD2617,RawConditionKey2:0x8B274BDE352E90D5}&&cond.ScriptCondition.PayloadOffset==conditionFixture.Length-16&&cond.EndOffset==conditionFixture.Length&&cond.AnimationReference is null,"condition full-width raw keys and exact 16-byte extent, not typed archive or evaluated condition");
Reject(()=>reader.Decode(4288,topFixture[..^1],0),"truncated top string rejected");Reject(()=>reader.Decode(4288,conditionFixture[..^1],0),"truncated condition key rejected");
foreach(var (data,tag) in new[]{(topFixture,"MPST_CHK"),(conditionFixture,"SCPTCOND")})
{var bad=(byte[])data.Clone();int at=bad.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(tag));BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(at+8),1);Reject(()=>reader.Decode(4288,bad,0),"unqualified legacy "+tag+" version rejected");}
var contiguous=topFixture.Concat(conditionFixture[61..]).Concat(Fixture(cls:0xfba)[61..]).Concat(Fixture(cls:0xdead)[61..]).ToArray();BinaryPrimitives.WriteUInt32LittleEndian(contiguous.AsSpan(57),4);var three=reader.DecodePrefix(4288,contiguous,0);Check(three.Actions.Count==3&&three.Actions[0].EndOffset==three.Actions[1].StartOffset&&three.Actions[1].EndOffset==three.Actions[2].StartOffset&&!three.Complete&&three.BlockedAction is {Index:3,ClassId:0xdead},"exact top+condition+animation contiguous prefix stops unknown without resync");
var ppcaFixture=Fixture(cls:0x1250);Check(reader.Decode(4288,ppcaFixture,0).Actions.Single().NativeClass=="PLAY_PARAMETER_CONTROL_ACTION","native v6 parameter control action exact framed curve");
var parameter=reader.Decode(4288,ppcaFixture,0).Actions.Single();
Check(parameter.ParameterControl is {StoredDurationRaw:35133,UnknownWord:1,SoundRtpc:{Type:1025,Id:170},EntityAsSoundComponent:{Type:0,Id:0},EntityKey:0x52A71CF706209D89,UseCurrentValueRaw:0,UnknownByte:1,CurveFlagRaw:1,CurveName:"Value"}&&parameter.ParameterControl.CurveKeys.Count==2&&parameter.ParameterControl.CurveKeys[1]==new MovieCurveKey(10,80,-5,-6,5,6)&&parameter.EndOffset==ppcaFixture.Length&&parameter.AnimationReference is null,"exact full PPCA fixed fields, typed holders, raw key, six named curve floats and end extent");
var absentCurve=reader.Decode(4288,Fixture(cls:0x1250,curveFlag:2),0).Actions.Single().ParameterControl;Check(absentCurve is {CurveFlagRaw:2,CurveName:null,CurveKeys.Count:0},"native non-one curve flag preserves raw byte without inventing data");
Check(reader.Decode(4288,Fixture(cls:0x1250,curveCount:0),0).Actions.Single().ParameterControl is {CurveFlagRaw:1,CurveName:"Value",CurveKeys.Count:0},"explicit present empty curve distinct from absent");
Reject(()=>reader.Decode(4288,ppcaFixture[..^1],0),"truncated PPCA curve rejected");Reject(()=>reader.Decode(4288,Fixture(cls:0x1250,curveCount:10001),0),"PPCA curve count cap enforced");Reject(()=>reader.Decode(4288,Fixture(cls:0x1250,curveNonfinite:true),0),"nonfinite PPCA curve field rejected");
var oldPPCA=(byte[])ppcaFixture.Clone();int ptag=oldPPCA.AsSpan().IndexOf("PPCA_CHK"u8);BinaryPrimitives.WriteUInt32LittleEndian(oldPPCA.AsSpan(ptag+8),5);Reject(()=>reader.Decode(4288,oldPPCA,0),"unqualified legacy PPCA version rejected");
var withNext=ppcaFixture.Concat(Fixture(cls:0x1195)[61..]).Concat(Fixture(cls:0xdead)[61..]).ToArray();BinaryPrimitives.WriteUInt32LittleEndian(withNext.AsSpan(57),3);var ppcaPrefix=reader.DecodePrefix(4288,withNext,0);Check(ppcaPrefix.Actions.Count==2&&ppcaPrefix.Actions[0].EndOffset==ppcaPrefix.Actions[1].StartOffset&&ppcaPrefix.BlockedAction is {Index:2,ClassId:0xdead},"exact PPCA end advances only to contiguous qualified next frame and stops unknown");
var eventFixture=Fixture(cls:0xff7,optional:true);
var cameraAction=reader.Decode(4288,eventFixture,0).Actions.Single();
Check(cameraAction.NativeClass=="MOVIE_EVENT_CAMERA_SYSTEM"&&cameraAction.EndOffset==eventFixture.Length&&cameraAction.AnimationReference is null&&
 cameraAction.CameraSystemEvent is {TagExpressionText:"introparc",CamSysInterpolationRaw:0x80,UseZoningRaw:1,HelperVersion:3,Mode:7,AngleYaw:10,AnglePitch:20,SnapToQuarterRaw:2,QuarterAngleOffset:90} ce&&
 ce.TagExpression.Span.SequenceEqual("introparc"u8)&&ce.GlobalPosComponents.SequenceEqual(new float[]{1,2,3,4})&&
 cameraAction.EncodedAction.Span.SequenceEqual(eventFixture.AsSpan(cameraAction.StartOffset)), "camera event v1 helper3 exact native fields, flags, unknown optional and full record retained");
var rawEvent=reader.Decode(4288,Fixture(cls:0xff7,cameraInvalidText:true),0).Actions.Single().CameraSystemEvent!;
Check(rawEvent.TagExpressionText is null&&rawEvent.TagExpression.Span.SequenceEqual(new byte[]{0xff,0xfe}),"optional camera tag invalid text retained as raw bytes");
foreach(byte helper in new byte[]{0,1,2,4})Reject(()=>reader.Decode(4288,Fixture(cls:0xff7,cameraHelper:helper),0),"unqualified event helper "+helper+" rejected");
Reject(()=>reader.Decode(4288,Fixture(cls:0xff7,cameraVersion:5),0),"v5 not accepted as v1 camera event");
Reject(()=>reader.Decode(4288,Fixture(cls:0xff7,cameraNonfinite:true),0),"nonfinite camera event field rejected");
Reject(()=>reader.Decode(4288,eventFixture[..^1],0),"truncated camera event rejected");
var oversizeEvent=(byte[])eventFixture.Clone();int evtag=oversizeEvent.AsSpan().IndexOf("MOVCAMSY"u8);
BinaryPrimitives.WriteUInt32LittleEndian(oversizeEvent.AsSpan(evtag+12),65537);
Reject(()=>reader.Decode(4288,oversizeEvent,0),"camera tag counted extent bounded");
var wrongSections=(byte[])eventFixture.Clone();BinaryPrimitives.WriteUInt32LittleEndian(wrongSections.AsSpan(65),5);
Reject(()=>reader.Decode(4288,wrongSections,0),"camera event wrong section count rejected");
var afterEvent=eventFixture.Concat(Fixture(cls:0x1195)[61..]).Concat(Fixture(cls:0xdead)[61..]).ToArray();
BinaryPrimitives.WriteUInt32LittleEndian(afterEvent.AsSpan(57),3);
var cameraPrefix=reader.DecodePrefix(4288,afterEvent,0);
Check(cameraPrefix.Actions.Count==2&&cameraPrefix.Actions[0].EndOffset==cameraPrefix.Actions[1].StartOffset&&
 cameraPrefix.BlockedAction is {Index:2,ClassId:0xdead},"camera event advances to exact next supported frame; does not skip next unknown");
var fxFixture=Fixture(cls:0x1240,optional:true);
var fxAction=reader.Decode(4288,fxFixture,0).Actions.Single();
Check(fxAction.NativeClass=="TYPE_INVOKE_FX_EVENT_ACTION"&&fxAction.EndOffset==fxFixture.Length&&fxAction.AnimationReference is null&&
 fxAction.InvokeFxEvent is {TargetKey:0x66C13C05F53E1BD0,FXEventName:"HOOD_OFF",StoredPair:{Type:0,Id:0},UnknownText:"",FXFullPath:""} fx&&
 fx.FXEventNameBytes.Span.SequenceEqual("HOOD_OFF"u8)&&fx.UnknownTextBytes.IsEmpty&&fx.FXFullPathBytes.IsEmpty&&
 fxAction.EncodedAction.Span.SequenceEqual(fxFixture.AsSpan(fxAction.StartOffset)),
 "v4 FX event exact target/name/absent typed pair and raw complete body preserved");
var fxExtra=reader.Decode(4288,Fixture(cls:0x1240,fxAdditions:true),0).Actions.Single();
Check(fxExtra.InvokeFxEvent is {StoredPair:{Type:777,Id:123456},UnknownText:"unknown-extra",FXFullPath:"_SCENE_:qdInstance1|Evt_TEST"} extra&&
 extra.UnknownTextBytes.Span.SequenceEqual("unknown-extra"u8)&&extra.FXFullPathBytes.Span.SequenceEqual("_SCENE_:qdInstance1|Evt_TEST"u8)&&
 fxExtra.AnimationReference is null,"additive nonempty unknown fields and nonzero pair preserved without fabricated typed target");
var fxRaw=reader.Decode(4288,Fixture(cls:0x1240,fxInvalidText:true),0).Actions.Single().InvokeFxEvent!;
Check(fxRaw.FXEventName is null&&fxRaw.FXEventNameBytes.Span.SequenceEqual(new byte[]{0xff,0xfe}),"invalid optional FX name preserved as raw bytes");
foreach(uint version in new uint[]{1,2,3,5})Reject(()=>reader.Decode(4288,Fixture(cls:0x1240,fxVersion:version),0),"unqualified FX version "+version+" rejected");
Reject(()=>reader.Decode(4288,fxFixture[..^1],0),"truncated required FX body rejected");
var oversizedFx=(byte[])fxFixture.Clone();int fxTag=oversizedFx.AsSpan().IndexOf("INVK_CHK"u8);
BinaryPrimitives.WriteUInt32LittleEndian(oversizedFx.AsSpan(fxTag+20),65537);
Reject(()=>reader.Decode(4288,oversizedFx,0),"bounded FX name count rejects oversized extent");
var wrongFxSections=(byte[])fxFixture.Clone();BinaryPrimitives.WriteUInt32LittleEndian(wrongFxSections.AsSpan(65),5);
Reject(()=>reader.Decode(4288,wrongFxSections,0),"wrong FX class sections rejected");
var afterFx=eventFixture.Concat(fxFixture[61..]).Concat(Fixture(cls:0xdead)[61..]).ToArray();
BinaryPrimitives.WriteUInt32LittleEndian(afterFx.AsSpan(57),3);
var fxPrefix=reader.DecodePrefix(4288,afterFx,0);
Check(fxPrefix.Actions.Count==2&&fxPrefix.Actions[0].CameraSystemEvent is not null&&fxPrefix.Actions[1].InvokeFxEvent is not null&&
 fxPrefix.Actions[0].EndOffset==fxPrefix.Actions[1].StartOffset&&fxPrefix.BlockedAction is {Index:2,ClassId:0xdead},
 "camera then FX events advance exactly and do not skip next unsupported class");
var clothFixture=Fixture(cls:0x1030,optional:true);
var clothAction=reader.Decode(4288,clothFixture,0).Actions.Single();
Check(clothAction.NativeClass=="CLOTH_STATE_ACTION"&&clothAction.EndOffset==clothFixture.Length&&clothAction.AnimationReference is null&&
 clothAction.ClothState is {EntityKey:0xE24E912719812319,StoredDurationRaw:-5,FadeInDurationRaw:3333,Setup:"BAG",State:"dynamic",ExecutionRaw:0xffffffff,FadeInDistance:0.25f} cloth&&
 cloth.SetupBytes.Span.SequenceEqual("BAG"u8)&&cloth.StateBytes.Span.SequenceEqual("dynamic"u8)&&
 clothAction.EncodedAction.Span.SequenceEqual(clothFixture.AsSpan(clothAction.StartOffset)),
 "v3 cloth state exact native raw words, signed duration, unknown execution enum, setup/state/fade and preserved optional body");
var invalidCloth=reader.Decode(4288,Fixture(cls:0x1030,clothInvalidText:true),0).Actions.Single().ClothState!;
Check(invalidCloth.Setup is null&&invalidCloth.SetupBytes.Span.SequenceEqual(new byte[]{0xff,0xfe})&&invalidCloth.State=="dynamic",
 "optional invalid setup text retained; valid state remains available");
foreach(uint version in new uint[]{1,2,4})Reject(()=>reader.Decode(4288,Fixture(cls:0x1030,clothVersion:version),0),"unqualified cloth version "+version+" rejected");
Reject(()=>reader.Decode(4288,Fixture(cls:0x1030,clothNonfinite:true),0),"nonfinite required cloth fade distance rejected");
Reject(()=>reader.Decode(4288,clothFixture[..^1],0),"truncated required cloth body rejected");
var oversizedCloth=(byte[])clothFixture.Clone();int clothTag=oversizedCloth.AsSpan().IndexOf("CLO_ST_A"u8);
BinaryPrimitives.WriteUInt32LittleEndian(oversizedCloth.AsSpan(clothTag+28),65537);
Reject(()=>reader.Decode(4288,oversizedCloth,0),"bounded cloth setup count rejects oversized extent");
var wrongClothSections=(byte[])clothFixture.Clone();BinaryPrimitives.WriteUInt32LittleEndian(wrongClothSections.AsSpan(65),5);
Reject(()=>reader.Decode(4288,wrongClothSections,0),"wrong cloth class section count rejected");
var afterCloth=eventFixture.Concat(fxFixture[61..]).Concat(clothFixture[61..]).Concat(Fixture(cls:0xdead)[61..]).ToArray();
BinaryPrimitives.WriteUInt32LittleEndian(afterCloth.AsSpan(57),4);
var clothPrefix=reader.DecodePrefix(4288,afterCloth,0);
Check(clothPrefix.Actions.Count==3&&clothPrefix.Actions[2].ClothState is not null&&clothPrefix.Actions[1].EndOffset==clothPrefix.Actions[2].StartOffset&&
 clothPrefix.BlockedAction is {Index:3,ClassId:0xdead},"camera then FX then cloth advances exactly; next unknown class still blocks");
var shotFixture=Fixture(cls:0xfbc,optional:true);
var shotAction=reader.Decode(4288,shotFixture,0).Actions.Single();
var shot=shotAction.Shot!.Shots.Single();
Check(shotAction.NativeClass=="MOVIE_PLAY_SHOT_ACTION"&&shotAction.EndOffset==shotFixture.Length&&shotAction.AnimationReference is null&&
 shot is {RawKey1:7,RawKey2:8,HelperVersion:7,RawFlag1:0x80,RawFlag2:1,Primary:{Name:"MARCHE2"},RawKey:15,RawWord:16}&&
 shot.Primary.Curves.Count==2&&shot.Primary.Curves[0] is {Name:"Pos X",PresentRaw:1}&&
 shot.Primary.Curves[0].Keys.SequenceEqual(new[]{new MovieCurveKey(0,1,-.25f,-.5f,.25f,.5f),new MovieCurveKey(1,2,-.25f,-.5f,.25f,.5f)})&&
 shot.Primary.Curves[1] is {PresentRaw:2,Name:null,Keys.Count:0}&&shot.RawKeys.SequenceEqual(new ulong[]{17})&&
 shot.RawFourWords.SequenceEqual(new uint[]{BitConverter.SingleToUInt32Bits(.25f),BitConverter.SingleToUInt32Bits(1.25f),BitConverter.SingleToUInt32Bits(2.25f),0x7fc00001u})&&shotAction.EncodedAction.Span.SequenceEqual(shotFixture.AsSpan(shotAction.StartOffset)),
 "v3 shot primary curves, absent raw channel, six-float keys, raw tail, exact end and original optional data");
var sec=shot.Secondary.Single();
Check(sec is {HelperVersion:11,RawFlag:0x81,RawWord:12,RawMiddleFlag:2,RawFinalFlag1:3,RawFinalFlag2:4,RawFinalKey:14,CurveBlock:{Name:"RIM"}}&&
 sec.RawThreeKeys.SequenceEqual(new ulong[]{9,10,11})&&sec.RawKeys.SequenceEqual(new ulong[]{13})&&
 sec.RawFirstSixFloats.SequenceEqual(new[]{0f,1f,2f,3f,4f,5f})&&sec.RawNextNineFloats.SequenceEqual(Enumerable.Range(0,9).Select(n=>n+.5f))&&
 sec.CurveBlock.Curves.Single().Keys.Single()==new MovieCurveKey(0,1,-.25f,-.5f,.25f,.5f),
 "v11 secondary exact nested curves and all raw fields retained");
Check(reader.Decode(4288,Fixture(cls:0xfbc,shotCount:0),0).Actions.Single().Shot is {OptionalShotRaw:0,Shots.Count:0},"explicit empty shot array retained");
var weirdShot=reader.Decode(4288,Fixture(cls:0xfbc,shotInvalidLabel:true),0).Actions.Single().Shot!.Shots.Single();
Check(weirdShot.Primary.Name is null&&weirdShot.Primary.NameBytes.Span.SequenceEqual(new byte[]{0xff,0xfe}),"invalid optional shot label kept raw while valid curves retained");
Reject(()=>reader.Decode(4288,Fixture(cls:0xfbc,shotVersion:4),0),"unsupported shot version rejected");
Reject(()=>reader.Decode(4288,Fixture(cls:0xfbc,shotOptional:1),0),"unqualified optional shot profile rejected");
Reject(()=>reader.Decode(4288,Fixture(cls:0xfbc,shotHelper:6),0),"unsupported shot helper rejected");
Reject(()=>reader.Decode(4288,Fixture(cls:0xfbc,secondaryHelper:10),0),"unsupported secondary helper rejected");
Reject(()=>reader.Decode(4288,Fixture(cls:0xfbc,shotCount:129),0),"bounded shot array count");
Reject(()=>reader.Decode(4288,Fixture(cls:0xfbc,shotCurveCount:4097),0),"bounded shot curve count");
Reject(()=>reader.Decode(4288,Fixture(cls:0xfbc,shotKeyCount:10001),0),"bounded shot curve key count");
Reject(()=>reader.Decode(4288,Fixture(cls:0xfbc,shotSecondaryCount:129),0),"bounded aggregate shot secondary count");
Reject(()=>reader.Decode(4288,Fixture(cls:0xfbc,shotRawKeyCount:16385),0),"bounded aggregate shot raw key count");
Reject(()=>reader.Decode(4288,Fixture(cls:0xfbc,shotNonfinite:true),0),"nonfinite shot curve key rejected");
Reject(()=>reader.Decode(4288,shotFixture[..^1],0),"truncated required shot tail rejected");
var badShotSections=(byte[])shotFixture.Clone();BinaryPrimitives.WriteUInt32LittleEndian(badShotSections.AsSpan(65),5);
Reject(()=>reader.Decode(4288,badShotSections,0),"wrong shot class section count rejected");
var afterShot=clothFixture.Concat(shotFixture[61..]).Concat(Fixture(cls:0xdead)[61..]).ToArray();
BinaryPrimitives.WriteUInt32LittleEndian(afterShot.AsSpan(57),3);
var shotPrefix=reader.DecodePrefix(4288,afterShot,0);
Check(shotPrefix.Actions.Count==2&&shotPrefix.Actions[1].Shot is not null&&shotPrefix.Actions[0].EndOffset==shotPrefix.Actions[1].StartOffset&&
 shotPrefix.BlockedAction is {Index:2,ClassId:0xdead},"exact shot frame advances to next unknown without resync");
var quakeFixture=Fixture(cls:0x1034,quakeAdditions:true);var quakeAction=reader.Decode(4288,quakeFixture,0).Actions.Single();var quake=quakeAction.CameraQuake!;
Check(quakeAction.NativeClass=="MOVIE_CAMERA_QUAKE_FX_ACTION"&&quakeAction.EndOffset==quakeFixture.Length&&quakeAction.EncodedAction.Span.SequenceEqual(quakeFixture.AsSpan(61))&&quake is {ModifierName:"DYNAMIC_OBJECT_54",RawBaseWord:100,RawBaseFlag:0x80,BaseHelper:0,BaseKey1:9,BaseKey2:0,NoiseRows.Count:6,RawNoiseWord:123,NoiseText:null,NoiseHelper:0,NoiseKey:0xFEDCBA9876543210,NoiseReference:"extra optional",RawNoiseVectors.Count:8,RawNoiseTail.Count:4,RawNoiseFlag:2,RawOuterFlag:3,Identifier:"{77b5e8df-3935-44c0-ba21-adb0e401c5ec}"}&&quake.NoiseTextBytes.Span.SequenceEqual(new byte[]{0xff,0xfe})&&quake.NoiseRows[3] is {RawFirst:3.1f,RawSecond:3.2f,RawMode:3,RawThird:3.3f}&&quake.RawOuterFloats.SequenceEqual(new[]{72400f,0,0}),"exact quake extent/fields and harmless unknown flags/text/keys preserved");
foreach(var (fixture,label) in new[]{(Fixture(cls:0x1034,quakeVersion:8),"quake version"),(Fixture(cls:0x1034,quakeBaseVersion:4),"base version"),(Fixture(cls:0x1034,quakeNoiseVersion:3),"noise version"),(Fixture(cls:0x1034,quakeClass:0xfd7),"foreign modifier"),(Fixture(cls:0x1034,quakeSections:3),"wrong modifier sections"),(Fixture(cls:0x1034,quakeBaseHelper:1),"unsupported base helper"),(Fixture(cls:0x1034,quakeNoiseHelper:1),"unsupported noise helper"),(Fixture(cls:0x1034,quakeNonfinite:true),"nonfinite noise field"),(quakeFixture[..^1],"truncated quake identifier")})Reject(()=>reader.Decode(4288,fixture,0),label+" rejected");
var quakePrefixBytes=shotFixture.Concat(quakeFixture[61..]).Concat(Fixture(cls:0xdead)[61..]).ToArray();BinaryPrimitives.WriteUInt32LittleEndian(quakePrefixBytes.AsSpan(57),3);
var quakePrefix=reader.DecodePrefix(4288,quakePrefixBytes,0);
Check(quakePrefix.Actions.Count==2&&quakePrefix.Actions[1].CameraQuake is not null&&quakePrefix.Actions[0].EndOffset==quakePrefix.Actions[1].StartOffset&&quakePrefix.BlockedAction is {Index:2,ClassId:0xdead},"shot then quake exact contiguous prefix stops at true next unsupported class");
var smoothFixture=Fixture(cls:0x1045,smoothAdditions:true);var smoothAction=reader.Decode(4288,smoothFixture,0).Actions.Single();var smooth=smoothAction.CameraSmoothing!;
Check(smoothAction.NativeClass=="CAMERA_MODIFIER_FX_SMOOTH"&&smoothAction.EndOffset==smoothFixture.Length&&smoothAction.EncodedAction.Span.SequenceEqual(smoothFixture.AsSpan(61))&&smooth is {RawScriptWord1:0,RawScriptWord2:1,ModifierPresent:1,ModifierName:"DYNAMIC_OBJECT_10",RawBaseWord:99,RawBaseFlag:0x80,BaseHelper:0,BaseKey1:9,BaseKey2:0,RawSmoothValue:.01f,RawSmoothFlags.Length:14,Identifier:null}&&smooth.RawSmoothFlags.Span[13]==0x82&&smooth.IdentifierBytes.Span.SequenceEqual(new byte[]{0xff,0xfe})&&smooth.RawModifierFloats.SequenceEqual(new[]{0f,0,0,1})&&smooth.RawOuterFloats.SequenceEqual(new[]{49600f,0,0}),"exact smoothing frame preserves optional unfamiliar raw flag, key, and invalid text bytes");
foreach(var (fixture,label) in new[]{(Fixture(cls:0x1045,smoothVersion:5),"outer version"),(Fixture(cls:0x1045,smoothFxClass:0x10a6),"FX class"),(Fixture(cls:0x1045,smoothFxSections:3),"FX sections"),(Fixture(cls:0x1045,smoothScriptVersion:3),"script version"),(Fixture(cls:0x1045,smoothModVersion:8),"modifier FX version"),(Fixture(cls:0x1045,smoothPresent:0),"absent unqualified modifier"),(Fixture(cls:0x1045,smoothClass:0x103e),"foreign modifier class"),(Fixture(cls:0x1045,smoothSections:3),"modifier sections"),(Fixture(cls:0x1045,smoothBaseVersion:4),"modifier base version"),(Fixture(cls:0x1045,smoothHelper:1),"unsupported base helper"),(Fixture(cls:0x1045,smoothBodyVersion:3),"smooth body version"),(Fixture(cls:0x1045,smoothNonfinite:true),"nonfinite smooth value"),(smoothFixture[..^1],"truncated smoothing identifier")})Reject(()=>reader.Decode(4288,fixture,0),label+" rejected");
var smoothPrefixBytes=quakeFixture.Concat(smoothFixture[61..]).Concat(Fixture(cls:0xdead)[61..]).ToArray();BinaryPrimitives.WriteUInt32LittleEndian(smoothPrefixBytes.AsSpan(57),3);
var smoothPrefix=reader.DecodePrefix(4288,smoothPrefixBytes,0);
Check(smoothPrefix.Actions.Count==2&&smoothPrefix.Actions[1].CameraSmoothing is not null&&smoothPrefix.Actions[0].EndOffset==smoothPrefix.Actions[1].StartOffset&&smoothPrefix.BlockedAction is {Index:2,ClassId:0xdead},"quake then smoothing exact contiguous prefix stops at unsupported class");
var reference=action.AnimationReference!.Value;
Check(MovieTimelineReader.ResolveAnimation(reference,"idx",[new("idx",1,2033,42),new("idx",2,2212,42),new("other",3,2033,42)]).Candidates.Single().Ordinal==1,"typed unique excludes wrong namespace/type");
Check(MovieTimelineReader.ResolveAnimation(reference,"idx",[]).Status==MovieReferenceStatus.Missing,"missing typed candidate");
Check(MovieTimelineReader.ResolveAnimation(reference,"idx",[new("idx",1,2033,42),new("idx",2,2033,42)]).Status==MovieReferenceStatus.Ambiguous,"ambiguous candidates not chosen");
Reject(()=>reader.Decode(4288,Fixture(cls:0xdead),0),"unsupported class precise rejection");
Reject(()=>reader.Decode(4288,Fixture()[..^1],0),"truncated required fields");
Reject(()=>reader.Decode(4288,Fixture(optional:true)[..^1],0),"truncated optional record");
Reject(()=>reader.Decode(4288,Fixture(end:float.NaN),0),"nonfinite field rejected");
Reject(()=>reader.Decode(4288,Fixture(),1),"wrong explicit offset");
try{reader.Decode(4288,Fixture(),0,new CancellationToken(true));throw new InvalidOperationException("cancel ignored");}
catch(OperationCanceledException){Check(true,"honor cancellation");}
Check(typeof(MovieTimelineAction).GetProperty("StoredAliasKeys") is not null,"movie actions expose stored alias keys");
Check(action.StoredAliasKeys==new MovieAnimationAliasKeys(123,456),"both 64-bit animation action aliases preserved");
byte[] Number(uint hash,ulong value){using var m=new MemoryStream();using var w=new BinaryWriter(m);w.Write((byte)0xB1);w.Write(hash);w.Write(value);return m.ToArray();}
byte[] ShortInteger(uint hash,long value,int width)
{
    using var m=new MemoryStream();using var w=new BinaryWriter(m);
    w.Write(width switch {1=>(byte)0x81,2=>(byte)0x91,4=>(byte)0xA1,_=>throw new ArgumentOutOfRangeException(nameof(width))});
    w.Write(hash);
    if(width==1)w.Write(unchecked((sbyte)value));else if(width==2)w.Write(unchecked((short)value));else w.Write(unchecked((int)value));
    return m.ToArray();
}
byte[] String(uint hash,string text){using var m=new MemoryStream();using var w=new BinaryWriter(m);var b=System.Text.Encoding.UTF8.GetBytes(text);w.Write((byte)0x83);w.Write(hash);w.Write((uint)b.Length);w.Write(b);return m.ToArray();}
byte[] Obj(params byte[][] values)=>Container(0x88,0,values);
byte[] Array(uint hash,params byte[][] values)=>Container(0x89,hash,values);
byte[] Container(byte tag,uint hash,params byte[][] values)
{
    using var m=new MemoryStream();using var w=new BinaryWriter(m);w.Write(tag);w.Write(hash);w.Write((ushort)values.Length);
    int offset=7+3*values.Length;
    foreach(var v in values){w.Write((byte)(offset>>16));w.Write((byte)(offset>>8));w.Write((byte)offset);offset+=v.Length;}
    foreach(var v in values)w.Write(v);return m.ToArray();
}
byte[] Alias(ulong parent,ulong id,string label,bool addition=false,byte[]? nested=null)
{
    var values=new List<byte[]>{Number(0x0C5D8374,parent),Number(0x0004EBF4,id),String(0x005278BC,label)};
    if(addition)values.Add(Number(0xCAFEBABE,91));
    if(nested is not null)values.Add(nested);
    return Obj(values.ToArray());
}
byte[] Trailer(bool duplicate=false,bool addition=false,bool duplicateGroup=false,byte[]? nested=null)
{
    var nodes=new List<byte[]>{Alias(0,789,"Aliases"),Alias(789,123,"Actor - Alias",addition,nested),Alias(789,456,"Pose - Alias"),Alias(987,123,"Unrelated - Alias")};
    if(duplicate)nodes.Add(Alias(789,123,"Duplicate - Alias"));
    if(duplicateGroup)nodes.Add(Alias(0,789,"Aliases"));
    var qd=Obj(nodes.ToArray());
    using var m=new MemoryStream();using var w=new BinaryWriter(m);w.Write((ushort)0);w.Write((uint)qd.Length);w.Write(qd);w.Write(new byte[3]);return m.ToArray();
}
var rid=new ResourceIdentity("idx",1);
var rev=new SourceRevision("idx","stamp");
MovieAliasEvidence Evidence(byte[] trailer)=>MovieAliasEvidenceReader.ReadTrailer(trailer,rid,rev,100,[new("movie.dat",0,trailer.Length+100)]);
var evidence=Evidence(Trailer());Console.WriteLine(evidence.Diagnostic);
Check(evidence.Qualified&&evidence.Entries.Count==2,"qualified QD aliases are scoped to named group");
Check(evidence.Resolve(123).Status==MovieAliasResolutionStatus.Unique&&evidence.Resolve(123).Candidates.Single().StoredName=="Actor - Alias","actor key resolves exact stored name");
Check(evidence.Resolve(456).Candidates.Single().StoredName=="Pose - Alias","secondary alias stays independently resolved");
Check(evidence.Resolve(999).Status==MovieAliasResolutionStatus.Missing,"missing alias not guessed");
Check(evidence.Resolve(0).Status==MovieAliasResolutionStatus.NotApplicable,"zero alias is not a target");
Check(Evidence(Trailer(duplicate:true)).Resolve(123).Status==MovieAliasResolutionStatus.Ambiguous,"duplicate alias identities are not chosen");
Check(!Evidence(Trailer(duplicateGroup:true)).Qualified,"duplicate alias groups are unqualified");
Check(Evidence(Trailer(addition:true)).Resolve(123).Status==MovieAliasResolutionStatus.Unique,"unfamiliar optional QD field accepts additive metadata");
Check(!Evidence(Trailer()[..^1]).Qualified,"broken trailer skipped without corrupting valid timeline");
Check(reader.Decode(4288,sample,0).Actions.Count==1,"failed optional evidence never blocks timeline");
byte[] Nested(byte[][] keys,uint outerMarker=0x093609D3,uint innerMarker=0x08E0A244,bool unknown=false,bool duplicateBranch=false)
{
    var inner=new List<byte[]>{Number(0x0069ED58,0x050DC364),Number(0x04F8E898,innerMarker),Number(0x0004EBF4,999)};
    inner.AddRange(keys);
    if(unknown)inner.Add(String(0xFEEDD00D,"harmless new property"));
    var innerObjects=new List<byte[]>{Obj(inner.ToArray()),Obj(Number(0x0069ED58,0x050DC364),Number(0x04F8E898,0x0DDDAA74),Number(0x090BADA4,9999),String(0x0A65ACB4,"UnrelatedFallbackContext"))};
    if(duplicateBranch)innerObjects.Add(Obj(inner.ToArray()));
    return Array(0x076023F3,Obj(Number(0x04F8E898,outerMarker),Array(0x08FD4173,innerObjects.ToArray())));
}
MovieAliasNestedKeyEvidence Raw(byte[] trailer)=>Evidence(trailer).Resolve(123).Candidates.Single().NestedKey;
var nestedValue=Number(0x090BADA4,0x123456789ABCDEF0);
var exactTrailer=Trailer(nested:Nested([nestedValue]));
var raw=Raw(exactTrailer);
Check(raw.Status==MovieAliasNestedKeyStatus.Unique&&raw.Key==0x123456789ABCDEF0&&raw.ValueOffset is long valueOffset&&
    BinaryPrimitives.ReadUInt64LittleEndian(exactTrailer.AsSpan(checked((int)(valueOffset-100)),8))==raw.Key,
    "qualified nested key preserves exact 64-bit value and byte offset");
Check(Raw(Trailer(nested:Nested([nestedValue],unknown:true))).Key==raw.Key,"unknown optional fields preserve nested key");
Check(Raw(Trailer(nested:Nested([nestedValue],outerMarker:1))).Status==MovieAliasNestedKeyStatus.Unavailable,"unqualified outer marker does not expose key");
Check(Raw(Trailer(nested:Nested([nestedValue],innerMarker:1))).Status==MovieAliasNestedKeyStatus.Unavailable,"unqualified inner marker does not expose key");
Check(Raw(Trailer(nested:Nested([nestedValue,nestedValue]))).Status==MovieAliasNestedKeyStatus.Ambiguous,"repeat key fields are ambiguous even when equal");
Check(Raw(Trailer(nested:Nested([nestedValue],duplicateBranch:true))).Status==MovieAliasNestedKeyStatus.Ambiguous,"multiple matching branches remain ambiguous");
Check(Raw(Trailer(nested:Nested([String(0x090BADA4,"invalid")]))).Status==MovieAliasNestedKeyStatus.Unavailable,"wrong nested field type skipped");
Check(Raw(Trailer(nested:Nested([Number(0x090BADA4,0)]))).Status==MovieAliasNestedKeyStatus.Unavailable,"zero nested key skipped");
Check(Raw(Trailer(nested:Nested([Number(0xCAFED00D,0x123456789ABCDEF0)]))).Status==MovieAliasNestedKeyStatus.Unavailable,
    "same value at unrelated property and other marker is not a match");
Check(Raw(Trailer()).Status==MovieAliasNestedKeyStatus.Unavailable,"missing optional nested path leaves alias available");
Check(Evidence(Trailer(nested:Nested([String(0x090BADA4,"invalid")]))).Resolve(123).Status==MovieAliasResolutionStatus.Unique,
    "malformed optional nested evidence preserves valid alias");


MovieAliasTargetContextEvidence Context(MovieAliasNestedKeyEvidence evidence)=>evidence.Context;
var emptyContext=Context(Raw(Trailer(nested:Nested([nestedValue,String(0x0A65ACB4,"")]))));
Check(emptyContext.Status==MovieAliasTargetContextStatus.Text&&emptyContext.Identifier==0&&emptyContext.StoredText=="","explicit empty native Context hashes to zero without guessing");
var namedTrailer=Trailer(nested:Nested([nestedValue,String(0x0A65ACB4,"Scene_Test")],unknown:true));
var namedContext=Context(Raw(namedTrailer));
Check(namedContext.Status==MovieAliasTargetContextStatus.Text&&namedContext.Identifier==78722404&&namedContext.StoredText=="Scene_Test"&&namedContext.ValueOffset is long nameOffset&&
    System.Text.Encoding.UTF8.GetString(namedTrailer.AsSpan(checked((int)(nameOffset-100)),10))=="Scene_Test","native named Context hash and value offset");
var numericContext=Context(Raw(Trailer(nested:Nested([nestedValue,ShortInteger(0x0A65ACB4,-5,1)]))));
Check(numericContext.Status==MovieAliasTargetContextStatus.Numeric&&numericContext.Identifier==0xFFFFFFFFFFFFFFFB&&numericContext.StoredText is null,"native numeric Context sign extends stored signed width");
var fullContext=Context(Raw(Trailer(nested:Nested([nestedValue,Number(0x0A65ACB4,0xAABBCCDD11223344)]))));
Check(fullContext.Status==MovieAliasTargetContextStatus.Numeric&&fullContext.Identifier==0xAABBCCDD11223344,"native full-width numeric Context preserves exact bits");
var utf8Context=Context(Raw(Trailer(nested:Nested([nestedValue,String(0x0A65ACB4,"D\u00e9tr\u00f3it")]))));
Check(utf8Context.Status==MovieAliasTargetContextStatus.Text&&utf8Context.Identifier==11392996,"native Context hash uses signed serialized UTF8 bytes");
Check(Context(Raw(Trailer(nested:Nested([nestedValue])))).Status==MovieAliasTargetContextStatus.Unavailable,"missing Context never inherits sibling fallback or fabricates zero");
var duplicateContext=Raw(Trailer(nested:Nested([nestedValue,String(0x0A65ACB4,""),Number(0x0A65ACB4,0)])));
Check(duplicateContext.Key==raw.Key&&Context(duplicateContext).Status==MovieAliasTargetContextStatus.Ambiguous&&Context(duplicateContext).Identifier is null,"duplicate Context rejects pair even when values coincide; ObjectId retained");
var malformedContext=Raw(Trailer(nested:Nested([nestedValue,Container(0x88,0x0A65ACB4)])));
Check(malformedContext.Key==raw.Key&&Context(malformedContext).Status==MovieAliasTargetContextStatus.Unavailable,"malformed optional Context preserves ObjectId");
Check(Raw(Trailer(nested:Nested([ShortInteger(0x090BADA4,123456,4)]))).Key==123456,"native valid 32-bit ObjectId accepted");
Check(Raw(Trailer(nested:Nested([ShortInteger(0x090BADA4,-1234,2)]))).Key==0xFFFFFFFFFFFFFB2E,"native signed 16-bit ObjectId sign extended");
byte[] ItemTrailer(byte[][] context,bool fallback=true,bool direct=false,bool duplicateObject=false,bool duplicateCatalog=false,bool foreignGuid=false,bool addition=false)
{
    const ulong objectGuid=0x123456789ABCDEF0,aliasGuid=0xEEFFEEDD00000001;
    byte[] Target(uint marker)
    {
        var fields=new List<byte[]>{Number(0x0069ED58,0x050DC364),Number(0x04F8E898,marker),Number(0x090BADA4,foreignGuid?0x876543219ABCDEF0:objectGuid)};
        fields.AddRange(context);return Obj(fields.ToArray());
    }
    byte[] Cat()=>Obj(Number(0x0069ED58,0x000106C5),Number(0x04F8E898,0x098A8317),Number(0x0005C065,3),Number(0x000004F4,1598));
    var catFields=new List<byte[]>{Cat()};if(duplicateCatalog)catFields.Add(Cat());if(addition)catFields.Add(Obj(Number(0x0069ED58,0x99887766),Number(0x04F8E898,123)));
    var component=Array(0x076023F3,Obj(Number(0x04F8E898,0x08DE9AD5),Array(0x08FD4173,catFields.ToArray())));
    var obj=Alias(456,objectGuid,"Stored fixture item",addition,component);
    var targets=new List<byte[]>();if(direct)targets.Add(Target(0x08E0A244));if(fallback)targets.Add(Target(0x0DDDAA74));
    var alias=Alias(789,aliasGuid,"Unrelated label - Alias",addition,Array(0x076023F3,Obj(Number(0x04F8E898,0x093609D3),Array(0x08FD4173,targets.ToArray()))));
    var nodes=new List<byte[]>{Alias(0,789,"Aliases"),Alias(0,456,"Objects"),alias,obj};
    if(duplicateObject)nodes.Add(obj);
    var qd=Obj(nodes.ToArray());using var m=new MemoryStream();using var w=new BinaryWriter(m);w.Write((ushort)0);w.Write((uint)qd.Length);w.Write(qd);w.Write(new byte[3]);return m.ToArray();
}
IReadOnlyList<MovieStoredObjectTarget> Items(byte[] trailer)=>MovieAliasEvidenceReader.ReadTrailer(trailer,rid,rev,100,[new("movie.dat",0,trailer.Length+100)],includeStoredObjects:true).StoredObjectTargets;
var storedFallback=Items(ItemTrailer([String(0x0A65ACB4,"")])).Single();
Check(storedFallback is {Kind:MovieStoredObjectTargetKind.Fallback,ObjectGuid:0x123456789ABCDEF0,StoredObjectLabel:"Stored fixture item",CatalogId:1598,AliasKey:0xEEFFEEDD00000001,Context.Identifier:0},"exact fallback item target with independent stored object label");
Check(Items(ItemTrailer([String(0x0A65ACB4,"")],fallback:false,direct:true)).Single().Kind==MovieStoredObjectTargetKind.Direct,"explicit direct target remains separate");
Check(Items(ItemTrailer([Number(0x0A65ACB4,0)],direct:true)).Select(i=>i.Kind).ToHashSet().SetEquals(new[]{MovieStoredObjectTargetKind.Direct,MovieStoredObjectTargetKind.Fallback}),"direct and fallback stored assertions coexist without runtime selection");
Check(Items(ItemTrailer([],direct:true)).Count==0,"absent context does not become local zero");
Check(Items(ItemTrailer([String(0x0A65ACB4,"RemoteScene")])).Count==0,"foreign context does not resolve same GUID");
Check(Items(ItemTrailer([String(0x0A65ACB4,""),Number(0x0A65ACB4,0)])).Count==0,"duplicate context rejects even equal values");
Check(Items(ItemTrailer([String(0x0A65ACB4,"")],duplicateObject:true)).Count==0,"duplicate object GUID rejects source identity");
Check(Items(ItemTrailer([String(0x0A65ACB4,"")],duplicateCatalog:true)).Count==0,"duplicate catalog attributes reject source identity");
Check(Items(ItemTrailer([String(0x0A65ACB4,"")],foreignGuid:true)).Count==0,"matching low32 GUID never resolves foreign upper bits");
Check(Items(ItemTrailer([String(0x0A65ACB4,"")],addition:true)).Single().CatalogId==1598,"unfamiliar additive props and fields preserve exact stored item relation");
MovieShotCurve Curve(params MovieCurveKey[] keys)=>new(1,ReadOnlyMemory<byte>.Empty,"Rot X",keys);
var linear=MovieShotCurveSampler.Create(Curve(new MovieCurveKey(0,0,0,0,1,2),new(3,6,-1,-2,0,0)))!;
Check(linear.Sample(-1)==0&&linear.Sample(4)==6&&Math.Abs(linear.Sample(1.25)-2.5)<1e-12,"monotone known linear raw-time and endpoint clamps");
var nonlinear=MovieShotCurveSampler.Create(Curve(new MovieCurveKey(0,0,0,0,0,4),new(8,8,-8,-4,0,0)));
Check(nonlinear is not null&&Math.Abs(nonlinear.Sample(1)-4)<1e-12,"nonlinear time inversion with independently known cubic parameter 0.5");
Check(MovieShotCurveSampler.Create(Curve(new MovieCurveKey(9,42,0,0,0,0)))!.Sample(100)==42,"constant sample");
Check(MovieShotCurveSampler.Create(Curve()) is null&&MovieShotCurveSampler.Create(Curve(new MovieCurveKey(0,0,0,0,0,0)) with{PresentRaw=0}) is null,"empty and absent curves unavailable");
Check(MovieShotCurveSampler.Create(Curve(new MovieCurveKey(0,0,0,0,2,0),new(1,2,-1,0,0,0))) is null,"nonmonotone controls remain unsupported");
Check(MovieShotCurveSampler.Create(Curve(new MovieCurveKey(1,0,0,0,0,0),new(1,2,0,0,0,0))) is null,"duplicate time unavailable");
Check(MovieShotCurveSampler.Create(Curve(new MovieCurveKey(1,0,0,0,0,0),new(0,2,0,0,0,0))) is null,"descending time unavailable");
Check(MovieShotCurveSampler.Create(Curve(new MovieCurveKey(1,float.NaN,0,0,0,0))) is null&&MovieShotCurveSampler.Create(Curve(Enumerable.Repeat(new MovieCurveKey(0,0,0,0,0,0),MovieShotCurveSampler.MaximumKeys+1).ToArray())) is null,"nonfinite required value and key cap rejected");
try{MovieShotCurveSampler.Create(Curve(new MovieCurveKey(0,0,0,0,0,0)),new CancellationToken(true));throw new Exception("cancel ignored");}catch(OperationCanceledException){Check(true,"cancelled qualification");}
try{linear.Sample(1,new CancellationToken(true));throw new Exception("cancel ignored");}catch(OperationCanceledException){Check(true,"cancelled sample");}
MovieAddressChecks.Synthetic(action,Check);
MovieAddressChecks.SyntheticCamera(shotAction,Check);
MovieAddressChecks.SyntheticConditions(reader.Decode(4288,conditionFixture,0).Actions.Single(),Check);
Console.WriteLine($"Synthetic gates {passed}");
if(args.Length==0)return;
if(args is ["--pinned-cameras",var cameraDirectory])
{
    MovieAddressChecks.PinnedCameras(cameraDirectory);
    return;
}
if(args is ["--pinned-addresses",var addressDirectory])
{
    MovieAddressChecks.Pinned(addressDirectory);
    return;
}
using var census=JsonDocument.Parse(File.ReadAllText(Path.Combine(args[0],"archive.json")));
var indexPath=census.RootElement.GetProperty("IndexPath").GetString()!;
using(var input=File.OpenRead(indexPath))
 if(Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant()!=IndexSha)throw new InvalidDataException("Exact index mismatch");
var volumes=census.RootElement.GetProperty("Volumes").EnumerateArray().ToDictionary(v=>v.GetProperty("Package").GetInt32(),v=>v.Clone());
var rows=File.ReadLines(Path.Combine(args[0],"resources.csv")).Skip(1).Select(s=>s.Split(',')).Where(r=>r[8]=="Valid").ToArray();
var targets=rows.Select(r=>new MovieArchiveTarget(IndexSha,long.Parse(r[0]),uint.Parse(r[1]),uint.Parse(r[3]))).ToArray();
foreach(var ordinal in new[]{9187,9190})
{
 var row=rows.Single(r=>int.Parse(r[0])==ordinal);var v=volumes[int.Parse(row[4])];
 var path=v.GetProperty("FilePath").GetString()!;
 if(Path.GetDirectoryName(path)!=Path.GetDirectoryName(indexPath)||Path.GetFileName(path)!=v.GetProperty("RelativeName").GetString())throw new InvalidDataException("Unexpected volume");
 using var stream=File.OpenRead(path);if(stream.Length!=v.GetProperty("Stamp").GetProperty("Length").GetInt64())throw new InvalidDataException("Volume length mismatch");
 var offset=long.Parse(row[5]);var length=int.Parse(row[6]);
 if(offset<0||length<0||length>MovieTimelineReader.MaximumInputBytes||offset>stream.Length-length)throw new InvalidDataException("Invalid resource extent");
 stream.Position=offset;var bytes=new byte[length];stream.ReadExactly(bytes);
 var result=reader.Decode(uint.Parse(row[1]),bytes,282);
 Check(result.ListEnd==1268&&result.ListOffset==330&&result.Actions.Count==3,$"actual movie {ordinal} contiguous end");
 var links=result.Actions.Where(a=>a.AnimationReference is not null).Select(a=>MovieTimelineReader.ResolveAnimation(a.AnimationReference!.Value,IndexSha,targets)).ToArray();
 Check(links.Length==2&&links.All(l=>l.Status==MovieReferenceStatus.Unique)&&links.Select(l=>l.Candidates.Single().Ordinal).SequenceEqual(new long[]{9161,9188}),$"actual movie {ordinal} typed links");
 Check(result.Actions[2].StoredDuration is null&&result.Actions[2].StoredEnd==-1,$"actual movie {ordinal} sentinel kept");
 Console.WriteLine(JsonSerializer.Serialize(new {ordinal,result.ListOffset,result.ListEnd,result.ListSha256,actions=result.Actions.Select(a=>new {a.ClassId,a.NativeClass,a.StoredStart,a.StoredEnd,a.StoredDuration,reference=a.AnimationReference}),targets=links.Select(l=>l.Candidates.Single().Ordinal)}));
}

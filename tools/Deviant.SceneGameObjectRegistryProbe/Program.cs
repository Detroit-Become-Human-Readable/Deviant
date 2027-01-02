using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Containers;
using Deviant.Formats.Narrative;
using Deviant.Formats.Scenes;

if(args.Length>=3&&args[0]=="--find-catalog-declarations"){await MenuDeclarationSearch.RunAsync(args[1],args[2..],true);return;}
if(args.Length>=3&&args[0]=="--find-declarations"){await MenuDeclarationSearch.RunAsync(args[1],args[2..]);return;}if(args.Length==2&&args[1]=="--cross-group"){await CrossGroupActualChecks.RunAsync(args[0]);return;}
if(args.Length==3&&args[0]=="--script-templates"){await SceneScriptTemplateChecks.RunActualAsync(args[1],long.Parse(args[2],System.Globalization.CultureInfo.InvariantCulture));return;}
int passed=0;
SceneScriptTemplateChecks.RunFixtures();
void Check(bool test,string name){if(!test)throw new InvalidOperationException(name);Console.WriteLine("PASS "+name);passed++;}
void Reject(Action a,string name){try{a();}catch(InvalidDataException){Check(true,name);return;}throw new InvalidOperationException(name);}
byte[] Number(uint hash,ulong value,int width=8)
{
    using var m=new MemoryStream(); using var w=new BinaryWriter(m);
    w.Write(width switch{1=>(byte)0x81,2=>(byte)0x91,4=>(byte)0xA1,8=>(byte)0xB1,_=>throw new ArgumentOutOfRangeException(nameof(width))});
    w.Write(hash);if(width==8)w.Write(value);else if(width==4)w.Write((uint)value);else if(width==2)w.Write((ushort)value);else w.Write((byte)value);return m.ToArray();
}
byte[] String(uint hash,string text){using var m=new MemoryStream();using var w=new BinaryWriter(m);var bytes=Encoding.UTF8.GetBytes(text);w.Write((byte)0x83);w.Write(hash);w.Write((uint)bytes.Length);w.Write(bytes);return m.ToArray();}
byte[] Object(params byte[][] nodes)=>Aggregate(0x88,0,nodes);
byte[] Array(uint hash,params byte[][] nodes)=>Aggregate(0x89,hash,nodes);
byte[] Aggregate(byte tag,uint key,byte[][] nodes)
{
    using var m=new MemoryStream();using var w=new BinaryWriter(m);w.Write(tag);w.Write(key);w.Write((ushort)nodes.Length);
    int offset=7+3*nodes.Length;
    foreach(var child in nodes){w.Write((byte)(offset>>16));w.Write((byte)(offset>>8));w.Write((byte)offset);offset+=child.Length;}
    foreach(var child in nodes)w.Write(child);return m.ToArray();
}
byte[] Entity(ulong guid,byte[] component,bool extra=false)
{
    var fields=new List<byte[]>{Number(0x0C5D8374,0),Number(0x0004EBF4,guid),String(0x005278BC,"Object"),Array(0x076023F3,component)};
    if(extra)fields.Add(String(0xCAFEBABE,"harmless optional"));
    return Object(fields.ToArray());
}
byte[] Catalog(uint id=42,bool duplicate=false,ulong component=0x0B941A38,uint nativeType=3)
{
    var fields=new List<byte[]>{Number(0x0069ED58,0x106C5),Number(0x04F8E898,0x098A8317),Number(0x0005C065,nativeType,1),Number(0x000004F4,id,4)};
    if(duplicate)fields.Add(Number(0x000004F4,id+1,4));
    return Object(Number(0x04F8E898,component),Array(0x08FD4173,Object(fields.ToArray())));
}
byte[] Child(ulong root,string context="",byte[]? authored=null)
{
    var name=Object(Number(0x0069ED58,0x048DDB57),Number(0x04F8E898,0x54835),String(0x005C83B5,"Some_Stored_Path"));
    var mesh=Object(Number(0x0069ED58,0x050DC364),Number(0x04F8E898,0x53C98),Number(0x090BADA4,root),String(0x0A65ACB4,context));
    var path=Object(Number(0x0069ED58,0x0B859988),Number(0x04F8E898,0x080E6D0D),Array(0x08FD4173,authored is null?[name,mesh]:[name,mesh,authored]));
    return Object(Number(0x04F8E898,0x0FCB7055),Array(0x06CCD6A3,path));
}
byte[] Group(params byte[][] entities)
{
    var qd=Object(String(0x54835,"Group"),String(0x4EBF4,"00000000-0000-0000-0000-000000000001"),Array(0x09AB83D4),Array(0x0590BAE3,entities));
    using var m=new MemoryStream();using var w=new BinaryWriter(m);w.Write("QZIP\0NOCHK___"u8);w.Write(1u);w.Write((uint)qd.Length+6);w.Write((ushort)0);w.Write((uint)qd.Length);w.Write(qd);return m.ToArray();
}
byte[] Collection(params (uint Type,uint Id)[] pairs)
{
    using var m=new MemoryStream();using var w=new BinaryWriter(m);w.Write("QZIP\0GOGCCHK_"u8);w.Write(0u);w.Write(4u+(uint)pairs.Length*8);w.Write((uint)pairs.Length);
    foreach(var pair in pairs){w.Write(pair.Type);w.Write(pair.Id);}return m.ToArray();
}
var rid=new ResourceIdentity("fixture",1);var rev=new SourceRevision("fixture","stamp");var rootGuid=0x674236051278EB15UL;var childGuid=0x3083530B5E2BA5C6UL;
GameObjectRegistryGroup Parse(byte[] bytes)=>GameObjectRegistryReader.ReadGroup(bytes,rid,rev,123,new("game.dat",0,bytes.Length));
var fixture=Parse(Group(Entity(rootGuid,Catalog(),true),Entity(childGuid,Child(rootGuid))));
Check(fixture.Objects.Count==2 && fixture.Objects[0].Guid==rootGuid && fixture.Objects[0].Catalog?.CatalogId==42,"exact full-width object and typed GC_MESH Catalog");
Check(fixture.Objects[1].ChildPath is {MeshGuid:var g,Context.Identifier:0,StoredPath:"Some_Stored_Path"}&&g==rootGuid,"exact child path and explicit Mesh object context");
byte[] PathEntry(ulong key,uint type,uint id,int idWidth=4,uint typeHash=0x0005C065,uint idHash=0x000004F4,bool extra=false)
    =>Object(extra?[Number(0x4EBF4,key),Number(typeHash,type,2),Number(idHash,id,idWidth),String(0xCAFEBABE,"extra")]:
        [Number(0x4EBF4,key),Number(typeHash,type,2),Number(idHash,id,idWidth)]);
byte[] PathAttr(params byte[][] entries)=>Object(Number(0x0069ED58,0x0B3770A9,4),Number(0x04F8E898,0x568A8,4),Array(0x489889,entries));
GameObjectRegistryObject PathObject(byte[] attr,string context="")=>Parse(Group(Entity(rootGuid,Catalog()),Entity(childGuid,Child(rootGuid,context,attr)))).Objects[1];
var authored=PathObject(PathAttr(PathEntry(1,2064,12095,2,extra:true),PathEntry(2,2207,34332),PathEntry(3,2207,34333)));
Check(authored.AuthoredPathStatus==GameObjectAuthoredPathStatus.Qualified&&authored.AuthoredPath is {MeshGuid:var pathMesh,Entries.Count:3}&&pathMesh==rootGuid&&
    authored.AuthoredPath.Entries.Select(e=>(e.Type,e.Id)).SequenceEqual(new (uint,uint)[]{(2064,12095),(2207,34332),(2207,34333)})&&
    authored.AuthoredPath.Entries[0].IdExtent.Length==2&&authored.AuthoredPath.Entries[1].IdExtent.Length==4,"uppercase authored path fields preserve order, width, GUID and harmless additions");
Check(fixture.Objects[1].AuthoredPathStatus==GameObjectAuthoredPathStatus.Absent,"optional absent path leaves legacy declaration intact");
Check(PathObject(PathAttr()).AuthoredPathStatus==GameObjectAuthoredPathStatus.Malformed,"empty path refused");
Check(PathObject(PathAttr(PathEntry(1,2064,12095,2,typeHash:0x0007C065))).AuthoredPathStatus==GameObjectAuthoredPathStatus.Malformed,"lowercase dataholder Type not substituted");
Check(PathObject(PathAttr(PathEntry(1,2064,12095,2,idHash:0x000006F4))).AuthoredPathStatus==GameObjectAuthoredPathStatus.Malformed,"lowercase dataholder Id not substituted");
Check(PathObject(PathAttr(PathEntry(1,2064,12095,2),PathEntry(1,2207,34332))).AuthoredPathStatus==GameObjectAuthoredPathStatus.Ambiguous,"duplicate authored entry GUID refused");
Check(PathObject(PathAttr(PathEntry(1,2064,65535,2))).AuthoredPathStatus==GameObjectAuthoredPathStatus.Malformed,"signed negative compact ID refused");
Check(PathObject(PathAttr(PathEntry(1,2064,0))).AuthoredPathStatus==GameObjectAuthoredPathStatus.Malformed,"zero typed ID refused");
Check(PathObject(PathAttr(PathEntry(1,2064,12095,2)),"foreign").AuthoredPathStatus==GameObjectAuthoredPathStatus.Malformed,"foreign Mesh context refused");
Check(PathObject(PathAttr(Enumerable.Range(1,65).Select(i=>PathEntry((ulong)i,2207,(uint)i)).ToArray())).AuthoredPathStatus==GameObjectAuthoredPathStatus.Malformed,"authored path cap enforced");
var projectionGroup=Parse(Group(Entity(rootGuid,Catalog()),Entity(childGuid,Child(rootGuid,"",
    PathAttr(PathEntry(1,2064,12095,2),PathEntry(2,2207,34332),PathEntry(3,2207,34333))))));
var scene=new ResourceIdentity("fixture",20);var firstBody=new ResourceIdentity("fixture",21);var terminalBody=new ResourceIdentity("fixture",22);
var physical=new SourceExtent("game.dat",100,100,new string('a',64));
var rootReceipt=new GameObjectSceneRoot(42,new("fixture",19),scene,physical,physical,new string('b',64));
var first=new ResourceIdentity("fixture",20,"dc-object/2/2207/34333");
var second=new ResourceIdentity("fixture",21,"dc-object/4/2207/34332");
var firstLocal=Matrix4x4.CreateTranslation(2,3,4);var secondLocal=Matrix4x4.CreateRotationY(0.5f)*Matrix4x4.CreateTranslation(5,0,0);
var firstReceipt=new SceneCatalogOccurrence(scene,rev,101,new("fixture",23),firstBody,new("fixture",20,"dc-object/0/2002/8"),
    [first],firstLocal,new(scene,0,196),new(scene,196,8),physical){ContainerWorld=firstLocal};
var secondReceipt=new SceneCatalogOccurrence(scene,rev,102,new("fixture",24),terminalBody,new("fixture",21,"dc-object/2/2002/9"),
    [first,second],secondLocal*firstLocal,new(firstBody,0,196),new(firstBody,196,8),physical){ContainerWorld=secondLocal};
var settled=new SettledSceneCatalogEvidence(scene,rev,[firstReceipt,secondReceipt],false,0,false);
void WriteU32(byte[] bytes,int offset,uint value)=>BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset),value);
void WriteTag(byte[] bytes,int offset,string tag)=>Encoding.ASCII.GetBytes(tag).CopyTo(bytes,offset);
var terminalBytes=new byte[94];WriteU32(terminalBytes,0,4);WriteTag(terminalBytes,4,"COM_CONT");WriteU32(terminalBytes,12,6);
WriteTag(terminalBytes,20,"LOADCONT");WriteU32(terminalBytes,28,2);WriteTag(terminalBytes,32,"ENTITY  ");WriteU32(terminalBytes,40,7);
WriteU32(terminalBytes,44,2002);WriteU32(terminalBytes,48,99);WriteTag(terminalBytes,81,"TRANSFOR");WriteU32(terminalBytes,89,2);
var terminalLocal=Matrix4x4.CreateTranslation(0,0,75);var nodeBytes=new byte[196];
WriteU32(nodeBytes,0,1);WriteTag(nodeBytes,4,"NODE    ");WriteU32(nodeBytes,12,5);
var nodeWords=SceneTransformMath.ToSource(terminalLocal).Elements;
for(int j=0;j<16;j++)
{
    BinaryPrimitives.WriteSingleLittleEndian(nodeBytes.AsSpan(32+j*4),nodeWords[15-j]);
    BinaryPrimitives.WriteSingleLittleEndian(nodeBytes.AsSpan(96+j*4),nodeWords[15-j]);
}
NativeObjectFrame Frame(int index,uint type,uint id,byte[] bytes,uint classes)=>new(new("fixture",22,$"dc-object/{index}/{type}/{id}"),index,type,id,
    new(terminalBody,index*8,8),new(terminalBody,100+index*300,13),new(terminalBody,113+index*300,bytes.Length),[],bytes,0,0,0,classes);
var terminalFrame=Frame(1,2064,12095,terminalBytes,4);var nodeFrame=Frame(0,2002,99,nodeBytes,1);
var terminalDirectory=new NativeObjectDirectoryDocument(terminalBody,rev,new(terminalBody,0,16),new(terminalBody,100,600),[],default,
    [nodeFrame,terminalFrame],null,default);
var nodeRecord=new NodeRecordReader().Read(nodeFrame,rev,[physical]).Value!;
var terminalGraph=new SceneHierarchyBuilder().Build(terminalDirectory,[nodeRecord]);
SceneAuthoredPathResult ProjectFixture(SettledSceneCatalogEvidence? e=null,NativeObjectDirectoryDocument? d=null,SceneHierarchy? h=null,
    GameObjectRegistryGroup? g=null,GameObjectSceneRoot? r=null)=>SceneAuthoredPathProjection.Project(g??projectionGroup,childGuid,r??rootReceipt,e??settled,d??terminalDirectory,h??terminalGraph,[physical]);
Check(ProjectFixture() is { Status:SceneAuthoredPathStatus.QualifiedObservedPath,Receipt:{ } qualified }&&
    qualified.StoredWorld==terminalLocal*secondLocal*firstLocal&&!qualified.ObservedScopeComplete&&qualified.Node==nodeFrame.Identity&&
    qualified.Root==rootReceipt&&qualified.CatalogOccurrences.SequenceEqual(settled.Candidates)&&qualified.AuthoredEntries.Count==3&&qualified.TerminalNodeReferenceExtent.Length==8,
    "pointer-free stored path composes noncommuting exact nested transforms, never claims complete branch");
Check(ProjectFixture(e:settled with{Candidates=[firstReceipt]}).Status==SceneAuthoredPathStatus.Missing,"missing intermediate authored instance never guesses");
Check(ProjectFixture(e:settled with{Candidates=[firstReceipt,secondReceipt,secondReceipt]}).Status==SceneAuthoredPathStatus.Ambiguous,"duplicate typed instance never selects first");
Check(ProjectFixture(d:terminalDirectory with{Objects=[nodeFrame]}).Status==SceneAuthoredPathStatus.Missing,"missing terminal refused");
Check(ProjectFixture(d:terminalDirectory with{Objects=[nodeFrame,terminalFrame,terminalFrame]}).Status==SceneAuthoredPathStatus.Ambiguous,"duplicate endpoint refused");
Check(ProjectFixture(d:terminalDirectory with{Objects=[nodeFrame,nodeFrame,terminalFrame]}).Status==SceneAuthoredPathStatus.Ambiguous,"duplicate local NODE refused");
Check(ProjectFixture(e:settled with{Candidates=[firstReceipt,secondReceipt with{ContainerWorld=Matrix4x4.CreateTranslation(float.NaN,0,0)}]}).Status==SceneAuthoredPathStatus.Malformed,
    "nonfinite authored composition refused");
Check(ProjectFixture(r:rootReceipt with{Scene=terminalBody}).Status==SceneAuthoredPathStatus.Foreign,"unrelated scene root refused");
Check(ProjectFixture(g:projectionGroup with{Revision=new("fixture","stale")}).Status==SceneAuthoredPathStatus.Foreign,"stale revision refused");
Check(ProjectFixture(g:projectionGroup with{Objects=[..projectionGroup.Objects,projectionGroup.Objects[1]]}).Status==SceneAuthoredPathStatus.Ambiguous,"duplicate full child GUID refused");
var compactTerminal=new SceneAuthoredTerminalEvidence(terminalBody,rev,[first,second],terminalFrame.Identity,12095,nodeFrame.Identity,
    terminalLocal,nodeFrame.PayloadExtent,new(terminalBody,terminalFrame.PayloadExtent.Offset+44,8),[physical]);
var captured=settled with {AuthoredTerminals=[compactTerminal]};
var preparedCodec=typeof(PreparedSceneCodec).Assembly.GetType("Deviant.Browser.ScenePreparedCatalogEvidence")!;
var packedMethod=preparedCodec.GetMethod("Pack",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!;
var restoreMethod=preparedCodec.GetMethod("Restore",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!;
System.Text.Json.JsonElement? PackWitness(SettledSceneCatalogEvidence? e,IReadOnlyList<SourceExtent>? sources=null)=>
    (System.Text.Json.JsonElement?)packedMethod.Invoke(null,[e,rev,sources??[physical],CancellationToken.None]);
var witnessBudget=new AssetMemoryBudget(8*1024*1024);
var witnessOwners=new List<IDisposable>();
SettledSceneCatalogEvidence? RestoreWitness(System.Text.Json.JsonElement? e,ResourceIdentity? owner=null,
    IReadOnlyList<SourceExtent>? sources=null,AssetMemoryBudget? b=null,CancellationToken token=default)=>
    (SettledSceneCatalogEvidence?)restoreMethod.Invoke(null,[e,owner??scene,rev,sources??[physical],null,b??witnessBudget,witnessOwners,token]);
var witness=PackWitness(captured with{TargetedOnly=true,ManifestPartial=true});
var restored=RestoreWitness(witness);
Check(restored is {TargetedOnly:true,ManifestPartial:true,ScopeComplete:false}&&restored.Candidates.Count==2&&
    restored.AuthoredTerminals.Count==1&&restored.AuthoredTerminals[0].ContainerWorld==compactTerminal.ContainerWorld&&witnessBudget.UsedBytes>0,
    "prepared witness roundtrip retains exact typed evidence, partial flags and budget");
foreach(var held in witnessOwners)held.Dispose();witnessOwners.Clear();
Check(witnessBudget.UsedBytes==0,"prepared witness ownership release");
Check(RestoreWitness(null)==null&&RestoreWitness(witness,firstBody)==null&&RestoreWitness(witness,sources:[])==null,
    "legacy missing, foreign and unverified source witness unknown");
Check(PackWitness(captured with{Candidates=[firstReceipt,firstReceipt,secondReceipt]})==null&&
    PackWitness(captured with{Candidates=[firstReceipt,secondReceipt with{World=Matrix4x4.CreateTranslation(float.NaN,0,0)}]})==null&&
    PackWitness(captured with{AuthoredTerminals=[compactTerminal with{PhysicalExtents=[]}]})==null,
    "duplicate catalog, nonfinite transform and missing terminal extent refused");
var smallWitnessBudget=new AssetMemoryBudget(1);
Check(RestoreWitness(witness,b:smallWitnessBudget)==null&&smallWitnessBudget.UsedBytes==0&&witnessOwners.Count==0,
    "optional overbudget witness omitted, no retained leases");
using(var invalidJson=System.Text.Json.JsonDocument.Parse("{\"Candidates\":{},\"AuthoredTerminals\":[]}"))
    Check(RestoreWitness(invalidJson.RootElement)==null,"malformed optional witness ignored");
using(var overlongJson=System.Text.Json.JsonDocument.Parse("{\"Candidates\":[],\"AuthoredTerminals\":[],\"FutureOptional\":\""+new string('x',600*1024)+"\"}"))
    Check(RestoreWitness(overlongJson.RootElement)==null&&witnessBudget.UsedBytes==0,"oversized optional JSON bounded before typed materialization");
var repeatedTerminal=RestoreWitness(PackWitness(captured with{AuthoredTerminals=[compactTerminal,compactTerminal]}));
Check(repeatedTerminal?.AuthoredTerminals.Count==2,"duplicate terminals retain ambiguity rather than deduplicate");
foreach(var held in witnessOwners)held.Dispose();witnessOwners.Clear();
Check(witnessBudget.UsedBytes==0,"bounded prepared witness ambiguity ownership releases");
using(var cancelWitness=new CancellationTokenSource())
{
    cancelWitness.Cancel();
    try{RestoreWitness(witness,token:cancelWitness.Token);throw new Exception("cancellation not observed");}
    catch(System.Reflection.TargetInvocationException e) when(e.InnerException is OperationCanceledException)
    {Check(witnessBudget.UsedBytes==0&&witnessOwners.Count==0,"prepared witness cancellation releases ownership");}
}
SceneAuthoredPathResult ProjectCaptured(SettledSceneCatalogEvidence e)=>SceneAuthoredPathProjection.Project(projectionGroup,childGuid,rootReceipt,e);
Check(ProjectCaptured(captured) is {Status:SceneAuthoredPathStatus.QualifiedObservedPath,Receipt:{ } capturedReceipt}&&
    capturedReceipt.StoredWorld==terminalLocal*secondLocal*firstLocal&&capturedReceipt.Terminal==terminalFrame.Identity,
    "settled pointer-free terminal matches exact direct projection without directory");
Check(ProjectCaptured(captured with {AuthoredTerminals=[]}).Status==SceneAuthoredPathStatus.Unavailable,"missing compact terminal is unknown, no reread");
Check(ProjectCaptured(captured with {AuthoredTerminalsCapped=true}).Status==SceneAuthoredPathStatus.Unavailable,"capped terminal capture remains unknown");
Check(ProjectCaptured(captured with {Capped=true}).Status==SceneAuthoredPathStatus.Unavailable,"capped catalog capture remains unknown");
Check(ProjectCaptured(captured with {AuthoredTerminals=[compactTerminal,compactTerminal]}).Status==SceneAuthoredPathStatus.Ambiguous,"duplicate compact terminal remains ambiguous");
Check(ProjectCaptured(captured with {AuthoredTerminals=[compactTerminal with {InstancePath=[first]}]}).Status==SceneAuthoredPathStatus.Unavailable,"wrong nested instance path remains unknown");
Check(ProjectCaptured(captured with {AuthoredTerminals=[compactTerminal with {Revision=new("fixture","foreign")}]}).Status==SceneAuthoredPathStatus.Malformed,"stale terminal receipt refused");
Check(ProjectCaptured(captured with {AuthoredTerminals=[compactTerminal with {NodeReferenceExtent=new(terminalBody,0,4)}]}).Status==SceneAuthoredPathStatus.Malformed,"bad typed NODE reference width refused");
Check(ProjectCaptured(captured with {AuthoredTerminals=[compactTerminal with {ContainerWorld=Matrix4x4.CreateTranslation(float.PositiveInfinity,0,0)}]}).Status==SceneAuthoredPathStatus.Malformed,"nonfinite terminal receipt refused");
var censusRoot=projectionGroup.Objects[0];var censusChild=projectionGroup.Objects[1];
MovieAliasEntry CensusAlias(ulong target,ulong aliasKey=1,ulong context=0)=>
    new(aliasKey,"alias "+aliasKey,1){NestedKey=new(MovieAliasNestedKeyStatus.Unique,target,1)
        {Context=new(MovieAliasTargetContextStatus.Numeric,context,ValueOffset:1)}};
SceneScriptGameObjectLink CensusLink(GameObjectRegistryGroup g,GameObjectRegistryObject child,ulong aliasKey=1,ulong context=0)=>
    new(new("fixture",30+(long)aliasKey),rev,new string('a',64),0,new string('b',64),CensusAlias(child.Guid,aliasKey,context),
        GameObjectRegistryStatus.Unique,child,g,null,censusRoot,rootReceipt);
var linkA=CensusLink(projectionGroup,censusChild);var repeatedAlias=CensusLink(projectionGroup,censusChild,2);
SceneStoredTargetCensus Census(IReadOnlyList<SceneScriptGameObjectLink> links,SettledSceneCatalogEvidence? e=null,int targets=4096,int refs=20000)=>
    SceneStoredTargetCensusReader.Analyze(links,scene,rev,e,[physical],targets,refs);
var repeated=Census([linkA,repeatedAlias],captured);
Check(repeated is {ReferenceCount:2,DistinctDeclarations:1,AuthoredTargets:1,VerifiedTargets:1,Partial:false},
    "bulk retained census counts multiple aliases separately, exact declaration once");
var foreignContext=CensusLink(projectionGroup,censusChild,3,1);
Check(Census([linkA,repeatedAlias,foreignContext],captured) is {ReferenceCount:3,DistinctDeclarations:1,VerifiedTargets:1,UnqualifiedReferences:1},
    "bulk census excludes foreign alias context without hiding unknown references");
var noResident=Census([linkA,repeatedAlias]);
Check(noResident is {AuthoredTargets:1,VerifiedTargets:null}&&noResident.DisplayText.Contains("verification unavailable")&&!noResident.DisplayText.Contains("0 verified"),
    "missing resident remains unknown, not false zero");
Check(Census([linkA],captured with{Revision=new("fixture","stale")}).VerifiedTargets is null,"stale settled evidence remains unknown");
Check(Census([linkA],captured with{AuthoredTerminalsCapped=true}).VerifiedTargets is null,"capped settled evidence remains unknown");
var rootLink=CensusLink(projectionGroup,censusRoot,4);
Check(Census([linkA,rootLink],captured) is {DistinctDeclarations:2,AuthoredTargets:1,NoAuthoredPath:1,VerifiedTargets:1},
    "distinct full root/child declarations are not conflated");
var targetCap=Census([linkA,rootLink],captured,targets:1);
Check(targetCap is {Partial:true,CheckedReferences:1,ReferenceCount:2,DistinctDeclarations:1}&&targetCap.DisplayText.Contains("partial check"),
    "distinct target cap explicitly leaves remaining references partial");
Check(Census([linkA,repeatedAlias],captured,refs:1) is {Partial:true,ReferenceCount:2,CheckedReferences:1},"reference cap explicit");
var conflictGroup=projectionGroup with{Source=projectionGroup.Source with{PayloadSha256=new string('c',64)}};
Check(Census([linkA,CensusLink(conflictGroup,censusChild,2)],captured) is {Ambiguous:1,AuthoredTargets:0,VerifiedTargets:0},
    "conflicting exact identity never chooses first authored path");
var malformedChild=censusChild with{AuthoredPathStatus=GameObjectAuthoredPathStatus.Malformed,AuthoredPath=null};
var malformedGroup=projectionGroup with{Objects=[censusRoot,malformedChild]};
Check(Census([CensusLink(malformedGroup,malformedChild)],captured) is {Malformed:1,AuthoredTargets:0,VerifiedTargets:0},"malformed declaration classified separately");
var unsupportedChild=censusChild with{AuthoredPath=censusChild.AuthoredPath! with{Entries=[censusChild.AuthoredPath!.Entries[0] with{Type=999},..censusChild.AuthoredPath.Entries.Skip(1)]}};
var unsupportedGroup=projectionGroup with{Objects=[censusRoot,unsupportedChild]};
Check(Census([CensusLink(unsupportedGroup,unsupportedChild)],captured) is {AuthoredTargets:1,UnsupportedTargets:1,VerifiedTargets:0},"unsupported exact authored type stays unverified");
try{SceneStoredTargetCensusReader.Analyze([linkA],scene,rev,captured,[physical],token:new CancellationToken(true));throw new InvalidOperationException("census cancellation ignored");}
catch(OperationCanceledException){Check(true,"pre-cancelled bulk census publishes no result");}
var manifest=SceneAuthoredCaptureManifest.Create([linkA,repeatedAlias,foreignContext,rootLink],scene,rev)!;
Check(manifest is {PrefixCount:2,TerminalCount:1,Partial:false}&&manifest.IncludesPrefix([first])&&
    manifest.IncludesPrefix([first,second])&&manifest.IncludesTerminal([first,second],2064,12095),
    "retained exact aliases deduplicate one typed capture manifest, shared prefixes");
Check(!manifest.IncludesPrefix([new("fixture",20,"dc-object/2/2009/34333")])&&
    !manifest.IncludesPrefix([new("fixture",20,"dc-object/2/2207/34334")])&&
    !manifest.IncludesTerminal([first],2064,12095)&&!manifest.IncludesTerminal([first,second],2009,12095),
    "capture manifest checks exact typed full prefix and terminal");
var duplicateFirst=first with{MemberPath="dc-object/99/2207/34333"};
Check(manifest.IncludesPrefix([duplicateFirst])&&manifest.IncludesTerminal([duplicateFirst,second],2064,12095),
    "manifest filter preserves duplicate typed occurrences rather than selecting one");
Check(!manifest.MatchesSource(scene,rev with{PhysicalSourceStamp="stale"})&&
    !manifest.MatchesSource(new("fixture",21),rev)&&!manifest.IncludesPrefix([first with{IndexContentId="foreign"}]),
    "manifest exact scene/source scope");
Check(SceneAuthoredCaptureManifest.Create([foreignContext],scene,rev) is null&&
    SceneAuthoredCaptureManifest.Create([linkA],new("fixture",21),rev) is null&&
    SceneAuthoredCaptureManifest.Create([linkA],scene,rev with{PhysicalSourceStamp="stale"}) is null,
    "no current qualified declaration yields no targeted preference");
Check(SceneAuthoredCaptureManifest.Create([linkA],scene,rev,maximumPrefixes:1) is null,"manifest cannot retain incomplete ancestor chain");
var extraChild=censusChild with{Guid=0x123456789abcdef0,AuthoredPath=censusChild.AuthoredPath! with{
    Entries=[censusChild.AuthoredPath!.Entries[0] with{Id=12096},..censusChild.AuthoredPath.Entries.Skip(1)]}};
var extraGroup=projectionGroup with{Objects=[censusRoot,censusChild,extraChild]};
var limitedManifest=SceneAuthoredCaptureManifest.Create([CensusLink(extraGroup,censusChild),CensusLink(extraGroup,extraChild,2)],scene,rev,maximumTerminals:1)!;
Check(limitedManifest is {PrefixCount:2,TerminalCount:1,Partial:true}&&limitedManifest.IncludesTerminal([first,second],2064,12095)&&
    !limitedManifest.IncludesTerminal([first,second],2064,12096),"bounded manifest explicitly omits excess exact target without guessing");
try{SceneAuthoredCaptureManifest.Create([linkA],scene,rev,new CancellationToken(true));throw new InvalidOperationException("manifest cancel ignored");}
catch(OperationCanceledException){Check(true,"manifest precancellation publishes no preference");}
Check(Census([linkA],captured with{TargetedOnly=true,ManifestPartial=true}).ManifestPartial,"bulk target census reports partial capture separately");
var actor=Parse(Group(Entity(rootGuid,Catalog(component:0x02DCBF62),true))).Objects.Single();
Check(actor.CharacterCatalog?.CatalogId==42&&actor.Catalog is null,"native GC_CHARACTER exact typed catalog distinct from scene GC_MESH");
Check(Parse(Group(Entity(rootGuid,Catalog(duplicate:true,component:0x02DCBF62)))).Objects.Single().CharacterCatalog is null,"ambiguous character catalog rejected");
Check(Parse(Group(Entity(rootGuid,Catalog(component:0x02DCBF62,nativeType:29)))).Objects.Single().CharacterCatalog is null,"unsupported character catalog type rejected");
Check(Parse(Group(Entity(rootGuid,Catalog(component:0xABCDEF)))).Objects.Single().CharacterCatalog is null,"unrelated component does not acquire character catalog");
Check(fixture.Objects[0].CharacterCatalog is null,"existing mesh catalog remains separate");
Check(fixture.Objects[1].Catalog is null,"child path never becomes own catalog or NODE binding");
Check(Parse(Group(Entity(rootGuid,Catalog(42,true)))).Objects.Single().Catalog is null,"duplicate required Catalog field not selected");
Check(Parse(Group(Entity(childGuid,Child(rootGuid,"foreign")))).Objects.Single().ChildPath?.Context.Identifier!=0,"nonlocal path context retained without substituting local");
Reject(()=>Parse(Group(Entity(rootGuid,Catalog()))[..^1]),"truncated group rejected");
var collectionBytes=Collection((19000,123),(99999,7));
var coll=GameObjectRegistryReader.ReadCollection(collectionBytes,new("fixture",2),rev,9,new("game.dat",0,collectionBytes.Length));
Check(coll.Members.Count==2&&coll.Members[0].Type==19000&&coll.Members[1].Type==99999,"unknown optional collection reference preserved");
Reject(()=>GameObjectRegistryReader.ReadCollection(collectionBytes[..^1],new("fixture",2),rev,9,new("game.dat",0,collectionBytes.Length-1)),"truncated collection rejected");
var localContext=new MovieAliasTargetContextEvidence(MovieAliasTargetContextStatus.Text,0,"",1);
var unavailable=new MovieAliasTargetContextEvidence(MovieAliasTargetContextStatus.Unavailable);
var roleRootReceipt=rootReceipt with{DependencyPairExtent=rootReceipt.DependencyPairExtent with{Length=20}};
var childRaw=Group(Entity(childGuid,Child(rootGuid,"",PathAttr(PathEntry(1,2064,12095,2),PathEntry(2,2207,34332),PathEntry(3,2207,34333)))));
var meshRaw=Group(Entity(rootGuid,Catalog()));
var separateChild=GameObjectRegistryReader.ReadGroup(childRaw,new("fixture",31),rev,124,new("game.dat",1000,childRaw.Length));
var separateMesh=GameObjectRegistryReader.ReadGroup(meshRaw,new("fixture",32),rev,125,new("game.dat",2000,meshRaw.Length));
var childCollRaw=Collection((19000,124));var meshCollRaw=Collection((19000,125));
var separateChildCollection=GameObjectRegistryReader.ReadCollection(childCollRaw,new("fixture",33),rev,11,new("game.dat",3000,childCollRaw.Length));
var separateMeshCollection=GameObjectRegistryReader.ReadCollection(meshCollRaw,new("fixture",34),rev,12,new("game.dat",4000,meshCollRaw.Length));
var separateGraph=new GameObjectRegistryGraph(rev,[separateChild,separateMesh],[separateChildCollection,separateMeshCollection]);
var separateContext=new MovieAliasTargetContextEvidence(MovieAliasTargetContextStatus.Text,0,"",1);
var childResolution=separateGraph.Resolve(childGuid,separateContext,rev);
var meshResolution=separateGraph.Resolve(rootGuid,separateContext,rev);
var crossLink=new SceneScriptGameObjectLink(new("fixture",35),rev,new string('a',64),0,new string('b',64),CensusAlias(childGuid),
    GameObjectRegistryStatus.Unique,childResolution.Declaration,separateChild,separateChildCollection,meshResolution.Declaration,roleRootReceipt)
    {TargetRegistryResolution=childResolution,MeshRegistryResolution=meshResolution};
var cross=SceneAuthoredPathProjection.Project(crossLink,captured);
Check(cross.Receipt is {} crossReceipt&&crossReceipt.Group==separateChild.Identity&&crossReceipt.MeshGroup==separateMesh.Identity&&
    crossReceipt.RegistryBinding?.Root?.Mesh.Collection==separateMeshCollection.Identity&&crossReceipt.RegistryBinding.Child.Collection==separateChildCollection.Identity&&
    crossReceipt.StoredWorld==terminalLocal*secondLocal*firstLocal,"cross-group separate exact child and mesh memberships produce same stored world");
Check(SceneAuthoredCaptureManifest.Create([crossLink],scene,rev) is {PrefixCount:2,TerminalCount:1} crossManifest&&
    crossManifest.IncludesTerminal([first,second],2064,12095),"cross-group exact typed target qualifies existing capture manifest");
Check(Census([crossLink],captured).VerifiedTargets==1,"cross-group existing census qualifies exact settled target");
Check(SceneAuthoredPathProjection.Project(crossLink with{TargetRegistryResolution=null,MeshRegistryResolution=null},captured).Status==SceneAuthoredPathStatus.Unavailable&&
    SceneAuthoredCaptureManifest.Create([crossLink with{TargetRegistryResolution=null}],scene,rev)==null,"cross-group missing receipts never fall back to same-group guess");
Check(SceneAuthoredPathProjection.Project(crossLink with{MeshRegistryResolution=meshResolution with{Status=GameObjectRegistryStatus.Ambiguous}},captured).Status==SceneAuthoredPathStatus.Ambiguous,"independent mesh ambiguity refused");
Check(SceneAuthoredPathProjection.Project(crossLink with{TargetRegistryResolution=childResolution with{Status=GameObjectRegistryStatus.Ambiguous}},captured).Status==SceneAuthoredPathStatus.Ambiguous,"independent child ambiguity refused");
Check(SceneAuthoredPathProjection.Project(crossLink with{MeshRegistryResolution=meshResolution with{Collection=separateChildCollection}},captured).Status!=SceneAuthoredPathStatus.QualifiedObservedPath,"wrong independent mesh collection refused");
Check(SceneAuthoredPathProjection.Project(crossLink with{MeshRegistryResolution=meshResolution with{Group=separateMesh with{Revision=new("fixture","foreign")}}},captured).Status!=SceneAuthoredPathStatus.QualifiedObservedPath,"foreign mesh group revision refused");
Check(SceneAuthoredPathProjection.Project(crossLink with{Root=roleRootReceipt with{CatalogId=43}},captured).Status!=SceneAuthoredPathStatus.QualifiedObservedPath&&
    SceneAuthoredPathProjection.Project(crossLink with{Revision=new("fixture","stale")},captured).Status!=SceneAuthoredPathStatus.QualifiedObservedPath,"wrong root and stale link refused");
Check(SceneAuthoredCaptureManifest.Create([crossLink with{Alias=CensusAlias(childGuid,1,7)}],scene,rev)==null,"nonlocal alias cannot qualify cross-group target");
Check(SceneAuthoredPathProjection.Project(crossLink,captured with{AuthoredTerminals=[compactTerminal,compactTerminal]}).Status==SceneAuthoredPathStatus.Ambiguous,"duplicate terminal remains ambiguous across groups");
var cachedCross=RestoreWitness(PackWitness(captured with{TargetedOnly=true}));
Check(cachedCross is not null&&SceneAuthoredPathProjection.Project(crossLink,cachedCross).Receipt?.StoredWorld==cross.Receipt?.StoredWorld,"prepared cached evidence reopens cross-group exact stored target");
foreach(var held in witnessOwners)held.Dispose();witnessOwners.Clear();
Check(witnessBudget.UsedBytes==0,"cross-group cache witness ownership releases");
var authoredGraph=new GameObjectRegistryGraph(rev,[projectionGroup],[coll]);
var roleAlias=CensusAlias(childGuid);
CinematicAuthoredPathResult RolePath(MovieAliasEntry a,GameObjectRegistryGraph g,SourceRevision revision,GameObjectSceneRoot? root)
{
    var childResolution=g.Resolve(a.NestedKey.Key??0,a.NestedKey.Context,revision);
    return CinematicAuthoredPathEvidenceReader.Resolve(a,childResolution,revision,g.Resolve,id=>root?.CatalogId==id?root:null);
}
var rolePath=RolePath(roleAlias,authoredGraph,rev,roleRootReceipt);
Check(rolePath is {Status:CinematicAuthoredPathStatus.QualifiedSceneRoot,Evidence:{} roleEvidence}&&
    roleEvidence.Child.Guid==childGuid&&roleEvidence.Child.Collection==coll.Identity&&roleEvidence.Child.MembershipExtent.Length==8&&
    roleEvidence.Root?.Mesh.Guid==rootGuid&&roleEvidence.Root.Scene==roleRootReceipt&&
    roleEvidence.Path.Entries.Select(e=>e.Id).SequenceEqual(new uint[]{12095,34332,34333})&&!roleEvidence.RuntimePlacementVerified,
    "cinematic role retains pointer-free exact typed path, child and mesh memberships, scene-root receipt; no runtime placement");
Check(RolePath(roleAlias,authoredGraph,rev,null) is {Status:CinematicAuthoredPathStatus.TypedPathOnly,Evidence.Root:null},
    "exact typed path retained when scene root unavailable, no invented root");
Check(RolePath(roleAlias,authoredGraph,new("foreign","stamp"),roleRootReceipt).Status==CinematicAuthoredPathStatus.RegistryUnqualified,
    "foreign cinematic registry revision refused");
Check(RolePath(roleAlias,authoredGraph,rev with{PhysicalSourceStamp="stale"},roleRootReceipt).Status==CinematicAuthoredPathStatus.RegistryUnqualified,
    "stale cinematic registry source refused");
Check(RolePath(CensusAlias(childGuid,1,7),authoredGraph,rev,roleRootReceipt).Status==CinematicAuthoredPathStatus.RegistryUnqualified,
    "nonlocal cinematic alias context refused");
var ambiguousGraph=new GameObjectRegistryGraph(rev,[projectionGroup with{Objects=[censusRoot,censusChild,censusChild]}],[coll]);
Check(RolePath(roleAlias,ambiguousGraph,rev,roleRootReceipt) is {Status:CinematicAuthoredPathStatus.Ambiguous,Evidence:null},"duplicate full GUID cannot retain authored role evidence");
var malformedRoleChild=censusChild with{AuthoredPath=censusChild.AuthoredPath! with{
    Entries=[censusChild.AuthoredPath!.Entries[0] with{Type=0},..censusChild.AuthoredPath.Entries.Skip(1)]}};
var malformedRoleGraph=new GameObjectRegistryGraph(rev,[projectionGroup with{Objects=[censusRoot,malformedRoleChild]}],[coll]);
Check(RolePath(roleAlias,malformedRoleGraph,rev,roleRootReceipt).Status==CinematicAuthoredPathStatus.Malformed,"invalid typed authored path refused");
Check(RolePath(roleAlias,authoredGraph,rev,roleRootReceipt with{Scene=new("foreign",20)}) is {Status:CinematicAuthoredPathStatus.TypedPathOnly,Evidence.Root:null},
    "foreign scene-root receipt never attaches to typed path");
var retainedBudget=new AssetMemoryBudget(1024*1024);
using(var ledger=new CinematicAuthoredPathLedger(retainedBudget,maximumPaths:1))
{
    var firstPath=ledger.Retain(rolePath);
    long retainedBytes=ledger.RetainedBytes;
    var repetition=ledger.Retain(RolePath(CensusAlias(childGuid,2),authoredGraph,rev,roleRootReceipt));
    Check(ReferenceEquals(firstPath.Evidence,repetition.Evidence)&&ledger.Count==1&&ledger.RetainedBytes==retainedBytes,
        "repeated cinematic aliases share one exact typed path receipt and reservation");
    var otherGuid=0x123456789abcdef0UL;
    var otherGroup=Parse(Group(Entity(rootGuid,Catalog()),Entity(otherGuid,Child(rootGuid,"",PathAttr(PathEntry(1,2064,12096,2),PathEntry(2,2207,34332),PathEntry(3,2207,34333))))));
    var otherGraph=new GameObjectRegistryGraph(rev,[otherGroup],[coll]);
    Check(ledger.Retain(RolePath(CensusAlias(otherGuid),otherGraph,rev,roleRootReceipt)).Status==CinematicAuthoredPathStatus.RetentionCapped&&
        ledger.Partial&&ledger.Count==1&&ledger.RetainedBytes==retainedBytes,"authored role retention cap explicit, existing evidence preserved");
    Check(ledger.Retain(RolePath(roleAlias,authoredGraph,rev,null)).Status==CinematicAuthoredPathStatus.Ambiguous,
        "conflicting exact path-root evidence is not replaced with cached prior root");
}
Check(retainedBudget.UsedBytes==0,"cinematic authored role metadata leases released");
using(var deniedLedger=new CinematicAuthoredPathLedger(new AssetMemoryBudget(1)))
    Check(deniedLedger.Retain(rolePath).Status==CinematicAuthoredPathStatus.RetentionCapped&&deniedLedger.Partial&&deniedLedger.Count==0,
        "optional memory refusal retains no authored path without aborting role indexing");
var graph=new GameObjectRegistryGraph(rev,[fixture],[coll]);
var search=graph.Search("OBJECT",1);
Check(search.MatchCount==2&&search.Matches.Count==1&&search.Truncated&&!search.IncompleteScope,"authored name search is case-insensitive and bounded");
Check(graph.Search("stored_path").Matches.Single().Declaration.Guid==childGuid,"authored path search retains exact declaration");
Check(graph.SearchCatalog(42).Matches.Single().Declaration.Guid==rootGuid&&graph.SearchCatalog(4).MatchCount==0,"exact typed catalog search, no substring or raw path inference");
Check(new GameObjectRegistryGraph(rev,[fixture],[coll],false).SearchCatalog(999).IncompleteScope,"missing catalog under incomplete scope is not absence proof");
try{graph.SearchCatalog(42,token:new CancellationToken(true));throw new InvalidOperationException("catalog search cancellation missed");}catch(OperationCanceledException){Check(true,"catalog search cancellation");}
var namedGroup=new GameObjectRegistryGraph(rev,[fixture with{StoredName="Menu_Proof"}],[coll],false);
Check(namedGroup.Search("menu").MatchCount==0&&namedGroup.Search("menu",includeGroupName:true) is {MatchCount:2,IncompleteScope:true},"group names explicit, absent incomplete scope is not proof");
try{graph.Search("object",token:new CancellationToken(true));throw new InvalidOperationException("search cancellation missed");}catch(OperationCanceledException){Check(true,"declaration search cancellation");}
Check(graph.Resolve(rootGuid,localContext,rev).Status==GameObjectRegistryStatus.Unique,"unique exact declaration and collection");
Check(graph.Resolve(rootGuid,unavailable,rev).Status==GameObjectRegistryStatus.ContextUnavailable,"absent context is not inferred");
Check(graph.Resolve(rootGuid,new(MovieAliasTargetContextStatus.Numeric,9,ValueOffset:1),rev).Status==GameObjectRegistryStatus.ContextUnavailable,"nonzero context not substituted");
Check(graph.Resolve(rootGuid,localContext,new("other","stamp")).Status==GameObjectRegistryStatus.Foreign,"foreign revision rejected");
var duplicateRaw=Group(Entity(rootGuid,Catalog())); var duplicateGroup=GameObjectRegistryReader.ReadGroup(duplicateRaw,new("fixture",3),rev,124,new("game.dat",10,duplicateRaw.Length));
Check(new GameObjectRegistryGraph(rev,[fixture,duplicateGroup],[coll]).Resolve(rootGuid,localContext,rev).Status==GameObjectRegistryStatus.Ambiguous,"duplicate GUID declarations are ambiguous");
Check(new GameObjectRegistryGraph(rev,[fixture],[coll,coll with {Identity=new("fixture",4)}]).Resolve(rootGuid,localContext,rev).Status==GameObjectRegistryStatus.Ambiguous,"duplicate collection membership ambiguous");
var partial=new GameObjectRegistryGraph(rev,[fixture],[coll],false,new HashSet<ulong>{childGuid});
Check(partial.Resolve(rootGuid,localContext,rev) is {Status:GameObjectRegistryStatus.Unique,UsedNegativeMarkerCoverage:true},"unreadable unrelated marker coverage does not erase unique parsed declaration");
Check(partial.Resolve(childGuid,localContext,rev).Status==GameObjectRegistryStatus.IncompleteScope,"unqualified matching full Guid marker blocks target");
Check(new GameObjectRegistryGraph(rev,[fixture],[coll],false).Resolve(rootGuid,localContext,rev).Status==GameObjectRegistryStatus.IncompleteScope,"unreadable unqualified frame remains globally unknown");
Check(new GameObjectRegistryGraph(rev,[fixture],[coll],false,new HashSet<ulong>(),false).Resolve(rootGuid,localContext,rev).Status==GameObjectRegistryStatus.IncompleteScope,"unqualified collection cannot prove membership");
Check(new GameObjectRegistryGraph(rev,[fixture],[],collectionScopeComplete:false).Resolve(rootGuid,localContext,rev).Status==GameObjectRegistryStatus.IncompleteScope,"unqualified missing membership remains unknown");
var markerRaw=Group(Entity(rootGuid,Catalog()),Entity(childGuid,Child(rootGuid)));
var markers=GameObjectRegistryReader.FindPotentialFullGuidMarkers(markerRaw,rid,rev,new("game.dat",0,markerRaw.Length));
Check(markers.Select(m=>m.Guid).ToHashSet().SetEquals([rootGuid,childGuid]),"exact full-width tag/hash marker negative-coverage census");
Reject(()=>GameObjectRegistryReader.FindPotentialFullGuidMarkers(markerRaw[..^1],rid,rev,new("game.dat",0,markerRaw.Length-1)),"malformed frame cannot support negative coverage");
if(args.Length>0)
{
    var snapshot=await new ArchiveReader().OpenAsync(args[0]);
    Check(snapshot.IndexContentId=="e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4","actual pinned index");
    var budget=new AssetMemoryBudget(512L*1024*1024);
    using(var index=await SceneGameObjectRegistryIndex.ReadAsync(snapshot,budget))
    {
        Console.WriteLine($"Registry: groups={index.QualifiedGroups}/{index.GroupCount}, collections={index.CollectionCount}, objects={index.ObjectCount}, roots={index.SceneRootCount}, bytes={index.SourceBytesRead}, retained={index.RetainedBytes}, notices={index.Diagnostics.Count}");
        foreach(var notice in index.Diagnostics)Console.WriteLine("NOTICE "+notice);
        foreach(var group in index.UnqualifiedGroups)Console.WriteLine($"Unqualified {group.Identity.Ordinal} exact sha {group.Source.PayloadSha256}, potential full Guid markers {group.PotentialGuidMarkers}");
        var script1=await index.ReadScriptAsync(232170);
        var script2=await index.ReadScriptAsync(232195);
        var script3=await index.ReadScriptAsync(232613);
        var c1=script1.Single(x=>x.Alias.StoredName=="FUN_FAIR_CYCLO - Alias");
        var c2=script2.Single(x=>x.Alias.StoredName=="FUN_FAIR_CYCLO - Alias");
        var outside=script3.Single(x=>x.Alias.StoredName=="FUN_FAIR - Alias");
        Console.WriteLine($"CYCLO {c1.RegistryStatus} {c1.Declaration?.Guid:X} collection {c1.Collection?.Identity.Ordinal}, OUTSIDE {outside.RegistryStatus}");
        Check(c1.RegistryStatus==GameObjectRegistryStatus.Unique&&c1.Root?.Scene.Ordinal==64905&&c2.Root?.Scene.Ordinal==64905&&c1.Declaration?.Guid==rootGuid,"actual both CYCLO script aliases join exact scene root");
        Check(c1.UsedNegativeMarkerCoverage&&c2.UsedNegativeMarkerCoverage&&index.UnqualifiedGroups.Count==3,"actual full-width negative coverage of exactly three memory-limited groups");
        Check(outside.RegistryStatus==GameObjectRegistryStatus.Unique&&outside.Root?.Scene.Ordinal==61016&&outside.Declaration?.Guid==0x16CB54B2BF45C599UL,"actual independent FUN_FAIR root join");
        var child=script1.Single(x=>x.Alias.StoredName=="FunFairCycloA - Alias");
        Check(child.Root?.Scene.Ordinal==64905&&child.Declaration?.ChildPath?.MeshGuid==rootGuid&&child.NodeIdentity is null,"actual child belongs to registry root, NODE mapping explicitly unknown");
        var actualSections=new List<SceneSectionDocument>();
        foreach(var (link,ordinal) in new[]{(c1,64905),(outside,61016)})
        {
            var r=snapshot.Records[ordinal];var decoded=await new SegsContainerReader().ReadAsync(snapshot,r,new(16*1024*1024,64*1024*1024));
            var section=new SceneSectionReader().Read(new NativeObjectDirectoryLoader().Read(decoded)).Value!;
            actualSections.Add(section);
            Check(index.MatchesDecodedScene(link,section),"actual independently decoded section accepts exact root join "+ordinal);
            Check(!index.MatchesDecodedScene(link,section with{Revision=new("foreign","stamp")}),"foreign decoded section rejected "+ordinal);
        }
        if(args.Contains("--all"))
        {
            var census=await index.ReadAllLinkedScriptsAsync();
            Console.WriteLine($"Linked script census: scanned {census.VisitedScripts}/{census.ScriptCount}, qualified {census.QualifiedScripts}, linked {census.Links.Count}, distinct scene candidates {census.Links.Select(l=>l.Root!.Scene).Distinct().Count()}");
            Check(census.Links.Any(l=>l.Script.Ordinal==232170&&l.Root?.Scene.Ordinal==64905)&&census.Links.Any(l=>l.Script.Ordinal==232613&&l.Root?.Scene.Ordinal==61016),"all-script dictionary join retains proven scenes");
            foreach(var s in actualSections){var exact=index.LinksForDecodedScene(s);Check(exact.Count>0&&exact.All(l=>l.Root?.Scene==s.SourceContainer),"scene dictionary retains only exact decoded section "+s.SourceContainer.Ordinal);Check(index.LinksForDecodedScene(s with{Revision=new("foreign","stamp")}).Count==0,"foreign dictionary query returns no links");}
            Console.WriteLine($"Retained bytes complete index {index.RetainedBytes}");
        }
    }
    Check(budget.UsedBytes==0,"registry releases retained memory budget");
}
Console.WriteLine($"GameObject registry checks: {passed}");
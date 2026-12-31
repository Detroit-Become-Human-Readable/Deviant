using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Narrative;
if(args is ["--pinned-conditions",var conditionIndex]){await PinnedConditionChecks.Run(conditionIndex);return;}
if(args.Length>=2&&args[1]=="--rigid-broom-segment"){await RigidItemProbe.RunSegment(args[0]);return;}
if(args.Length>=2&&args[1]=="--rigid-broom")
{
    await RigidItemProbe.Run(args[0],args.Length>2?args[2]:null);
    return;
}
if(args.Length>=2&&args[1]=="--bulk")
{
    var source=await new ArchiveReader().OpenAsync(args[0]);var budget=new AssetMemoryBudget(2L*1024*1024*1024);
    var watch=System.Diagnostics.Stopwatch.StartNew();
    var progress=new Progress<CinematicIndexProgress>(p=>{if(p.Visited%512==0||p.Visited==p.Total)Console.WriteLine($"Index {p.Visited}/{p.Total}: actions={p.CompleteActions}, named={p.NamedRoles}, scripts bytes={p.ScriptBytes}, clip header bytes={p.ClipHeaderBytes}");});
    using(var bulkIndex=await MovieCinematicBulkIndex.ReadAsync(source,budget,progress))
    {
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {bulkIndex.Scope.ScriptRoots,Candidates=bulkIndex.Scope.Candidates.Count,bulkIndex.Scope.TypedClipIds,bulkIndex.Scope.ScriptBytes,bulkIndex.Scope.DependencySha256,
            bulkIndex.VisitedScripts,bulkIndex.QualifiedScripts,bulkIndex.ActionCandidates,bulkIndex.RejectedActions,CompleteActions=bulkIndex.Rows.Count,bulkIndex.KnownRoleRows,bulkIndex.ExactClipRows,bulkIndex.FramedClipRows,bulkIndex.DistinctExactClips,
            NamedActionRows=bulkIndex.Rows.Count(r=>!string.IsNullOrWhiteSpace(r.StoredActionName)),DistinctRoleKeys=bulkIndex.Rows.Where(r=>r.PrimaryRole is not null).Select(r=>(r.Script,r.Keys.Primary)).Distinct().Count(),
            bulkIndex.ScriptBytesRead,bulkIndex.ClipHeaderBytesRead,bulkIndex.RetainedBytes,bulkIndex.CompleteCandidateScope,bulkIndex.LimitDiagnostic,seconds=watch.Elapsed.TotalSeconds,budgetUsed=budget.UsedBytes}));
        foreach(var group in bulkIndex.Diagnostics.GroupBy(d=>d.Message).OrderByDescending(g=>g.Count()).Take(10))Console.WriteLine($"Diagnostic {group.Count()}: {group.Key}");
        foreach(var r in bulkIndex.Rows.Where(r=>r.Script.Ordinal is 238087 or 9187 or 9190).Take(15))Console.WriteLine($"Source {r.Script.Ordinal} {r.ActionStart}..{r.ActionEnd} clip {r.Clip?.Ordinal}/{r.RawClip.Id} {r.RoleName} {r.StoredActionName} frame {r.ClipFrame.Qualified} parent {r.Keys.ParentEntity:X16}");
        var exact=bulkIndex.Rows.Where(r=>r.Clip?.Ordinal==44785&&r.PrimaryRole is not null).Select(r=>r.RoleName).Distinct().ToHashSet();
        if(!exact.Contains("FinalNPCShared_ManAnd05 - Alias")||!exact.Contains("FinalNPCShared_WomAnd05 - Alias"))throw new Exception("Actual shared exact cinematic clip roles lost.");
        if(!bulkIndex.Rows.Any(r=>r.Script.Ordinal==238087&&r.ActionStart==12484&&r.ActionEnd==12838&&r.Clip?.Ordinal==234476&&r.RoleName=="Kara - Alias"&&r.ClipFrame.Qualified))throw new Exception("Actual exact Kara role/clip source lost.");
        bulkIndex.EnsureCurrent(source);
        try{bulkIndex.EnsureCurrent(source with{IndexContentId="foreign"});throw new Exception("Stale revision accepted");}catch(Deviant.Core.ArchiveException ex)when(ex.Code=="SourceChanged"){}
    }
    if(budget.UsedBytes!=0)throw new Exception($"Bulk cinematic index leaked {budget.UsedBytes} bytes.");
    Console.WriteLine("Bulk actual source controls passed.");return;
}
var rev=new SourceRevision("fixture","same");int checks=0;
void Assert(bool value,string label){if(!value)throw new Exception(label);Console.WriteLine("PASS "+label);checks++;}
MovieActorRoleInspection Fake(long script,int start,long clip,ulong alias,string role,bool qualified=true){
 var source=new ResourceIdentity(rev.IndexContentId,script);var clipId=new ResourceIdentity(rev.IndexContentId,clip);var keys=new MovieAnimationAliasKeys(alias,0);
 var action=new MovieTimelineAction(0,start,start+8,0xfba,"MOVIE_PLAY_ANIM_ACTION",6,0,0,1,1,new(2033,(uint)clip),new byte[8]){StoredAliasKeys=keys};
 var primary=new MovieAliasResolution(alias,qualified?MovieAliasResolutionStatus.Unique:MovieAliasResolutionStatus.Ambiguous,qualified?[new(alias,role,100)]:[]);
 return new(source,rev,new(source,start,8),new(source,100,20),new("fixture.dat",0,120,new string('a',64)),action,new string('b',64),new string('c',64),primary,new(0,MovieAliasResolutionStatus.NotApplicable,[]),new(ReferenceStatus.Unique,[clipId]),new(ReferenceStatus.Unresolved,[]),true,false);
}
var a=Fake(1,10,55,0x12340000002,"Man - Alias");var b=Fake(1,20,55,0x22340000002,"Woman - Alias");var c=Fake(2,10,56,0x12340000002,"Man - Alias");var bad=Fake(2,20,55,3,"Ambiguous",false);
var index=MovieActorRoleReverseIndex.Build(rev,[a,a,b,c,bad]);
Assert(index.Uses.Count==3&&index.DuplicateActions==1&&index.UnqualifiedActions==1,"deduplicate exact action only; skip unqualified without hiding others");
Assert(index.ForClip(new("fixture",55)).Select(x=>x.StoredRoleName).ToHashSet().SetEquals(new[]{"Man - Alias","Woman - Alias"}),"one clip preserves two independently exact roles");
Assert(index.ForRole(new(new("fixture",1),0x12340000002)).Single().Clip.Ordinal==55,"full script-local 64-bit role identity");
Assert(index.SearchRoleName("Man - Alias").Where(x=>x.StoredRoleName=="Man - Alias").Select(x=>x.Clip.Ordinal).Order().SequenceEqual(new long[]{55,56}),"same label with different exact clip and script identities remains distinct");
Assert(index.ForClip(new("foreign",55)).Count==0&&index.ForRole(new(new("fixture",1),0x2340000002)).Count==0,"wrong namespace or truncated role key does not match");
var conflict=MovieActorRoleReverseIndex.Build(rev,[a,a with{ActionSha256=new string('d',64)},b]);
Assert(conflict.Uses.Count==1&&conflict.ConflictingActions==1,"conflicting same-action evidence rejected, independent use retained");
try{_=MovieActorRoleReverseIndex.Build(rev,[a with{Revision=new("fixture","foreign")}]);throw new Exception("mixed revisions accepted");}catch(ArgumentException){checks++;}
byte[] NativeAction(ulong primary,ulong relative,ulong parent,string name)
{
    using var m=new MemoryStream();using var w=new BinaryWriter(m);
    void Tag(ReadOnlySpan<byte> tag,uint v){w.Write(tag);w.Write(v);}
    void Text(string value){var bytes=System.Text.Encoding.UTF8.GetBytes(value);w.Write((uint)bytes.Length);w.Write(bytes);}
    w.Write(0xfbau);w.Write(6u);Tag("COM_CONT"u8,6);w.Write(0u);Tag("LOADCONT"u8,2);
    Tag("SCRIPT  "u8,5);Text(name);w.Write(new byte[5]);Tag("SC_FRM_W"u8,0);w.Write(new byte[12]);
    Tag("MOVIEABC"u8,6);w.Write(1f);w.Write(2f);w.Write(3f);w.Write(new byte[44]);w.Write(0u);
    Tag("MPAA_CHK"u8,18);w.Write(primary);w.Write(relative);w.Write(parent);w.Write(new byte[6]);w.Write(0xfa2u);w.Write(0xfa2u);w.Write(1u);
    Tag("ANIM_CHK"u8,15);w.Write(2033u);w.Write(42u);w.Write(new byte[43]);w.Write(0u);w.Write(new byte[6]);w.Write(0u);w.Write(0u);
    w.Write(0u);w.Write((byte)0);w.Write(0u);w.Write(new byte[16]);w.Write(0u);w.Flush();return m.ToArray();
}
var large=Enumerable.Repeat((byte)0xff,2*1024*1024).ToArray();int a1=1024*1024+7,a2=a1+1024;
var frame1=NativeAction(0x123456789ABCDEF0,0x9876543210123456,0xF234567890ABCDEF,"Exact prop action");
var frame2=NativeAction(0x123456789ABCDEF1,0,0,"Other action");
frame1.CopyTo(large,a1);frame2.CopyTo(large,a2);frame1.AsSpan(0,20).CopyTo(large.AsSpan(large.Length-20));
var bulkFrames=MovieCinematicBulkIndex.FindActions(new MovieTimelineReader(),large,a1,large.Length,default,out var signatures,out var rejected);
Assert(signatures==3&&rejected==1&&bulkFrames.Count==2&&bulkFrames[0].StartOffset==a1&&bulkFrames[0].EndOffset==a1+frame1.Length&&bulkFrames[0].StoredScriptName=="Exact prop action","large immutable script exact complete frames and truncated candidate rejection");
Assert(bulkFrames[0].StoredAliasKeys==new MovieAnimationAliasKeys(0x123456789ABCDEF0,0x9876543210123456,0xF234567890ABCDEF)&&bulkFrames[1].StoredAliasKeys?.ParentEntity==0,"full 64-bit Entity/RelativeTo/ParentEntity preserved");
try{_=new MovieTimelineReader().DecodeAction(4288,large,a1);throw new Exception("legacy bounds relaxed");}catch(InvalidDataException){checks++;}
var trailer=Enumerable.Repeat((byte)0xff,128).ToArray();trailer.AsSpan(125).Clear();trailer.AsSpan(90,2).Clear();
System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(92),29);
Assert(MovieCinematicBulkIndex.FindTrailer(trailer,20)==90,"unique exact editor trailer boundary");
trailer.AsSpan(70,2).Clear();System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(trailer.AsSpan(72),49);
Assert(MovieCinematicBulkIndex.FindTrailer(trailer,20) is null,"ambiguous trailer boundary not selected");
byte[] Outer()
{
    var bytes=new byte[100];"COM_CONT"u8.CopyTo(bytes);
    void Word(int o,uint v)=>System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(o),v);
    Word(8,6);Word(12,34);Word(16,3);Word(20,2033);Word(24,42);Word(29,2033);Word(33,42);Word(38,12345);Word(42,99);return bytes;
}
var outer=Outer();var references=MovieCinematicBulkIndex.ParseOuterReferences(outer,out int body);
Assert(body==50&&references[(2033,42)]==2&&references[(12345,99)]==1,"duplicate typed reference stays ambiguous; unfamiliar rows preserved");
System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(outer.AsSpan(12),30);
try{MovieCinematicBulkIndex.ParseOuterReferences(outer,out _);throw new Exception("truncated outer extent accepted");}catch(InvalidDataException){checks++;}
if(args.Length>0){
 var snapshot=await new ArchiveReader().OpenAsync(args[0]);var budget=new AssetMemoryBudget();
 var reader=new MovieActorRoleIndexReader();var selected=new[]{new ResourceIdentity(snapshot.IndexContentId,9161),new(snapshot.IndexContentId,9188),new(snapshot.IndexContentId,234476)};
 var discovery=await reader.FindCandidateScriptsAsync(snapshot,selected,budget);
 Assert(discovery.TotalCandidates==38&&discovery.EligibleOrdinals.Count==17,"exact dependency candidate scope bounded to 17 small scripts, not a search of archive assets");
 var actual=await reader.ReadAsync(snapshot,discovery.EligibleOrdinals,budget);
 Assert(actual.Index.Uses.Count==75&&actual.CandidateActions==75&&actual.Diagnostics.Count==0,"all 75 real exact native role and clip actions verified");
 var man=actual.Index.ForClip(new(snapshot.IndexContentId,44785));Assert(man.Count==2&&man.Select(x=>x.StoredRoleName).ToHashSet().SetEquals(new[]{"FinalNPCShared_ManAnd05 - Alias","FinalNPCShared_WomAnd05 - Alias"}),"one actual clip explicitly assigned to two named script roles");
 Assert(actual.Index.ForClip(new(snapshot.IndexContentId,9161)).Count==24&&actual.Index.ForClip(new(snapshot.IndexContentId,9188)).Count==20,"keep SWAT actor and gun role clip identities separate");
 Assert(actual.Index.ForClip(new(snapshot.IndexContentId,234476)).Count==4&&actual.Index.Uses.All(x=>!x.CharacterModelIdentityVerified),"Kara script role known, no real character model claim");
 Assert(budget.UsedBytes==0,"bounded index reader releases scratch reservations");
}
Console.WriteLine($"{checks} checks passed.");

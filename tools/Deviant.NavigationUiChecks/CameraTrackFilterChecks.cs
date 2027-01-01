using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using Deviant.Formats.Narrative;

internal static class CameraTrackFilterChecks
{
    private static void Check(bool condition,string label)
    {
        if(!condition)throw new InvalidOperationException(label);
        Console.WriteLine("PASS camera tracks: "+label);
    }
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // Independently framed exact MOV_SHOT v3/helper 7 profiles, with no source archive.
    private static byte[] Shot(string channel,bool hasKey=true,bool valid=true,int alternatives=1)
    {
        using var stream=new MemoryStream();using var w=new BinaryWriter(stream);
        void T(ReadOnlySpan<byte> name,uint version){w.Write(name);w.Write(version);}
        void Str(string value){var b=Encoding.UTF8.GetBytes(value);w.Write((uint)b.Length);w.Write(b);}
        w.Write(0xfbcu);w.Write(6u);
        T("COM_CONT"u8,6);w.Write(0u);T("LOADCONT"u8,2);
        T("SCRIPT  "u8,5);Str("");w.Write(new byte[5]);
        T("SC_FRM_W"u8,0);w.Write(new byte[12]);T("MOVIEABC"u8,6);
        w.Write(1000f);w.Write(0f);w.Write(3000f);w.Write(new byte[44]);w.Write(0u);
        T("MOV_SHOT"u8,3);w.Write((byte)0);w.Write((ushort)alternatives);
        for(int i=0;i<alternatives;i++)
        {
            w.Write(0ul);w.Write(0ul);w.Write((byte)1);Str("");Str("Fixture shot");w.Write(1u);
            w.Write((byte)1);Str(channel);w.Write(hasKey?1u:0u);
            if(hasKey){w.Write(0f);w.Write(valid?1f:float.NaN);for(int n=0;n<4;n++)w.Write(0f);}
            w.Write((byte)7);w.Write((byte)0x80);w.Write((byte)0);w.Write(0u);
            for(int n=0;n<4;n++)w.Write(0u);w.Write(0ul);w.Write(0u);w.Write(0u);
        }
        w.Flush();return stream.ToArray();
    }
    private static byte[] List(string name,params byte[][] actions)
    {
        using var stream=new MemoryStream();using var w=new BinaryWriter(stream);
        byte[] text=Encoding.UTF8.GetBytes(name);
        w.Write("SCRIPT  "u8);w.Write(5u);w.Write((uint)text.Length);w.Write(text);w.Write(new byte[5]);
        w.Write("SC_FRM_W"u8);w.Write(0u);w.Write(0u);w.Write(new byte[8]);
        w.Write("MOV_MISC"u8);w.Write(7u);w.Write((uint)text.Length);w.Write(text);w.Write(new byte[29]);
        w.Write("MOV_ELEM"u8);w.Write(1u);w.Write((uint)actions.Length);
        foreach(var action in actions)w.Write(action);
        w.Flush();return stream.ToArray();
    }
    private static T Create<T>(params object?[] args) where T:class =>
        (T)typeof(T).GetConstructors(BindingFlags.Instance|BindingFlags.NonPublic).Single().Invoke(args);
    private static void Field(object owner,string name,object? value)=>
        owner.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.SetValue(owner,value);

    internal static void Run()
    {
        var pos=Shot("Pos X");var fov=Shot("Fov");var unknown=Shot("Unknown");
        var decoder=new MovieTimelineReader();
        byte[] list=List("Cap",pos,fov);
        var doc=decoder.Decode(4288,list,45+"Cap".Length);
        Check(CinematicCameraTrackSummary.Inspect(doc)==new CinematicCameraTrackSummary(2,true),"two exact decoded primary camera actions");
        Check(CinematicCameraTrackSummary.Inspect(doc,maximumCurves:1)==new CinematicCameraTrackSummary(1,false),"cap keeps observed positive with partial census");
        var combined=List("Extra",unknown,Shot("Rot Y",alternatives:2));
        doc=decoder.Decode(4288,combined,45+"Extra".Length);
        Check(CinematicCameraTrackSummary.Inspect(doc)==new CinematicCameraTrackSummary(1,true),"unknown optional channel accepted; alternative shots count once");
        Check(MovieCameraTrack.Create(doc.Actions[1]) is null,"metadata admits camera-bearing action without claiming complete playable profile");
        try{CinematicCameraTrackSummary.Inspect(doc,new CancellationToken(true));throw new InvalidOperationException("cancel ignored");}
        catch(OperationCanceledException){Check(true,"cancellation honored");}

        var budget=new AssetMemoryBudget(128L*1024*1024);
        var stamp=new FileStamp(false,"fixture",0,0,0,false);
        var source=new ArchiveSnapshot("synthetic.idx","fixture",18,0,new byte[73],0,[],[],stamp,"fixture-stamp",[]);
        var revision=new SourceRevision(source.IndexContentId,source.PhysicalSourceStamp);
        var script=new ResourceIdentity(source.IndexContentId,0);
        byte[] bytes=[..List("A positive",pos),..List("B empty",Shot("Fov",hasKey:false)),..List("C partial",fov,new byte[8]),
            ..List("D malformed",Shot("Pos X",valid:false)),..List("E unknown",unknown)];
        string hash=Hash(bytes),trailer=Hash([]);
        var catalog=new CinematicCutsceneCatalog(budget);
        catalog.CollectScript(revision,script,hash,0,bytes.Length,trailer,bytes,[],0);
        var entries=catalog.Rows.ToArray();
        Check(entries.Length==5&&catalog.IndexedScripts==1,"real optional catalog retains five exact independently framed lists");
        Check(entries.Single(e=>e.DisplayName=="A positive").CameraTracks==new CinematicCameraTrackSummary(1,true),"stored positive retained");
        Check(entries.Single(e=>e.DisplayName=="B empty").CameraTracks==new CinematicCameraTrackSummary(0,true),"empty camera channel not a track");
        Check(entries.Single(e=>e.DisplayName=="C partial") is {Complete:false,CameraTracks:{ObservedActions:1,Complete:false}},"decoded partial list retains proven camera action");
        Check(entries.Single(e=>e.DisplayName=="D malformed") is {Complete:false,CameraTracks:{ObservedActions:0,Complete:false}},"malformed key never a positive");
        Check(entries.Single(e=>e.DisplayName=="E unknown").CameraTracks==new CinematicCameraTrackSummary(0,true),"unknown optional channel not treated as known camera");
        var roleRow=new CinematicActionReference(script,hash,10,20,hash,"action",new(11,0),new(2033,1),script,
            new(true,14,"fixture"),MovieAliasResolutionStatus.Unique,new MovieAliasEntry(11,"Orchard gatherer",0),null,null,null,bytes.Length,trailer);
        var target=new MovieStoredObjectTarget(22,MovieStoredObjectTargetKind.Fallback,22,"Apple fruit",new(MovieAliasTargetContextStatus.Text,0,"",100),19,1,2,3,4);
        var model=new CinematicStoredCatalogSource(script,hash,script,0,1,0,0,1,[],"fixture");
        var link=new CinematicStoredItemLink(target,model,new(hash,1,[0u],"fixture"),[]);
        var itemRow=roleRow with{Keys=new(22,0),PrimaryRole=new MovieAliasEntry(22,"Prop role",0),StoredItems=[link]};
        var mixedEntry=entries[0] with{ExactIndexedAnimations=[roleRow,itemRow]};
        Check(CinematicAnimationLibraryView.MatchesCutsceneFilter(mixedEntry,"orchard",false,true)&&
            CinematicAnimationLibraryView.MatchesCutsceneFilter(mixedEntry,"APPLE",false,true)&&
            !CinematicAnimationLibraryView.MatchesCutsceneFilter(mixedEntry,"orchard",false)&&
            !CinematicAnimationLibraryView.MatchesCutsceneFilter(mixedEntry with{CameraTracks=null},"apple",true,true)&&
            !CinematicAnimationLibraryView.MatchesCutsceneFilter(mixedEntry with{ExactIndexedAnimations=[roleRow]},"orchard",false,true),
            "mixed search includes stored actor and item names only for item-bearing lists and respects camera intersection");
        var actorClock=new CinematicCutsceneActionClock(0,11,0,1,true,roleRow);
        var itemClock=new CinematicCutsceneActionClock(1,22,0,1,true,itemRow);
        var mixedPlan=new CinematicMixedPreviewGroupPlan(mixedEntry,actorClock,new CinematicOverlapCensus.Binding(11,script,script,script,script,true),[new(itemClock,link)],0,1);
        var mixedChoice=new CinematicAnimationLibraryView.CutsceneChoice(mixedEntry,2,4){MixedGroup=mixedPlan};
        Check(mixedChoice.DisplayLabel.StartsWith("Orchard gatherer + 1 item | ",StringComparison.Ordinal)&&mixedChoice.DisplayLabel.EndsWith(" v2",StringComparison.Ordinal),
            "mixed candidate labels lead with actor and item count before the generic cutscene name");
        long held=budget.UsedBytes;
        using(var capped=new CinematicCutsceneCatalog(budget,0))
        {
            capped.CollectScript(revision,script,hash,0,bytes.Length,trailer,bytes,[],0);
            Check(capped.Rows.Count==0&&capped.OmittedScripts==1&&budget.UsedBytes==held,"optional retained budget cap preserves essential lease");
        }

        // Actual existing cutscene UI projection over in-memory retained index objects.
        // Source path intentionally nonexistent; no record or archive resolution.
        using var noReads=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,_)=>throw new InvalidOperationException("Unexpected archive read "+stage));
        var scope=new CinematicCandidateScope(1,[0],0,bytes.Length,"fixture",stamp);
        var index=Create<MovieCinematicBulkIndex>(source,scope);Field(index,"cutsceneCatalog",catalog);
        var registry=Create<CinematicRegistryRoleIndex>(source,stamp,new HashSet<uint>(),
            new Dictionary<MovieScriptRoleIdentity,CinematicRegistryRoleEvidence>(),0L,0L,budget.Reserve(4096,"fixture registry"),new CinematicAuthoredPathLedger(budget));
        var rig=Create<CinematicRigCompatibilityIndex>(revision,0,new Dictionary<CinematicRigPairIdentity,CinematicRigCompatibility>(),0L,0L,0,0,0,0,null,
            budget.Reserve(4096,"fixture rig"),Array.Empty<AssetMemoryBudget.Reservation>());
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml")});
        ThemePalette.Initialize(app,false);
        try
        {
            var research=new MovieActorRoleView();
            Field(research,"snapshot",source);Field(research,"bulkIndex",index);Field(research,"registryRoleIndex",registry);Field(research,"rigCompatibilityIndex",rig);
            var library=new CinematicAnimationLibraryView();
            library.Bind(research,budget);
            Field(library,"projectedCinematic",index);Field(library,"projectedRegistry",registry);Field(library,"projectedCompatibility",rig);
            T Named<T>(string name) where T:FrameworkElement=>(T)library.FindName(name)!;
            var byCutscene=Named<RadioButton>("BrowseByCutscene");
            var filter=Named<CheckBox>("StoredCameraTracks");var search=Named<TextBox>("CutsceneSearch");
            var rows=Named<ListBox>("CutsceneList");var count=Named<TextBlock>("CutsceneCount");
            CinematicAnimationLibraryView.CutsceneChoice[] Page()=>rows.Items.Cast<CinematicAnimationLibraryView.CutsceneChoice>().ToArray();
            void Settle()=>library.RefreshIfIndexed();
            byCutscene.IsChecked=true;
            Check(filter.IsChecked!=true&&Page().Length==5&&Page().All(r=>r.CameraLabel==""),"default ordinary cutscene browse unchanged");
            var mixed=Named<CheckBox>("MixedActorItemCandidates");
            var mixedRank=Named<CheckBox>("SequentialActorCandidates");
            Check(mixed.IsChecked!=true,"mixed filter defaults off");
            mixed.IsChecked=true;Settle();
            Check(Page().Length==0&&count.Text.Contains("0 actor + item candidates from 5/5"),"mixed filter excludes unqualified retained lists and reports exact coverage");
            var cache=library.GetType().GetField("mixedRankCache",BindingFlags.Instance|BindingFlags.NonPublic)!;
            var firstCache=cache.GetValue(library);Settle();
            Check(firstCache is not null&&ReferenceEquals(firstCache,cache.GetValue(library)),"empty result uses exact query cache");
            filter.IsChecked=true;Settle();
            Check(mixed.IsChecked==true&&Page().Length==0&&count.Text.Contains("from 2/2")&&!ReferenceEquals(firstCache,cache.GetValue(library)),"camera flag intersects mixed census and invalidates query cache");
            search.Text="PARTIAL";Settle();Check(count.Text.Contains("from 1/1"),"name search intersects mixed and camera filters");
            mixedRank.IsChecked=true;Settle();Check(mixed.IsChecked!=true&&filter.IsChecked==true,"actor rank mode excludes mixed while camera remains independent");
            mixed.IsChecked=true;Settle();Check(mixedRank.IsChecked!=true,"mixed excludes other actor rank modes");
            var mixedNegative=entries.Single(e=>e.DisplayName=="B empty");
            var mixedLocator=new CinematicCutsceneLocator(revision,script,hash,mixedNegative.TrailerStart,trailer,mixedNegative.ListStart,mixedNegative.ListEnd,mixedNegative.ListSha256,mixedNegative.DeclaredActions,mixedNegative.QualifiedActions,mixedNegative.Complete);
            Check(library.TryRevealExactCutscene(mixedLocator)&&mixed.IsChecked!=true&&filter.IsChecked!=true&&ReferenceEquals((rows.SelectedItem as CinematicAnimationLibraryView.CutsceneChoice)?.Entry,mixedNegative)&&cache.GetValue(library) is null,
                "exact linked navigation clears mixed and camera flags and releases cache");
            filter.IsChecked=true;Settle();
            Check(Page().Select(r=>r.Entry.DisplayName).SequenceEqual(new[]{"A positive","C partial"})&&
                Page()[0].CameraLabel.Contains("1 camera action")&&Page()[1].CameraLabel.Contains("partial census"),"actual checkbox filters exact positives and identifies partial census");
            Check(count.Text.Contains("Camera playback is not verified"),"camera search status does not claim renderability");
            search.Text="PARTIAL";Settle();Check(Page().Length==1&&Page()[0].Entry.DisplayName=="C partial","name search intersects camera filter");
            search.Text="";Settle();
            var rank=Named<CheckBox>("PotentialCombinedAnimations");rank.IsChecked=true;Settle();
            Check(filter.IsChecked==true&&rank.IsChecked==true,"camera filter independent of ranking choice");
            filter.IsChecked=false;Settle();Check(rank.IsChecked==true,"camera toggle preserves current ranking mode");
            rank.IsChecked=false;Settle();Check(Page().Length==5,"clearing camera filter restores ordinary results");
            filter.IsChecked=true;Settle();var negative=entries.Single(e=>e.DisplayName=="B empty");
            var locator=new CinematicCutsceneLocator(revision,script,hash,negative.TrailerStart,trailer,negative.ListStart,negative.ListEnd,negative.ListSha256,negative.DeclaredActions,negative.QualifiedActions,negative.Complete);
            Check(library.TryRevealExactCutscene(locator)&&filter.IsChecked!=true&&ReferenceEquals((rows.SelectedItem as CinematicAnimationLibraryView.CutsceneChoice)?.Entry,negative),"exact linked navigation resets camera filter and reveals exact list");
            library.Bind(null,null);
            Check(app.Windows.Count==0,"actual UI projection never creates a foreground window");
        }
        finally{ThemePalette.Dispose();rig.Dispose();registry.Dispose();index.Dispose();}
        Check(budget.UsedBytes==0,"all retained and browse leases drained");
    }
}
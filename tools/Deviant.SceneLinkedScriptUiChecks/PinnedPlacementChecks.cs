using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Desktop;
using Deviant.Formats.Narrative;
using Library = Deviant.Desktop.CinematicAnimationLibraryView;
using Roles = Deviant.Desktop.MovieActorRoleView;

// Opt-in, unshown WPF. Seed just three verified script projections, with empty model/rig indexes.
// Exercise the actual selection handlers, archive session and decoder. No catalog or clip loading.
internal static class PinnedPlacementChecks
{
    private const string Sha = "e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    private const int IndexSize = 10465049;
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private sealed record Pin(int Ordinal, uint Id, uint Package, int Offset, int Size, string Digest, int Trailer);
    private static readonly Pin[] Pins =
    [
        new(232613,16453,16,1121216512,102333,"75e332e1cdffdc81d5a36cc1d48dde04626603a3c5c992fc456e8bec166ec71b",85650),
        new(232195,15769,16,1070657536,328682,"76979aee2cbc283756ba75223276003c34fa266d05a5841660cef7e5bf0268a4",292778),
        new(129357,11631,10,744464384,3934,"bf93aab8f559b4271744a1f568477ac4087daf0936945e0c2af22644c42d2ccb",1299)
    ];

    private static void Check(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException("Placement check: " + reason);
    }
    private static void Set(object owner, string field, object value) =>
        owner.GetType().GetField(field,Private)!.SetValue(owner,value);
    private static T Create<T>(params object[] args) =>
        (T)typeof(T).GetConstructors(Private).Single().Invoke(args);
    private static T Control<T>(FrameworkElement owner,string name) where T:FrameworkElement => (T)owner.FindName(name);
    private static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    internal static async Task Run(string directory, CancellationToken token)
    {
        Check(Path.IsPathFullyQualified(directory),"absolute game directory");
        var provider = new FileRevisionProvider();
        var budget = new AssetMemoryBudget(128L<<20);
        using var fixtures = budget.Reserve(24L<<20,"Three script fixtures");
        VolumeSource Capture(uint package, string name)
        {
            string path=Path.Combine(directory,name);
            var stamp=provider.Capture(path);
            Check(stamp is { Exists:true, Reliable:true, Error:null },"reliable stamp");
            return new(package,name,path,stamp);
        }
        byte[] Read(VolumeSource volume,long offset,int length,string hash)
        {
            token.ThrowIfCancellationRequested();
            using var f=SourceIdentity.OpenPinned(volume.FilePath);
            SourceIdentity.EnsureUnchanged(provider,f,volume.FilePath,volume.Stamp);
            Check(IndexLayout.InBounds(offset,length,volume.Stamp.Length),"pinned extent");
            byte[] bytes=new byte[length];
            int n=0;
            while(n<length)
            {
                int read=RandomAccess.Read(f,bytes.AsSpan(n),offset+n);
                if(read==0)throw new EndOfStreamException();
                n+=read;
            }
            SourceIdentity.EnsureUnchanged(provider,f,volume.FilePath,volume.Stamp);
            Check(Hash(bytes)==hash,"pinned digest");
            return bytes;
        }

        var idx=Capture(0,"BigFile_PC.idx");
        Check(idx.Stamp.Length==IndexSize,"index length");
        var data=Read(idx,0,IndexSize,Sha);
        var rows=new List<ResourceRecord>();
        for(int at=IndexLayout.HeaderLength,i=0;at<data.Length;at+=IndexLayout.RecordLength,i++)
        {
            if((i&2047)==0)token.ThrowIfCancellationRequested();
            if(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at))!=4288)continue;
            var row=IndexLayout.ReadRecord(data.AsSpan(at,IndexLayout.RecordLength),i,"BigFile_PC");
            if(Pins.SingleOrDefault(p=>p.Id==row.Id) is not {} pin)continue;
            Check(i==pin.Ordinal&&row.Offset==pin.Offset&&row.Package==pin.Package&&row.StoredSize==pin.Size,"unique typed locator");
            rows.Add(row);
        }
        Check(rows.Count==3,"three script rows");
        var volumes=Pins.Select(p=>p.Package).Distinct().Order().Select(p=>Capture(p,IndexLayout.VolumeName("BigFile_PC",p))).ToArray();
        var snapshot=new ArchiveSnapshot(idx.FilePath,Sha,18,BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(24)),
            data[28..101],BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(101)),rows,volumes,idx.Stamp,SourceIdentity.PhysicalStamp(volumes),[]);
        var revision=new SourceRevision(Sha,snapshot.PhysicalSourceStamp);
        using var catalog=new CinematicCutsceneCatalog(budget);
        var actions=new Dictionary<(int,int),CinematicActionReference>();
        MovieActorRoleReverseIndex? scoped=null;
        foreach(var p in Pins)
        {
            var row=rows.Single(r=>r.Ordinal==p.Ordinal);
            var bytes=Read(volumes.Single(v=>v.Package==p.Package),p.Offset,p.Size,p.Digest);
            var id=new ResourceIdentity(Sha,p.Ordinal);
            var tail=Hash(bytes.AsSpan(p.Trailer));
            _=MovieCinematicBulkIndex.ParseOuterReferences(bytes,out int body);
            Check(MovieCinematicBulkIndex.FindTrailer(bytes,body,token)==p.Trailer,"exact trailer");
            var aliases=MovieAliasEvidenceReader.ReadTrailer(bytes.AsMemory(p.Trailer),id,revision,p.Trailer,
                [new(row.VolumeName,p.Offset,p.Size,p.Digest)],token);
            MovieAliasEntry? Resolve(ulong key)=>aliases.Resolve(key) is {Status:MovieAliasResolutionStatus.Unique,Candidates:[var entry]}?entry:null;
            var frames=MovieCinematicBulkIndex.FindActions(new(),bytes,body,p.Trailer,token,out _,out int rejected);
            Check(rejected==0&&frames.Count==(p.Ordinal==232613?26:p.Ordinal==232195?66:2),"qualified animation frames");
            var projected=frames.Select(a=>{
                var k=a.StoredAliasKeys!.Value;
                return new CinematicActionReference(id,p.Digest,a.StartOffset,a.EndOffset,Hash(a.EncodedAction.Span),
                    a.StoredScriptName,k,a.AnimationReference!.Value,null,new(false,null,"Unloaded"),
                    aliases.Resolve(k.Primary).Status,Resolve(k.Primary),Resolve(k.Secondary),Resolve(k.ParentEntity),null,p.Trailer,tail);
            }).ToArray();
            foreach(var a in projected)actions.Add((p.Ordinal,a.ActionStart),a);
            if(p.Ordinal==232613)catalog.CollectScript(revision,id,p.Digest,body,p.Trailer,tail,bytes,projected,0,token);
            if(p.Ordinal==129357)
            {
                // Only the clip availability is stubbed for this reverse-index projection.
                // The script, action, alias and trailer are the independently authenticated originals.
                var frame=frames.Single(a=>a.StartOffset==731);
                var keys=frame.StoredAliasKeys!.Value;
                scoped=MovieActorRoleReverseIndex.Build(revision,[new(id,revision,
                    new(id,frame.StartOffset,frame.EndOffset-frame.StartOffset),new(id,p.Trailer,bytes.Length-p.Trailer),
                    new(row.VolumeName,row.Offset,p.Size,p.Digest),frame,Hash(frame.EncodedAction.Span),tail,
                    aliases.Resolve(keys.Primary),aliases.Resolve(keys.Secondary),new(ReferenceStatus.Unique,[new(Sha,33627)]),
                    new(ReferenceStatus.Unresolved,[]),true,false)]);
            }
        }

        var movie=catalog.Rows.Single(x=>x.Script.Ordinal==232613&&x.ListStart==16919&&x.ListEnd==60241);
        Check(movie.ExactIndexedAnimations.Count==22,"Fun Fair exact list");
        using var index=Create<MovieCinematicBulkIndex>(snapshot,new CinematicCandidateScope(3,[],0,0,"",idx.Stamp));
        using var registry=Create<CinematicRegistryRoleIndex>(snapshot,idx.Stamp,new HashSet<uint>(),
            new Dictionary<MovieScriptRoleIdentity,CinematicRegistryRoleEvidence>(),0L,0L,budget.Reserve(1,"fixture"),new CinematicAuthoredPathLedger(budget));
        using var compatibility=Create<CinematicRigCompatibilityIndex>(revision,0,
            new Dictionary<CinematicRigPairIdentity,CinematicRigCompatibility>(),0L,0L,0,0,0,0,"",budget.Reserve(1,"fixture"),
            Array.Empty<AssetMemoryBudget.Reservation>());
        var roles=new Roles();
        roles.Bind(snapshot,budget);
        Set(roles,"bulkMode",true);Set(roles,"bulkIndex",index);
        Set(roles,"registryRoleIndex",registry);Set(roles,"rigCompatibilityIndex",compatibility);
        var library=new Library();
        library.Bind(roles,budget);
        Control<RadioButton>(library,"BrowseByCutscene").IsChecked=true;
        Set(library,"projectedCinematic",index);Set(library,"projectedRegistry",registry);Set(library,"projectedCompatibility",compatibility);
        Library.CutsceneChoice[] scenes=[new(movie,1,1)];
        Set(library,"cutscenePage",scenes);

        long requested=0;
        var allowed=new Queue<long>();
        using var admission=AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((stage,n)=>{
            if(!allowed.TryDequeue(out long expected)||expected!=n||stage!=(n==IndexSize?"VerificationRead":"ArchiveRead"))
                throw new InvalidDataException("Unexpected placement read.");
            Interlocked.Add(ref requested,n);
        });
        await using(var outer=ArchiveSourceSession.Acquire(snapshot,budget.Reserve))
        {
            var list=Control<ListBox>(library,"CutsceneList");
            list.ItemsSource=scenes;list.SelectedIndex=0;
            var picker=Control<ListBox>(library,"Animations");
            picker.SelectedItem=picker.Items.Cast<Library.CutsceneActionChoice>().Single(a=>a.Action.ActionStart==30913);
            var placement=Control<CinematicPlacementInspector>(library,"CutscenePlacement");
            static Expander Exp(CinematicPlacementInspector host)=>Control<Expander>(host,"Placement");
            static string Text(CinematicPlacementInspector host,string field)=>Control<TextBlock>(host,field).Text;
            async Task Inspect(CinematicPlacementInspector host,int size)
            {
                Check(host.Visibility==Visibility.Visible&&!Exp(host).IsExpanded,"collapsed until requested");
                allowed.Enqueue(size);
                Exp(host).IsExpanded=true;
                while(Text(host,"Summary").StartsWith("Reading",StringComparison.Ordinal))await Task.Delay(5,token);
                host.Measure(new Size(320,240));host.Arrange(new Rect(0,0,320,host.DesiredSize.Height));
                Check(allowed.Count==0&&host.ActualHeight is > 0 and <= 230,"exact acquisition and bounded narrow layout");
            }
            Check(requested==0,"selection read nothing");
            long baseline=budget.UsedBytes;
            allowed.Enqueue(IndexSize);
            await Inspect(placement,102333);
            Check(Text(placement,"Summary").StartsWith("Stored address")&&Text(placement,"Values").Contains("-260.577")&&
                Text(placement,"Values").Contains("Head -6.858")&&Text(placement,"Values").Contains("no axes stored")&&
                Text(placement,"Origin").Contains("6EAF8C26FB4CDF67")&&Text(placement,"Origin").Contains("fallback")&&
                Text(placement,"Caution").Contains("unverified")&&!Control<Button>(library,"PreviewAnimation").IsEnabled,
                "verified address with absent scale, no preview");
            picker.SelectedIndex=-1;
            Check(!Exp(placement).IsExpanded&&Text(placement,"Values")==""&&budget.UsedBytes<=baseline,"selection retires address");
            library.Bind(null,null);
            var roleGrid=Control<DataGrid>(roles,"RoleRows");
            var roleHost=Control<CinematicPlacementInspector>(roles,"RolePlacement");
            void Choose(CinematicActionReference action)
            {
                Roles.BulkRow[] page=[new(action,[])];
                Set(roles,"pageRows",page);roleGrid.ItemsSource=page;roleGrid.SelectedItem=page[0];
            }
            var car=actions[(232195,19280)];
            Choose(car);
            await Inspect(roleHost,328682);
            Check(Text(roleHost,"Summary").Contains("Car")&&Text(roleHost,"Values").Contains("may move")&&
                Text(roleHost,"Origin").Contains("08761C1CEF909E91"),"direct car reference");
            Choose(actions[(232195,20713)]);
            await Inspect(roleHost,328682);
            Check(Text(roleHost,"Summary")=="No placement reference"&&!Text(roleHost,"Origin").Contains("08761C1CEF909E91"),
                "null reference clears previous actor");
            var broom=actions[(129357,731)];
            var use=scoped!.Uses.Single();
            Check(use.Placement==CinematicPlacementRequest.From(revision,broom),"same scoped and bulk action receipt");
            Set(roles,"bulkMode",false);
            Set(roles,"result",new MovieActorRoleIndexReadResult(scoped,1,1,[]));
            Roles.Row[] scopedRows=[new(use.StoredRoleName,use.ClipNativeId,use.Clip.Ordinal,use.Role.Script.Ordinal,
                use.ActionStart,use.StoredRelativeTo!,"Unknown",use)];
            Set(roles,"rows",scopedRows);
            roleGrid.ItemsSource=scopedRows;
            roleGrid.SelectedItem=scopedRows[0];
            await Inspect(roleHost,3934);
            Check(Text(roleHost,"Summary").StartsWith("Object reference")&&Text(roleHost,"Origin").Contains("9199A4384D3E8978")&&
                !Text(roleHost,"Values").Contains("Position"),"prop does not inherit actor's address");
            Set(roles,"bulkMode",true);
            Choose(broom with { ActionSha256 = new string('0',64) });
            await Inspect(roleHost,3934);
            Check(Text(roleHost,"Summary").Contains("could not be verified")&&Text(roleHost,"Origin")=="","mismatched action");
            Choose(broom);
            var receipt=CinematicPlacementRequest.From(revision,broom)!;
            var tiny=new AssetMemoryBudget(1);
            try { using var failed=await CinematicPlacementInspection.ReadAsync(snapshot,receipt,tiny,token); throw new Exception("budget"); }
            catch(ArchiveException e)when(e.Code=="AssetMemoryLimit"){Check(tiny.UsedBytes==0,"budget denial");}
            try { using var failed=await CinematicPlacementInspection.ReadAsync(snapshot,receipt with {Revision=revision with {PhysicalSourceStamp="old"}},budget,token);throw new Exception("stale"); }
            catch(InvalidDataException){}
            long beforeCancel=budget.UsedBytes;
            using var admitted=new ManualResetEventSlim(false);
            allowed.Enqueue(3934);
            using(AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_,_)=>admitted.Set()))
            {
                Exp(roleHost).IsExpanded=true;
                Check(admitted.Wait(TimeSpan.FromSeconds(5),token),"admitted cancellation");
                Choose(car);
                while(budget.UsedBytes!=beforeCancel)await Task.Delay(5,token);
                await roleHost.Dispatcher.InvokeAsync(()=>{},System.Windows.Threading.DispatcherPriority.Background,token);
                Check(!Exp(roleHost).IsExpanded&&Text(roleHost,"Origin")==""&&Text(roleHost,"Summary")=="","late result suppressed");
            }
            roles.Bind(null);
            Check(allowed.Count==0&&requested==IndexSize+102333+2*328682+3*3934,"exact requested bytes");
        }
        catalog.Dispose();fixtures.Dispose();registry.Dispose();compatibility.Dispose();
        Check(budget.UsedBytes==0,"release");
        Console.WriteLine($"PASS unshown WPF Fun Fair, car, null, broom, mismatch, cancel, stale, budget. Fixture 10899998 + production {requested} bytes. Peak {budget.PeakBytes}, final {budget.UsedBytes}.");
    }

}

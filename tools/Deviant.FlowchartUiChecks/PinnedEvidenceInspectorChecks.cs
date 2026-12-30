using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;
using Match = Deviant.Browser.FlowchartAccessMatch;

// Opt-in only. The fixture verifies its own selected rows before the production acquisition pass.
// Each opt-in mode exposes only its approved rows. Discovery chooses associations within that scope.
internal static partial class PinnedEvidenceInspectorChecks
{
    private const int IndexBytes = 10_465_049, PayloadBytes = 1_660_901;
    private const string IndexSha = "e1a97a33ae8c9e651266dc2370aa5e18b64db697bc83b77f16c84031b62c36a4";
    private sealed record Pin(int Ordinal, uint Type, uint Id, uint Package, int Offset, int Size, string Sha);
    private sealed record Chapter(string Code, string Context, ulong Active, ulong Saved, ulong ScriptOwner,
        int VariableCount, Pin Menu, Pin Gui, Pin Variables, Pin Script)
    {
        public Pin[] Pins => [Menu, Gui, Variables, Script];
    }

    private static readonly Chapter[] Chapters =
    [
        new("07K", "961660e8-5056-4b12-a4b1-d9d47f253940", 0xcb7b9a539c805a61, 0x27f602bd27e120bd,
            0x516c2a3d2a00ba28, 76,
            new(137591,18002,163,11,308615168,688536,"73441704557ee1dd1e90c9325417941a745ce6c6962a82da95f33291ecfc7ee4"),
            new(292,19000,7387,0,2007040,2694,"7ba3449c8c1db8bed8e5386fb633abf31bca6ad62fb466e2ec6add78d4a57d65"),
            new(256,19000,7449,0,1466368,24359,"d1b5298e6a0c99725c7a2e24ea2716e650c67e1875c3ff17f60454f35ebd7770"),
            new(137263,63,1097,11,275357696,97280,"1dfc4735f1e41c81b9f75b87449aa72424179c8362b56ca6767a809a2f632702")),
        new("05M", "2bea2270-d13e-4ed9-9ea3-20451407404d", 0x2bb2740687151e12, 0x6c036b0502231f71,
            0x2e60a21556b10d82, 30,
            new(137593,18002,176,11,309434368,796661,"0f0324d0076d6369677418cae41f4abc95b8a782a7dce5e031575acf6a7839d6"),
            new(281,19000,7394,0,1961984,2692,"e372a2cf43222b1693bf8811c8e98995298bc9c73a291e087f28f659922ebbee"),
            new(245,19000,7443,0,1220608,11252,"6c935c8b93874b8bfad500a0f717c9392bd4f7b2c03170890c1e0397786a34c2"),
            new(137265,63,1099,11,275601408,37427,"0e562e6cbef4f769e7483b8d331df2c096fafae1b5195500ba3e9a00afc1cb69"))
    ];

    private const int Requested = 24_469_881;
    private const int Unique = IndexBytes + PayloadBytes;

    private sealed record Read(string Stage, string File, long At, long Bytes);
    private sealed class Guard(CancellationToken token,Pin[] approved,int allowance) : IObserver<KeyValuePair<string, object?>>
    {
        private readonly List<Read> remaining = [];
        private (string Stage, long Bytes)? pending;
        private bool rejected;
        public long Bytes { get; private set; }
        public int Count { get; private set; }
        public bool Complete => !rejected && remaining.Count == 0 && pending is null;
        public void Begin(Chapter c)
        {
            Require(Complete, "previous read ledger");
            if (Count == 0) remaining.Add(new("VerificationRead", "BigFile_PC.idx", 0, IndexBytes));
            foreach (var p in approved.Where(p => p.Type == 19000))
            {
                Add(p, 160);
                Add(p, p.Size);
            }
            Add(c.Script, c.Script.Size);
            foreach (var p in c.Pins) Add(p, p.Size);
        }

        private void Add(Pin p,int size)=>remaining.Add(new("ArchiveRead",
            IndexLayout.VolumeName("BigFile_PC",p.Package),p.Offset,size));

        public void BeginMessages(Chapter chapter)
        {
            Require(Complete&&approved.SequenceEqual(MessagePins),"completed message chapter ledger");
            foreach(var p in Scenes(chapter))Add(p,p.Size);
        }

        public void BeginRelated()
        {
            Require(Complete&&Count==14&&Bytes==RelatedChapterBytes&&approved.SequenceEqual(RelatedPins),
                "related scope requires the exact completed chapter ledger");
            foreach(var p in RelatedPins.Skip(4))
            {
                if(p.Type==19000)Add(p,160);
                Add(p,p.Size);
            }
        }

        public void Admit(string stage, long length)
        {
            token.ThrowIfCancellationRequested();
            if(rejected||pending!=null||length>allowance-Bytes||!remaining.Any(r=>r.Stage==stage&&r.Bytes==length))
            {
                rejected=true; // A UI error handler must not turn a refused read into an apparent success.
                throw new InvalidDataException("Unexpected or concurrent read request.");
            }
            pending = (stage, length);
        }

        public void OnNext(KeyValuePair<string, object?> item)
        {
            if (item.Value is not AssetLoadMeasurement m || m.RequestedBytes == 0) return;
            Require(pending == (m.Stage, m.RequestedBytes) &&
                remaining.Remove(new(m.Stage, m.RelativeSource ?? "", m.Offset, m.RequestedBytes)),
                $"unexpected measured extent {m.Stage} at {m.Offset}");
            pending = null;
            Bytes += m.RequestedBytes;
            Count++;
        }
        public void OnCompleted() { }
        public void OnError(Exception error) => throw new InvalidDataException("Measurement error", error);
    }

    internal static int Run(string desktop,string directory,bool related=false,bool messages=false)
    {
        Require(Environment.Is64BitProcess&&Path.IsPathFullyQualified(directory),"explicit 64-bit fixture");
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown};
        var assembly=Assembly.LoadFrom(Path.GetFullPath(desktop));
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri(
            $"pack://application:,,,/{assembly.GetName().Name};component/ControlStyles.xaml",UriKind.Absolute)});
        var type=assembly.GetType("Deviant.Desktop.FlowchartView",true)!;
        int exit=1;
        app.Dispatcher.BeginInvoke(async()=>{
            using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var view=(UserControl)Activator.CreateInstance(type)!;
            var window=new Window{ShowActivated=false,ShowInTaskbar=false,WindowStyle=WindowStyle.None,
                ResizeMode=ResizeMode.NoResize,WindowStartupLocation=WindowStartupLocation.Manual,
                Left=-16000,Top=-16000,Width=1050,Height=690,Content=view};
            bool activated=false;window.Activated+=(_,_)=>activated=true;
            try
            {
                var handle=Program.PrepareHidden(window);
                void CheckHost(){Program.RequireHidden(handle);Require(!activated,"foreground activation");}
                window.Show();CheckHost();
                await window.Dispatcher.InvokeAsync(CheckHost,DispatcherPriority.Loaded,deadline.Token);
                await Exercise(view,directory,CheckHost,deadline.Token,related,messages);
                CheckHost();Console.WriteLine("PASS real inspector, offscreen and never activated.");exit=0;
            }
            catch(Exception error){Console.Error.WriteLine(error);}
            finally{((IDisposable)view).Dispose();window.Close();app.Shutdown(exit);}
        });
        return app.Run();
    }

    private static async Task Exercise(UserControl view,string directory,Action checkHost,CancellationToken token,bool related,bool messages)
    {
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        var type=view.GetType();
        void Set(string key,object? value)=>type.GetField(key,flags)!.SetValue(view,value);
        object? Get(string key)=>type.GetField(key,flags)!.GetValue(view);
        void Invoke(string name,params object[] args)=>type.GetMethod(name,flags|BindingFlags.Public)!.Invoke(view,args);
        T Control<T>(string key) where T:FrameworkElement=>(T)view.FindName(key);
        var action=Control<Button>("InspectScriptEvidence");
        var panel=Control<Grid>("EvidencePanel");
        var list=Control<ListBox>("EvidenceList");
        var filter=Control<ComboBox>("EvidenceFilter");
        var search=Control<TextBox>("EvidenceSearch");
        var navigate=Control<Button>("GoToEvidenceNode");
        var hidden=Control<CheckBox>("ShowHiddenNodes");
        var summary=Control<TextBlock>("EvidenceStatus");
        var details=Control<TextBlock>("EvidenceSources");
        var initialToggle=hidden.IsChecked;
        var initialSound=Control<CheckBox>("Sounds").IsChecked;
        static void Click(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static string? Value(object item,string key)=>(string?)item.GetType().GetProperty(key)!.GetValue(item);
        IEnumerable<FlowchartAccessEvidence> AllWrites()=>((Array)Get("evidenceRows")!).Cast<object>().SelectMany(item=>
            (FlowchartAccessEvidence[])item.GetType().GetProperty("Writes")!.GetValue(item)!);
        Require(type.GetProperty("EvidenceProvider",flags)!.GetValue(view) is Delegate loader&&
            loader.Method==typeof(FlowchartEvidenceArchiveSource).GetMethod("InspectAsync")&&loader.Target==null&&
            !action.IsEnabled,"production provider must already be wired");
        var approved = messages ? MessagePins : related ? RelatedPins : Chapters.SelectMany(c=>c.Pins).ToArray();
        int unique=messages?15_997_112:related?RelatedUnique:Unique,requested=messages?34_999_613:related?RelatedCap:Requested;
        Require(approved.Length==(messages?28:related?7:8)&&approved.DistinctBy(p=>p.Ordinal).Count()==approved.Length&&
            IndexBytes+approved.Sum(p=>p.Size)==unique,"resource budget");
        if(related)Require(RelatedUnique+RelatedChapterBytes+SupplementalBytes==RelatedCap,"two-button read allowance");
        var budget=new AssetMemoryBudget(192L<<20);
        using var preflight=budget.Reserve(32L<<20,"Pinned menu and index preflight");
        var provider = new FileRevisionProvider();
        var indexPath = Path.Combine(directory, "BigFile_PC.idx");
        using var idx = SourceIdentity.OpenPinned(indexPath);
        var stamp = provider.Capture(idx, indexPath);
        Require(stamp is { Reliable: true, Length: IndexBytes }, "index stamp");
        var data = new byte[IndexBytes];
        await Deviant.Archives.ArchiveReader.ReadExactlyAsync(idx, data, 0, token);
        Require(Convert.ToHexStringLower(SHA256.HashData(data)) == IndexSha, "index digest");
        SourceIdentity.EnsureUnchanged(provider, idx, indexPath, stamp);

        // Retain only the exact locators. Count duplicate typed identities using
        // the same index bytes, without opening any unrelated volume or descriptor.
        var pins = approved.ToDictionary(p => (p.Type, p.Id));
        var rows = new Dictionary<int, ResourceRecord>();
        for (int at = IndexLayout.HeaderLength, ordinal = 0; at < data.Length; at += IndexLayout.RecordLength, ordinal++)
        {
            if ((ordinal & 2047) == 0) token.ThrowIfCancellationRequested();
            var key = (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at)),
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at + 8)));
            if (!pins.TryGetValue(key, out var p)) continue;
            var row = IndexLayout.ReadRecord(data.AsSpan(at, IndexLayout.RecordLength), ordinal, "BigFile_PC");
            Require(ordinal == p.Ordinal && row.Package == p.Package && row.Offset == p.Offset &&
                row.StoredSize == p.Size && rows.TryAdd(ordinal, row), "unique pinned locator");
        }
        Require(rows.Count == approved.Length, "complete pinned locator set");
        var declared = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(101));
        var header = data[28..101];
        var unknown = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(24));
        Array.Clear(data);
        data = [];

        var volumes = approved.Select(p=>p.Package).Distinct().Order().Select(pkg =>
        {
            var name = IndexLayout.VolumeName("BigFile_PC", pkg);
            var path = Path.Combine(directory, name);
            var info = provider.Capture(path);
            Require(info is { Exists: true, Reliable: true, Error: null }, "reliable selected volume");
            return new VolumeSource(pkg, name, path, info);
        }).ToArray();
        var snapshot = new ArchiveSnapshot(indexPath, IndexSha, IndexLayout.SupportedVersion, unknown, header,
            declared, rows.Values.ToArray(), volumes, stamp, SourceIdentity.PhysicalStamp(volumes), []);
        var revision = new SourceRevision(IndexSha, snapshot.PhysicalSourceStamp);
        var guard = new Guard(token,approved,requested-unique);
        using var listener = AssetLoadDiagnostics.Listener.Subscribe(guard);
        using var admission = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission(guard.Admit);
        var heldMenus = new Dictionary<int, byte[]>();
        try
        {
            // Authenticate every input before allowing either inspector button to read.
            foreach (var p in approved)
            {
                token.ThrowIfCancellationRequested();
                var volume = volumes.Single(v => v.Package == p.Package);
                using var handle = SourceIdentity.OpenPinned(volume.FilePath);
                SourceIdentity.EnsureUnchanged(provider, handle, volume.FilePath, volume.Stamp);
                Require(IndexLayout.InBounds(p.Offset, p.Size, volume.Stamp.Length), "payload bounds");
                var bytes = new byte[p.Size];
                try
                {
                    await Deviant.Archives.ArchiveReader.ReadExactlyAsync(handle, bytes, p.Offset, token);
                    Require(Convert.ToHexStringLower(SHA256.HashData(bytes)) == p.Sha, $"payload {p.Ordinal}");
                    SourceIdentity.EnsureUnchanged(provider, handle, volume.FilePath, volume.Stamp);
                    if (p.Type==18002)
                    {
                        heldMenus.Add(p.Ordinal, bytes);
                        bytes = [];
                    }
                }
                finally { Array.Clear(bytes); }
            }
            preflight.Dispose();
            await using var outer = ArchiveSourceSession.Acquire(snapshot, (n, category) => budget.Reserve(n, category));
            foreach (var c in Chapters.Where(c=>heldMenus.ContainsKey(c.Menu.Ordinal)))
            {
                long before = guard.Bytes;
                var menu = heldMenus[c.Menu.Ordinal];
                var chart = new FlowchartMenuReader().Read(menu, token: token);
                Require(chart.ChartIndex == 0 && chart.ChartCount == 1 && chart.MenuName == $"MENU_FLOWCHART_{c.Code}.gfx" &&
                    chart.InputSha256 == c.Menu.Sha, "selected chart");
                // Supply only the preverified menu selection to the real WPF control.
                // No discovery request, owner, script, or evidence is injected.
                Invoke("PrepareSource",snapshot);Set("localizationBudget",budget);Set("selectedMenuRecord",rows[c.Menu.Ordinal]);
                Set("selectedMenuBytes",menu);Set("chart",chart);Set("graphSession",null);
                Invoke("PublishChart");
                var session=Get("graphSession");
                Require(guard.Bytes==before&&action.IsEnabled&&list.Items.Count==0&&panel.Visibility==Visibility.Collapsed,
                    "no evidence before click");
                checkHost();
                guard.Begin(c);
                Click(action);
                while(Get("evidenceCancellation")!=null)await Task.Delay(10,token);
                await view.Dispatcher.InvokeAsync(checkHost,DispatcherPriority.Background,token);
                view.UpdateLayout();checkHost();
                Require(panel.IsVisible&&list.IsVisible&&list.ActualHeight>0&&list.Items.Count>0&&guard.Complete,
                    "no visible state list: "+summary.Text);
                var inspection=Get("evidenceResult") as FlowchartArchiveInspection??throw new Exception("No retained result.");
                long afterRead=guard.Bytes;
                async Task OpenEvent(string variable,string expected)
                {
                    search.Text=variable;
                    list.SelectedItem=list.Items.Cast<object>().Single(item=>Value(item,"Variable")==variable);
                    Require(Value(list.SelectedItem!,"EventId")==expected&&navigate.IsEnabled&&
                        details.Text.Contains(variable)&&details.Text.Contains("→ 2"),"mapped search "+expected);
                    Click(navigate);view.UpdateLayout();
                    Require(Equals(Get("selectedNode"),expected)&&Control<ScrollViewer>("EventInspector").IsVisible&&
                        panel.Visibility==Visibility.Collapsed,"mapped event details "+expected);
                    Click(action);search.Text="";
                    await view.Dispatcher.InvokeAsync(checkHost,DispatcherPriority.Background,token);
                    Require(ReferenceEquals(Get("evidenceResult"),inspection)&&panel.IsVisible,"no new discovery after navigation");
                }
                var d = inspection.Discovery;
                int groupCount=messages?17:4;
                Require(d.Status == FlowchartDiscoveryStatus.Matched && d.Coverage is
                    { Bundles: 1, Chunks: 2, IsPartial: false } && d.Coverage.BundleBytes == c.Script.Size&&
                    d.Coverage.SuppliedGroups==groupCount&&d.Coverage.Prefixes==groupCount&&
                    d.Coverage.PrefixBytes==160*groupCount&&d.Coverage.FullGroups==groupCount&&
                    d.Coverage.GroupBytes==approved.Where(p=>p.Type==19000).Sum(p=>p.Size),
                    $"discovery {c.Code}: {d.Status}, {d.Reason}");
                var result = inspection.Evidence ?? throw new InvalidDataException("Missing acquisition");
                var e = result.GetCurrent();
                Require(guard.Complete && e.FromArchive && e.Revision == revision && e.Sources.Count == 4 &&
                    c.Pins.All(p => e.Sources.Count(s => s.Identity.Ordinal == p.Ordinal && s.Id == p.Id &&
                        s.Type == p.Type && s.Extent == new SourceExtent(rows[p.Ordinal].VolumeName, p.Offset, p.Size, p.Sha)) == 1),
                    "production receipts");
                Require(e.ActiveContainer.Variables.Count == c.VariableCount &&
                    e.ActiveContainer.Owner == new FlowchartVariableOwner(c.Active, "") &&
                    e.ActiveReference.ObjectReference?.Target == e.ActiveContainer.Owner &&
                    e.SavedReference.ObjectReference?.Target == new FlowchartVariableOwner(c.Saved, "") &&
                    e.MenuLink.Owner == new FlowchartVariableOwner(0xa89927c5a6b56861, c.Context) &&
                    e.Scripts.Single().Declarations.Single().Owner.ObjectId == c.ScriptOwner &&
                    e.Scripts.Single().Chunk.Chunk.MemberPath == "script/chunk/0", "scoped bindings");
                void Node(string guid, string node) => Require(e.Accesses.Any(a =>
                    a.Operation == FlowchartVariableOperation.WriteInt && a.IntegerValue == 2 &&
                    a.Owner == e.ActiveContainer.Owner && a.Match == Match.SelectedNode && a.NodeId == node &&
                    a.VariableId == Guid.Parse(guid)), $"writer to node {node}");
                if (c.Code == "07K")
                {
                    var writes = e.Accesses.Where(a => a.Operation == FlowchartVariableOperation.WriteInt).ToArray();
                    var ids = writes.GroupBy(a => a.VariableId).ToArray();
                    Require(writes.Length == 99 && ids.Length == 75 &&
                        ids.Count(g => g.All(a => a.Match == Match.SelectedNode)) == 51 &&
                        ids.Count(g => g.All(a => a.Match == Match.ScriptOnly && a.NodeId is null)) == 24 &&
                        writes.Where(w => w.NodeId != null).Select(w => w.NodeId).Distinct().Count() == 51,
                        "Fun Fair evidence counts");
                    Node("ea1e0798-eecf-4dce-9a82-2a058a56fe66","54");
                    Node("e66915ab-0a8a-4b1c-9903-1e90fc5c56b9","46");
                    Require(list.Items.Count==24&&filter.SelectedIndex==0&&summary.Text.Contains("51 mapped")&&summary.Text.Contains("24 script-only"),
                        "script-only category is the first result");
                    var keys=ids.Where(g=>g.First().Match==Match.ScriptOnly).Select(g=>g.Key).ToHashSet();
                    var names=e.ActiveContainer.Variables.Where(v=>keys.Contains(v.Id)).Select(v=>v.Name).ToHashSet();
                    Require(names.Count==24&&names.SetEquals(list.Items.Cast<object>().Select(item=>Value(item,"Variable")!)),
                        "every script-only name appears once");
                    var query=names.OrderByDescending(x=>x.Length).First();
                    search.Text=query;
                    Require(list.Items.Count==1&&!navigate.IsEnabled&&Get("selectedNode")==null&&
                        details.Text.Contains(query)&&!string.IsNullOrWhiteSpace(Value(list.SelectedItem!,"Title")),"script-only search and source detail");
                    search.Text="";
                    filter.SelectedIndex=1;
                    Require(list.Items.Count==51,"mapped row count");
                    await OpenEvent("07K_huntersArrive","54");
                    await OpenEvent("07K_attackThreaten","46");
                    Console.WriteLine("PASS 99 writes, 75 IDs, 51 mapped, 24 script-only, nodes 54 and 46.");
                }
                else
                {
                    Node("396a8ace-91fb-48e1-ab6d-1d1a1ff3fc19","31");
                    Node("8bdff754-169d-43ee-88b3-ad141699d361","32");
                    var read = e.Accesses.Single(a => a.Operation == FlowchartVariableOperation.ReadBool &&
                        a.VariableId == Guid.Parse("16380b6e-3afd-4145-abef-9b5e264212ce"));
                    Require(read.Owner == new FlowchartVariableOwner(0x15d77ed32e94a855,"") &&
                        read.Match == Match.OtherOwner && new[] {true,false}.All(flag =>
                            e.Dispatches.Count(call => call.Guards is [{ Operation: "TEST" } g] &&
                                g.DirectCallResult == read.Call && g.Required == flag) == 1), "opposite guards");
                    Require(!AllWrites().Any(w=>w.VariableId==read.VariableId),"other-owner read excluded");
                    filter.SelectedIndex=1;
                    await OpenEvent("05M_magazine01","31");
                    await OpenEvent("05M_magazine02","32");
                    Console.WriteLine("PASS magazine 31 and 32, independent Boolean read and opposite guards.");
                }
                Require(budget.UsedBytes is > 0 and <= 16L << 20, "compact retention");
                Console.WriteLine($"{c.Code} scoped adapter: {guard.Bytes - before} requested, " +
                    $"{d.Coverage.PrefixBytes + d.Coverage.GroupBytes + d.Coverage.BundleBytes} discovery, " +
                    $"{e.Diagnostics.Count} diagnostics, {budget.UsedBytes} retained.");
                Require(guard.Bytes==afterRead&&guard.Complete&&Equals(session,Get("graphSession"))&&hidden.IsChecked==initialToggle&&
                    Control<CheckBox>("Sounds").IsChecked==initialSound&&Get("audio")==null&&Get("renderedSession")==null,
                    "search and navigation preserve session, hidden options, sound and read count");
                Require(AllWrites().All(w=>w.Operation is FlowchartVariableOperation.WriteBool or FlowchartVariableOperation.WriteInt&&
                    w.Match is Match.SelectedNode or Match.ScriptOnly),"state categories contain only eligible writes");
                if(related)await ExerciseRelated(view,result,guard,budget,checkHost,token);
                if(messages)await ExerciseMessages(view,c,result,guard,budget,checkHost,token);
                Invoke("CancelActivity");
                Require(!(bool)type.GetMethod("EvidenceCurrent",flags)!.Invoke(view,[e.Generation])!&&
                    panel.Visibility==Visibility.Collapsed&&list.Items.Count==0&&budget.UsedBytes==0,"cancel invalidates selection and releases result");
                try{result.GetCurrent();throw new Exception("Stale result retained.");}catch(ObjectDisposedException){}
                Set("selectedNode",null);
                Console.WriteLine($"PASS {c.Code} UI search, mapped navigation, cancellation, stale rejection, unchanged graph and audio.");
            }
        }
        finally { foreach (var bytes in heldMenus.Values) Array.Clear(bytes); }
        using var remaining=ArchiveSourceSession.TryAcquire(snapshot);
        Require(remaining==null,"no retained source leases");
        Require(guard.Complete && guard.Count == (messages?99:related?19:27) && guard.Bytes + unique == requested &&
            budget.UsedBytes == 0 && budget.PeakBytes <= 192L << 20, "read and memory accounting");
        Console.WriteLine($"PASS restricted snapshot only: {guard.Count} production reads, {guard.Bytes} production bytes " +
            $"+ {unique} fixture = {requested} requested, peak admission {budget.PeakBytes}, final {budget.UsedBytes}.");
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException("Pinned archive discovery: " + message);
    }
}

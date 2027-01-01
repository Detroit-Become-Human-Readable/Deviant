using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;

internal static partial class PinnedEvidenceInspectorChecks
{
    // Selected scene groups only. No global coverage is implied.
    private static readonly Pin[] Fugitives =
    [
        new(254,19000,7378,0,1402880,30800,"dfe39e86ab800985b723d49e08f6e936e671163f4d79099a569b02a6996b2dc8"),
        new(290,19000,7426,0,1998848,2696,"668a76425d187d04d4be501c1a100c60ae891c95731a916baed35a918234cba4"),
        new(757,19000,937,0,39331840,391057,"de935214ff2259025389c47e3faca49adb684f8f03e402815343a0dd0dcef61f"),
        new(768,19000,7139,0,39796736,28799,"0122e2d6241187d107ab46ca019a87793f55f90100b8c3a4e02b32d280f13678"),
        new(769,19000,7140,0,39827456,338155,"855c33a74f200a5ff4dd20659c4ec7925332c235257d452fd23b91718b6f6ae7"),
        new(770,19000,7128,0,40167424,140933,"08ac710b3bd7653baee82308ae9353ae09654231eea86b05e158b91399cf5a32"),
        new(771,19000,7141,0,40308736,225756,"bdf35b3831c452190ae58eb593cac4d6b9315b0474e99e3b46a541da9cbc83e1"),
        new(772,19000,7129,0,40536064,213771,"26e1a42a675220dd1eb565143df6702e48570e69bb65c4b5630850b1c0f047db"),
        new(773,19000,7138,0,40751104,255115,"9158db62913b637292c65589b7268528b4cb941a2534ef252da5662608e06a61"),
        new(774,19000,7130,0,41007104,59158,"c90d8167d655f8a4b68b87751fab2cb755854df28108e9bf252c41d0eb202f22"),
        new(137246,63,1080,11,274204672,128097,"02a74795162d78a48c4f0915af3a840959c70b245dbc716482e9a331e423fd3e"),
        new(137607,18002,183,11,317122560,1118000,"dc97fa3e6d35e79022f1040b346dc5f9571a97b64332b25eaf6f44a4069975ba"),
        new(175666,63,10,13,594458624,314489,"03de338e1ef8ffca37a596035f0d4384687fa324b1cca4397bd966dd78a24a62"),
        new(175668,63,884,13,594905088,420164,"a8c0a5e4a12fd88705ad6b06a9a93435a273adc5049a8aaf198a66a9b0829472"),
        new(175671,63,896,13,595474432,80799,"e6868d28cbb129dcffea70e6fbeefb09f93cd15b83d3c1eeea0bde53035fd036"),
        new(175672,63,897,13,595556352,735509,"a170255f108cbb67f570cb834b23825b9c273799a38c1e952de0313c33982a6e"),
        new(177850,63,885,13,1060042752,711844,"7572367d94745c5627938dbf112814ee018bb027d170b3ac6bd6b490f57d1d8a"),
        new(177851,63,898,13,1060755456,871901,"6a09fb5addf8bd2e2a1ee50e66afe703fa67b2225c6a838cd8b001ace0f0aac1"),
        new(182524,63,886,13,1552400384,302818,"616f5c028a17b8ca77b468680135ca4d734f6242b81f6b6c25bb1d5a2f118f13"),
        new(182525,63,895,13,1552703488,897940,"fe3c4f173c47e6f2e31b7885801a9685114adc6f35bf41e2b12bded83a66dc73"),
    ];

    internal static int RunHandlers(string desktop, string directory)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var assembly = Assembly.LoadFrom(Path.GetFullPath(desktop));
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml", UriKind.Absolute)
        });
        var type = assembly.GetType("Deviant.Desktop.FlowchartView", true)!;
        app.Dispatcher.BeginInvoke(async () =>
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try { await VerifyHandlers(directory, type, stop.Token); app.Shutdown(0); }
            catch (Exception e) { Console.Error.WriteLine(e); app.Shutdown(1); }
        });
        return app.Run();
    }

    private static async Task VerifyHandlers(string directory, Type type, CancellationToken token)
    {
        string path = ArchiveReader.ResolveIndex(directory);
        Require(new FileInfo(path).Length == IndexBytes, "index length");
        long charged = 2 * IndexBytes;
        using var cap = AssetLoadDiagnostics.UseAdditionalArchiveReadAdmission((_, n) =>
        {
            token.ThrowIfCancellationRequested();
            if (n <= 0 || Interlocked.Add(ref charged, n) > 128L << 20) throw new InvalidDataException("Read limit.");
        });
        var full = await new ArchiveReader().OpenAsync(path, cancellationToken: token);
        Require(full.IndexContentId == IndexSha && full.IndexStamp.Reliable, "index pin");
        var budget = new AssetMemoryBudget(192L << 20);
        foreach (var pins in new[] { Fugitives }.Concat(Chapters.Select(c => c.Pins.Concat(Scenes(c)).ToArray())))
        {
            var menu = pins.Single(p => p.Type == 18002);
            var update = pins.Single(p => p.Type == 63 && p.Package == 11);
            byte[] bytes = [];
            foreach (var pin in pins)
            {
                var record = full.Records[pin.Ordinal];
                Require((record.Type,record.Id,record.Package,record.Offset,record.StoredSize) ==
                    (pin.Type,pin.Id,pin.Package,(long)pin.Offset,(long)pin.Size), "locator");
                var volume = full.Volumes.Single(v => v.Package == pin.Package);
                using var handle = SourceIdentity.OpenPinned(volume.FilePath);
                var provider = new FileRevisionProvider();
                SourceIdentity.EnsureUnchanged(provider, handle, volume.FilePath, volume.Stamp);
                if (Interlocked.Add(ref charged, pin.Size) > 128L << 20) throw new InvalidDataException("Read limit.");
                var raw = new byte[pin.Size];
                await ArchiveReader.ReadExactlyAsync(handle, raw, pin.Offset, token);
                SourceIdentity.EnsureUnchanged(provider, handle, volume.FilePath, volume.Stamp);
                Require(Convert.ToHexStringLower(SHA256.HashData(raw)) == pin.Sha, "payload " + pin.Ordinal);
                if (pin == menu) bytes = raw;
                if (pin == update) CheckRegistration(raw, pin, full, token);
                if (pin.Ordinal == 177851) CheckWrapper(raw, pin, full, token);
            }
            var snapshot = full with { Records = pins.Select(p => full.Records[p.Ordinal]).OrderBy(r => r.Ordinal).ToArray() };
            var view = (UserControl)Activator.CreateInstance(type)!;
            try { await ExerciseHandlers(snapshot, menu, bytes, view, budget, token); }
            finally { ((IDisposable)view).Dispose(); }
            Require(budget.UsedBytes == 0, "retained inspection");
        }
        Console.WriteLine($"PASS unshown WPF, charged {charged}, peak {budget.PeakBytes}, final {budget.UsedBytes}.");
    }

    private static async Task ExerciseHandlers(ArchiveSnapshot snapshot, Pin menu, byte[] bytes, UserControl view,
        AssetMemoryBudget budget, CancellationToken token)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = view.GetType();
        object? Get(string key) => type.GetField(key, flags)!.GetValue(view);
        void Set(string key, object? value) => type.GetField(key, flags)!.SetValue(view, value);
        T Control<T>(string name) where T : FrameworkElement => (T)view.FindName(name);
        void Click(string key) => Control<Button>(key).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task Wait(string key)
        {
            while (Get(key) != null) await Task.Delay(10, token);
            view.Measure(new Size(1050, 690));
            view.Arrange(new Rect(0, 0, 1050, 690));
            view.UpdateLayout();
        }
        type.GetMethod("PrepareSource", flags)!.Invoke(view, [snapshot]);
        Set("localizationBudget", budget);
        Set("selectedMenuRecord", snapshot.Records.Single(r => r.Ordinal == menu.Ordinal));
        Set("selectedMenuBytes", bytes);
        Set("chart", new FlowchartMenuReader().Read(bytes, token: token));
        type.GetMethod("PublishChart", flags)!.Invoke(view, null);
        var graph = Get("graphSession");
        var toggle = Control<CheckBox>("ShowHiddenNodes").IsChecked;
        Click("InspectScriptEvidence");
        await Wait("evidenceCancellation");
        var existing = (Get("evidenceResult") as FlowchartArchiveInspection)?.Evidence ??
            throw new Exception(Control<TextBlock>("EvidenceStatus").Text);
        var retained = budget.UsedBytes;
        var filter = Control<ComboBox>("EvidenceFilter");
        var terms = Control<TextBox>("EvidenceSearch");
        var status = Control<TextBlock>("HandlerStatus");
        var list = Control<ListBox>("EvidenceList");
        filter.SelectedItem = Control<ComboBoxItem>("HandlerFilter");
        Require(Get("handlers") == null && budget.UsedBytes == retained, "implicit search");
        Click("CheckHandler");
        await Wait("handlerRequest");
        FlowchartHandlerInspection Current() => Get("handlers") as FlowchartHandlerInspection ?? throw new Exception(status.Text);
        var template = Current().Template;
        Require(template.Methods.Count == (menu.Ordinal switch { 137607 => 97, 137591 => 74, _ => 28 }), "method count");
        Require(template.Methods.All(m => m.Name != "StartRunForYourLife"), "listener became a method");
        var small = new AssetMemoryBudget(1);
        try { using var invalid = await FlowchartHandlerInspection.OpenAsync(snapshot, existing, small, token);
            throw new Exception("Ignored memory limit."); }
        catch (ArchiveException) { Require(small.UsedBytes == 0, "limit cleanup"); }
        foreach (string method in menu.Ordinal switch
        {
            137607 => new[] { "MARKET_HOLD_UP_INSISTED", "MARKET_HOLD_UP_KARA_SHOTTED", "MARKET_HOLD_UP_CASHIER_CONVINCED" },
            137591 => ["HUNT_START"],
            _ => ["MARKUS_ENTERED_IN_BOAT"]
        })
        {
            terms.Text = method.ToLowerInvariant();
            Require(list.Items.Count == 1 && list.SelectedIndex == 0, "selection " + method);
            var selected = template.Methods.Single(m => m.Name == method);
            Click("CheckHandler");
            await Wait("handlerRequest");
            var report = Current().Report ?? throw new Exception(status.Text);
            Require(report.Selected == selected && report.BundleBytes <= 4 << 20, "selected page");
            if (menu.Ordinal == 137607)
            {
                Require(report.More && report.Bundles == 7 && report.BundleBytes == 3463563 &&
                    report.Scripts == 74 && report.References.Count == 0 &&
                    status.Text.Contains("more available"), "first page " + status.Text);
                try { using var invalid = await Current().FindAsync(snapshot, template.Methods.First(), budget, true, token);
                    throw new Exception("Accepted foreign cursor."); }
                catch (InvalidDataException) { }
                Click("CheckHandler");
                await Wait("handlerRequest");
                report = Current().Report!;
                Require(!report.More && report.Pages == 2 && report.Bundles == 8 &&
                    report.BundleBytes == 4335464 && report.Scripts == 96, "continuation " + status.Text);
                try { using var third = await Current().FindAsync(snapshot, selected, budget, true, token);
                    throw new Exception("Exceeded two-page limit."); }
                catch (InvalidDataException) { }
            }
            bool omitted = method is "MARKET_HOLD_UP_INSISTED" or "MARKET_HOLD_UP_KARA_SHOTTED";
            Require(Control<Button>("CheckHandler").ActualWidth > 0 && list.ActualHeight >= 98, "inspector layout");
            var details = Control<TextBlock>("EvidenceDetails").Text;
            var sources = Control<TextBlock>("EvidenceSources").Text;
            Require(!details.Contains("unreachable") && !sources.Contains('<') &&
                !Control<Button>("GoToEvidenceNode").IsEnabled && sources.Contains(template.Id.ToString()), "safe source");
            if (omitted) Require(report.Analyzed == 0 && report.References.Count == 0 && details.Contains("scripts checked"), "scope wording");
            else
            {
                var (ordinal, proto, title) = menu.Ordinal switch
                {
                    137607 => (177851, "58/proto/0/0/88", "zHoldup"),
                    137591 => (233183, "0/proto/0/0/91", "04 - HUNT (RIP)"),
                    _ => (211301, "2/proto/0/0/30", "Intro_Boat")
                };
                var r = report.References.Single(r => r.Source.Chunk.Ordinal == ordinal &&
                    r.Call.Invoke.Prototype.MemberPath == "script/chunk/" + proto);
                Require(r.Update.Target == template.Owner && r.Call is { Activate.Pc: 12, Lookup.Pc: 18,
                    Test.Pc: 19, Invoke.Pc: 24 } && sources.Contains(title) && sources.Contains(ordinal.ToString()),
                    "caller " + sources);
            }
            Console.WriteLine($"PASS {template.Methods.Count} registered, {method}, {report.References.Count} references, {status.Text}, {report.BundleBytes} bytes.");
        }
        var prior = Current();
        filter.SelectedIndex = 0;
        try { _ = prior.Template; throw new Exception("Stale result."); } catch (ObjectDisposedException) { }
        Require(Get("handlers") == null && budget.UsedBytes == retained && graph == Get("graphSession") &&
            Control<CheckBox>("ShowHiddenNodes").IsChecked == toggle, "graph or reservation changed");
        if (menu.Ordinal != 137607)
        {
            filter.SelectedItem = Control<ComboBoxItem>("MessageFilter");
            terms.Clear();
            Click("CheckLinkedMessages");
            await Wait("messageCancellation");
            var linked = (Get("messageInspection") as FlowchartMessageInspection)?.GetCurrent()
                ?? throw new Exception(Control<TextBlock>("MessageStatus").Text);
            Require(linked.Entries.Count == (menu.Ordinal == 137591 ? 98 : 3), "linked message count");
            if (menu.Ordinal == 137591)
            {
                var listener = linked.Entries.Single(e => e.Name == "StartRunForYourLife");
                Require(listener.Kind == FlowchartMessageKind.Listener && listener.Call.Extent.Offset == 9423 &&
                    listener.Source.Chunk.Ordinal == 233183 && listener.Handler != null, "separate listener");
            }
            Console.WriteLine($"PASS {linked.Entries.Count} existing linked message sites, separate from methods.");
        }
        filter.SelectedItem = Control<ComboBoxItem>("HandlerFilter");
        Require(Get("messageInspection") == null && budget.UsedBytes == retained, "linked message release");
        Click("CheckHandler");
        Click("CheckHandler");
        for (int i = 0; i < 150 && budget.UsedBytes != retained; i++) await Task.Delay(10, token);
        Require(Get("handlers") == null && budget.UsedBytes == retained, "cancelled result published");
    }

    private static (Lua51ChunkDocument Chunk, Lua51OperandEvidence Data) Decode(byte[] raw, Pin pin,
        ArchiveSnapshot source, int chunk, CancellationToken token)
    {
        var id = new ResourceIdentity(IndexSha, pin.Ordinal);
        var decoded = new ScriptBundleInspectionReader().Read(raw, id, new(IndexSha, source.PhysicalSourceStamp),
            new(id, 0, raw.Length), [new(source.Records[pin.Ordinal].VolumeName, pin.Offset, raw.Length, pin.Sha)],
            chunk, null, null, token).LuaChunk!;
        return (decoded.Value!, Lua51OperandReader.Read(decoded, token: token));
    }

    private static void CheckRegistration(byte[] raw, Pin pin, ArchiveSnapshot source, CancellationToken token)
    {
        var (chunk, data) = Decode(raw, pin, source, 0, token);
        var owner = new FlowchartVariableOwner(Convert.ToUInt64(chunk.RootPrototype.SourceName.DisplayText.Substring(1,16),16), "");
        var template = FlowchartHandlerReader.Register(chunk, data, owner, token);
        var first = template.Methods.First();
        var field = data.ClosureFields.Single(f => f.Site == first.Assignment);
        foreach (var invalid in new[] { data with { ClosureFields = [.. data.ClosureFields, field] },
            data with { ClosureFields = data.ClosureFields.Where(f => f != field).ToArray() },
            data with { Calls = [.. data.Calls, data.Calls.Single(c => c.Site == template.Registration)] } })
        {
            try { FlowchartHandlerReader.Register(chunk, invalid, owner, token); throw new Exception("Ambiguous template."); }
            catch (InvalidDataException) { }
        }
    }

    private static void CheckWrapper(byte[] raw, Pin pin, ArchiveSnapshot source, CancellationToken token)
    {
        var (_, data) = Decode(raw, pin, source, 58, token);
        var calls = data.Calls.Where(c => c.Site.Prototype.MemberPath == "script/chunk/58/proto/0/0/88")
            .OrderBy(c => c.Site.Pc).ToArray();
        var method = new FlowchartHandler("MARKET_HOLD_UP_CASHIER_CONVINCED", calls[0].Site, calls[0].Site.Prototype);
        var owner = new FlowchartVariableOwner(0x3b8fc96e9c1261e3, "");
        var template = new FlowchartTemplate(Guid.Parse("1e32b42e-c6b5-4941-9179-0e2d4ee97a4f"), owner, calls[0].Site, [method]);
        int Find(FlowchartTemplate selected, params Lua51CallSite[] sites) =>
            FlowchartHandlerReader.Find(data with { Calls = sites }, selected, method, token).Count;
        var invoke = calls[2];
        Require(Find(template, calls) == 1 && Find(template with { Id = Guid.Empty }, calls) == 0 &&
            Find(template with { Owner = owner with { Context = "other" } }, calls) == 0 &&
            Find(template with { Owner = new(1, "") }, calls) == 0 &&
            Find(template, calls[0], calls[1], invoke with { Conditions = [] }) == 0 &&
            Find(template, calls[0], calls[1], invoke with { Conditions = [invoke.Conditions[0] with { Required = false }] }) == 0 &&
            Find(template, calls[0], calls[1], invoke with { Arguments = calls[0].Arguments }) == 0 &&
            Find(template, calls[0], calls[1], calls[1], invoke) == 0, "unverified caller accepted");
    }
}

using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Desktop;

internal static class StartupPresentationDiagnosticChecks
{
    internal static void Run()
    {
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            Console.WriteLine("PASS " + label);
        }

        Check(!StartupPresentationDiagnostic.IsRequested([]), "startup diagnostic off by default");
        Check(!StartupPresentationDiagnostic.IsRequested(["--diagnose-startup-presentation=1", "--Diagnose-Startup-Presentation"]), "startup diagnostic requires exact argument");
        Check(StartupPresentationDiagnostic.IsRequested(["other", "--diagnose-startup-presentation"]), "startup diagnostic explicit opt-in");

        var tabs = new TabControl();
        var home = new Grid();
        const string marker = "PRIVATE_PATH_SENTINEL";
        var library = new TabItem { Header = marker, Content = home };
        var characters = new TabItem { Header = marker, Content = new Grid() };
        var other = new TabItem { Header = marker, Content = marker };
        tabs.Items.Add(library); tabs.Items.Add(characters); tabs.Items.Add(other);
        tabs.SelectedItem = library;
        home.Measure(new Size(450, 275)); home.Arrange(new Rect(0,0,450,275));
        string State(WindowPlacement.InitialResult? result = null) =>
            StartupPresentationDiagnostic.Snapshot(tabs, library, characters, home, result);
        string before = State();
        Check(before.Contains("tab=Library;content=SelectedTab;homeVisibility=Visible"), "selected Library uses actual selected content");
        Check(before.Contains("homeConnected=False") && before.Contains("homeLoaded=False"), "unshown Home correctly disconnected");
        Check(before.Contains("homeSize=450x275") && before.Contains("homeMeasureValid=True") && before.Contains("homeArrangeValid=True"), "actual measured Home dimensions and valid layout");
        tabs.SelectedItem = characters; home.Visibility = Visibility.Collapsed;
        Check(State().Contains("tab=Characters;content=SelectedTab;homeVisibility=Collapsed"), "characters and collapsed Home classified independently");
        tabs.SelectedItem = other;
        Check(State().Contains("tab=Other;content=SelectedTab") && !State().Contains(marker), "unknown content is allowlisted, never copied");
        tabs.SelectedIndex = -1;
        Check(State().Contains("tab=None;content=None"), "missing selection represented without inference");
        Check(State(WindowPlacement.InitialResult.AlreadyFits).EndsWith("placement=AlreadyFits"), "skipped placement represented");
        Check(State(WindowPlacement.InitialResult.Applied).EndsWith("placement=Applied"), "applied placement represented");
        var unshown = new Window();
        Check(WindowPlacement.ApplyInitial(unshown) == WindowPlacement.InitialResult.NativeBoundsUnavailable, "missing native handle branch returned without showing window");

        string scratch = Path.Combine(Path.GetTempPath(), "deviant-startup-presentation-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            var log = new LocalDiagnosticLog(scratch, "synthetic-startup-check", maximumFileBytes: 16384);
            try
            {
                using (var probe = new StartupPresentationDiagnostic(log))
                {
                    int captures = 0;
                    string Capture() { captures++; return State(); }
                    probe.Record(StartupPresentationPhase.Attached, Capture);
                    probe.Record(StartupPresentationPhase.Attached, Capture);
                    probe.Record(StartupPresentationPhase.HomeAfter, Capture);
                    probe.Record((StartupPresentationPhase)999, Capture);
                    probe.Record(StartupPresentationPhase.SourceInitialized, Capture);
                    probe.Record(StartupPresentationPhase.Placement, () => State(WindowPlacement.InitialResult.AlreadyFits));
                    probe.Record(StartupPresentationPhase.Loaded, Capture);
                    probe.Record(StartupPresentationPhase.ContentRendered, () => throw new InvalidOperationException(marker));
                    probe.Record(StartupPresentationPhase.ShowReturned, Capture);
                    Check(probe.Record(StartupPresentationPhase.HomeBefore, Capture), "first Home attempt receives sample token");
                    probe.Record(StartupPresentationPhase.HomeAfter, Capture);
                    Check(!probe.Record(StartupPresentationPhase.HomeBefore, Capture), "later Home attempts cannot supply the first after sample");
                    probe.Record(StartupPresentationPhase.HomeAfter, Capture);
                    probe.Record(StartupPresentationPhase.Closed, Capture);
                    Check(captures == 7, "duplicate, out-of-order and unknown events never sample");
                    probe.Dispose();
                    probe.Record(StartupPresentationPhase.Attached, Capture);
                    Check(captures == 7, "disposed observer never samples");
                }
                log.FlushAsync().GetAwaiter().GetResult();
                Check(log.DroppedRecords == 0 && log.LastWriteError is null, "bounded local log flushed all events");
            }
            finally { log.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            var path = Path.Combine(scratch, "diagnostics-0.jsonl");
            var lines = File.ReadAllLines(path);
            var records = lines.Select(x=>JsonSerializer.Deserialize<WorkflowDiagnosticEvent>(x)!).ToArray();
            Check(records.Length == 11 && records.All(r=>r.Operation=="Application.StartupPresentation"), "bounded 9 lifecycle observations plus start/complete");
            Check(records.Select(r => r.OperationId).Distinct().Count() == 1, "one correlated operation across lifecycle");
            Check(records.Zip(records.Skip(1)).All(pair=>pair.First.ElapsedMilliseconds <= pair.Second.ElapsedMilliseconds) && records.All(r=>r.Timestamp != default), "every observation timestamped with monotonic elapsed time");
            Check(records.Single(r=>r.Phase=="ContentRendered").Unit=="snapshot=unavailable", "failed snapshot is nonfatal and redacted");
            Check(records.Single(r=>r.Phase=="Placement").Unit!.EndsWith("placement=AlreadyFits"), "actual placement receipt included");
            Check(Array.FindIndex(records,r=>r.Phase=="HomeBefore") < Array.FindIndex(records,r=>r.Phase=="HomeAfter"), "before and after ordered");
            Check(records.All(r=>r.AssetKey is null && r.MaterialKey is null && r.Exception is null) && !lines.Any(x=>x.Contains(marker)), "no private strings/assets/exception details recorded");
            File.Delete(path);
        }
        finally { if (Directory.Exists(scratch) && !Directory.EnumerateFileSystemEntries(scratch).Any()) Directory.Delete(scratch); }
    }
}
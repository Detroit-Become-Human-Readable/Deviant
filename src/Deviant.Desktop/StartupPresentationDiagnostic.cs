using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;

namespace Deviant.Desktop;

internal enum StartupPresentationPhase
{
    Attached, SourceInitialized, Placement, Loaded, ContentRendered, ShowReturned, HomeBefore, HomeAfter, Closed,
    RefreshRequested, RefreshSkipped, RefreshUnavailable
}

/// <summary>Opt-in observation only. No frame sampling, automatic navigation, layout or rendering requests.</summary>
internal sealed class StartupPresentationDiagnostic : IDisposable
{
    private readonly WorkflowDiagnosticOperation operation;
    private readonly HashSet<StartupPresentationPhase> recorded = [];
    private bool disposed;

    internal static bool IsRequested(IEnumerable<string> args) =>
        args.Contains("--diagnose-startup-presentation", StringComparer.Ordinal);

    internal StartupPresentationDiagnostic(LocalDiagnosticLog log) =>
        operation = log.Begin("Application.StartupPresentation");

    internal bool Record(StartupPresentationPhase phase, Func<string> snapshot)
    {
        if (disposed || !Enum.IsDefined(phase) ||
            phase == StartupPresentationPhase.HomeAfter && !recorded.Contains(StartupPresentationPhase.HomeBefore) ||
            !recorded.Add(phase)) return false;
        // A diagnostic failure must not affect initialization or leak exception paths.
        string data;
        try { data = snapshot(); }
        catch (Exception) { data = "snapshot=unavailable"; }
        operation.Progress(phase.ToString(), unit: data);
        return true;
    }

    internal static string Snapshot(TabControl tabs, TabItem library, TabItem characters, FrameworkElement home,
        WindowPlacement.InitialResult? placement = null)
    {
        string tab = ReferenceEquals(tabs.SelectedItem, library) ? "Library" :
            ReferenceEquals(tabs.SelectedItem, characters) ? "Characters" :
            tabs.SelectedItem is null ? "None" : "Other";
        string content = tabs.SelectedContent is null ? "None" :
            tabs.SelectedItem is TabItem selected && ReferenceEquals(selected.Content, tabs.SelectedContent) ? "SelectedTab" : "Other";
        // Never record content objects, names, headers, file paths, assets or user strings.
        return FormattableString.Invariant($"tab={tab};content={content};homeVisibility={home.Visibility};homeVisible={home.IsVisible};homeConnected={PresentationSource.FromVisual(home) is not null};homeLoaded={home.IsLoaded};homeSize={home.ActualWidth:0.##}x{home.ActualHeight:0.##};homeMeasureValid={home.IsMeasureValid};homeArrangeValid={home.IsArrangeValid};placement={placement?.ToString() ?? "NotSampled"}");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        operation.Complete();
        operation.Dispose();
    }
}

public partial class AudioWindow
{
    private StartupPresentationDiagnostic? startupPresentationDiagnostic;

    internal void EnableStartupPresentationDiagnostic(LocalDiagnosticLog log)
    {
        if (startupPresentationDiagnostic is not null) return;
        startupPresentationDiagnostic = new(log);
        Loaded += OnStartupPresentationLoaded;
        ContentRendered += OnStartupPresentationRendered;
        Closed += OnStartupPresentationClosed;
        RecordStartupPresentation(StartupPresentationPhase.Attached);
    }

    internal bool RecordStartupPresentation(StartupPresentationPhase phase, WindowPlacement.InitialResult? placement = null)
    {
        if (startupPresentationDiagnostic is not { } diagnostic) return false;
        return diagnostic.Record(phase,
            () => StartupPresentationDiagnostic.Snapshot(WorkspaceTabs, LibraryTab, CharactersTab, HomeHost, placement));
    }

    private void OnStartupPresentationLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnStartupPresentationLoaded;
        RecordStartupPresentation(StartupPresentationPhase.Loaded);
    }

    private void OnStartupPresentationRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnStartupPresentationRendered;
        RecordStartupPresentation(StartupPresentationPhase.ContentRendered);
    }

    private void OnStartupPresentationClosed(object? sender, EventArgs e)
    {
        Loaded -= OnStartupPresentationLoaded;
        ContentRendered -= OnStartupPresentationRendered;
        Closed -= OnStartupPresentationClosed;
        RecordStartupPresentation(StartupPresentationPhase.Closed);
        startupPresentationDiagnostic?.Dispose();
        startupPresentationDiagnostic = null;
    }
}
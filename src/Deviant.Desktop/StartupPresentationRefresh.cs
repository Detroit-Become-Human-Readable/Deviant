using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;

namespace Deviant.Desktop;

/// <summary>Opt-in A/B probe: one app-local redraw request after the first rendered content.
/// A request is not proof that the compositor presented the window.</summary>
internal sealed class StartupPresentationRefresh(Dispatcher dispatcher, Func<bool> stillInitialHome,
    Func<bool> requestRedraw, Action<StartupPresentationPhase> finished)
{
    private bool queued, complete;
    private DispatcherOperation? pending;

    internal static bool IsRequested(IEnumerable<string> args) =>
        args.Contains("--refresh-startup-presentation", StringComparer.Ordinal);

    internal void AfterFirstContentRendered()
    {
        if (queued || complete) return;
        queued = true;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) { Cancel(); return; }
        try { pending = dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(Attempt)); }
        catch (InvalidOperationException) { Cancel(); }
    }

    internal void Cancel()
    {
        if (complete) return;
        pending?.Abort();
        Finish(StartupPresentationPhase.RefreshSkipped);
    }

    private void Attempt()
    {
        pending = null;
        if (complete) return;
        StartupPresentationPhase result;
        try
        {
            result = !dispatcher.HasShutdownStarted && stillInitialHome()
                ? requestRedraw() ? StartupPresentationPhase.RefreshRequested : StartupPresentationPhase.RefreshUnavailable
                : StartupPresentationPhase.RefreshSkipped;
        }
        catch (Exception) { result = StartupPresentationPhase.RefreshUnavailable; }
        Finish(result);
    }

    private void Finish(StartupPresentationPhase result)
    {
        complete = true;
        pending = null;
        finished(result);
    }

    internal static bool TryRequestWindowRedraw(Window owner, FrameworkElement home)
    {
        // Only the already-created, visible client window; never create/activate it.
        if (!owner.IsLoaded || !owner.IsVisible || owner.WindowState == WindowState.Minimized ||
            !home.IsLoaded || !home.IsVisible || owner.Content is not UIElement root ||
            PresentationSource.FromVisual(root) is not HwndSource source ||
            !ReferenceEquals(PresentationSource.FromVisual(home),source) || source.Handle == IntPtr.Zero ||
            source.Handle != new WindowInteropHelper(owner).Handle) return false;
        // WPF root invalidation requests layout/render. The native non-erasing damage
        // request covers the whole client, without a synchronous paint or global mode.
        root.InvalidateVisual();
        return InvalidateRect(source.Handle, IntPtr.Zero, false);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(IntPtr window, IntPtr rectangle, [MarshalAs(UnmanagedType.Bool)] bool erase);
}

public partial class AudioWindow
{
    private StartupPresentationRefresh? startupPresentationRefresh;

    internal void ArmStartupPresentationRefresh()
    {
        if (startupPresentationRefresh is not null) return;
        long generation = navigationGeneration;
        startupPresentationRefresh = new(Dispatcher,
            () => navigationGeneration == generation && currentView == "home" && !closingInProgress &&
                ReferenceEquals(WorkspaceTabs.SelectedItem,LibraryTab) &&
                ReferenceEquals(WorkspaceTabs.SelectedContent,LibraryTab.Content) && HomeHost.IsVisible &&
                HomeHost.IsLoaded && IsVisible && IsLoaded && WindowState != WindowState.Minimized,
            () => StartupPresentationRefresh.TryRequestWindowRedraw(this,HomeHost),
            StartupPresentationRefreshFinished);
        ContentRendered += OnStartupRefreshContentRendered;
        Closing += OnStartupRefreshClosing;
        Closed += OnStartupRefreshClosed;
        Unloaded += OnStartupRefreshUnloaded;
        PreviewMouseDown += OnStartupRefreshMouseDown;
        PreviewKeyDown += OnStartupRefreshKeyDown;
        PreviewTouchDown += OnStartupRefreshTouchDown;
        PreviewStylusDown += OnStartupRefreshStylusDown;
    }

    private void OnStartupRefreshContentRendered(object? sender, EventArgs e)
    {
        ContentRendered -= OnStartupRefreshContentRendered;
        startupPresentationRefresh?.AfterFirstContentRendered();
    }
    private void OnStartupRefreshClosing(object? sender, CancelEventArgs e) => startupPresentationRefresh?.Cancel();
    private void OnStartupRefreshClosed(object? sender, EventArgs e) => startupPresentationRefresh?.Cancel();
    private void OnStartupRefreshUnloaded(object sender, RoutedEventArgs e) => startupPresentationRefresh?.Cancel();
    private void OnStartupRefreshMouseDown(object sender, MouseButtonEventArgs e) => startupPresentationRefresh?.Cancel();
    private void OnStartupRefreshKeyDown(object sender, KeyEventArgs e) => startupPresentationRefresh?.Cancel();
    private void OnStartupRefreshTouchDown(object? sender, TouchEventArgs e) => startupPresentationRefresh?.Cancel();
    private void OnStartupRefreshStylusDown(object sender, StylusDownEventArgs e) => startupPresentationRefresh?.Cancel();

    private void StartupPresentationRefreshFinished(StartupPresentationPhase phase)
    {
        ContentRendered -= OnStartupRefreshContentRendered;
        Closing -= OnStartupRefreshClosing;
        Closed -= OnStartupRefreshClosed;
        Unloaded -= OnStartupRefreshUnloaded;
        PreviewMouseDown -= OnStartupRefreshMouseDown;
        PreviewKeyDown -= OnStartupRefreshKeyDown;
        PreviewTouchDown -= OnStartupRefreshTouchDown;
        PreviewStylusDown -= OnStartupRefreshStylusDown;
        startupPresentationRefresh = null;
        RecordStartupPresentation(phase);
    }
}
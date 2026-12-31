using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Deviant.Desktop;

internal static class WindowPlacement
{
    internal static Rect Fit(Rect requested, Rect workArea)
    {
        if (workArea.IsEmpty || workArea.Width <= 0 || workArea.Height <= 0) return requested;
        var width = Math.Min(requested.Width, workArea.Width);
        var height = Math.Min(requested.Height, workArea.Height);
        return new Rect(Math.Clamp(requested.Left, workArea.Left, workArea.Right - width),
            Math.Clamp(requested.Top, workArea.Top, workArea.Bottom - height), width, height);
    }

    // A native window that already fits does not need a second size/location pass
    // during SourceInitialized. Preserve WPF's initial placement in that case.
    internal static bool TryGetInitialFit(Rect requested, Rect workArea, double minWidth, double minHeight, out Rect fitted)
    {
        fitted = Fit(requested, workArea);
        if (workArea.IsEmpty || workArea.Width <= 0 || workArea.Height <= 0) return false;
        return fitted != requested || minWidth > workArea.Width || minHeight > workArea.Height;
    }

    internal enum InitialResult { Applied, AlreadyFits, NativeBoundsUnavailable, CompositionTargetUnavailable, WorkAreaUnavailable }

    internal static InitialResult ApplyInitial(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = MonitorFromWindow(handle, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (handle == IntPtr.Zero || !GetMonitorInfo(monitor, ref info) || !GetWindowRect(handle, out var bounds)) return InitialResult.NativeBoundsUnavailable;
        var source = HwndSource.FromHwnd(handle);
        if (source?.CompositionTarget is not { } target) return InitialResult.CompositionTargetUnavailable;
        var transform = new System.Windows.Media.MatrixTransform(target.TransformFromDevice);
        var requested = transform.TransformBounds(bounds.ToRect());
        var workArea = transform.TransformBounds(info.Work.ToRect());
        if (workArea.IsEmpty || workArea.Width <= 0 || workArea.Height <= 0) return InitialResult.WorkAreaUnavailable;
        if (!TryGetInitialFit(requested, workArea, window.MinWidth, window.MinHeight, out var fitted)) return InitialResult.AlreadyFits;
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.MinWidth = Math.Min(window.MinWidth, workArea.Width);
        window.MinHeight = Math.Min(window.MinHeight, workArea.Height);
        window.Width = fitted.Width;
        window.Height = fitted.Height;
        window.Left = fitted.Left;
        window.Top = fitted.Top;
        return InitialResult.Applied;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
        public readonly Rect ToRect() => new(Left, Top, Right - Left, Bottom - Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect bounds);
}


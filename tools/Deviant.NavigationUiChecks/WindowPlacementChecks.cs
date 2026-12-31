using System;
using System.Windows;
using Deviant.Desktop;

internal static class WindowPlacementChecks
{
    internal static void Run()
    {
        var portrait = new Rect(-1440, -1114, 1264, 2508);
        var primary = new Rect(0, 0, 2560, 1400);
        void Check(string label, Rect requested, Rect work, double minWidth, double minHeight, bool needsFit, Rect expected)
        {
            bool actual = WindowPlacement.TryGetInitialFit(requested, work, minWidth, minHeight, out var fitted);
            if (actual != needsFit || fitted != expected) throw new InvalidOperationException($"{label}: {actual}, {fitted}");
            Console.WriteLine("PASS " + label);
        }
        var normal = new Rect(480, 250, 1600, 900);
        Check("initial primary bounds already fit: no setters", normal, primary, 1000, 660, false, normal);
        var preplaced = new Rect(-1440, -310, 1264, 900);
        Check("negative-coordinate portrait bounds already fit: no setters", preplaced, portrait, 1000, 660, false, preplaced);
        Check("portrait width clamp remains active", new Rect(-1608, -310, 1600, 900), portrait, 1000, 660, true, preplaced);
        Check("offscreen position is corrected", new Rect(2300, 1200, 1000, 660), primary, 1000, 660, true, new Rect(1560, 740, 1000, 660));
        var compact = new Rect(0, 0, 800, 600);
        Check("minimum dimensions larger than work area still require clamping", compact, compact, 1000, 660, true, compact);
        Check("empty work area leaves WPF placement alone", normal, Rect.Empty, 1000, 660, false, normal);
        Check("zero-height work area leaves WPF placement alone", normal, new Rect(0,0,1000,0), 1000, 660, false, normal);
    }
}

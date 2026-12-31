using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Deviant.Browser;
using Deviant.Core;
using Deviant.Formats.Narrative;

namespace Deviant.Desktop;

public partial class CinematicPlacementInspector : UserControl
{
    private sealed record Selection(ArchiveSnapshot Snapshot, AssetMemoryBudget Budget,
        CinematicPlacementRequest Request, string? Alias, Func<bool> Current);
    private Selection? selection;
    private CancellationTokenSource? pending;
    private CinematicPlacementInspection? result;

    public CinematicPlacementInspector() => InitializeComponent();

    internal void Select(ArchiveSnapshot source, AssetMemoryBudget budget, CinematicPlacementRequest request,
        string? storedAlias, Func<bool> current)
    {
        Clear();
        string? alias = storedAlias is { Length: > 0 and <= 100 } &&
            !storedAlias.Any(c => char.IsControl(c) || c is '<' or '>' ||
                char.GetUnicodeCategory(c) == UnicodeCategory.Format) ? storedAlias : null;
        selection = new(source, budget, request, alias, current);
        Visibility = Visibility.Visible;
    }

    internal void Clear()
    {
        selection = null;
        Cancel();
        Visibility = Visibility.Collapsed;
    }

    internal void Cancel()
    {
        if (Placement.IsExpanded) Placement.IsExpanded = false;
        else Retire();
    }

    private void VisibilityChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (!IsVisible && Placement != null) Placement.IsExpanded = false;
    }

    private void ClosePlacement(object sender, RoutedEventArgs args) => Retire();

    private void Retire()
    {
        var request = pending;
        pending = null;
        request?.Cancel();
        result?.Dispose();
        result = null;
        Summary.Text = Values.Text = Caution.Text = Origin.Text = "";
    }

    private async void OpenPlacement(object sender, RoutedEventArgs args)
    {
        if (selection is not { } selected || !Placement.IsExpanded) return;
        Retire();
        Details.ScrollToTop();
        if (!selected.Current()) { Summary.Text = "Select the action again to check its placement."; return; }
        using var request = new CancellationTokenSource();
        pending = request;
        Summary.Text = "Reading the selected script…";
        CinematicPlacementInspection? loaded = null;
        bool OwnsSelection() => ReferenceEquals(pending, request) && ReferenceEquals(selection, selected) &&
            Placement.IsExpanded && !request.IsCancellationRequested;
        try
        {
            loaded = await CinematicPlacementInspection.ReadAsync(selected.Snapshot, selected.Request, selected.Budget, request.Token);
            if (!OwnsSelection()) return;
            if (!selected.Current()) { Clear(); return; }
            Present(loaded.GetCurrent().Actions.Single(), selected);
            result = loaded;
            loaded = null;
        }
        catch (OperationCanceledException)
        {
            if (OwnsSelection()) Summary.Text = "Placement lookup cancelled.";
        }
        catch (Exception error)
        {
            if (!OwnsSelection()) return;
            System.Diagnostics.Trace.TraceWarning("Cinematic placement unavailable: " + error.Message);
            Summary.Text = error switch
            {
                ArchiveException { Code: "AssetMemoryLimit" } => "Insufficient free memory for placement details.",
                ArchiveException { Code: "SourceChanged" } => "The archive changed. Reopen it to check placement.",
                _ => "The selected script or action could not be verified."
            };
        }
        finally
        {
            loaded?.Dispose();
            if (ReferenceEquals(pending, request)) pending = null;
        }
    }

    private void Present(MovieActionAddress action, Selection selected)
    {
        var target = action.RelativeTo;
        string alias = selected.Alias is { } label ? " · " + label : "";
        Summary.Text = target.Kind switch
        {
            MovieRelativeTargetKind.AddressCandidate => "Stored address" + alias,
            MovieRelativeTargetKind.DirectObject or MovieRelativeTargetKind.FallbackObject => "Object reference" + alias,
            MovieRelativeTargetKind.Null => "No placement reference",
            MovieRelativeTargetKind.Ambiguous => "Ambiguous placement",
            _ => "Placement unresolved"
        };
        static string Number(MovieAddressNumber? n) => n == null ? "absent" :
            n.Encoding == QdPropertyNumberEncoding.Float32
                ? ((float)n.Value).ToString("R", CultureInfo.InvariantCulture)
                : n.Value.ToString("R", CultureInfo.InvariantCulture);
        static string Axes(MovieAddressVector v) => $"X {Number(v.X)}   Y {Number(v.Y)}   Z {Number(v.Z)}" +
            (v.W == null ? "" : $"   W {Number(v.W)}");
        if (target.Address is { } address)
        {
            var rotation = address.Rotation;
            string scale = address.Scale switch
            {
                null => "absent",
                { X: null, Y: null, Z: null, W: null } => "no axes stored",
                { } vector => Axes(vector)
            };
            Values.Text = $"Position   {Axes(address.Position)}\nRotation   Head {Number(rotation.Head)}   " +
                $"Pitch {Number(rotation.Pitch)}   Roll {Number(rotation.Roll)}\nScale   {scale}";
            Caution.Text = address.LiteralTransformOnly
                ? "Angles are in degrees. Runtime attachments and in-game placement are unverified."
                : "Additional fields may affect this transform. In-game placement is unverified.";
        }
        else if (target.Kind is MovieRelativeTargetKind.DirectObject or MovieRelativeTargetKind.FallbackObject)
        {
            Values.Text = "The referenced actor or object may move. This reference supplies no fixed position.";
            Caution.Text = "The active object and its motion are unknown.";
        }
        else
        {
            Values.Text = target.Kind == MovieRelativeTargetKind.Null
                ? "The action stores a zero RelativeTo key. Its in-game position is unknown." : target.Reason ?? "";
            Caution.Text = "";
        }

        static string Slot(MovieAddressReference? reference)
        {
            if (reference == null) return "unverified";
            if (reference.ObjectId == null) return "empty";
            if (reference.ObjectId == 0) return "unassigned (zero)";
            string scope = reference.Context is { Identifier: 0, Status: MovieAliasTargetContextStatus.Numeric }
                or { Identifier: 0, Status: MovieAliasTargetContextStatus.Text, StoredText: "" } ? "local" : "other context";
            return $"0x{reference.ObjectId:X16} ({scope})";
        }
        string chosen = target.SelectedSlot switch
        {
            MovieAddressSlot.Primary => " · primary",
            MovieAddressSlot.Fallback => " · fallback",
            _ => ""
        };
        Origin.Text = $"Script {selected.Request.Script.Ordinal} · action byte {action.StartOffset} · " +
            $"RelativeTo 0x{action.Keys.Secondary:X16}{chosen}" +
            (target.Primary == null && target.Fallback == null ? "" :
                $"\nPrimary   {Slot(target.Primary)}   ·   Fallback   {Slot(target.Fallback)}") +
            (target.Address is { } a ? $"\nAddress ID byte {a.GuidOffset} · transform byte {a.TransformOffset}" : "");
    }
}

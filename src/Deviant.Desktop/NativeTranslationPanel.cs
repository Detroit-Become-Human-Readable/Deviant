using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using Deviant.Assets;
using Deviant.Formats.Scenes;

namespace Deviant.Desktop;

internal sealed record NativeTranslationSelection(ResourceIdentity Node, SourceRevision Revision, string OccurrenceKey, long Generation);

/// <summary>Independent source-local eligibility check; never applies or saves a change.</summary>
internal sealed class NativeTranslationPanel : Expander
{
    private readonly Func<NativeTranslationSelection, Vector3, CancellationToken, Task<NodeTranslationValidationResult>> inspect;
    private NativeTranslationSelection? selection;
    private CancellationTokenSource? active;
    private long epoch;
    internal TextBox Delta { get; } = new() { Text = "0 0 0", MaxLength = 128, Margin = new(0,2,0,5) };
    internal Button CheckButton { get; } = new() { Content = "Check native translation", IsEnabled = false, Margin = new(0,0,6,0) };
    internal Button CancelButton { get; } = new() { Content = "Cancel", IsEnabled = false };
    internal TextBlock Status { get; } = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0,5,0,0) };

    internal NativeTranslationPanel(Func<NativeTranslationSelection, Vector3, CancellationToken, Task<NodeTranslationValidationResult>> inspect)
    {
        this.inspect = inspect ?? throw new ArgumentNullException(nameof(inspect));
        Header = "Native translation eligibility (read-only)"; Margin = new(0,8,0,0);
        var body = new StackPanel { Margin = new(0,4,0,0) };
        body.Children.Add(new TextBlock { Text = "Checks one native source node and all its uses, not the selected rendered instance alone. No edit, save, export or game changes; runtime loading is not verified.", TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = "Source-local translation delta (X Y Z, source units)", Margin = new(0,5,0,0), TextWrapping = TextWrapping.Wrap });
        System.Windows.Automation.AutomationProperties.SetName(Delta, "Native source-local translation delta");
        body.Children.Add(Delta);
        var buttons = new WrapPanel(); buttons.Children.Add(CheckButton); buttons.Children.Add(CancelButton); body.Children.Add(buttons);
        body.Children.Add(Status); Content = body;
        CheckButton.Click += async (_, _) => await CheckAsync();
        CancelButton.Click += (_, _) => active?.Cancel();
        Delta.TextChanged += (_, _) => Invalidate("Enter a source-local delta and check eligibility.");
        Unloaded += (_, _) => SetSelection(null);
        SetSelection(null);
    }

    internal void SetSelection(NativeTranslationSelection? value)
    {
        if (selection == value) { UpdateButtons(); return; }
        selection = value;
        Invalidate(value is null ? "Select one exact, complete rendered leaf with no active preview." : "Enter a source-local delta and check eligibility.");
    }

    private void Invalidate(string status)
    {
        ++epoch; active?.Cancel(); Status.Text = selection is null ? "Select one exact, complete rendered leaf with no active preview." : status;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        CheckButton.IsEnabled = selection is not null && active is null;
        Delta.IsEnabled = selection is not null && active is null;
        CancelButton.IsEnabled = active is not null;
        if (selection is null && active is null) Status.Text = "Select one exact, complete rendered leaf with no active preview.";
    }

    internal async Task CheckAsync()
    {
        Dispatcher.VerifyAccess();
        if (selection is not { } selected || active is not null) return;
        var parts = Delta.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 3 || !TryComponent(parts[0], out float x) || !TryComponent(parts[1], out float y) || !TryComponent(parts[2], out float z) || new Vector3(x,y,z) == Vector3.Zero)
        { Status.Text = "Enter three finite numbers within +/-10000; at least one must be nonzero."; return; }
        using var own = new CancellationTokenSource(); active = own;
        long current = ++epoch; Status.Text = "Checking exact source node, dependency owner and detached compression fit..."; UpdateButtons();
        try
        {
            var delta = new Vector3(x,y,z);
            var result = await inspect(selected, delta, own.Token);
            own.Token.ThrowIfCancellationRequested();
            if (current != epoch || selection != selected) return;
            Status.Text = result.IsValid && result.Recipe is { Scope: NodeTranslationScope.SourceNodeAllUses } recipe &&
                recipe.Node == selected.Node && recipe.Revision == selected.Revision && recipe.LocalDelta == delta &&
                recipe.Schema == NodeTranslationRecipeValidator.Schema && result.Receipt is { } receipt && receipt.RecipeSchema == recipe.Schema
                ? $"Qualified detached proof for this source node (all uses). Compressed chunk {receipt.OriginalCompressedBytes:N0} → {receipt.DetachedCompressedBytes:N0} bytes within {receipt.AllocatedChunkBytes:N0} bytes. No edit saved; runtime loading unverified."
                : "Not qualified: " + (result.Diagnostic ?? "The proof did not match the selected source node.");
        }
        catch (OperationCanceledException) { if (current == epoch && selection == selected) Status.Text = "Native translation check cancelled."; }
        catch (Exception error) { if (current == epoch && selection == selected) Status.Text = "Not qualified: " + error.Message; }
        finally { if (ReferenceEquals(active, own)) active = null; UpdateButtons(); }
    }

    private static bool TryComponent(string value, out float result) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) && float.IsFinite(result) && MathF.Abs(result) <= 10000;
}

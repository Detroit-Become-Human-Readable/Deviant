using System.Numerics;
using System.Windows.Controls;
using Deviant.Browser;
using Deviant.Formats.Scenes;

namespace Deviant.Desktop;

public partial class SceneView
{
    private NativeTranslationPanel? nativeTranslationPanel;

    private void RefreshNativeTranslationPanel()
    {
        if (TransformPreviewPanel.Content is not StackPanel body) return;
        if (nativeTranslationPanel is null)
        {
            nativeTranslationPanel = new NativeTranslationPanel(CheckNativeTranslationAsync);
            nativeTranslationPanel.Loaded += (_, _) => nativeTranslationPanel.SetSelection(CurrentNativeTranslationSelection());
            body.Children.Add(nativeTranslationPanel);
        }
        nativeTranslationPanel.SetSelection(CurrentNativeTranslationSelection());
    }

    private NativeTranslationSelection? CurrentNativeTranslationSelection()
    {
        if (transformPreviewBusy || !RenderedTab.IsSelected || SceneViewport.HasTemporaryPreview ||
            CurrentStagedRecipe() is not null || !RecipeSourceAvailable() ||
            renderSnapshot is not { IncompletePreviewReason: null, HasSkippedGeometry: false } source ||
            PreviewSelection() is not { PlacementOrigin: RenderPlacementOrigin.SceneOccurrence } leaf ||
            leaf.Node.MemberPath is null) return null;
        return new(leaf.Node, source.Revision, leaf.Key, renderGeneration);
    }

    private async Task<NodeTranslationValidationResult> CheckNativeTranslationAsync(NativeTranslationSelection selected,
        Vector3 delta, CancellationToken token)
    {
        Dispatcher.VerifyAccess();
        using var own = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        var ct = own.Token; ct.ThrowIfCancellationRequested();
        if (CurrentNativeTranslationSelection() != selected || renderSnapshot is not { } source ||
            lastSuccessfulSceneRenderRequest is not { } request || session is not { } current)
            throw new InvalidOperationException("Select a current exact scene leaf first.");
        using var hold = source.AcquireLease();
        await VerifyRecipeSourceAsync(source, selected.Generation, request, ct);
        if (CurrentNativeTranslationSelection() != selected) throw new OperationCanceledException(ct);
        var result = await SceneNativeTranslationInspection.InspectAsync(current.Snapshot, selected.Node,
            selected.Revision, delta, source.MemoryBudget, ct);
        ct.ThrowIfCancellationRequested();
        if (CurrentNativeTranslationSelection() != selected) throw new OperationCanceledException(ct);
        return result;
    }
}

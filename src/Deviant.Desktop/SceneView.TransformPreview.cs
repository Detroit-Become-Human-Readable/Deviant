using System.Globalization;
using System.Numerics;
using System.Windows;
using Deviant.Browser;

namespace Deviant.Desktop;

public partial class SceneView
{
    private bool transformPreviewBusy;
    private RenderTreeRow? selectedPreviewGroup;
    private long selectedPreviewGroupGeneration;

    private RenderTreeRow? PreviewGroupSelection()
    {
        if(renderSnapshot is not { } source || selectedPreviewGroup is not { } row || !RenderedTab.IsSelected ||
            selectedPreviewGroupGeneration!=renderGeneration || !ReferenceEquals(renderRows.GetValueOrDefault(row.Node.Key),row) ||
            row.Children.Count==0 || selectedOccurrence is not null || SceneViewport.SelectedMeshes.Count!=0 ||
            source.IncompletePreviewReason is not null || source.HasSkippedGeometry || source.Revision!=session?.Revision ||
            section?.Result.Revision!=source.Revision || !CanRetainScene(source,false) ||
            renderLoadingActive || sectionLoadingActive || scenePipelineActive || regionsLoadingActive || exportActive) return null;
        return row;
    }
    private RenderOccurrence? PreviewSelection()
    {
        if (renderSnapshot is not { } source || selectedOccurrence is not { } selected ||
            SceneViewport.SelectedMeshes is not [var selection] || selection.OccurrenceKey != selected.Key ||
            selection.PrimitiveKey is not null || section?.Result.Revision != source.Revision || session?.Revision != source.Revision ||
            renderLoadingActive || sectionLoadingActive || scenePipelineActive || regionsLoadingActive || exportActive) return null;
        return SceneOccurrencePreview.FindLeaf(source, selected.Key);
    }

    private void RefreshTransformPreview()
    {
        if (TransformPreviewPanel is null) return;
        RefreshNativeTranslationPanel();
        var selected = PreviewSelection();
        var group = PreviewGroupSelection();
        var active = SceneViewport.PreviewOccurrence;
        var activeGroup = SceneViewport.ActiveSubtreePreview;
        var temporary = SceneViewport.HasTemporaryPreview;
        var staged=CurrentStagedRecipe();var savedLeaf=CurrentAppliedLeafRecipe();
        TransformPreviewApply.IsEnabled = !transformPreviewBusy && activeGroup is null &&
            (active is null ? selected is not null || group is not null : selected?.Key == active.Key);
        TransformPreviewReset.IsEnabled = !transformPreviewBusy && (temporary||staged is not null);
        SavePreviewRecipe.IsEnabled=!transformPreviewBusy&&RecipeSourceAvailable()&&(activeGroup is not null||savedLeaf is not null);
        LoadPreviewRecipe.IsEnabled=!transformPreviewBusy&&!temporary&&RecipeSourceAvailable();
        TransformPreviewPosition.IsEnabled = TransformPreviewRotation.IsEnabled = TransformPreviewScale.IsEnabled = !transformPreviewBusy && activeGroup is null&&staged is null;
        ExportPanel.IsEnabled = !transformPreviewBusy && !temporary;
        ExportSelectionButton.IsEnabled = ExportPanel.IsEnabled && selectedOccurrence is not null && SceneViewport.SelectedMeshes.Count > 0 && renderSnapshot is { IncompletePreviewReason: null };
        if(activeGroup is not null)
        {
            TransformPreviewStatus.Text = $"Group preview active: {activeGroup.Entries.Length:N0} exact rendered objects. Reset before selecting another transform or exporting. No source changes.";
            TransformPreviewMatrix.Text = "Common world transform delta:\n"+FormatMatrix(activeGroup.Delta);
        }
        else if(staged is not null)ShowStagedRecipe(staged);
        else if (active is null)
        {
            TransformPreviewPosition.Text = "0 0 0"; TransformPreviewRotation.Text = "0 0 0"; TransformPreviewScale.Text = "1 1 1";
            TransformPreviewStatus.Text = group is not null ? $"Selected group: {group.Label}. Apply checks exact descendant coverage, visibility and memory. All eligible descendants move about the original group origin." :
                selected is not null ? "Preview only. Original local and world matrices above are unchanged." :
                selectedPreviewGroup is not null ? "Group preview unavailable: load a complete current rendered scene and select one parent in its Rendered tree." :
                "Select one rendered leaf or one parent in the Rendered tree (not multiple objects or a mesh part).";
            TransformPreviewMatrix.Text = "";
        }
        else
        {
            TransformPreviewStatus.Text = "Preview active: " + active.Key + "\nReset to return to source. Export is unavailable until reset.";
            TransformPreviewMatrix.Text = FormatMatrix(active.World);
        }
    }

    private void RequireGroupPresentation()
    {
        var viewport=SceneViewport.Viewport;
        if(!viewport.IsLoaded || !viewport.IsVisible || viewport.RenderHost is not {IsRendering:true})
            throw new InvalidOperationException("Group preview requires a visible, active render host. Return to the rendered scene first.");
        if(SceneViewport.IsStreamingMaterials)
            throw new InvalidOperationException("Wait for scene materials to finish processing, then retry the group preview.");
    }

    private static Vector3 PreviewVector(string input)
    {
        var values = input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (values.Length != 3 || !float.TryParse(values[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !float.TryParse(values[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !float.TryParse(values[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
            throw new ArgumentException("Enter three numbers separated by spaces (X Y Z, decimal point).");
        return new(x, y, z);
    }

    private async void TransformPreviewApply_Click(object sender, RoutedEventArgs e) => await ChangeTransformPreviewAsync(false);
    private async void TransformPreviewReset_Click(object sender, RoutedEventArgs e) => await ChangeTransformPreviewAsync(true);

    internal async Task ChangeTransformPreviewAsync(bool reset)
    {
        if (transformPreviewBusy) return;
        transformPreviewBusy = true;
        TransformPreviewApply.IsEnabled = TransformPreviewReset.IsEnabled = false;
        SavePreviewRecipe.IsEnabled=LoadPreviewRecipe.IsEnabled=false;
        TransformPreviewPosition.IsEnabled = TransformPreviewRotation.IsEnabled = TransformPreviewScale.IsEnabled = false;
        ExportPanel.IsEnabled = ExportSelectionButton.IsEnabled = false;
        string? error = null;
        long requestGeneration=renderGeneration;
        try
        {
            var source = renderSnapshot ?? throw new InvalidOperationException("Load a scene first.");
            if (renderLoadingActive || sectionLoadingActive || scenePipelineActive || regionsLoadingActive || exportActive || section?.Result.Revision != source.Revision || session?.Revision != source.Revision)
                throw new InvalidOperationException("Finish the current scene operation first.");
            if(CurrentStagedRecipe() is {} staged)
            {
                if(reset){stagedPreviewRecipe=null;return;}
                await ApplyStagedRecipeAsync(staged,source,requestGeneration,lifetime.Token);
            }
            else if(SceneViewport.ActiveSubtreePreview is { } activeGroup)
            {
                if(!reset)throw new InvalidOperationException("Reset the active group preview first.");
                RequireGroupPresentation();
                await SceneViewport.SetSubtreePreviewAsync(source,activeGroup,true,lifetime.Token);
            }
            else if(!reset && PreviewGroupSelection() is { } group)
            {
                if(SceneViewport.HasTemporaryPreview)throw new InvalidOperationException("Reset the active leaf preview first.");
                var plan=SceneSubtreePreviewPlanner.Create(source,source.Revision,group.Node.Key,PreviewVector(TransformPreviewPosition.Text),
                    PreviewVector(TransformPreviewRotation.Text),PreviewVector(TransformPreviewScale.Text),lifetime.Token);
                if(requestGeneration!=renderGeneration || !ReferenceEquals(renderSnapshot,source) || !ReferenceEquals(PreviewGroupSelection(),group))
                    throw new OperationCanceledException(lifetime.Token);
                RequireGroupPresentation();
                await SceneViewport.SetSubtreePreviewAsync(source,plan,false,lifetime.Token);
                if(SceneViewport.ActiveSubtreePreview is null)error="No group transform change requested.";
            }
            else
            {
                var original = reset && SceneViewport.PreviewOccurrenceKey is { } active ? SceneOccurrencePreview.FindLeaf(source, active) : PreviewSelection();
                if (original is null) throw new InvalidOperationException("Select one exact rendered leaf or parent group.");
                var position=reset?Vector3.Zero:PreviewVector(TransformPreviewPosition.Text);
                var rotation=reset?Vector3.Zero:PreviewVector(TransformPreviewRotation.Text);
                var scale=reset?Vector3.One:PreviewVector(TransformPreviewScale.Text);
                var changed=reset?original:SceneOccurrencePreview.Transform(original,position,rotation,scale);
                await SceneViewport.SetOccurrencePreviewAsync(source,original,changed,lifetime.Token);
                if(reset)appliedLeafRecipe=null;else RecordLeafRecipe(source,requestGeneration,original.Key,position,rotation,scale);
            }
        }
        catch (OperationCanceledException) { error = "Preview cancelled or scene changed."; }
        catch (Exception failure) { error = failure.Message; }
        finally
        {
            transformPreviewBusy = false;
            RefreshTransformPreview();
            if (error is not null && requestGeneration==renderGeneration) TransformPreviewStatus.Text = error + (SceneViewport.HasTemporaryPreview ? " Reset the active preview before exporting." : "");
        }
    }
}

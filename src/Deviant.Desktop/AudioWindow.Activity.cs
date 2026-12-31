using System.Windows;
using System.Windows.Threading;
using Deviant.Browser;

namespace Deviant.Desktop;

public partial class AudioWindow
{
    private readonly DispatcherTimer activityTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private CoalescedProgress<AudioUpdateEnvelope>? audioUpdates;
    private CoalescedProgress<AudioExplorerProgress>? archiveProgress;
    private bool foregroundBusy, indexOpeningActive;
    private string foregroundStage = "Ready";
    private long foregroundCompleted, foregroundTotal;
    private long displayedAudioGeneration = -1;
    private AudioExplorerSession? displayedAudioSession;
    private bool workspaceActivityDisplayed;
    private WorkspaceActivityProgress? displayedChildActivity;
    private string? displayedActivityView;

    private sealed record AudioUpdateEnvelope(AudioExplorerSession Session, AudioExplorerUpdate Update, long Opening);

    private void InitializeActivity()
    {
        activityTimer.Tick += (_, _) =>
        {
            RefreshActivity();
        };
        audioUpdates = new(value => Dispatcher.BeginInvoke(new Action(async () => await ApplyAudioUpdateAsync(value))));
        sceneView.ActivityProgressChanged += SceneActivityChanged;
        moviesView.ActivityProgressChanged += (_, _) => { if (currentView == "movies") RefreshActivity(); };flowchartView.ActivityProgressChanged+=(_,_)=>{if(currentView=="flowcharts")RefreshActivity();};
        modelView.ActivityProgressChanged += (_, _) => { if (currentView is "model" or "characters") RefreshActivity(); };
        textureExplorer.NativeImageBrowser.ActivityProgressChanged += (_, _) => { if (currentView == "textures") RefreshActivity(); };
        stringsView.ActivityProgressChanged += (_, _) => { if (currentView is "strings" or "audio") RefreshActivity(); };
        Loaded += (_, _) => { activityTimer.Start(); RefreshHomeState(); };
    }

    private bool AudioIndexingActive => session is { IsEnrichmentStarted: true, IsEnrichmentComplete: false } current &&
        !current.EnrichmentTask.IsCompleted;

    private bool TextureIndexingActive => textureCatalogs?.Progress.State == TextureCatalogSessionState.Running ||
        textureDiscovery?.IndexingProgress.IsRunning == true;

    private void SceneActivityChanged(object? sender, SceneActivityProgress progress)
    {
        if (closingInProgress || currentView != "scenes") return;
        if (!progress.IsActive && !foregroundBusy && !displayingQueueProgress) StatusText.Text = progress.Stage switch
        {
            "Ready" => sceneView.CurrentRenderSnapshot is null ? "Scene list ready" : "Scene ready",
            "Cancelled" => "Scene loading cancelled",
            "Failed" => "Scene loading failed",
            _ => progress.Stage
        };
        RefreshActivity();
    }

    internal static bool HasInlineAnimationProgress(AnimationRecordView view, bool foregroundBusy)
    {
        var library = view.CinematicLibrary;
        if (foregroundBusy || !view.CinematicTab.IsSelected || !library.IsProcessing ||
            !library.CancelOperation.IsEnabled) return false;

        // IsVisible stays true for controls scrolled out of the library viewport.
        var scroll = library.PageScroll;
        var viewport = new Rect(0, 0, scroll.ViewportWidth, scroll.ViewportHeight);
        bool InView(FrameworkElement element) =>
            element.Visibility == Visibility.Visible && element.IsArrangeValid &&
            element.ActualWidth > 0 && element.ActualHeight > 0 && element.IsDescendantOf(scroll) &&
            viewport.Contains(element.TransformToAncestor(scroll).TransformBounds(new Rect(element.RenderSize)));
        return InView(library.LibraryStatus) && InView(library.LibraryProgress) && InView(library.CancelOperation);
    }

    private void RefreshActivity()
    {
        if (closingInProgress) return;
        var active = false;
        var stage = StatusText.Text;
        var childActivity = GetWorkspaceActivity();
        var childChanged = displayedActivityView != currentView || displayedChildActivity != childActivity;
        long completed = 0, total = 0;
        if (foregroundBusy)
        {
            active = true; stage = foregroundStage; completed = foregroundCompleted; total = foregroundTotal;
        }
        else if (currentView == "physics" && physicsBusy)
        {
            active = true; stage = physicsStatus.Text;
        }
        else if (currentView == "scenes" && sceneView.ActivityProgress is { IsActive: true } scene)
        {
            active = true; stage = scene.Stage; completed = scene.Completed; total = scene.Total;
        }
        else if (childActivity is { IsActive: true } child)
        {
            active = true; stage = child.Stage; completed = child.Completed; total = child.Total;
        }
        else if (currentView is "audio" or "home" && AudioIndexingActive && session is { } current)
        {
            var progress = current.CurrentProgress;
            active = true; stage = progress.Phase; completed = progress.Completed; total = progress.Total;
        }
        else if (currentView == "textures" && TextureIndexingActive)
        {
            active = true;
            if (textureDiscovery?.BaselineProgress is { } baseline)
            {
                stage = "Indexing texture records"; completed = baseline.Completed; total = baseline.Total;
            }
            else if (textureCatalogs?.Progress is { State: TextureCatalogSessionState.Running } catalogs)
            {
                stage = "Reading image catalogs"; completed = catalogs.CatalogsVisited; total = catalogs.TotalCatalogs;
            }
            else if (textureDiscovery?.IndexingProgress is { } images)
            {
                stage = "Reading image details"; completed = images.Completed; total = images.Total;
            }
        }
        displayingQueueProgress = !active && queueStop is not null;
        if (displayingQueueProgress)
        {
            active = true;
            stage = queueProgress?.Stage ?? queueActivity ?? "Starting export queue";
            completed = queueProgress?.Completed ?? 0;
            total = queueProgress?.Total ?? 0;
        }
        // Only change footer presentation. Diagnostics and sidebar motion still track the actual operation.
        bool inline = currentView == "animation" && animationView.CinematicLibrary.IsVisible &&
            HasInlineAnimationProgress(animationView, foregroundBusy);
        bool showProgress = active && !inline;
        StatusText.Visibility = inline ? Visibility.Collapsed : Visibility.Visible;
        WorkspaceCancelButton.Content = displayingQueueProgress ? "Pause queue" : "Cancel";
        WindowProcessing.IsActive = showProgress;
        ProgressBar.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
        ProgressBar.IsIndeterminate = showProgress && total <= 0;
        ProgressBar.Maximum = Math.Max(1, total);
        ProgressBar.Value = Math.Clamp(completed, 0, Math.Max(1, total));
        WorkspaceCancelButton.Visibility = showProgress ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceCancelButton.IsEnabled = !workspaceCancellationActive && !(displayingQueueProgress && queueStop!.IsCancellationRequested);
        if (active)
        {
            var nextStatus = FormatActivity(stage, completed, total);
            if (StatusText.Text != nextStatus) StatusText.Text = nextStatus;
        }
        else if ((workspaceActivityDisplayed || childChanged) && childActivity is { IsActive: false, Stage.Length: > 0 } settled) StatusText.Text = settled.Stage;
        else if (workspaceActivityDisplayed) StatusText.Text = currentView == "audio" ? audioResultStatus : "Ready";
        UpdateDiagnosticActivity(active, stage, completed, total);
        workspaceActivityDisplayed = active;
        displayedChildActivity = childActivity;
        displayedActivityView = currentView;
        RefreshHomeState();
    }

    private WorkspaceActivityProgress? GetWorkspaceActivity() => currentView switch
    {
        "scenes" => new(sceneView.ActivityProgress.IsActive, sceneView.ActivityProgress.Stage switch
            { "Ready" => sceneView.CurrentRenderSnapshot is null ? "Scene list ready" : "Scene ready",
              "Cancelled" => "Scene loading cancelled", "Failed" => "Scene loading failed", var value => value },
            sceneView.ActivityProgress.Completed, sceneView.ActivityProgress.Total),
        "model" => new(modelView.ActivityProgress.IsActive, modelView.ActivityProgress.Stage, modelView.ActivityProgress.Completed, modelView.ActivityProgress.Total),
        "physics" => new(physicsBusy, physicsStatus.Text),
        "strings" => stringsView.ActivityProgress,
        "characters" when characterCatalogTasks.Any(task => !task.IsCompleted) => characterCatalogActivity with { IsActive = true },
        "characters" when characterBindingTasks.Any(task => !task.IsCompleted) => new(true, "Reading model details"),
        "characters" when modelView.IsLoading => new(true, modelView.ActivityProgress.Stage, modelView.ActivityProgress.Completed, modelView.ActivityProgress.Total),
        "characters" when charactersView.IsExporting=>new(true,"Exporting model animation"),
        "characters" when animationView.GameplayGraph.IsAssignedActionRunning=>new(true,"Preparing named clip"),
        "characters" => new(charactersView.IsPreviewLoading, charactersView.ActivityStatus),
        "audio" when pendingDialogueRefresh is not null || audioDialogueTasks.Any(task => !task.IsCompleted) => stringsView.ActivityProgress.IsActive
            ? stringsView.ActivityProgress : audioDialogueActivity with { IsActive = true },
        "movies" => moviesView.ActivityProgress, "flowcharts"=>flowchartView.ActivityProgress, "animation" => animationView.ActivityProgress,
        "shader" => shaderView.ActivityProgress,
        "references" => referencesView.ActivityProgress,
        "buffer" => bufferView.ActivityProgress,
        "dds" => ddsView.ActivityProgress,
        "textures" when textureExplorer.ActivityProgress.IsActive => textureExplorer.ActivityProgress,
        _ => null
    };

    private static string FormatActivity(string stage, long completed, long total) =>
        total > 0 ? $"{stage} · {completed:N0} / {total:N0}" : stage;

    private void ReceiveArchiveProgress(AudioExplorerProgress progress, long opening)
    {
        if (opening != openGeneration || closingInProgress) return;
        if (indexOpeningActive)
        {
            foregroundStage = progress.Phase;
            foregroundCompleted = progress.Completed;
            foregroundTotal = progress.Total;
        }
        RefreshActivity();
    }

    private async Task ApplyAudioUpdateAsync(AudioUpdateEnvelope envelope)
    {
        var current = envelope.Session;
        var update = envelope.Update;
        if (closingInProgress || envelope.Opening != openGeneration || !ReferenceEquals(current, session)) return;
        var changed = !ReferenceEquals(displayedAudioSession, current) || displayedAudioGeneration != update.Generation;
        if (changed)
        {
            displayedAudioSession = current;
            displayedAudioGeneration = update.Generation;
            UpdateFilterChoices(current);
            UpdateExplorerGroups();
            if (currentView == "audio") await RefreshAudioQueryAsync();
        }
        if (update.IsComplete && currentView is "audio" or "home") StatusText.Text = $"{update.MediaCount:N0} audio resources ready";
        RefreshActivity();
    }

    private void DisposeActivity()
    {
        diagnosticActivity?.Dispose(); diagnosticActivity = null;
        activityTimer.Stop();
        audioUpdates?.Dispose();
        archiveProgress?.Dispose();
        sceneView.ActivityProgressChanged -= SceneActivityChanged;
        HomeProcessing.Dispose();
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Deviant.Core;

namespace Deviant.Desktop;

public partial class AudioWindow
{
    private bool synchronizingExplorer;
    private WelcomeMotionCoordinator? welcomeMotion;
    private long explorerSelectionRequest;
    private ArchiveSnapshot? homeTypeSnapshot;
    private HashSet<uint> homeResourceTypes = [];

    private void HomeSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (HomeBrand is not null)
            HomeBrand.Visibility = e.NewSize.Height < 455 ? Visibility.Collapsed : Visibility.Visible;
        if (HomeTitle is not null) HomeTitle.FontSize = Math.Clamp(e.NewSize.Width * .03, 30, 42);
        if (HomeLogo is not null) HomeLogo.Width = HomeLogo.Height = Math.Clamp(e.NewSize.Height * .13, 82, 122);
    }

    private void RefreshHomeState()
    {
        RefreshWorkspaceNavigation();
        var indexing = indexOpeningActive || AudioIndexingActive;
        var ready = IsWorkspaceValidated && !indexing;
        // Use the centralized activity indicator rather than special-casing individual editors.
        // Preserve the existing home index state; use the visible processing indicator for all other actions.
        welcomeMotion?.SetIndexPhase(WelcomeIndexTransition.ResolvePhase(ready,
            workspaceActivityDisplayed || foregroundBusy || indexing || workspaceTransitionDepth != 0));
        HomeLogo.Visibility = indexing ? Visibility.Collapsed : Visibility.Visible;
        HomeProcessing.IsActive = indexing && currentView == "home";
        HomeTitle.Text = ready ? "Welcome, Deviant" : "Deviant";
        HomeQuestion.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        HomeSetupActions.Visibility = !ready && !indexing ? Visibility.Visible : Visibility.Collapsed;
        HomeIndexingState.Visibility = indexing ? Visibility.Visible : Visibility.Collapsed;
        HomeLaunchers.Visibility = ready ? Visibility.Visible : Visibility.Collapsed;
        PrivateProjectButton.Visibility = indexing ? Visibility.Collapsed : Visibility.Visible;
        if (indexing)
        {
            var progress = session?.CurrentProgress;
            HomeIndexingDetail.Text = indexOpeningActive
                ? FormatActivity(foregroundStage, foregroundCompleted, foregroundTotal)
                : progress is null ? "Reading audio" : FormatActivity(progress.Phase, progress.Completed, progress.Total);
        }
        if (!ready || session is not { } current) return;
        if (!ReferenceEquals(homeTypeSnapshot, current.Snapshot))
        {
            homeTypeSnapshot = current.Snapshot;
            homeResourceTypes = current.Snapshot.Records.Select(record => record.Type).ToHashSet();
        }
        var types = homeResourceTypes;
        HomeAudioButton.Visibility = current.MediaCount > 0 || current.BankCount > 0 ||
            types.Overlaps([65u, 1016u, 1022u, 1023u, 1031u, 1033u, 4091u]) ? Visibility.Visible : Visibility.Collapsed;
        HomeStringsButton.Visibility = types.Contains(1016) ? Visibility.Visible : Visibility.Collapsed;
        HomeCharactersButton.Visibility = types.Contains(29) ? Visibility.Visible : Visibility.Collapsed;
        HomeTexturesButton.Visibility = types.Contains(2229) || types.Contains(2230) ? Visibility.Visible : Visibility.Collapsed;
        HomeScenesButton.Visibility = types.Contains(29) ? Visibility.Visible : Visibility.Collapsed;
        HomeMoviesButton.Visibility = types.Contains(29) ? Visibility.Visible : Visibility.Collapsed; HomeAnimationButton.Visibility = types.Contains(Deviant.Formats.Animation.AnimationDataReader.ResourceType) ? Visibility.Visible : Visibility.Collapsed;
        HomeFlowchartsButton.Visibility=types.Contains(18002)?Visibility.Visible:Visibility.Collapsed;HomeResearchButton.Visibility = Visibility.Visible;
    }

    internal Action<Window>? PresentPrivateProject { get; set; }

    private async void PrivateProject_Click(object sender, RoutedEventArgs e)
    {
        if (closingInProgress || !PrivateProjectButton.IsEnabled || indexOpeningActive || AudioIndexingActive) return;
        PrivateProjectButton.IsEnabled = false;
        try
        {
            await using var panel = new PrivateTexturePanel(renderMemoryBudget ?? new(cache.AssetMemoryMiB * 1048576L),
                session?.Snapshot.SourceRoot);
            var dialog = new Window
            {
                Title = "Private texture project", Content = panel, Width = 760, Height = 600,
                MinWidth = 316, MinHeight = 380, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            ThemePalette.ApplyWindow(dialog);
            dialog.Closing += (_, args) =>
            {
                if (panel.IsWriting) { args.Cancel = true; return; }
                if (panel.HasDraft && MessageBox.Show(dialog, "Discard the unsaved preview?", dialog.Title,
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                    args.Cancel = true;
            };
            if (PresentPrivateProject != null) PresentPrivateProject(dialog);
            else { dialog.Owner = this; dialog.ShowDialog(); }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            HomeStatus.Text = "Could not open the private texture editor. " + error.Message;
        }
        finally { PrivateProjectButton.IsEnabled = !closingInProgress; }
    }

    private async void HomeView_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string view }) return;
        await OpenHomeViewAsync(view);
    }

    public async Task OpenHomeViewAsync(string view, CancellationToken token = default)
    {
        if(IsLibraryRoute(view)){BeginNavigation();ShowLibrary(view);return;}
        if(view=="home"){Home_Click(this,new());return;}
        if (!RequireWorkspaceNavigation() || session is null) return;
        var navigation = BeginNavigation();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(navigation.Token, token);
        SelectExplorerView(view);
        try
        {
            switch (view)
            {
                case "audio":
                    ShowBrowse("audio", queryOnEntry: false);
                    await QueryAsync(true);
                    break;
                case "strings": await ShowStringsAsync(linked.Token); break;
                case "characters": await ShowCharactersCoreAsync(linked.Token, navigation); break;
                case "textures": await ShowTexturesAsync(linked.Token); break;
                case "scenes": await ShowScenesAsync(linked.Token); break;
                case "records": ShowRecords(); break;
                case "movies": await ShowMoviesAsync(linked.Token); break;case "flowcharts":await ShowFlowchartsAsync(linked.Token);break; case "animation": await ShowAnimationAsync(linked.Token); break;
                case "shader-picker": case "physics-picker": case "raw-archive":
                    await OpenRecordCategoryAsync(view,linked.Token);
                    break;
                default: throw new ArgumentException("Unknown home view.", nameof(view));
            }
            await Dispatcher.InvokeAsync(() =>
            {
                if (navigation.Generation == navigationGeneration) SelectExplorerView(view);
            }, DispatcherPriority.Loaded, linked.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { NavigationError(error); }
    }

    private void SelectExplorerView(string view)
    {
        var request = ++explorerSelectionRequest;
        var navigation = navigationGeneration;
        if (ExplorerTree.SelectedItem is NavigationItem selected && selected.View == view) return;
        TrySelect(allowRetry: true);

        void TrySelect(bool allowRetry)
        {
            if (request != explorerSelectionRequest || navigation != navigationGeneration || closingInProgress) return;
            if (ExplorerTree.SelectedItem is NavigationItem current && current.View == view) return;
            var previousSynchronization = synchronizingExplorer;
            synchronizingExplorer = true;
            try
            {
                if (!Select(ExplorerTree) && allowRetry)
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => TrySelect(allowRetry: false));
            }
            finally { synchronizingExplorer = previousSynchronization; }
        }

        bool Select(ItemsControl parent)
        {
            foreach (var item in parent.Items.OfType<NavigationItem>())
            {
                if (parent.ItemContainerGenerator.ContainerFromItem(item) is not TreeViewItem container) continue;
                if (item.View == view && item.Group is null && item.Language is null)
                {
                    container.IsSelected = true;
                    return true;
                }
                if (!item.Children.Any(child => child.View == view)) continue;
                container.IsExpanded = true;
                if (Select(container)) return true;
            }
            return false;
        }
    }
}

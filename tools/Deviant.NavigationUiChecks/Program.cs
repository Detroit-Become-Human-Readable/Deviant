using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Catalog;
using Deviant.Core;
using Deviant.Desktop;

class Program
{
    static void Check(bool value,string label){if(!value)throw new InvalidOperationException(label);Console.WriteLine("PASS "+label);}
    static T Named<T>(FrameworkElement host,string name) where T:FrameworkElement => (T)(host.FindName(name)??throw new InvalidOperationException(name));
    static Task InvokeAsync(AudioWindow window,string method,params object[] args)=>(Task)typeof(AudioWindow).GetMethod(method,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(window,args)!;
    internal static void WriteArchive(string index)
    {
        const int count=251; var bytes=new byte[IndexLayout.HeaderLength+count*IndexLayout.RecordLength];
        IndexLayout.Magic.CopyTo(bytes);BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20),18);BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(101),count);
        for(int i=0;i<count;i++)
        {
            var row=bytes.AsSpan(IndexLayout.HeaderLength+i*IndexLayout.RecordLength,IndexLayout.RecordLength);
            BinaryPrimitives.WriteUInt32BigEndian(row,(uint)(i==250?1:29));
            BinaryPrimitives.WriteUInt32BigEndian(row[8..],(uint)(1000+i));
            BinaryPrimitives.WriteUInt32BigEndian(row[12..],(uint)(i*8));
            BinaryPrimitives.WriteUInt32BigEndian(row[16..],8);
        }
        File.WriteAllBytes(index,bytes);File.WriteAllBytes(Path.ChangeExtension(index,".dat"),new byte[count*8]);
    }
    // Exercise the real controls and scroll viewport without creating a native window.
    static void CheckInlineActivity(bool light)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml") });
        ThemePalette.Initialize(app, light);
        try
        {
            var view = new AnimationRecordView();
            var library = view.CinematicLibrary;
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var operation = library.GetType().GetField("operation", flags)!;
            var update = library.GetType().GetMethod("UpdateButtons", flags)!;
            void SetWork(CancellationTokenSource? work)
            {
                operation.SetValue(library, work);
                update.Invoke(library, null);
            }
            bool Inline(bool foreground = false) => AudioWindow.HasInlineAnimationProgress(view, foreground);
            void Layout(int width = 980, int height = 570)
            {
                view.Measure(new Size(width, height));
                view.Arrange(new Rect(0, 0, width, height));
                view.UpdateLayout();
            }
            Layout();
            Check(!Inline(), "idle library does not own progress");
            using var first = new CancellationTokenSource();
            SetWork(first);
            library.LibraryStatus.Text = "Finding animations";
            Layout();
            Check(Inline() && view.ActivityProgress is { IsActive:true, Stage:"Finding animations" },
                "visible inline controls own presentation while the workspace stays active");
            Check(!Inline(true), "foreground operation keeps the footer");
            library.CancelOperation.IsEnabled = false;
            Check(!Inline(), "unavailable inline Cancel keeps the footer");
            library.CancelOperation.IsEnabled = true;
            Layout(420, 210);
            Check(!Inline(), "horizontally clipped controls keep the footer");
            Layout(980, 210);
            library.PageScroll.ScrollToBottom();
            view.UpdateLayout();
            Check(library.PageScroll.VerticalOffset > 0 && !Inline(), "scrolling away restores footer progress");
            library.PageScroll.ScrollToTop();
            Layout();
            Check(Inline(), "scrolling back restores inline ownership");
            library.CancelOperation.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(first.IsCancellationRequested && view.ActivityProgress.IsActive, "inline cancellation keeps tracking until completion");
            SetWork(null);
            Check(!Inline() && !view.ActivityProgress.IsActive, "completion releases progress");
            using var second = new CancellationTokenSource();
            SetWork(second);
            Layout();
            view.WorkspaceTabs.SelectedItem = view.NamedGameplayTab;
            Layout();
            Check(second.IsCancellationRequested && !Inline() && view.ActivityProgress.IsActive,
                "tab switch preserves cancellation and footer tracking while work drains");
            SetWork(null);
            Check(!view.ActivityProgress.IsActive && app.Windows.Count == 0, "unshown fixture settled");
        }
        finally { ThemePalette.Dispose(); }
    }
    [STAThread] static void Main(string[] args)
    {
        BuildIdentityChecks.Run();
        WindowPlacementChecks.Run();
        if(args is ["--window-placement"]) return;
        if(args is ["--mesh-project-panel",var projectSource,var projectFirst,var projectSecond,var projectWire,var projectOutput]){NativeMeshProjectPanelChecks.Run(projectSource,projectFirst,projectSecond,projectWire,projectOutput);return;}
        if(args is ["--mesh-panel-unqualified-placement",var noPlaceSource,var noPlaceGlb,var noPlaceOutput,var noPlaceReceipt]){NativeMeshRecipePanelChecks.Run(noPlaceSource,noPlaceGlb,noPlaceOutput,expectedPath:noPlaceReceipt,placementUnsupported:true);return;}
        if(args is ["--broader-mesh-panel",var broadSource,var broadGlb,var broadOutput,var broadReceipt]){NativeMeshRecipePanelChecks.Run(broadSource,broadGlb,broadOutput,expectedPath:broadReceipt);return;}
        if(args is ["--mesh-recipe-panel",var fbxSource,var fbxGlb,var fbxOutput,var blenderExe]){NativeMeshRecipePanelChecks.Run(fbxSource,fbxGlb,fbxOutput,blenderExe);return;}
        if(args is ["--mesh-recipe-panel",var meshSource,var meshGlb,var meshOutput]){NativeMeshRecipePanelChecks.Run(meshSource,meshGlb,meshOutput);return;}
        if(args is ["--private-texture-panel"]) { PrivateTexturePanelChecks.Run(); return; }
        if(args is ["--private-texture-panel", var output]) { PrivateTexturePanelChecks.Run(output); return; }
        if(args is ["--startup-presentation"]) { StartupPresentationDiagnosticChecks.Run(); StartupPresentationRefreshChecks.Run(); StartupRetainedRasterChecks.Run(); return; }
        if(args is ["--playback-close"]) { PlaybackCloseChecks.Run(); return; }
        if(args is ["--actor-scene-ui",var actorSceneIndex]) { ActorSceneUiChecks.Run(actorSceneIndex);return; }
        if(args is ["--pair-materials-ui",var materialIndex]) { PairMaterialsUiChecks.Run(materialIndex);return; }
        if(args is ["--mixed-preview-ui"]) { Environment.ExitCode=MixedPreviewUiChecks.Run();return; }
        if(args is ["--owner-only-items",var indexPath]) { OwnerOnlyItemChecks.Run(indexPath);return; }
        if(args is ["--environment-roles",var sceneIndex]) { EnvironmentRoleChecks.Run(sceneIndex);return; }
        if(args is ["--isolated-preview-ui"]) { Environment.ExitCode=IsolatedPreviewUiChecks.Run();return; }
        if(args is ["--camera-tracks"]) { CameraTrackFilterChecks.Run(); return; }
        if(args is ["--native-translation"]) { Environment.ExitCode=NativeTranslationUiChecks.Run();return; }
        if(args is ["--inline-activity", "light" or "dark"]) { CheckInlineActivity(args[1]=="light");return; }
        if(args is ["--menu-ui"]) { Environment.ExitCode=MenuMusicChecks.RunWindow();return; }
        if(args is ["--menu-music"] or ["--verify-menu-music",_,_])
        {
            MenuMusicChecks.RunAsync(args).GetAwaiter().GetResult();
            return;
        }
        var app=new Application{ShutdownMode=ShutdownMode.OnExplicitShutdown}; int exit=1;
        app.Resources.MergedDictionaries.Add(new ResourceDictionary{Source=new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml",UriKind.Absolute)});
        var theme=typeof(AudioWindow).Assembly.GetType("Deviant.Desktop.ThemePalette")!;
        theme.GetMethod("Initialize")!.Invoke(null,new object[]{app,true});
        Dispatcher.CurrentDispatcher.BeginInvoke(async()=>
        {
            AudioWindow? window=null;
            try
            {
                var root=Path.GetFullPath(args[0]);if(Directory.Exists(root))throw new InvalidOperationException("Fresh scratch path required");Directory.CreateDirectory(root);
                var archiveDir=Path.Combine(root,"archive");Directory.CreateDirectory(archiveDir);var index=Path.Combine(archiveDir,"synthetic.idx");WriteArchive(index); WorkflowDiagnostics.Current=new LocalDiagnosticLog(Path.Combine(root,"logs"),"nav-fixture");
                var aliases=new AliasStore(Path.Combine(root,"library"));var library=new LibraryStore(aliases.LibraryRoot);
                var cache=new CacheManager(Path.Combine(root,"settings"),new CacheSettings(Path.Combine(root,"cache"),512L*1024*1024,1){AssetMemoryMiB=512,AnimatedBackground=false});
                window=new AudioWindow(cache,aliases);using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var privateProject=Named<Button>(window,"PrivateProjectButton");
                int projects=0;
                window.PresentPrivateProject=dialog=>
                {
                    if(dialog.Content is PrivateTexturePanel { Current:null } panel && panel.Open.IsEnabled &&
                        !dialog.IsVisible && !privateProject.IsEnabled)projects++;
                    dialog.Close();
                };
                privateProject.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(projects==1&&privateProject.IsEnabled&&!window.IsWorkspaceValidated&&
                    Named<Grid>(window,"HomeHost").Visibility==Visibility.Visible&&app.Windows.Count==1,
                    "private texture project opens from Home without an archive and closes cleanly");
                await window.OpenHomeViewAsync("bookmarks",timeout.Token);
                var list=Named<ListView>(window,"LibraryList");var open=Named<Button>(window,"LibraryOpenButton");var clear=Named<Button>(window,"LibraryClearSelectionButton");
                Check(!window.IsWorkspaceValidated && Named<Grid>(window,"LibraryHost").Visibility==Visibility.Visible && Named<Grid>(window,"ContentHost").Visibility==Visibility.Collapsed,"Bookmarks without an open archive is a real list, not a modal");
                Check(list.Items.Count==0&&!open.IsEnabled&&Named<TextBlock>(window,"LibraryEmpty").Text.Contains("No bookmarks yet"),"clear empty state and disabled Open");
                Check(Named<Button>(window,"HistoryBack").IsEnabled,"Back enabled without workspace");
                await InvokeAsync(window,"MoveHistoryAsync",-1);Check(Named<Grid>(window,"HomeHost").Visibility==Visibility.Visible,"Back to Home");
                await InvokeAsync(window,"MoveHistoryAsync",1);Check(Named<Grid>(window,"LibraryHost").Visibility==Visibility.Visible,"Forward to Bookmarks");
                var snapshot=await new ArchiveReader().OpenAsync(index,cancellationToken:timeout.Token);
                var revision=new SourceRevision(snapshot.IndexContentId,snapshot.PhysicalSourceStamp);
                var entry=await library.OpenWorkspaceAsync(index,revision,"Synthetic archive");
                var identity=new ResourceIdentity(snapshot.IndexContentId,250);
                await library.BookmarkAsync(entry.Id,"references",identity,revision,"Exact saved reference");
                await library.BookmarkAsync(entry.Id,"references",new(snapshot.IndexContentId,249),revision,"Other saved reference");
                await InvokeAsync(window,"RefreshLibraryAsync");
                Check(list.Items.Count==2&&!open.IsEnabled,"populated saved items and no default selection");
                list.SelectedItems.Add(list.Items[0]);list.SelectedItems.Add(list.Items[1]);Check(!open.IsEnabled&&clear.IsEnabled,"multiple selections cannot silently open the first");
                clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Check(list.SelectedItems.Count==0&&!open.IsEnabled,"clear selection works");
                list.SelectedItem=list.Items.Cast<object>().Single(x=>(string)x.GetType().GetProperty("Label")!.GetValue(x)! == "Exact saved reference");
                Check(open.IsEnabled,"one saved asset can open");await InvokeAsync(window,"OpenLibrarySelectionAsync");

                Check(window.IsWorkspaceValidated&&Named<ContentControl>(window,"ReferencesHost").Visibility==Visibility.Visible&&window.ReferenceBrowser.SelectedIdentity==identity,"saved asset reopens exact workspace and exact resource directly");
                await window.OpenHomeViewAsync("home",timeout.Token);
                privateProject.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Check(projects==2&&privateProject.IsEnabled&&window.IsWorkspaceValidated&&
                    Named<Grid>(window,"HomeHost").Visibility==Visibility.Visible&&app.Windows.Count==1,
                    "private project closes back to Home without replacing the active workspace");
                await window.OpenHomeViewAsync("shader-picker",timeout.Token);
                var research=(FrameworkElement)typeof(AudioWindow).GetField("recordsView",BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(window)!;
                var rows=Named<ListView>(research,"ContainerRows");var search=Named<TextBox>(research,"ContainerSearch");var inspect=Named<Button>(research,"OpenContainerButton");
                Check(Named<FrameworkElement>(research,"ContainerPicker").Visibility==Visibility.Visible&& rows.Items.Count==250&&!inspect.IsEnabled,"embedded selector shows all 250 containers, no modal/truncation");
                search.Text="0x000004E1";Check(rows.Items.Count==1&&Named<TextBlock>(research,"ContainerStatus").Text.Contains("1 of 250"),"exact last-container search and accurate count");
                rows.SelectedIndex=0;Check(inspect.IsEnabled,"Inspect enabled only with explicit selection");
                Named<Button>(research,"ClearContainerSelection").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));Check(!inspect.IsEnabled&&rows.SelectedIndex<0,"research clear selection");
                await window.OpenHomeViewAsync("bookmarks",timeout.Token);Check(Named<Grid>(window,"LibraryHost").Visibility==Visibility.Visible&&Named<Grid>(window,"ContentHost").Visibility==Visibility.Collapsed,"Bookmarks escapes research selector immediately");
                var missing=await library.OpenWorkspaceAsync(Path.Combine(root,"missing","absent.idx"),revision,"Missing archive"); await library.BookmarkAsync(missing.Id,"references",identity,revision,"Unavailable bookmark"); await InvokeAsync(window,"RefreshLibraryAsync"); list.SelectedItem=list.Items.Cast<object>().Single(x=>(string)x.GetType().GetProperty("Label")!.GetValue(x)! == "Unavailable bookmark"); await InvokeAsync(window,"OpenLibrarySelectionAsync"); Check(Named<Grid>(window,"LibraryHost").Visibility==Visibility.Visible && Named<TextBlock>(window,"LibraryEmpty").Text.Contains("absent.idx"),"unavailable workspace reports the real failure and stays on Bookmarks"); Check(app.Windows.Count<=1,"no blocking dialog or extra window created");exit=0;
            }
            catch(Exception error){Console.Error.WriteLine(error);}
            finally{window?.Close(); if(WorkflowDiagnostics.Current is {} log){WorkflowDiagnostics.Current=null;await log.DisposeAsync();} app.Shutdown(exit);}
        });app.Run();Environment.ExitCode=exit;
    }
}

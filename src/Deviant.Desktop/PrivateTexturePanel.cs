using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Deviant.Browser;
using Deviant.Formats.Textures;
using Microsoft.Win32;
using Store = Deviant.Browser.ProjectTextureStore;

namespace Deviant.Desktop;

/// <summary>Editor for an existing private copy. Its only writable target is the verified project.</summary>
internal sealed class PrivateTexturePanel : UserControl, IAsyncDisposable
{
    private sealed record ImageLease(BitmapSource Image, byte[]? Draft, IDisposable Lease) : IDisposable
    { public void Dispose() => Lease.Dispose(); }

    private readonly AssetMemoryBudget budget;
    private readonly string? archiveRoot;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TextBlock title = Label(""), properties = Label(""), savedName = Label("Saved");
    private readonly TextBlock hint = Label("Choose an existing private project folder to compare a PNG or DDS with the saved texture, save a replacement, or restore the original.");
    private readonly StackPanel layout = new() { Margin = new Thickness(18) };
    private readonly UniformGrid pictures = new() { Margin = new Thickness(0, 8, 0, 12) };
    internal readonly TextBlock FolderPath = Label(""), Status = Label("");
    internal readonly Button Open = Command("Open project folder…"), Reload = Command("Reload"), CloseProject = Command("Close project");
    internal readonly Button Pick = Command("Preview PNG or DDS…"), Apply = Command("Save replacement"),
        Discard = Command("Discard draft"), Undo = Command("Undo replacement"), Cancel = Command("Cancel");
    internal readonly Button ExportSaved = Command("Export saved PNG…"), ExportOriginal = Command("Export original PNG…");
    internal readonly Button ExportOverlay = Command("Export overlay package");
    internal readonly Image Original = Preview("Original texture"), Saved = Preview("Saved texture"), Draft = Preview("Unsaved replacement");
    internal Func<string?> ChooseFolder { get; set; }
    internal Func<string?> ChooseImage { get; set; }
    internal Func<bool, string?> ChooseExport { get; set; }
    internal Func<string?> ChooseOverlay { get; set; }
    internal Task Running { get; private set; } = Task.CompletedTask;
    internal ProjectTextureCheckpoint? Current { get; private set; }
    private string? folder;
    private ImageLease? original, saved, draft;
    private CancellationTokenSource? pending;
    internal bool HasDraft => draft != null;
    internal bool IsWriting { get; private set; }
    private bool busy, disposed;

    internal PrivateTexturePanel(AssetMemoryBudget budget, string? archiveRoot = null)
    {
        this.budget = budget;
        this.archiveRoot = archiveRoot;
        ChooseFolder = () =>
        {
            var dialog = new OpenFolderDialog { Title = "Open a private texture project" };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FolderName : null;
        };
        ChooseImage = () =>
        {
            var dialog = new OpenFileDialog { Title = "Preview a replacement",
                Filter = "PNG or DDS texture|*.png;*.dds" };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
        };
        ChooseExport = useOriginal =>
        {
            var dialog = new SaveFileDialog { Title = useOriginal ? "Export the original texture" : "Export the saved texture",
                Filter = "PNG texture|*.png", DefaultExt = ".png", AddExtension = true,
                FileName = useOriginal ? "original.png" : "saved.png", CheckPathExists = true, OverwritePrompt = false };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
        };
        ChooseOverlay = () =>
        {
            var dialog = new SaveFileDialog { Title = "Export detached texture overlay",
                Filter = "Deviant texture overlay|*.dtx", DefaultExt = ".dtx", AddExtension = true,
                FileName = "replacement.dtx", CheckPathExists = true, OverwritePrompt = false };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
        };
        ExportOverlay.ToolTip = "Portable saved DDS and source receipt. Not yet a game-loadable mod.";
        SetResourceReference(BackgroundProperty, "SurfaceBackground");
        SetResourceReference(ForegroundProperty, "WindowForeground");
        title.FontWeight = FontWeights.SemiBold; title.FontSize = 21;
        title.Margin = new Thickness(0, 2, 0, 2);
        FolderPath.FontSize = 12;
        FolderPath.SetResourceReference(TextBlock.ForegroundProperty, "WindowForeground");
        AutomationProperties.SetName(FolderPath, "Project folder");
        properties.FontWeight = FontWeights.SemiBold;
        properties.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        properties.Margin = new Thickness(0, 8, 0, 4);
        AutomationProperties.SetLiveSetting(Status, AutomationLiveSetting.Polite);
        foreach (var primary in new[] { Open, Pick, Apply })
        {
            primary.FontWeight = FontWeights.SemiBold;
            primary.SetResourceReference(BorderBrushProperty, "AccentBrush");
            primary.SetResourceReference(BackgroundProperty, "SelectionBackground");
            primary.SetResourceReference(ForegroundProperty, "SelectionForeground");
        }
        pictures.Children.Add(Card(Label("Original"), Original));
        pictures.Children.Add(Card(savedName, Saved));
        pictures.Children.Add(Card(Label("Draft"), Draft));
        var footer = Label("Edits stay in this project. Game files are unchanged.");
        footer.Margin = new Thickness(0, 10, 0, 0);
        footer.FontSize = 12;
        var actions = new WrapPanel { Children = { Pick, Apply, Discard, Undo, Cancel, ExportSaved, ExportOriginal, ExportOverlay } };
        var commands = new WrapPanel { Children = { Open, Reload, CloseProject } };
        foreach (var child in new FrameworkElement[] { title, hint, FolderPath, commands, properties, pictures, actions, Status, footer })
            layout.Children.Add(child);
        Content = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = layout
        };
        SizeChanged += (_, e) =>
        {
            double height = Math.Clamp(e.NewSize.Width * .4, 108, 244);
            Saved.Height = Draft.Height = Original.Height = height;
        };
        Cancel.Click += (_, _) => { if (!IsWriting) pending?.Cancel(); };
        foreach (var button in new[] { Open, Reload, CloseProject, Pick, Apply, Discard, Undo, ExportSaved, ExportOriginal, ExportOverlay })
            button.Click += (_, _) => { if (button.IsEnabled && !busy && !disposed) Running = Execute(button); };
        Refresh();
    }

    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 7) };
    private static Button Command(string label) => new() { Content = label, Margin = new Thickness(0, 2, 6, 5), Padding = new Thickness(11, 6, 11, 6) };
    private static Image Preview(string label)
    {
        var image = new Image { Height = 160, Stretch = Stretch.Uniform, Margin = new Thickness(4) };
        AutomationProperties.SetName(image, label);
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        return image;
    }

    private static StackPanel Card(TextBlock label, Image image)
    {
        var checks = new DrawingGroup();
        using (var drawing = checks.Open())
        {
            drawing.DrawRectangle(Brushes.Gainsboro, null, new Rect(0, 0, 16, 16));
            drawing.DrawRectangle(Brushes.DarkGray, null, new Rect(0, 0, 8, 8));
            drawing.DrawRectangle(Brushes.DarkGray, null, new Rect(8, 8, 8, 8));
        }
        var background = new DrawingBrush(checks) { TileMode = TileMode.Tile,
            ViewportUnits = BrushMappingMode.Absolute, Viewport = new Rect(0, 0, 16, 16) };
        background.Freeze();
        label.FontWeight = FontWeights.SemiBold;
        var card = new Border { Background = background, Child = image, Margin = new Thickness(0, 0, 6, 0) };
        return new StackPanel { Children = { label, card } };
    }

    private void Refresh()
    {
        bool available = !busy && !disposed;
        layout.MaxWidth = folder == null ? 440 : 1000;
        layout.VerticalAlignment = folder == null ? VerticalAlignment.Center : VerticalAlignment.Top;
        Open.IsEnabled = available && draft == null;
        Reload.IsEnabled = CloseProject.IsEnabled = available && folder != null && draft == null;
        Pick.IsEnabled = available && draft == null && Current is { Texture.ReplacementSha256: null };
        Apply.IsEnabled = Discard.IsEnabled = available && draft != null;
        Undo.IsEnabled = available && Current?.Texture.ReplacementSha256 != null;
        bool edited = Current?.Texture.ReplacementSha256 != null;
        ExportSaved.IsEnabled = available && Current != null && draft == null;
        ExportOverlay.IsEnabled = ExportOriginal.IsEnabled = ExportSaved.IsEnabled && edited;
        ExportSaved.Visibility = Current != null && draft == null ? Visibility.Visible : Visibility.Collapsed;
        ExportOverlay.Visibility = ExportOriginal.Visibility = edited && draft == null ? Visibility.Visible : Visibility.Collapsed;
        var readOnlyTask = busy && !IsWriting && pending != null;
        Open.Visibility = folder == null && !busy ? Visibility.Visible : Visibility.Collapsed;
        Reload.Visibility = CloseProject.Visibility = available && folder != null && draft == null ?
            Visibility.Visible : Visibility.Collapsed;
        Cancel.Visibility = readOnlyTask ? Visibility.Visible : Visibility.Collapsed;
        Apply.Visibility = Discard.Visibility = draft != null ? Visibility.Visible : Visibility.Collapsed;
        Pick.Visibility = Current != null && draft == null && !edited ? Visibility.Visible : Visibility.Collapsed;
        Undo.Visibility = edited ? Visibility.Visible : Visibility.Collapsed;
        pictures.Visibility = Current == null ? Visibility.Collapsed : Visibility.Visible;
        pictures.Columns = draft == null && !edited ? 1 : 2;
        pictures.Children[0].Visibility = original == null ? Visibility.Collapsed : Visibility.Visible;
        pictures.Children[2].Visibility = draft == null ? Visibility.Collapsed : Visibility.Visible;
        savedName.Text = edited ? "Saved replacement" : "Saved original";
        FolderPath.Visibility = properties.Visibility = folder != null ? Visibility.Visible : Visibility.Collapsed;
        hint.Visibility = folder == null ? Visibility.Visible : Visibility.Collapsed;
        FolderPath.Text = folder == null ? "" : "Folder  " + folder;
        if (Current?.Texture is { } texture)
        {
            title.Text = Path.GetFileName(folder);
            properties.Text = $"{texture.Mip.Width} × {texture.Mip.Height} · BGRA8 · {(texture.IsSrgb ? "sRGB" : "Linear")} · Revision {texture.Revision}";
        }
        else { title.Text = "Edit a private texture"; properties.Text = ""; }
    }

    private void DropDraft()
    {
        Draft.Source = null; draft?.Dispose(); draft = null;
    }

    private void Reset()
    {
        DropDraft();
        Original.Source = null; original?.Dispose(); original = null;
        Saved.Source = null; saved?.Dispose(); saved = null;
        Current = null; folder = null;
    }

    private void CheckFolder(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal)) throw new InvalidDataException("Select a local folder.");
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
        {
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0 ||
                string.Equals(dir.FullName, archiveRoot, StringComparison.OrdinalIgnoreCase) ||
                File.Exists(Path.Combine(dir.FullName, "BigFile_PC.idx")))
                throw new InvalidDataException("Choose a private project outside the game folder.");
        }
    }

    /// <summary>Publish a new file only after the full export succeeds. Never write inside a project or game folder.</summary>
    private void ExportFile(string project, ProjectTextureCheckpoint checkpoint, string destination,
        bool useOriginal, bool overlay, CancellationToken token)
    {
        CheckFolder(project);
        if (!Path.IsPathFullyQualified(destination) || destination.StartsWith(@"\\", StringComparison.Ordinal) ||
            destination.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("Choose a local export file.");
        var full = Path.GetFullPath(destination);
        string extension = overlay ? ".dtx" : ".png";
        if (!string.Equals(Path.GetExtension(full), extension, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(full).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException($"Choose a {extension} filename.");
        var parent = Path.GetDirectoryName(full)!;
        void ValidateDestination()
        {
            CheckFolder(parent);
            for (var dir = new DirectoryInfo(parent); dir != null; dir = dir.Parent)
                if (string.Equals(dir.FullName, project, StringComparison.OrdinalIgnoreCase) ||
                    File.Exists(Path.Combine(dir.FullName, "original.etf")) && Directory.Exists(Path.Combine(dir.FullName, "edits")))
                    throw new InvalidDataException("Choose a location outside private project folders.");
            if (Path.Exists(full)) throw new IOException("The export file already exists. Choose a new name.");
        }
        ValidateDestination();
        token.ThrowIfCancellationRequested();
        var temporary = Path.Combine(parent, $".deviant-export-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                if (overlay) Store.ExportOverlay(project, checkpoint, stream, budget, token);
                else Store.ExportPng(project, checkpoint, stream, budget, useOriginal, token);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            ValidateDestination();
            File.Move(temporary, full, overwrite: false);
            created = false;
        }
        finally { if (created) File.Delete(temporary); }
    }

    private async Task Execute(Button command)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        pending = request;
        bool save = command == Apply, undo = command == Undo;
        bool overlay = command == ExportOverlay;
        bool export = command == ExportSaved || command == ExportOriginal || overlay;
        IsWriting = save || undo;
        busy = true; Refresh();
        var token = request.Token;
        bool committed = false;
        try
        {
            if (command == CloseProject) { Reset(); Status.Text = "Project closed."; return; }
            if (command == Discard) { DropDraft(); Status.Text = "Draft discarded. The saved texture is unchanged."; return; }
            if (export)
            {
                bool useOriginal = command == ExportOriginal;
                var file = overlay ? ChooseOverlay() : ChooseExport(useOriginal);
                if (file == null) return;
                var selected = Current!;
                var root = folder!;
                Status.Text = "Exporting verified texture pixels…";
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                token.ThrowIfCancellationRequested();
                await Task.Run(() => ExportFile(root, selected, file, useOriginal, overlay, token), token);
                if (!disposed) Status.Text = overlay ? $"Exported {Path.GetFileName(file)}. Detached package only; game unchanged." : $"Exported {Path.GetFileName(file)}. Project unchanged.";
                return;
            }
            if (command == Pick)
            {
                var file = ChooseImage();
                if (file == null) return;
                Status.Text = "Checking image and texture layout…";
                var selected = Current!;
                var root = folder!;
                await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                token.ThrowIfCancellationRequested();
                var preview = await Task.Run(() => { CheckFolder(root); return LoadImage(root, selected, file, token); }, token);
                if (token.IsCancellationRequested) { preview.Dispose(); token.ThrowIfCancellationRequested(); }
                draft = preview; Draft.Source = preview.Image;
                Status.Text = $"Draft from {Path.GetFileName(file)}. Save to update this project.";
                return;
            }
            var path = command == Open ? ChooseFolder() : folder;
            if (path == null) return;
            var pin = Current;
            var bytes = draft?.Draft;
            Status.Text = save ? "Saving the reviewed draft…" : undo ? "Restoring the original…" : "Verifying project…";
            var checkpoint = await Task.Run(() =>
            {
                CheckFolder(path);
                if (save) return Store.Apply(path, pin!, bytes!, budget, token);
                if (undo) return Store.Undo(path, pin!, budget, token);
                return Store.Open(path, budget, token);
            }, token);
            committed = save || undo;
            if (disposed) return;
            ImageLease? next = null, previous = null;
            try
            {
                next = await Task.Run(() => LoadImage(path, checkpoint, null, token), token);
                if (checkpoint.Texture.ReplacementSha256 != null)
                    previous = await Task.Run(() => LoadImage(path, checkpoint, null, token, true), token);
                token.ThrowIfCancellationRequested();
                Reset();
                folder = Path.GetFullPath(path); Current = checkpoint;
                saved = next; Saved.Source = next.Image;
                original = previous; Original.Source = previous?.Image;
                next = previous = null;
            }
            finally { next?.Dispose(); previous?.Dispose(); }
            Status.Text = checkpoint.Texture.ReplacementSha256 != null ? "Undo restores the original texture." :
                "Choose a matching single-mip RGBA8 DDS or an 8-bit PNG up to 16 MiB.";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!disposed) Status.Text = "Cancelled. No changes saved.";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or
            InvalidOperationException or NotSupportedException or UnauthorizedAccessException or OverflowException)
        {
            if (command != Pick && !export) { Reset(); }
            Status.Text = committed ? "The project changed on disk. Reopen it to verify the result." :
                export ? "PNG export unavailable. Choose a new PNG outside game and project folders, or reload the project." :
                command == Pick ? "Preview unavailable. Check the dimensions, color space, format and saved revision." :
                "Project unavailable or changed. Reopen it before editing.";
        }
        finally { pending = null; IsWriting = busy = false; Refresh(); }
    }

    private ImageLease LoadImage(string path, ProjectTextureCheckpoint checkpoint, string? file, CancellationToken token,
        bool showOriginal = false)
    {
        var pin = checkpoint.Texture;
        int pixelBytes = checked(pin.Mip.Width * pin.Mip.Height * 4);
        const int limit = MaterialOverrideManifest.MaximumReplacementBytes;
        var memory = budget.Reserve(checked(pixelBytes * 2L + (file == null ? 0 : limit)), "private texture preview");
        try
        {
            byte[]? input = null;
            if (file != null)
            {
                if (!Path.IsPathFullyQualified(file) || file.StartsWith(@"\\", StringComparison.Ordinal) ||
                    file.StartsWith("//", StringComparison.Ordinal))
                    throw new InvalidDataException("Select a local texture.");
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length is < 1 or > limit) throw new InvalidDataException("Image size limit.");
                input = new byte[(int)stream.Length];
                stream.ReadExactly(input);
                token.ThrowIfCancellationRequested();
                if (!DdsTextureReader.IsDds(input))
                {
                    using var conversion = budget.Reserve(stream.Length + (256L << 10), "private texture PNG");
                    input = ProjectPngTexture.ToDds(input, pin.IsSrgb, token);
                }
            }
            byte[] bgra = showOriginal ? Store.PreviewOriginalBgra(path, checkpoint, budget, token) :
                Store.PreviewBgra(path, checkpoint, budget, input, token);
            // Encode linear channels for display only. Never modify the saved data or alpha.
            if (!pin.IsSrgb)
            {
                var lut = Enumerable.Range(0,256).Select(v => Color.FromScRgb(1, v / 255f, 0, 0).R).ToArray();
                for (int i = 0; i < bgra.Length; i += 4)
                {
                    if ((i & 65535) == 0) token.ThrowIfCancellationRequested();
                    for (int c = i; c < i + 3; c++) bgra[c] = lut[bgra[c]];
                }
            }
            var bitmap = BitmapSource.Create(pin.Mip.Width, pin.Mip.Height, 96, 96, PixelFormats.Bgra32,
                null, bgra, checked(pin.Mip.Width * 4));
            bitmap.Freeze();
            token.ThrowIfCancellationRequested();
            memory.ReduceTo(pixelBytes + (input?.Length ?? 0));
            return new(bitmap, input, memory);
        }
        catch { memory.Dispose(); throw; }
    }

    public async ValueTask DisposeAsync()
    {
        Dispatcher.VerifyAccess();
        if (!disposed) { disposed = true; lifetime.Cancel(); }
        await Running;
        Reset(); Refresh(); lifetime.Dispose();
    }
}

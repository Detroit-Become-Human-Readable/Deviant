using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Desktop;
using Deviant.Formats.Textures;

internal static class PrivateTexturePanelChecks
{
    private static void Need(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    internal static void Run(string? output = null)
    {
        if (output != null) output = Path.GetFullPath(output);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri("pack://application:,,,/Deviant;component/ControlStyles.xaml") });
        var dispatcher = Dispatcher.CurrentDispatcher;
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        try
        {
            var pump = new DispatcherFrame();
            var work = Exercise(app, output);
            _ = work.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => pump.Continue = false)), TaskScheduler.Default);
            Dispatcher.PushFrame(pump);
            work.GetAwaiter().GetResult();
            Need(app.Windows.Count == 0, "Unexpected visible UI.");
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }

    private static async Task Exercise(Application app, string? output)
    {
        foreach (bool light in new[] { false, true })
        {
            ThemePalette.Initialize(app, light);
            var root = Directory.CreateTempSubdirectory("private-panel-");
            var budget = new AssetMemoryBudget(96L << 20);
            string path = Path.Combine(root.FullName, "Blue weave");
            bool srgb = !light;
            string image = Path.Combine(root.FullName, srgb ? "sample.png" : "sample.dds");
            try
            {
                var initial = Fixture(path, image, srgb, budget, output);
                var panel = new PrivateTexturePanel(budget) { ChooseFolder = () => path, ChooseImage = () => image };
                await using (panel)
                {
                    async Task Click(Button button)
                    {
                        Need(button.IsEnabled, "Disabled " + button.Content);
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await panel.Running.WaitAsync(TimeSpan.FromSeconds(12));
                    }
                    byte[] Pixels(Image view)
                    {
                        var bitmap = (BitmapSource)view.Source;
                        Need(bitmap.IsFrozen && bitmap.PixelWidth == 8 && bitmap.PixelHeight == 8, "Unexpected preview.");
                        byte[] pixels = new byte[256];
                        bitmap.CopyPixels(pixels, 32, 0);
                        return pixels;
                    }
                    void Render(string stage, params FrameworkElement[] controls)
                    {
                        foreach (int width in new[] { 276, 710 })
                        {
                            var size = new Size(width, 580);
                            panel.Measure(size); panel.Arrange(new Rect(size)); panel.UpdateLayout();
                            foreach (var element in controls)
                            {
                                var box = element.TransformToAncestor(panel).TransformBounds(new Rect(element.RenderSize));
                                Need(element.Visibility == Visibility.Visible && box.Width > 0 && box.Height > 0 &&
                                    new Rect(size).Contains(box), $"Clipped control {element} at {width} in {stage}.");
                            }
                            var raster = new RenderTargetBitmap(width, 580, 96, 96, PixelFormats.Pbgra32);
                            raster.Render(panel);
                            var data = new byte[width * 580 * 4]; raster.CopyPixels(data, width * 4, 0);
                            Need(data.Distinct().Count() > 16, "Blank panel.");
                            if (output == null) continue;
                            var name = $"private-{(light ? "light" : "dark")}-{width}-{stage}.png";
                            using var target = new FileStream(Path.Combine(output, name), FileMode.CreateNew, FileAccess.Write);
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(raster)); encoder.Save(target);
                        }
                    }
                    Render("open", panel.Open);
                    panel.ChooseFolder = () => null;
                    await Click(panel.Open);
                    Need(panel.Current == null && panel.Open.IsEnabled, "Picker cancellation changed project.");
                    panel.ChooseFolder = () => path;
                    await Click(panel.Open);
                    Need(panel.Current == initial && !panel.Undo.IsEnabled && !panel.Apply.IsEnabled &&
                        panel.FolderPath.Text.EndsWith(path, StringComparison.Ordinal), "Initial state or folder.");
                    Render("original", panel.Pick, panel.Saved, panel.FolderPath, panel.Reload, panel.CloseProject, panel.ExportSaved);
                    var original = Pixels(panel.Saved);
                    Need(panel.ExportSaved.IsEnabled && !panel.ExportOriginal.IsEnabled && !panel.ExportOverlay.IsEnabled, "Initial export controls.");
                    string exportedPath = Path.Combine(root.FullName, "saved.png");
                    panel.ChooseExport = _ => null;
                    await Click(panel.ExportSaved);
                    Need(!File.Exists(exportedPath) && panel.Current == initial, "Cancelled export changed state.");
                    panel.ChooseExport = _ => Path.Combine(path, "forbidden.png");
                    await Click(panel.ExportSaved);
                    Need(!File.Exists(Path.Combine(path, "forbidden.png")) && panel.Current == initial,
                        "Export entered the private project or lost the view.");
                    string cancelledPath = Path.Combine(root.FullName, "cancelled.png");
                    panel.ChooseExport = _ => cancelledPath;
                    panel.ExportSaved.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Need(panel.Cancel.Visibility == Visibility.Visible, "Export has no in-flight cancel.");
                    await Click(panel.Cancel);
                    Need(!File.Exists(cancelledPath) && panel.Current == initial, "Cancelled export created an output.");
                    string protectedDir = Path.Combine(root.FullName, "game-fixture");
                    Directory.CreateDirectory(protectedDir);
                    string protectedIndex = Path.Combine(protectedDir, "BigFile_PC.idx");
                    try
                    {
                        File.WriteAllBytes(protectedIndex, [1,2,3]);
                        panel.ChooseExport = _ => Path.Combine(protectedDir, "forbidden.png");
                        await Click(panel.ExportSaved);
                        Need(!File.Exists(Path.Combine(protectedDir, "forbidden.png")) && panel.Current == initial,
                            "Export wrote into a guarded game folder.");
                    }
                    finally { File.Delete(protectedIndex); Directory.Delete(protectedDir); }
                    panel.ChooseExport = _ => exportedPath;
                    await Click(panel.ExportSaved);
                    Need(File.Exists(exportedPath) && panel.Current == initial, "Original export failed.");
                    byte[] originalExport = File.ReadAllBytes(exportedPath);
                    var decodedOriginal = ProjectPngTexture.ToDds(originalExport, srgb);
                    var rawOriginal = ProjectTextureStore.PreviewBgra(path, initial, budget);
                    for (int i = 0; i < rawOriginal.Length; i += 4)
                        (rawOriginal[i], rawOriginal[i + 2]) = (rawOriginal[i + 2], rawOriginal[i]);
                    Need(decodedOriginal.AsSpan(148).SequenceEqual(rawOriginal), "Export changed original pixels.");
                    await Click(panel.ExportSaved);
                    Need(File.ReadAllBytes(exportedPath).SequenceEqual(originalExport) && panel.Current == initial,
                        "Existing export overwritten or view reset.");
                    Need(!Directory.GetFiles(root.FullName, ".deviant-export-*").Any(), "Export staging leaked.");
                    panel.ChooseImage = () => null;
                    await Click(panel.Pick);
                    Need(!panel.HasDraft && panel.Current == initial, "Image cancellation changed state.");
                    panel.ChooseImage = () => image;
                    panel.Pick.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Need(panel.Cancel.Visibility == Visibility.Visible, "No in-flight cancel control.");
                    await Click(panel.Cancel);
                    Need(!panel.HasDraft && ProjectTextureStore.Open(path, budget) == initial, "Cancelled draft published.");
                    await Click(panel.Pick);
                    Need(panel.Apply.IsEnabled && !panel.Reload.IsEnabled && ProjectTextureStore.Open(path, budget) == initial &&
                        panel.Pick.Visibility == Visibility.Collapsed && panel.Undo.Visibility == Visibility.Collapsed &&
                        panel.Open.Visibility == Visibility.Collapsed && panel.HasDraft, "Preview mutated the project or actions.");
                    Render("draft", panel.FolderPath, panel.Apply, panel.Discard, panel.Saved, panel.Draft);
                    var draft = Pixels(panel.Draft);
                    var color = srgb ? Color.FromRgb(239, 86, 13) : Color.FromScRgb(1, 239f/255, 86f/255, 13f/255);
                    Need(!draft.SequenceEqual(original) && draft.AsSpan(0, 4).SequenceEqual(new byte[] { color.B, color.G, color.R, 0 }),
                        "Transparent RGB or channel order changed.");
                    await Click(panel.Discard);
                    Need(panel.Draft.Source == null && panel.Current == initial && panel.Pick.IsEnabled, "Discard lost saved state.");
                    var raw = File.ReadAllBytes(image);
                    var canonical = srgb ? ProjectPngTexture.ToDds(raw, true) : raw;
                    await Click(panel.Pick);
                    File.WriteAllBytes(image, [1,2,3]); // the draft must own the reviewed bytes
                    await Click(panel.Apply);
                    Need(panel.Current?.Texture.Revision == 1 && panel.Current.Texture.ReplacementSha256 == Hash(canonical) &&
                        !panel.Pick.IsEnabled && panel.Undo.IsEnabled &&
                        Pixels(panel.Saved).SequenceEqual(draft) && Pixels(panel.Original).SequenceEqual(original) &&
                        panel.Draft.Source == null, "Save did not publish reviewed pixels.");
                    var reviewed = StoreBytes();
                    byte[] StoreBytes() => ProjectTextureStore.PreviewBgra(path, panel.Current!, budget);
                    for(int i = 0; i < 64; i++)
                        Need(reviewed.AsSpan(i * 4, 4).SequenceEqual(new byte[] { 13,86,239,(byte)(i % 9 == 0 ? 0 : 255) }),
                            "Saved channels or hidden RGB changed.");
                    Render("saved", panel.Original, panel.Saved, panel.FolderPath, panel.Undo, panel.ExportSaved, panel.ExportOriginal);
                    Need(panel.ExportSaved.IsEnabled && panel.ExportOriginal.IsEnabled, "Saved export controls.");
                    Need(panel.ExportOverlay.IsEnabled, "Overlay disabled after save.");
                    Render("overlay", panel.ExportOverlay);
                    string overlayPath = Path.Combine(root.FullName, "replacement.dtx");
                    panel.ChooseOverlay = () => Path.Combine(path, "forbidden.dtx");
                    await Click(panel.ExportOverlay);
                    Need(!File.Exists(Path.Combine(path, "forbidden.dtx")) && panel.ExportOverlay.IsEnabled,
                        "Overlay entered project or lost saved view.");
                    panel.ChooseOverlay = () => overlayPath;
                    await Click(panel.ExportOverlay);
                    using (var stream = File.OpenRead(overlayPath))
                        Need(TextureOverlayPackage.Read(stream, budget).ReplacementDds.Span.SequenceEqual(canonical),
                            "Overlay file differs from reviewed replacement.");
                    await Click(panel.ExportOverlay);
                    Need(File.Exists(overlayPath) && panel.Current?.Texture.Revision == 1, "Overlay overwrote or changed project.");
                    string editedPath = Path.Combine(root.FullName, "edited.png");
                    panel.ChooseExport = _ => editedPath;
                    await Click(panel.ExportSaved);
                    Need(ProjectPngTexture.ToDds(File.ReadAllBytes(editedPath), srgb).AsSpan(148).SequenceEqual(canonical.AsSpan(148)),
                        "Export lost reviewed replacement pixels or transparent RGB.");
                    string previousPath = Path.Combine(root.FullName, "original.png");
                    panel.ChooseExport = _ => previousPath;
                    await Click(panel.ExportOriginal);
                    Need(File.ReadAllBytes(previousPath).SequenceEqual(originalExport) && StoreBytes().SequenceEqual(reviewed),
                        "Original export changed the saved replacement.");
                    Need(!Directory.GetFiles(root.FullName, ".deviant-export-*").Any(), "Export staging leaked.");
                    await Click(panel.Reload);
                    Need(Pixels(panel.Saved).SequenceEqual(draft) && StoreBytes().SequenceEqual(reviewed), "Reload changed the saved texture.");
                    await Click(panel.CloseProject);
                    Need(panel.Current == null && panel.Saved.Source == null && budget.UsedBytes == 0, "Close leaked.");
                    await Click(panel.Open);
                    Need(Pixels(panel.Saved).SequenceEqual(draft) && Pixels(panel.Original).SequenceEqual(original), "Reopen lost edit.");
                    await Click(panel.Undo);
                    Need(panel.Current?.Texture.Revision == 2 && Pixels(panel.Saved).SequenceEqual(original) &&
                        panel.Original.Source == null && panel.Pick.Visibility == Visibility.Visible, "Undo changed source.");
                    await Click(panel.Pick);
                    Need(!panel.Apply.IsEnabled && Pixels(panel.Saved).SequenceEqual(original), "Malformed draft admitted.");
                    WriteImage(image, srgb);
                    await Click(panel.Pick);
                    var other = ProjectTextureStore.Apply(path, panel.Current!, srgb
                        ? ProjectPngTexture.ToDds(File.ReadAllBytes(image), true) : File.ReadAllBytes(image), budget);
                    await Click(panel.Apply);
                    Need(panel.Current == null && !panel.Apply.IsEnabled && ProjectTextureStore.Open(path, budget) == other,
                        "Stale writer replaced newer revision.");
                    await Click(panel.Open);
                    Need(panel.Current == other && Pixels(panel.Saved).SequenceEqual(draft), "Fresh reopen failed.");
                    var externalUndo = ProjectTextureStore.Undo(path, other, budget);
                    string staleExport = Path.Combine(root.FullName, "stale.png");
                    panel.ChooseExport = _ => staleExport;
                    await Click(panel.ExportSaved);
                    Need(!File.Exists(staleExport) && panel.Current == other && Pixels(panel.Saved).SequenceEqual(draft),
                        "Stale export published or discarded the reviewed view.");
                    string staleOverlay = Path.Combine(root.FullName, "stale.dtx");
                    panel.ChooseOverlay = () => staleOverlay;
                    await Click(panel.ExportOverlay);
                    Need(!File.Exists(staleOverlay) && panel.Current == other, "Stale overlay published.");
                    Need(!Directory.GetFiles(root.FullName, ".deviant-export-*").Any(), "Stale export leaked staging.");
                    await Click(panel.Reload);
                    Need(panel.Current == externalUndo && Pixels(panel.Saved).SequenceEqual(original),
                        "Reload did not recover after stale export.");
                    panel.Pick.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await panel.DisposeAsync();
                    Need(panel.Current == null && !panel.Open.IsEnabled, "Late preview publication.");
                }
                Need(budget.UsedBytes == 0, "Panel retained texture buffers.");
                await using (var guarded = new PrivateTexturePanel(budget, root.FullName) { ChooseFolder = () => path })
                {
                    guarded.Open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await guarded.Running;
                    Need(guarded.Current == null && !guarded.Pick.IsEnabled, "Project under active archive root was accepted.");
                }
                Console.WriteLine($"PASS private project {(light ? "light" : "dark")} · 276/710 px, cancel, preview, discard, save, reload, reopen, undo, stale writer, PNG export/cancel/guards/stale, close · peak={budget.PeakBytes} end={budget.UsedBytes}");
            }
            finally
            {
                ThemePalette.Dispose();
                foreach (string dir in new[] { Path.Combine(path, "edits"), path, root.FullName })
                {
                    if (!Directory.Exists(dir)) continue;
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) throw new IOException("Fixture link.");
                    foreach (var file in Directory.GetFiles(dir)) File.Delete(file);
                    Directory.Delete(dir);
                }
            }
        }
    }

    private static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static void WriteImage(string file, bool srgb)
    {
        byte[] bytes = new byte[256];
        for (int i = 0; i < 64; i++)
        {
            bytes[4*i] = 239; bytes[4*i+1] = 86; bytes[4*i+2] = 13;
            bytes[4*i+3] = (byte)(i % 9 == 0 ? 0 : 255);
        }
        var surface = TextureSurface.RestoreRgba8(8, 8, bytes, false, srgb, 0, TextureStorageFormat.Rgba8,
            "RGBA8", Hash(bytes), new(), null, null);
        using var output = new MemoryStream();
        PngTextureWriter.Write(output, surface);
        File.WriteAllBytes(file, srgb ? output.ToArray() : ProjectPngTexture.ToDds(output.ToArray(), false));
    }

    // A single locally authored 8x8 literal mip, with no archive input.
    private static ProjectTextureCheckpoint Fixture(string path, string image, bool srgb, AssetMemoryBudget budget, string? output)
    {
        WriteImage(image, srgb);
        var index = new string('a', 64);
        var revision = new SourceRevision(index, new string('b', 64));
        var file = new ResourceIdentity(index, 1);
        var catalog = new ResourceIdentity(index, 2);
        var texture = new ResourceIdentity(index, 3);
        var owner = new MaterialSlotReceipt(revision, new(1, "dc-object/0/2130/9", 0, 0, 1), 2,
            "dc-object/1/2133/8", "dc-object/2/2137/7", 3, new string('d',64));
        var bytes = new byte[320];
        "QZIP\0ETF_RAW_"u8.CopyTo(bytes);
        "segs"u8.CopyTo(bytes.AsSpan(32));
        void Word(int at, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at), value);
        Word(21, 288); Word(36, 0x00010001); Word(40, 256); Word(44, 256); Word(48, 0x01000100);
        for (int i = 64; i < bytes.Length; i += 4)
        { bytes[i] = 184; bytes[i+1] = (byte)(i % 157); bytes[i+2] = 24; bytes[i+3] = 255; }
        var meta = new byte[125];
        "FILETEXT"u8.CopyTo(meta);
        meta[8] = 24; meta[13] = meta[15] = meta[99] = meta[101] = 8;
        meta[17] = meta[19] = meta[24] = meta[96] = meta[98] = meta[103] = meta[105] = 1;
        meta[26] = srgb ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(109), 256);
        BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(113), 2229);
        BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(117), 7);
        BinaryPrimitives.WriteUInt32LittleEndian(meta.AsSpan(121), 256);
        var extent = new SourceExtent("local", 0, meta.Length, Hash(meta));
        var member = new TextureCatalogReference(0, TextureCatalogEntryKind.Raw,
            new(IdentifierNamespace.Archive, "7", catalog, 2229), ReferenceStatus.Unique,
            [texture], 0, new("local", 140, 9), false, null);
        var header = new TextureFileTextV24Reader().Parse(meta, 0, meta.Length, file, revision, new(file,0,meta.Length),
            [extent], new(catalog,revision,1,member.Extent,1,0,[member])).Value!;
        var source = new NativeTextureSource(texture,revision,catalog,Hash(meta),
            new(file,29,1,extent,meta,Hash(meta)),header,meta,Hash(meta),
            [new(texture,2229,7,new("local",200,bytes.Length,Hash(bytes)),bytes,Hash(bytes))])
            { NativeTextureIdentity = new(index,1,owner.TextureMember) };
        var initial = ProjectTextureStore.Create(path, Guid.NewGuid(), [owner], source, budget);
        if (output != null)
        {
            // Opt-in synthetic examples for manual checks. Existing folders and images are never replaced.
            string example = Path.Combine(output, srgb ? "Blue weave sRGB" : "Blue weave linear");
            var created = ProjectTextureStore.Create(example, Guid.NewGuid(), [owner], source, budget);
            Need(ProjectTextureStore.Open(example, budget) == created && created.Texture.Stored == initial.Texture.Stored,
                "Sample differs from the fixture.");
            File.Copy(image, Path.Combine(output, Path.GetFileName(image)), overwrite: false);
        }
        return initial;
    }
}

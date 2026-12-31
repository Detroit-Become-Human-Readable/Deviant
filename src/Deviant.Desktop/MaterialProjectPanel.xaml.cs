using System.IO;
using System.Windows;
using System.Windows.Controls;
using Deviant.Browser;
using Deviant.Assets;
using Deviant.Formats.Textures;
using Microsoft.Win32;

namespace Deviant.Desktop;

public partial class MaterialProjectPanel : UserControl
{
    private sealed record Choice(MaterialSlotKey Key, string Label, string Hint, string Details, bool Supported, bool IsSrgb=false);
    private sealed record Draft(MaterialSlotReceipt Source, byte[] Content, IDisposable Memory) : IDisposable
    {
        public void Dispose() => Memory.Dispose();
    }

    private AssetViewport? viewport;
    private RenderAssetSnapshot? model;
    private NativeTextureSession? textures;
    private MaterialOverrideProject? project;
    private string? folder;
    private Draft? draft;
    private MaterialSlotKey? shown;
    private Choice? Selection => SlotPicker.SelectedItem as Choice;
    private bool binding, closing, restoreAfterInspectionCancel;
    private CancellationTokenSource? operation;
    private Task running = Task.CompletedTask;

    public MaterialProjectPanel()
    {
        InitializeComponent();
        PickFolder = create =>
        {
            var dialog = new OpenFolderDialog { Title = create ? "Choose the parent folder for your new project" : "Open a material project folder" };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FolderName : null;
        };
        PickImage = () =>
        {
            var dialog = new OpenFileDialog { Title = "Preview a replacement texture",
                Filter = "Texture images (*.png, *.dds)|*.png;*.dds|PNG (*.png)|*.png|DDS (*.dds)|*.dds" };
            return dialog.ShowDialog(Window.GetWindow(this)) == true ? dialog.FileName : null;
        };
    }

    // The unshown fixture substitutes only the dialogs. All operations use the real controls.
    internal Func<bool,string?> PickFolder { get; set; }
    internal Func<string?> PickImage { get; set; }
    internal Task Running => running;

    internal bool Attach(AssetViewport view, RenderAssetSnapshot source, NativeTextureSession session)
    {
        if (model != null || source.Meshes.Count != 1 || source.Occurrences is not [{ PlacementOrigin: RenderPlacementOrigin.ModelLocal }] ||
            source.Revision != session.Revision || source.MemoryBudget != session.MemoryBudget ||
            source.IncompletePreviewReason != null || source.Meshes.Values.Single() is not { Pose: null, CatalogIdentity: not null } mesh ||
            mesh.Identity.MemberPath == null || mesh.Geometry.Primitives.Count is < 1 or > 4096) return false;

        (viewport, model, textures) = (view, source, session);
        closing = false;
        PartPicker.ItemsSource = mesh.Geometry.Primitives.Select((p,i) => $"Part {i+1} · {p.Positions.Count:N0} vertices").ToArray();
        PartPicker.SelectedIndex = 0;
        return true;
    }

    internal async Task DetachAsync()
    {
        if (model == null) return;
        closing = true;
        operation?.Cancel();
        await running;
        // The owning view now unloads this exact viewport, including its material leases.
        ForgetDraft();
        ClearPlan();
        shown = null;
        viewport = null; model = null; textures = null; project = null; folder = null;
        PartPicker.ItemsSource = SlotPicker.ItemsSource = null;
        CreatePanel.Visibility = Visibility.Collapsed;
        NewProject.Content = "New";
        Refresh();
    }

    private void PartChanged(object sender, SelectionChangedEventArgs args)
    {
        if (model == null || viewport == null || PartPicker.SelectedIndex < 0) return;
        binding = true;
        try
        {
            var mesh = model.Meshes.Values.Single();
            int part = PartPicker.SelectedIndex;
            var primitive = mesh.Geometry.Primitives[part];
            var choices = new List<Choice>();
            if (mesh.MaterialsByPrimitive?.GetValueOrDefault(primitive.Key) is { } id &&
                model.Materials.TryGetValue(id, out var material))
            {
                foreach (int index in Enumerable.Range(0, material.Asset.References.Count))
                {
                    var key = new MaterialSlotKey(mesh.Identity.Ordinal, mesh.Identity.MemberPath!, mesh.GroupIndex, part, index);
                    var texture = material.TexturesBySlot.GetValueOrDefault(index);
                    var details = $"Mesh {key.MeshMember}\nNative group {key.Group} · primitive {part}\nMaterial {id.MemberPath}\nNative slot {index} · {texture?.NativeIdentity.MemberPath ?? "Unresolved"}\nOriginal resource {texture?.SourceIdentity?.Ordinal}";
                    try
                    {
                        var role = viewport.DescribeMaterialSlot(model, key);
                        var label = role == MaterialTextureRole.Opacity ? "Blended opacity" : "Base color";
                        var space = texture!.Surface.IsSrgb ? "sRGB" : "linear";
                        choices.Add(new(key, $"Slot {index+1} · {label}", $"Original · {space}\nUse an 8-bit PNG or single-mip {space} RGBA8 DDS. Up to 2048 px and 16 MiB after conversion.", details, true, texture.Surface.IsSrgb));
                    }
                    catch (InvalidDataException ex)
                    {
                        choices.Add(new(key, $"Slot {index+1} · Unavailable", ex.Message, details, false));
                    }
                }
            }
            SlotPicker.ItemsSource = choices;
            SlotPicker.SelectedItem = choices.FirstOrDefault(c => c.Supported) ?? choices.FirstOrDefault();
        }
        finally { binding = false; }
        SelectionChanged();
    }

    private void SlotChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!binding && model != null) SelectionChanged();
    }

    private void SelectionChanged()
    {
        Status.Text = "";
        ClearPlan();
        CancelPreview();
        Refresh();
    }

    private void Refresh()
    {
        bool idle = operation == null && !closing;
        var item = Selection;
        bool stale = project is { IsReadOnly: false } && project.Journal.Active().Any(e => e.Source.Revision != model?.Revision);
        bool writable = idle && !stale && project is { IsReadOnly: false } && item?.Supported == true;
        bool saved = false, conflict = false, undo = false;
        if (writable)
        {
            var key = item!.Key;
            var entries = project!.Journal.Active().Where(e => (e.Source.Key with { Slot = key.Slot }) == key).ToArray();
            saved = entries.Length == 1 && entries[0].Source.Key == key;
            conflict = entries.Length != 0 && !saved;
            if (saved)
                undo = !project.Journal.Undo().Active().Contains(entries[0]);
        }
        FolderLabel.Text = folder == null ? "No project open" : Path.GetFileName(folder);
        FolderLabel.ToolTip = folder;
        Original.Text = item?.Hint ?? "No stored texture slots on this part.";
        Details.Text = item?.Details ?? "";
        ProjectCommands.IsEnabled = CreatePanel.IsEnabled = PartPicker.IsEnabled = idle;
        SlotPicker.IsEnabled = idle && SlotPicker.Items.Count > 0;
        Reopen.IsEnabled = folder != null;
        PreviewFile.IsEnabled = writable && !conflict;
        PreviewSaved.IsEnabled = writable && saved;
        ApplyFile.IsEnabled = writable && draft != null && draft.Source.Key == item?.Key;
        Undo.IsEnabled = writable && undo && draft == null;
        InspectExport.IsEnabled = writable && saved && draft == null;
        IncludeLocalUses.IsEnabled = InspectExport.IsEnabled;
        Restore.Content = operation == null ? "Show original" : "Cancel";
        Restore.IsEnabled = operation != null || shown != null;
        if (Status.Text.Length == 0)
            Status.Text = project == null ? "Create or open a project to start." :
                project.IsReadOnly ? "Newer project format. Read-only." :
                stale ? "This project belongs to another archive revision." :
                conflict ? "Another slot on this part already has a change. Only one is supported per part." :
                saved && !undo ? "Saved change available. The latest edit belongs to another slot." :
                saved ? "Showing original. A saved change is available." : "Showing original.";
    }

    private void ToggleNew(object sender, RoutedEventArgs e)
    {
        bool show = CreatePanel.Visibility != Visibility.Visible;
        CreatePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        NewProject.Content = show ? "Close" : "New";
    }

    private void CancelClicked(object sender, RoutedEventArgs e)
    {
        if (operation != null) operation.Cancel();
        else CancelPreview();
    }

    internal void CancelPreview()
    {
        if (operation != null)
        {
            // Navigation must release a preview even if a read-only inspection is in progress.
            restoreAfterInspectionCancel = true;
            operation.Cancel();
            return;
        }
        if (shown != null) Start(async _ => { await RestoreAsync(); Status.Text = ""; });
    }

    private void ForgetDraft()
    {
        draft?.Dispose();
        draft = null;
    }

    private async Task RestoreAsync()
    {
        ForgetDraft();
        if (shown == null || closing) return;
        await viewport!.PreviewMaterialAsync(textures!, null, shown);
        shown = null;
    }

    private void Start(Func<CancellationToken,Task> work, bool restoreOnFailure = true)
    {
        if (closing || operation != null || model == null) return;
        restoreAfterInspectionCancel = false;
        operation = new CancellationTokenSource();
        Refresh();
        running = ExecuteAsync(work, operation, restoreOnFailure);
    }

    private async Task ExecuteAsync(Func<CancellationToken,Task> work, CancellationTokenSource own, bool restoreOnFailure)
    {
        try
        {
            await work(own.Token);
            if (own.IsCancellationRequested && !closing && (restoreOnFailure || restoreAfterInspectionCancel))
            {
                await RestoreAsync();
                Status.Text = "";
            }
        }
        catch (Exception error)
        {
            string message = error is OperationCanceledException ? "Cancelled." : error.Message;
            try { if (restoreOnFailure || restoreAfterInspectionCancel) await RestoreAsync(); }
            catch (Exception restore) { message += " Could not restore the original. " + restore.Message; }
            Status.Text = message;
        }
        finally
        {
            operation = null;
            own.Dispose();
            Refresh();
        }
    }

    private void Command(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { IsEnabled: true } button || operation != null || textures == null) return;
        var session = textures;
        var selectedModel = model;
        var target = Selection;
        var selectedProject = project;
        bool create = button == CreateProject;
        string? picked = null;
        try
        {
            if (create || button == OpenProject) picked = PickFolder(create);
            else if (button == PreviewFile) picked = PickImage();
        }
        catch (Exception error) { Status.Text = error.Message; return; }
        if ((create || button == OpenProject || button == PreviewFile) && picked == null) return;
        if (closing || model != selectedModel || textures != session || target != Selection ||
            selectedProject != project || !button.IsEnabled) return;
        ClearPlan();
        Start(async token =>
        {
            if (create || button == OpenProject || button == Reopen)
            {
                var name = FolderName.Text;
                if (create && (string.IsNullOrWhiteSpace(name) || name is "." or ".." ||
                    name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name != name.Trim()))
                    throw new ArgumentException("Choose a single new folder name.");
                string path = create ? Path.Combine(picked!, name) : picked ?? folder!;
                CheckLocation(path, session.Snapshot.SourceRoot);
                Status.Text = create ? "Creating project…" : "Opening project…";
                await RestoreAsync();
                var result = await Task.Run(() => create ? MaterialOverrideProject.Create(path) :
                    MaterialOverrideProject.Open(path, token), token);
                project = result;
                folder = path;
                CreatePanel.Visibility = Visibility.Collapsed;
                NewProject.Content = "New";
                Status.Text = result.IsReadOnly ? "Newer project format. Read-only." :
                    result.PendingFiles != 0 ? "Incomplete saves found. Opened the last committed revision." : "";
                return;
            }
            var key = target!.Key;
            var current = selectedProject!;
            if (button == PreviewFile)
            {
                Status.Text = "Checking the image and original slot…";
                await RestoreAsync();
                var input = await Task.Run(() => ReadDraftAsync(model!, picked!, target.IsSrgb, token), token);
                try
                {
                    var receipt = await viewport!.PreviewDraftAsync(session, key, input.Bytes, token);
                    draft = new(receipt, input.Bytes, input.Memory);
                }
                catch { input.Memory.Dispose(); throw; }
                shown = key;
                Status.Text = input.Converted
                    ? $"Previewing {Path.GetFileName(picked)}. Apply saves an RGBA8 DDS in the project."
                    : $"Previewing {Path.GetFileName(picked)}. Apply to save.";
            }
            else if (button == ApplyFile)
            {
                var pending = draft!;
                Status.Text = "Checking original and saving…";
                project = await Task.Run(async () =>
                {
                    using var lease = await NativeContainerLease.OpenMetadataAsync(session.Snapshot,
                        new(session.Revision.IndexContentId, key.Container), session.MemoryBudget, token);
                    await NativeMaterialSlotReader.ValidateAsync(current.Journal.Set(pending.Source, pending.Content),
                        session, lease, new(session.Revision.IndexContentId, pending.Source.Catalog), key, pending.Content, token);
                    return current.Set(pending.Source, pending.Content, token);
                }, token);
                ForgetDraft();
                Status.Text = "Saved to project. Showing replacement.";
            }
            else if (button == PreviewSaved || button == Undo)
            {
                await RestoreAsync();
                bool undo = button == Undo;
                Status.Text = undo ? "Undoing last change…" : "Checking saved change…";
                if (undo) project = await Task.Run(() => current.Undo(token), token);
                if (!project!.Journal.Active().Any(x => x.Source.Key == key))
                {
                    Status.Text = "Change undone. Showing original.";
                    return;
                }
                await viewport!.PreviewMaterialAsync(session, project, key, token);
                shown = key;
                Status.Text = undo ? "Change undone. Showing previous replacement." : "Showing saved replacement.";
            }
        });
    }

    private void ClearPlan()
    {
        PlanStatus.Text = "";
        PlanDetails.Text = "";
        PlanDetails.Visibility = Visibility.Collapsed;
    }

    private void InspectPlan(object sender, RoutedEventArgs e)
    {
        if (!InspectExport.IsEnabled || operation != null || textures == null ||
            project == null || folder == null || Selection is not { } item) return;
        var session = textures;
        var current = project;
        var location = folder;
        bool includeLocalUses = IncludeLocalUses.IsChecked == true;
        ClearPlan();
        Start(async token =>
        {
            PlanStatus.Text = "Verifying saved edit and original archive references.";
            try
            {
                var plan = await Task.Run(async () =>
                {
                    var selected = MaterialExportSelection.FromProject(current, item.Key);
                    using var lease = await NativeContainerLease.OpenMetadataAsync(session.Snapshot,
                        new(session.Revision.IndexContentId, item.Key.Container), session.MemoryBudget, token);
                    return await MaterialExportPlanReader.InspectAsync(location, selected, session, lease,
                        new(session.Revision.IndexContentId, selected.Original.Catalog), item.Key, token, includeLocalUses);
                }, token);
                token.ThrowIfCancellationRequested();
                if (closing || Selection != item || project != current) return;
                PlanDetails.Text = DescribeExportPlan(plan);
                PlanDetails.Visibility = Visibility.Visible;
                PlanStatus.Text = "Verified direct references for this saved revision. Native export is not supported yet." +
                    (plan.LocalUseDiagnostic != null ? " Local usage inspection could not complete." : "");
            }
            catch (OperationCanceledException)
            {
                PlanStatus.Text = "Inspection cancelled.";
            }
            catch (Exception error)
            {
                PlanStatus.Text = "Could not verify the export plan: " + error.Message;
            }
        }, restoreOnFailure: false);
    }

    private static string DescribeExportPlan(MaterialExportPlan plan)
    {
        var key = plan.Selection.Original.Key;
        var lines = new List<string>
        {
            $"PROJECT REVISION {plan.Selection.ProjectRevision}",
            $"Catalog resource {plan.Selection.Original.Catalog} · container {key.Container}",
            $"Mesh {key.MeshMember}",
            $"Group {key.Group + 1} · part {key.Primitive + 1} · slot {key.Slot + 1} (display numbering)",
            $"Shader {plan.Shader.Member}",
            $"Texture {plan.Texture.Member} · base resource {plan.Selection.Original.TextureResource}",
            $"FILETEXT {plan.FileTextMember}",
            "FILETEXT metadata: byte-identical round trip verified",
            $"Round-trip SHA-256: {plan.FileTextRoundTripSha256}",
            "",
            "ORIGINAL AND REPLACEMENT",
            Image(plan.Dds.Original) + " → " + Image(plan.Dds.Replacement),
            $"Replacement: {plan.Dds.ReplacementBytes:N0} bytes · color space matches: {plan.Dds.ColorSpaceMatches}",
            "",
            "VERIFIED DIRECT REFERENCES",
            $"Catalog: {Physical(plan.CatalogTable)}",
            $"Container metadata: {Physical(plan.ContainerMetadata)}",
            $"Decoded shader slot: offset {plan.Slot.Extent.Offset:N0}, length {plan.Slot.Extent.Length:N0} bytes (not a file offset)",
        };
        foreach (var reference in plan.References)
            lines.Add($"Reference {reference.Sequence}: resource {reference.ResourceOrdinal}; catalog indices {string.Join(", ", reference.CatalogReferenceIndices)}");
        foreach (var payload in plan.Payloads)
            lines.Add(Physical(payload));
        foreach (var mip in plan.Mips)
            lines.Add($"Mip {mip.MipIndex}: {mip.Width} × {mip.Height} · resource {mip.Identity.Ordinal}");
        if (plan.LocalUses is { } local)
        {
            lines.AddRange(["","KNOWN USES IN THIS CONTAINER AND CATALOG",
                $"Resolved catalog rows: {local.KnownCatalogRows:N0}; FILETEXT references: {local.KnownFileTextReferences:N0}",
                $"Resolved primitive-slot payload links: {local.KnownPrimitiveSlots:N0} (other than selected slot: {local.OtherKnownPrimitiveSlots:N0})",
                $"Possible but unresolved matches: {local.PossibleMatches:N0}",
                $"Stored mesh/slot coverage: {(local.MeshCoverageComplete ? "complete" : "partial")}; FILETEXT payload coverage: {(local.PayloadCoverageComplete ? "complete" : "partial")}",
                $"Unresolved evidence gaps: {local.UnresolvedGaps:N0}; other frame types: {local.UnknownFrameCount:N0} frames; opaque shader suffixes: {local.OpaqueShaderSuffixes:N0}",
                "Counts are payload-reference links, not distinct models or exclusive ownership.",
                "Other containers, catalogs, unknown consumers and runtime uses were not searched."]);
            if (local.LimitReached) lines.Add("Scan limit reached: counts are partial.");
            if (local.GapCodes.Length > 0) lines.Add("Unresolved: " + string.Join(", ",local.GapCodes));
            foreach (var row in local.Rows)
            {
                var source = row.Source.Split(':',3).Last();
                string place = row.Kind switch
                {
                    NativeMaterialPayloadUseKind.CatalogReference => $"catalog {local.Catalog} row {row.Sequence}",
                    NativeMaterialPayloadUseKind.FileTextReference => $"texture {source} reference {row.Sequence}",
                    _ => $"mesh {source}, group {row.Group + 1}, part {row.Primitive + 1}, slot {row.Slot + 1}" +
                         (row.SelectedPrimitive ? " (selected)" : "")
                };
                lines.Add($"{(row.Unique ? "Resolved" : "Possible")} resource {row.PayloadOrdinal}: {place}");
            }
            if (local.OmittedDisplayRows > 0) lines.Add($"{local.OmittedDisplayRows:N0} additional links not shown.");
        }
        else if (plan.LocalUseDiagnostic is { } diagnostic)
            lines.AddRange(["","KNOWN USES IN THIS CONTAINER AND CATALOG",diagnostic]);
        var eligibility = plan.DetachedCandidate;
        lines.Add("");
        lines.Add("DETACHED PAYLOAD ELIGIBILITY");
        lines.Add(eligibility.ByteLayoutQualified
            ? "Original single-mip BGRA8 byte layout qualifies for channel-order conversion."
            : "Replacement cannot use the currently qualified BGRA8 byte layout.");
        lines.AddRange(eligibility.LayoutIssues.Select(issue => issue.Message));
        lines.AddRange(eligibility.RemainingProofs.Select(issue => issue.Message));
        lines.Add("A detached material payload cannot be constructed yet.");
        lines.AddRange([
            "",
            "LIMITATIONS",
            $"Other saved edits using this base resource: {plan.OtherActiveEditsWithSameBaseResource}",
            $"Other saved edits on this primitive: {plan.OtherActiveEditsOnPrimitive}",
            "Shared use outside this project, transitive dependencies and native shader role remain unresolved.",
            "A verified plan is not a native patch. No game files or project files were changed."
        ]);
        return string.Join(Environment.NewLine, lines);

        static string Image(MaterialImageProfile info) =>
            $"{info.Width} × {info.Height}, {info.Mips} mip(s), {info.Format}, {(info.IsSrgb ? "sRGB" : "linear")}";
        static string Physical(MaterialStoredSource source) =>
            $"Resource {source.Row.Ordinal} · {source.Verified.RelativeSource} at {source.Verified.Offset:N0} ({source.Verified.Length:N0} bytes verified of {source.Row.StoredSize:N0})";
    }

    private static void CheckLocation(string directory, string archive)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(archive));
        var chosen = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (chosen.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            chosen.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a material project outside the game folder.");
    }

    private static async Task<(byte[] Bytes, IDisposable Memory, bool Converted)> ReadDraftAsync(RenderAssetSnapshot source,
        string file, bool slotIsSrgb, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read,
            65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length is <= 0 or > MaterialOverrideManifest.MaximumReplacementBytes)
            throw new InvalidDataException("Select a PNG or DDS file up to 16 MiB.");
        var memory = source.MemoryBudget.Reserve(input.Length, "unsaved project texture");
        try
        {
            var bytes = new byte[(int)input.Length];
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            bool converted = !DdsTextureReader.IsDds(bytes);
            if (converted)
            {
                using var scratch = source.MemoryBudget.Reserve(input.Length + (256L << 10), "PNG stream and rows");
                using var original = memory;
                memory = source.MemoryBudget.Reserve(MaterialOverrideManifest.MaximumReplacementBytes, "converted project DDS");
                bytes = ProjectPngTexture.ToDds(bytes, slotIsSrgb, token);
                memory.ReduceTo(bytes.Length);
            }
            return (bytes, memory, converted);
        }
        catch { memory.Dispose(); throw; }
    }
}

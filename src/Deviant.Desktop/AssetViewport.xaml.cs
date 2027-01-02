using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using Deviant.Assets;
using Deviant.Browser;
using HelixToolkit.SharpDX;
using HelixToolkit.Wpf.SharpDX;
using SharpDX;
using HelixToolkit.Maths;
using WpfPoint = System.Windows.Point;
using Numerics = System.Numerics;
using PerspectiveCamera = HelixToolkit.Wpf.SharpDX.PerspectiveCamera;
using HitTestResult = HelixToolkit.SharpDX.HitTestResult;

namespace Deviant.Desktop;

public partial class AssetViewport : UserControl, IAsyncDisposable
{
    private readonly SemaphoreSlim loadGate = new(1, 1);
    private readonly List<Part> parts = [];
    private readonly HashSet<string> loadedGeometryKeys = new(StringComparer.Ordinal);
    private readonly List<IDisposable> leases = [];
    private readonly Dictionary<string, RenderOccurrence> occurrences = [];
    private readonly Dictionary<Guid, string> instanceKeys = [];
    private readonly OccurrenceVisibility visibility = new();
    private readonly HashSet<Key> flyKeys = [];
    private readonly List<RenderIssue> rendererIssues = [];
    private readonly Stopwatch flyClock = Stopwatch.StartNew();
    private bool flyRendering;
    private readonly DispatcherTimer hiddenTimer;
    private AssetViewportService? service;
    private RenderAssetSnapshot? snapshot;
    private IDisposable? streamingSourceLease;
    private CancellationTokenSource? loadCancellation;
    private long generation;
    private bool cameraEdited;
    private bool disposed;
    private WpfPoint pointerStart;
    private WpfPoint flyPointer;
    private bool flyDragging;
    private int manuallyHiddenCount;
    private HashSet<string>? isolatedObjects;
    private double lastFlyTime;
    private string? selection;
    private readonly HashSet<RenderMeshSelection> meshSelections = [];
    private Exception? renderException;
    private Func<CancellationToken, Task>? frameWaitAsyncOverride = null;
    private MSAALevel? previousDepthMsaa;
    private ViewportRefraction? refraction;

    public string? RefractionLimitation => refraction?.Limitation;

    private ViewportRefraction? RefractionFor(AssetViewportService.MaterialLease material)
    {
        if (!material.RequiresSceneColor) return null;
        if (refraction is not null) return refraction;
        var created = new ViewportRefraction(service!);
        created.AvailabilityChanged += () => Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!disposed && ReferenceEquals(created, refraction))
                MaterialResidencyChanged?.Invoke(this, EventArgs.Empty);
        });
        return refraction = created;
    }

    public AssetViewport()
    {
        InitializeComponent();
        PreviewMouseDown += (_, _) => cameraEdited = true;
        PreviewMouseWheel += (_, _) => cameraEdited = true;
        PreviewKeyDown += (_, _) => cameraEdited = true;
        foreach (var binding in RenderView.InputBindings.OfType<KeyBinding>().Where(binding =>
            binding.Key == Key.D && binding.Modifiers == ModifierKeys.None &&
            binding.Command == ViewportCommands.BottomView).ToArray())
            RenderView.InputBindings.Remove(binding);
        hiddenTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(33), DispatcherPriority.Render, HiddenTick, Dispatcher);
        hiddenTimer.Stop();
        InitializeMaterialResidency();
        LostKeyboardFocus += (_, _) => StopFlight();
        Loaded += (_, _) => { StartPresentationChecks(); RefreshHiddenAnimation(); };
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) StopFlight();
            RefreshHiddenAnimation();
        };
        RenderView.Loaded += (_, _) => RefreshHiddenAnimation();
        RenderView.IsVisibleChanged += (_, _) => RefreshHiddenAnimation();
        Unloaded += (_, _) => { ClearReferenceArrows(); StopPresentationChecks(); StopFlight(); hiddenTimer.Stop(); };
        RenderView.RenderExceptionOccurred += (_, args) =>
        {
            args.Handled = true;
            void Report()
            {
                renderException = args.Exception;
                StatusText.Text = "Unable to render scene";
                loadCancellation?.Cancel();
                RefreshHiddenAnimation();
                RenderFailed?.Invoke(this, args.Exception);
            }
            if (Dispatcher.CheckAccess()) Report(); else Dispatcher.BeginInvoke(Report);
        };
    }

    public event EventHandler<string?>? SelectionChanged;
    public event EventHandler<IReadOnlyList<RenderMeshSelection>>? MeshSelectionChanged;
    public event EventHandler? VisibilityChangedByUser;
    public IReadOnlyList<RenderMeshSelection> SelectedMeshes => meshSelections.ToArray();
    internal bool UseSelectionTint { get; set; } = true;
    private bool modelControls;
    internal void InitializeModelControls()
    {
        modelControls = true;
        void ShowSpeed() => FlySpeed.Visibility = FlyToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        FlyToggle.Checked += (_, _) => ShowSpeed();
        FlyToggle.Unchecked += (_, _) => ShowSpeed();
        ShowSpeed();
    }
    internal void SetModelObjectControls(bool multiple)
    {
        HideObjectsButton.Visibility = IsolateObjectsButton.Visibility = RestoreObjectsButton.Visibility =
            multiple ? Visibility.Visible : Visibility.Collapsed;
    }
    public event EventHandler<RenderLoadProgress>? LoadProgressChanged;
    public event EventHandler<Exception>? RenderFailed;
    public Exception? LastRenderException => renderException;
    public string? SelectedOccurrenceKey => selection;
    public int RenderedOccurrenceCount => occurrences.Count;
    public int RenderedPartCount => parts.Sum(x => x.Occurrences.Count);
    // Material uploads update progress repeatedly without changing the object set.
    private int? visibleOccurrences, visibleMeshes;
    private void InvalidateVisibleCounts() => visibleOccurrences = visibleMeshes = null;
    public int VisibleOccurrenceCount => visibleOccurrences ??= occurrences.Keys.Count(visibility.IsVisible);
    public int VisiblePartCount => parts.Where(IsLayerVisible).Sum(part => part.Occurrences.Count(row => visibility.IsVisible(row.Key)));
    public bool HasVisibleGeometry => parts.Any(part => part.Model.Visibility == Visibility.Visible);
    public int VisibleMeshCount => visibleMeshes ??= parts.Where(part => IsLayerVisible(part) && part.Occurrences.Any(row => visibility.IsVisible(row.Key)))
        .Select(part => part.GeometryKey ?? part.PrimitiveKey).Distinct(StringComparer.Ordinal).Count();
    public bool IsHiddenAnimationRunning => hiddenTimer.IsEnabled;
    public bool ShowHidden
    {
        get => visibility.ShowHidden;
        set
        {
            Dispatcher.VerifyAccess();
            if (visibility.ShowHidden == value) return;
            visibility.ShowHidden = value;
            InvalidateVisibleCounts();
            foreach (var part in parts) ApplyInstances(part);
            MarkMaterialResidencyDirty();
            UpdateVisibleStatus(); RefreshHiddenAnimation(); RenderView.InvalidateRender();
        }
    }
    public IReadOnlyList<RenderIssue> RendererIssues => rendererIssues;
    public Viewport3DX Viewport => RenderView;

    public void SetService(AssetViewportService sharedService)
    {
        Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(sharedService);
        if (service is not null && !ReferenceEquals(service, sharedService))
            throw new InvalidOperationException("Unload the viewport before changing its shared service.");
        service = sharedService;
        RenderView.EffectsManager = sharedService.EffectsManager;
    }

    public Task LoadSnapshotAsync(RenderAssetSnapshot source, CancellationToken token = default)
        => LoadSnapshotCoreAsync(source, false, token);

    public Task AppendSnapshotAsync(RenderAssetSnapshot source, CancellationToken token = default)
        => LoadSnapshotCoreAsync(source, true, token);

    private async Task LoadSnapshotCoreAsync(RenderAssetSnapshot source, bool append, CancellationToken token)
    {
        Dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(source);
        if (service is null) throw new InvalidOperationException("The viewport service has not been assigned.");
        long currentGeneration = ++generation;
        loadCancellation?.Cancel();
        StopMaterialResidency();
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        loadCancellation = cancellation;
        bool entered = false;
        var pendingGeometry = new List<PendingGeometry>();
        try
        {
            await loadGate.WaitAsync(cancellation.Token);
            entered = true;
            bool firstBatch = parts.Count == 0;
            if (!append || firstBatch) cameraEdited = false;
            if (!append) ClearScene();
            renderException = null;
            CheckCurrent();
            if (append)
            {
                var held = source.AcquireLease(); streamingSourceLease?.Dispose(); streamingSourceLease = held;
            }
            else leases.Add(source.AcquireLease());
            snapshot = source;
            if (append && firstBatch && source.Materials.Count != 0)
            {
                FrameRegion();
                FrameSceneContent(source);
            }
            if (!append) await service.RestoreShaderBundleAsync(source, cancellation.Token);
            if (source.Occurrences.Select(x => x.Key).Distinct().Count() != source.Occurrences.Count)
                throw new InvalidDataException("Duplicate occurrence keys.");
            var changedInstances = new HashSet<string>(StringComparer.Ordinal);
            foreach (var occurrence in source.Occurrences)
            {
                CheckCurrent();
                if (!source.Meshes.ContainsKey(occurrence.GeometryKey))
                    throw new InvalidDataException($"The geometry for {occurrence.Label} is missing.");
                if (occurrences.TryAdd(occurrence.Key, occurrence))
                {
                    visibility.Add(occurrence.Key, occurrence.SourceVisible);
                    InvalidateVisibleCounts();
                    if (isolatedObjects is not null && !isolatedObjects.Contains(occurrence.Key) &&
                        visibility.SetManualVisibility(occurrence.Key, false))
                    {
                        manuallyHiddenCount++;
                        UpdateInteractionButtons();
                    }
                    changedInstances.Add(occurrence.GeometryKey);
                }
                else
                {
                    var previous = occurrences[occurrence.Key];
                    if (previous.GeometryKey != occurrence.GeometryKey)
                        throw new InvalidDataException("The streamed occurrence changed its geometry.");
                    if (previous.World != occurrence.World || previous.SourceVisible != occurrence.SourceVisible)
                        changedInstances.Add(occurrence.GeometryKey);
                }
            }
            int total = source.Meshes.Values.Sum(m => m.Geometry.Primitives.Sum(p => Math.Max(1, p.Submeshes.Count)));
            int completed = 0;
            int queuedUploads = 0;
            var pendingMaterialUses = new Dictionary<AssetViewportService.MaterialLease, int>();
            long queuedUploadBytes = 0;
            int uploadsSinceFrame = 0;
            long bytesSinceFrame = 0;
            bool presentedInitialBatch = append && !firstBatch;
            long lastInputYield = Stopwatch.GetTimestamp();
            var instanceBatch = new InstanceRetirementBatch(this);
            const int maximumQueuedUploads = 8;
            const long maximumQueuedUploadBytes = 16L * 1024 * 1024;
            async Task FlushUploadsAsync()
            {
                if (queuedUploads == 0) return;
                foreach (var job in pendingGeometry)
                {
                    var geometry = await job.Geometry;
                        leases.Add(geometry);
                        CheckCurrent();
                        // Matrices, GUIDs, row table, and pending instance-buffer copies.
                        leases.Add(source.MemoryBudget.Reserve(checked((long)job.Rows.Length * 384), "instance upload copies"));
                        leases.Add(service.ReserveGpu(checked((long)job.Rows.Length * 104), "instance buffers"));
                        var keys = job.Rows.Select(x => Guid.NewGuid()).ToArray();
                        for (int i = 0; i < job.Rows.Length; i++) instanceKeys.Add(keys[i], job.Rows[i].Key);
                        InstancingMeshGeometryModel3D model = new SurfaceInstancingModel(job.Material.TechniqueName, RefractionFor(job.Material), job.Material.SuppressCoverage);
                        model.Geometry = geometry.Geometry; model.Material = job.Material.Material;
                        model.IsTransparent = job.Material.IsTransparent;
                        model.OctreeManager = new InstancingModel3DOctreeManager();
                        model.CullMode = SharpDX.Direct3D11.CullMode.None; model.IsHitTestVisible = !job.Material.SuppressCoverage;
                        var partMaterial = job.Material.Retain(); leases.Add(partMaterial);
                        bool highlight = modelControls && job.Mesh.MaterialsByPrimitive?.TryGetValue(job.Primitive.Key, out var materialId) == true &&
                            source.Materials.GetValueOrDefault(materialId)?.Asset.SurfaceGraph?.IsHighlightOverlay == true;
                        if (highlight) ShowHighlights.Visibility = Visibility.Visible;
                        var part = new Part(model, job.Rows, keys, job.Primitive.Key, job.Mesh.Key, job.Submesh, geometry, partMaterial, highlight);
                        ApplyInstances(part);
                        parts.Add(part);
                        visibleMeshes = null;
                        RenderView.Items.Add(model);
                        if (--pendingMaterialUses[job.Material] == 0)
                        { pendingMaterialUses.Remove(job.Material); leases.Remove(job.Material); job.Material.Dispose(); }
                        completed++;
                }
                Progress("Loading", completed, total);
                pendingGeometry.Clear();
                uploadsSinceFrame += queuedUploads;
                bytesSinceFrame += queuedUploadBytes;
                if (!presentedInitialBatch || uploadsSinceFrame >= 128 || bytesSinceFrame >= maximumQueuedUploadBytes)
                {
                    await WaitForFrameAsync(cancellation.Token);
                    instanceBatch.ReleaseAfterFrame();
                    presentedInitialBatch = true; uploadsSinceFrame = 0; bytesSinceFrame = 0;
                }
                if (Stopwatch.GetElapsedTime(lastInputYield).TotalMilliseconds >= 10)
                {
                    using var wait = AssetLoadDiagnostics.Measure("GeometryInputYield");
                    await Dispatcher.Yield(DispatcherPriority.Input);
                    lastInputYield = Stopwatch.GetTimestamp();
                }
                CheckCurrent();
                queuedUploads = 0;
                queuedUploadBytes = 0;
            }
            var occurrencesByGeometry = source.Occurrences.GroupBy(row => row.GeometryKey)
                .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
            foreach (var mesh in source.Meshes.Values)
            {
                if (append && loadedGeometryKeys.Contains(mesh.Key))
                {
                    if (changedInstances.Contains(mesh.Key))
                        await ReconcileGeometryInstancesBatchedAsync(source, mesh.Key,
                            occurrencesByGeometry.GetValueOrDefault(mesh.Key) ?? [], cancellation.Token, instanceBatch);
                    CheckCurrent();
                    continue;
                }
                var rows = occurrencesByGeometry.GetValueOrDefault(mesh.Key) ?? [];
                if (rows.Length == 0) continue;
                foreach (var primitive in mesh.Geometry.Primitives)
                {
                    RenderMaterial? materialSource = null;
                    if (mesh.MaterialsByPrimitive?.TryGetValue(primitive.Key, out var identity) == true)
                        source.Materials.TryGetValue(identity, out materialSource);
                    var material = await service.AcquireMaterialAsync(source, materialSource, primitive, cancellation.Token,
                        deferred: append && materialSource is not null, scenePreview: append, cinematic: TransientGeometry);
                    leases.Add(material);
                    if (material.RequiresSceneDepth)
                    {
                        previousDepthMsaa ??= RenderView.MSAA;
                        if (RenderView.MSAA == MSAALevel.Disable) RenderView.MSAA = MSAALevel.Two;
                    }
                    if (!append && materialSource is not null)
                        foreach (string diagnostic in material.Diagnostics)
                            rendererIssues.Add(new(materialSource.Asset.Identity,
                                material.IsUnavailable ? AssetViewportService.UnsupportedMaterialPassIssueCode : "MaterialRenderer", diagnostic));
                    var submeshes = primitive.Submeshes.Count > 0 ? primitive.Submeshes :
                        [new GeometrySubmesh(primitive.Key, 0, primitive.Indices.Count, [])];
                    pendingMaterialUses.Add(material, submeshes.Count);
                    foreach (var submesh in submeshes)
                    {
                        CheckCurrent();
                        bool colors = primitive.Colors?.Count == primitive.Positions.Count;
                        long uploadBytes = ViewportGeometry.GeometryBytes(primitive.Positions.Count, submesh.IndexCount, colors);
                        long admissionBytes = checked(ViewportGeometry.RetainedConversionBytes(primitive.Positions.Count,
                            submesh.IndexCount, colors) + (long)primitive.Positions.Count * HelixToolkit.SharpDX.DefaultVertex.SizeInBytes +
                            (long)rows.Length * 384);
                        if (queuedUploads > 0 && (queuedUploads >= maximumQueuedUploads ||
                            uploadBytes > maximumQueuedUploadBytes - queuedUploadBytes ||
                            admissionBytes > source.MemoryBudget.MaximumBytes - source.MemoryBudget.UsedBytes))
                            await FlushUploadsAsync();
                        pendingGeometry.Add(new(service.AcquireGeometryAsync(source, mesh, primitive, submesh,
                            material.UvSet, material.NormalMapped, cancellation.Token,allowRetention:!TransientGeometry),
                            mesh, primitive, submesh, rows, material));
                        queuedUploads++;
                        queuedUploadBytes = checked(queuedUploadBytes + uploadBytes);
                        // Bound pending uploads by count, bytes and the existing CPU admission limit.
                        if (queuedUploads >= maximumQueuedUploads || queuedUploadBytes >= maximumQueuedUploadBytes)
                            await FlushUploadsAsync();
                    }
                }
                loadedGeometryKeys.Add(mesh.Key);
            }
            await FlushUploadsAsync();
            await instanceBatch.FlushAsync(cancellation.Token);
            CheckCurrent();
            // A standalone effect mesh must still have a visible initial preview.
            if (!append && parts.Count > 0 && parts.All(part => part.Highlight))
                ShowHighlights.IsChecked = true;
            if (!append || !cameraEdited && source.Materials.Count == 0)
            {
                FrameRegion();
                if (append) FrameSceneContent(source);
                if (!append || firstBatch)
                    await WaitForFrameAsync(cancellation.Token);
                else
                    RenderView.InvalidateRender();
                CheckCurrent();
            }
            UpdateVisibleStatus();
            RefreshHiddenAnimation();
            Progress("Ready", completed, total);
            if (!append) await service.PrepareShaderBundleAsync(source, cancellation.Token);
        }
        catch (Exception error)
        {
            cancellation.Cancel();
            foreach (var pending in pendingGeometry)
                try { (await pending.Geometry).Dispose(); } catch { }
            pendingGeometry.Clear();
            if (entered)
            {
                ClearScene();
                StatusText.Text = renderException is not null ? "Unable to render scene" :
                    cancellation.IsCancellationRequested ? "" : "Unable to load scene";
            }
            if (renderException is not null && error is OperationCanceledException)
                throw new InvalidOperationException("Unable to render scene.", renderException);
            throw;
        }
        finally
        {
            if (entered) loadGate.Release();
            if (ReferenceEquals(loadCancellation, cancellation)) loadCancellation = null;
            cancellation.Dispose();
        }

        void CheckCurrent()
        {
            if (renderException is not null) throw new InvalidOperationException("Unable to render scene.", renderException);
            cancellation.Token.ThrowIfCancellationRequested();
            if (currentGeneration != generation || disposed) throw new OperationCanceledException(cancellation.Token);
        }
    }

    private async Task WaitForFrameAsync(CancellationToken token)
    {
        using var timing = AssetLoadDiagnostics.Measure("UploadFrameWait");
        if (frameWaitAsyncOverride is { } waitOverride)
        {
            await waitOverride(token);
            return;
        }
        if (!RenderView.IsLoaded || !RenderView.IsVisible || RenderView.RenderHost is not { } host ||
            !host.IsRendering && !ReferenceEquals(host, deferredHost))
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render, token);
            return;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Rendered(object? sender, EventArgs args) => completion.TrySetResult();
        RenderView.OnRendered += Rendered;
        try
        {
            RenderView.InvalidateRender();
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var limit = TimeSpan.FromSeconds(5);
            while (!completion.Task.IsCompleted)
            {
                var remaining = limit - System.Diagnostics.Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("The viewport did not render a frame.");
                try
                {
                    await completion.Task.WaitAsync(remaining < TimeSpan.FromMilliseconds(100)
                        ? remaining : TimeSpan.FromMilliseconds(100), token);
                }
                catch (TimeoutException) when (System.Diagnostics.Stopwatch.GetElapsedTime(started) < limit)
                {
                    // A request made while the host finishes its previous frame can be consumed by that frame.
                    // Keep requesting presentation until an actual completed-frame event arrives.
                    RenderView.InvalidateRender();
                }
            }
            await completion.Task;
        }
        finally { RenderView.OnRendered -= Rendered; }
    }

    private void Progress(string stage, int completed, int total)
    {
        StatusText.Text = stage == "Ready" ? VisibleCountText : $"{completed:N0} / {total:N0}";
        LoadProgressChanged?.Invoke(this, new(stage, completed, total, snapshot?.MemoryBudget.UsedBytes ?? 0));
    }

    public void SetSelection(string? occurrenceKey)
        => SetSelections(occurrenceKey is null ? [] : [new(occurrenceKey)]);

    public void SetSelections(IEnumerable<RenderMeshSelection> selected)
    {
        Dispatcher.VerifyAccess();
        var next = new HashSet<RenderMeshSelection>();
        foreach (var item in selected)
            if (occurrences.TryGetValue(item.OccurrenceKey, out var occurrence) && (item.PrimitiveKey is null ||
                snapshot!.Meshes[occurrence.GeometryKey].Geometry.Primitives.Any(p => p.Key == item.PrimitiveKey)))
                next.Add(item);
        if (meshSelections.SequenceEqual(next)) return;
        var affected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in meshSelections)
            if (!next.Contains(item)) affected.Add(item.OccurrenceKey);
        foreach (var item in next)
            if (!meshSelections.Contains(item)) affected.Add(item.OccurrenceKey);
        meshSelections.Clear();
        meshSelections.UnionWith(next);
        selection = meshSelections.LastOrDefault()?.OccurrenceKey;
        UpdateInteractionButtons();
        foreach (var part in parts)
            foreach (var instance in part.Occurrences)
                if (affected.Contains(instance.Key)) { UpdateAppearance(part); break; }
        RenderView.InvalidateRender();
        MarkMaterialResidencyDirty();
    }

    public void SetVisibility(string occurrenceKey, bool visible)
    {
        Dispatcher.VerifyAccess();
        if (!occurrences.ContainsKey(occurrenceKey)) return;
        bool changed = visibility.SetManualVisibility(occurrenceKey, visible);
        if (!changed) return;
        InvalidateVisibleCounts();
        if (isolatedObjects is not null)
        {
            if (visible) isolatedObjects.Add(occurrenceKey);
            else isolatedObjects.Remove(occurrenceKey);
        }
        manuallyHiddenCount += visible ? -1 : 1;
        foreach (var part in parts.Where(p => p.Occurrences.Any(x => x.Key == occurrenceKey)))
            ApplyInstances(part);
        UpdateVisibleStatus(); RefreshHiddenAnimation(); RenderView.InvalidateRender();
        MarkMaterialResidencyDirty();
        UpdateInteractionButtons();
    }

    public bool IsOccurrenceVisible(string key) => visibility.IsVisible(key);
    public bool IsOccurrenceManuallyVisible(string key) => visibility.IsManuallyVisible(key);

    internal void RestoreObjectVisibility(IReadOnlySet<string> hidden)
    {
        isolatedObjects = null;
        SetObjectVisibility(key => !hidden.Contains(key));
    }

    private string VisibleCountText => VisibleOccurrenceCount == 1 ? "1 object" : $"{VisibleOccurrenceCount:N0} objects";
    private void UpdateVisibleStatus()
    { if (snapshot is not null) StatusText.Text = VisibleCountText; }

    private bool IsSelected(string key, string? primitiveKey) => meshSelections.Count != 0 &&
        (meshSelections.Contains(new(key)) || primitiveKey is not null && meshSelections.Contains(new(key, primitiveKey)));
    private void InspectionModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (snapshot is null) return;
        foreach (var part in parts) UpdateAppearance(part);
        RenderView.InvalidateRender();
    }

    private void UpdateAppearance(Part part)
    {
        int mode = Math.Max(0, InspectionMode.SelectedIndex);
        part.Model.FillMode = mode == 4 ? SharpDX.Direct3D11.FillMode.Wireframe : SharpDX.Direct3D11.FillMode.Solid;
        var color = new Color4(.62f, .65f, .68f, 1);
        if (mode == 5 && part.GeometryKey is { } geometry &&
            snapshot?.Meshes.GetValueOrDefault(geometry)?.MaterialsByPrimitive?.GetValueOrDefault(part.PrimitiveKey) is { } id)
        {
            uint hash = 2166136261;
            foreach (char c in id.Key) hash = unchecked((hash ^ c) * 16777619);
            color = new Color4(.2f + (hash & 255) / 320f, .2f + ((hash >> 8) & 255) / 320f,
                .2f + ((hash >> 16) & 255) / 320f, 1);
        }
        part.Model.InstanceParamArray = part.Model.InstanceIdentifiers!.Select(id =>
            InstanceAppearance(instanceKeys[id], part.PrimitiveKey, color, mode)).ToArray();
    }

    private InstanceParameter InstanceAppearance(string key, string primitiveKey, Color4 color, int mode) => new()
    {
        DiffuseColor = mode == 0 && UseSelectionTint && IsSelected(key, primitiveKey) ? new Color4(.95f, .64f, .22f, 1) : color,
        EmissiveColor = UseSelectionTint && IsSelected(key, primitiveKey)
            ? new Color4(.1f, .06f, 0, occurrences[key].SourceVisible ? -mode : 1)
            : new Color4(0, 0, 0, occurrences[key].SourceVisible ? -mode : 1),
        TexCoordOffset = Numerics.Vector2.Zero
    };

    private bool IsLayerVisible(Part part) => !part.Highlight || ShowHighlights.IsChecked == true;

    private void HighlightsChanged(object sender, RoutedEventArgs e)
    {
        InvalidateVisibleCounts();
        foreach (var part in parts)
            if (part.Highlight) ApplyInstances(part);
        RenderView.InvalidateRender();
    }

    private void ApplyInstances(Part part)
    {
        var indices = Enumerable.Range(0, part.Occurrences.Count).Where(i => visibility.IsVisible(part.Occurrences[i].Key)).ToArray();
        part.Model.Instances = indices.Select(i => ViewportGeometry.NativeMatrix(part.Occurrences[i].World)).ToArray();
        part.Model.InstanceIdentifiers = indices.Select(i => part.Identifiers[i]).ToArray();
        UpdateAppearance(part);
        part.Model.Visibility = indices.Length == 0 || !IsLayerVisible(part) ? Visibility.Collapsed : Visibility.Visible;
    }
    public void FrameSelection()
    { if (selection is not null && occurrences.TryGetValue(selection, out var row)) Frame(row.WorldBounds); }
    public void FrameRegion()
    { if (!ReframeIsolatedPose() && snapshot is not null) Frame(snapshot.Region); }

    private void Frame(GeometryBounds bounds)
    {
        Dispatcher.VerifyAccess();
        using var timing = AssetLoadDiagnostics.Measure("CameraFrame", $"{bounds.Minimum}|{bounds.Maximum}");
        if (!ViewportGeometry.Finite(bounds.Minimum) || !ViewportGeometry.Finite(bounds.Maximum))
            throw new InvalidDataException("Invalid camera bounds.");
        double x = (double)bounds.Maximum.X - bounds.Minimum.X;
        double y = (double)bounds.Maximum.Y - bounds.Minimum.Y;
        double z = (double)bounds.Maximum.Z - bounds.Minimum.Z;
        double radius = Math.Max(Math.Sqrt(x * x + y * y + z * z) / 2, .01);
        if (RenderView.Camera is PerspectiveCamera camera)
        {
            camera.NearPlaneDistance = ViewportGeometry.CameraNearPlane(radius);
            camera.FarPlaneDistance = Math.Max(radius * 100, 100);
        }
        var center = new Point3D(((double)bounds.Minimum.X + bounds.Maximum.X) / 2,
            ((double)bounds.Minimum.Y + bounds.Maximum.Y) / 2, ((double)bounds.Minimum.Z + bounds.Maximum.Z) / 2);
        RenderView.ZoomExtents(center, radius, 0);
    }

    private void PointerDown(object sender, MouseButtonEventArgs e)
    { pointerStart = e.GetPosition(RenderView); RenderView.Focus(); }
    private void PointerUp(object sender, MouseButtonEventArgs e)
    {
        if ((e.GetPosition(RenderView) - pointerStart).Length > 4 || snapshot is null) return;
        string? key = null;
        string? primitiveKey = null;
        foreach (var hit in RenderView.FindHits(e.GetPosition(RenderView)))
            if (TryResolveHit(hit, out key))
            { primitiveKey = parts.First(p => ReferenceEquals(p.Model, hit.ModelHit)).PrimitiveKey; break; }
        var next = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ? meshSelections.ToHashSet() : [];
        if (key is not null)
        {
            var item = new RenderMeshSelection(key, primitiveKey);
            if (!next.Remove(item)) next.Add(item);
        }
        SetSelections(next);
        SelectionChanged?.Invoke(this, key);
        MeshSelectionChanged?.Invoke(this, SelectedMeshes);
    }

    public bool TryResolveHit(HitTestResult hit, out string? occurrenceKey)
    {
        Dispatcher.VerifyAccess();
        occurrenceKey = null;
        if (!hit.IsValid || snapshot is null) return false;
        var part = parts.FirstOrDefault(p => ReferenceEquals(p.Model, hit.ModelHit));
        if (part is null) return false;
        Guid? identity = hit.Tag switch
        {
            Guid id => id,
            int index when index >= 0 && index < (part.Model.InstanceIdentifiers?.Count ?? 0) => part.Model.InstanceIdentifiers![index],
            _ => null
        };
        if (identity is not { } guid || !instanceKeys.TryGetValue(guid, out var key) || !visibility.IsVisible(key)) return false;
        occurrenceKey = key;
        return true;
    }

    private void FrameClicked(object sender, RoutedEventArgs e) => FrameRegion();
    private void SelectionClicked(object sender, RoutedEventArgs e) => FrameSelection();
    private void FlyEnabled(object sender, RoutedEventArgs e)
    {
        if (RenderView.Camera is PerspectiveCamera camera)
        {
            var look = RotateFlightLook(new((float)camera.LookDirection.X,
                (float)camera.LookDirection.Y, (float)camera.LookDirection.Z), 0, 0);
            camera.LookDirection = new(look.X, look.Y, look.Z);
            camera.UpDirection = new(0, 1, 0);
        }
        RenderView.Focus();
    }
    private void FlyDisabled(object sender, RoutedEventArgs e) => StopFlight();
    private void FlyDown(object sender, MouseButtonEventArgs e)
    {
        if (FlyToggle.IsChecked != true) return;
        flyDragging = true;
        flyPointer = e.GetPosition(RenderView);
        RenderView.Focus(); RenderView.CaptureMouse(); e.Handled = true;
    }
    private void FlyUp(object sender, MouseButtonEventArgs e)
    { if (flyDragging) { flyDragging = false; RenderView.ReleaseMouseCapture(); e.Handled = true; } }
    private void FlyMove(object sender, MouseEventArgs e)
    {
        if (!flyDragging || RenderView.Camera is not PerspectiveCamera camera) return;
        var next = e.GetPosition(RenderView);
        var delta = next - flyPointer; flyPointer = next;
        var look = new Numerics.Vector3((float)camera.LookDirection.X, (float)camera.LookDirection.Y, (float)camera.LookDirection.Z);
        look = RotateFlightLook(look, delta.X, delta.Y);
        camera.LookDirection = new(look.X, look.Y, look.Z); camera.UpDirection = new(0, 1, 0);
        e.Handled = true;
    }
    private static Numerics.Vector3 RotateFlightLook(Numerics.Vector3 look, double deltaX, double deltaY)
    {
        var length = look.Length();
        if (!float.IsFinite(length) || length < 1e-6f) { look = -Numerics.Vector3.UnitZ; length = 1; }
        if (!double.IsFinite(deltaX) || !double.IsFinite(deltaY)) return look;
        var horizontal = new Numerics.Vector3(look.X, 0, look.Z);
        horizontal = horizontal.LengthSquared() < 1e-8f ? -Numerics.Vector3.UnitZ : Numerics.Vector3.Normalize(horizontal);
        horizontal = Numerics.Vector3.TransformNormal(horizontal,
            Numerics.Matrix4x4.CreateFromAxisAngle(Numerics.Vector3.UnitY, (float)(-deltaX * .004)));
        var maximumPitch = Math.Asin(.995);
        var pitch = Math.Clamp(Math.Asin(Math.Clamp(look.Y / length, -1, 1)) - deltaY * .004,
            -maximumPitch, maximumPitch);
        return (horizontal * (float)Math.Cos(pitch) + Numerics.Vector3.UnitY * (float)Math.Sin(pitch)) * length;
    }
    private void KeyDownHandler(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F) { FrameSelection(); e.Handled = true; return; }
        if (e.Key is not (Key.W or Key.A or Key.S or Key.D or Key.Q or Key.E)) return;
        if (FlyToggle.IsChecked != true) return;
        e.Handled = true;
        if (flyKeys.Count == 0) lastFlyTime = flyClock.Elapsed.TotalSeconds;
        if (!flyKeys.Add(e.Key)) return;
        flyRendering = true;
        RenderView.InvalidateRender();
    }
    private void KeyUpHandler(object sender, KeyEventArgs e)
    {
        if (flyKeys.Remove(e.Key) || FlyToggle.IsChecked == true &&
            e.Key is Key.W or Key.A or Key.S or Key.D or Key.Q or Key.E) e.Handled = true;
        if (flyKeys.Count == 0) StopFlightFrames();
    }
    private void FlyTick(object? sender, EventArgs e)
    {
        if (FlyToggle.IsChecked != true || RenderView.Camera is not PerspectiveCamera camera) { StopFlight(); return; }
        if (!IsVisible || !IsKeyboardFocusWithin) { StopFlight(); return; }
        double now = flyClock.Elapsed.TotalSeconds, elapsed = Math.Clamp(now - lastFlyTime, 0, .1); lastFlyTime = now;
        var forward = new Vector3D(camera.LookDirection.X, camera.LookDirection.Y, camera.LookDirection.Z);
        if (!double.IsFinite(forward.LengthSquared) || forward.LengthSquared < 1e-12) forward = new(0, 0, -1);
        else forward.Normalize();
        var right = Vector3D.CrossProduct(forward, new(0, 1, 0));
        if (right.LengthSquared < 1e-8) right = new(1, 0, 0); else right.Normalize();
        var direction = new Vector3D();
        if (flyKeys.Contains(Key.W)) direction += forward;
        if (flyKeys.Contains(Key.S)) direction -= forward;
        if (flyKeys.Contains(Key.D)) direction += right;
        if (flyKeys.Contains(Key.A)) direction -= right;
        if (flyKeys.Contains(Key.E)) direction += new Vector3D(0, 1, 0);
        if (flyKeys.Contains(Key.Q)) direction -= new Vector3D(0, 1, 0);
        if (direction.LengthSquared == 0) { RenderView.InvalidateRender(); return; }
        direction.Normalize();
        double distance = camera.LookDirection.Length;
        double speed = (double.IsFinite(distance) ? Math.Max(distance * .12, .1) : 1) * FlySpeed.Value;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) speed *= 4;
        camera.Position += direction * (speed * elapsed);
        RenderView.InvalidateRender();
    }
    private void StopFlightFrames()
    {
        if (!flyRendering) return;
        flyRendering = false;
    }
    private void StopFlight()
    { flyKeys.Clear(); StopFlightFrames(); flyDragging = false; if (RenderView.IsMouseCaptured) RenderView.ReleaseMouseCapture(); }

    private void HideSelectedClicked(object sender, RoutedEventArgs e) => ChangeSelectedVisibility(isolate: false);
    private void IsolateSelectedClicked(object sender, RoutedEventArgs e) => ChangeSelectedVisibility(isolate: true);
    private void RestoreVisibilityClicked(object sender, RoutedEventArgs e)
    {
        isolatedObjects = null;
        SetObjectVisibility(_ => true);
    }

    private void ChangeSelectedVisibility(bool isolate)
    {
        var selected = meshSelections.Select(item => item.OccurrenceKey).ToHashSet(StringComparer.Ordinal);
        if (selected.Count == 0) return;
        if (isolate) isolatedObjects = selected;
        else isolatedObjects?.ExceptWith(selected);
        SetObjectVisibility(key => isolate ? selected.Contains(key) : !selected.Contains(key) && visibility.IsManuallyVisible(key));
    }

    private void SetObjectVisibility(Func<string, bool> shouldShow)
    {
        Dispatcher.VerifyAccess();
        bool changed = false;
        foreach (var key in occurrences.Keys)
        {
            bool visible = shouldShow(key);
            if (!visibility.SetManualVisibility(key, visible)) continue;
            manuallyHiddenCount += visible ? -1 : 1;
            changed = true;
        }
        if (!changed) { UpdateInteractionButtons(); return; }
        InvalidateVisibleCounts();
        foreach (var part in parts) ApplyInstances(part);
        UpdateVisibleStatus(); RefreshHiddenAnimation(); RenderView.InvalidateRender();
        MarkMaterialResidencyDirty(); UpdateInteractionButtons();
        VisibilityChangedByUser?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateInteractionButtons()
    {
        HideObjectsButton.IsEnabled = IsolateObjectsButton.IsEnabled = meshSelections.Count > 0;
        RestoreObjectsButton.IsEnabled = manuallyHiddenCount > 0 || isolatedObjects is not null;
    }

    private bool ShouldAnimateHidden() => !disposed && renderException is null && IsLoaded && IsVisible &&
        RenderView.IsLoaded && RenderView.IsVisible && snapshot is not null &&
        occurrences.Values.Any(row => !row.SourceVisible && visibility.IsVisible(row.Key));
    private void RefreshHiddenAnimation()
    { if (ShouldAnimateHidden()) hiddenTimer.Start(); else hiddenTimer.Stop(); }
    private void HiddenTick(object? sender, EventArgs args)
    { if (!ShouldAnimateHidden()) hiddenTimer.Stop(); else RenderView.InvalidateRender(); }

    private void ClearScene()
    {
        Dispatcher.VerifyAccess();
        ClearReferenceArrows();
        ClearEventTargetOrigins(); previewOccurrenceKey = null; activeSubtreePreview = null;
        StopFlight();
        StopMaterialResidency();
        ClearPoseGeometry();
        hiddenTimer.Stop();
        foreach (var part in parts) { RenderView.Items.Remove(part.Model); part.Model.Dispose(); }
        refraction?.Dispose(); refraction = null;
        InvalidateVisibleCounts();
        parts.Clear(); loadedGeometryKeys.Clear(); instanceKeys.Clear(); occurrences.Clear(); visibility.Clear(); manuallyHiddenCount = 0; isolatedObjects = null; rendererIssues.Clear(); selection = null; meshSelections.Clear();
        ShowHighlights.Visibility = Visibility.Collapsed;
        ShowHighlights.IsChecked = false;
        UpdateInteractionButtons();
        for (int i = leases.Count - 1; i >= 0; i--) leases[i].Dispose();
        leases.Clear(); residencyRetirements.Clear(); snapshot = null; StatusText.Text = "";
        streamingSourceLease?.Dispose(); streamingSourceLease = null;
        if (previousDepthMsaa is { } msaa) { RenderView.MSAA = msaa; previousDepthMsaa = null; }
    }

    public async Task UnloadAsync()
    {
        Dispatcher.VerifyAccess();
        ++generation; loadCancellation?.Cancel();
        StopMaterialResidency();
        await loadGate.WaitAsync();
        try { ClearScene(); } finally { loadGate.Release(); }
    }
    public async ValueTask DisposeAsync()
    {
        Dispatcher.VerifyAccess();
        if (disposed) return;
        disposed = true;
        StopPresentationChecks();
        await UnloadAsync();
        RenderView.EffectsManager = null;
        RenderView.Dispose(); service = null;
    }
    private sealed record Part(InstancingMeshGeometryModel3D Model, IReadOnlyList<RenderOccurrence> Occurrences,
        IReadOnlyList<Guid> Identifiers, string PrimitiveKey, string? GeometryKey = null, GeometrySubmesh? Submesh = null,
        AssetViewportService.GeometryLease? GeometryLease = null, AssetViewportService.MaterialLease? MaterialLease = null,
        bool Highlight = false);
    private sealed record PendingGeometry(Task<AssetViewportService.GeometryLease> Geometry, RenderMesh Mesh,
        MeshPrimitive Primitive, GeometrySubmesh Submesh, RenderOccurrence[] Rows, AssetViewportService.MaterialLease Material);

}

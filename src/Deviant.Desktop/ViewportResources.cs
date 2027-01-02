using System.IO;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Textures;
using HelixToolkit.SharpDX;
using HelixToolkit.SharpDX.Shaders;
using HelixToolkit.Wpf.SharpDX;
using SharpDX;
using HelixToolkit.Maths;
using Vector2 = System.Numerics.Vector2;
using ShaderDescription = HelixToolkit.SharpDX.Shaders.ShaderDescription;
using SharpDX.D3DCompiler;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using System.Windows.Threading;

namespace Deviant.Desktop;

/// <summary>Application-owned Direct3D resources shared by the scene and model viewports.</summary>
public sealed partial class AssetViewportService : IDisposable
{
    internal const string UnsupportedMaterialPassIssueCode = "MaterialPassUnavailable";

    private readonly Dispatcher dispatcher;
    private readonly Dictionary<string, GeometryEntry> geometries = [];
    private readonly ViewportResourceCache unusedGeometries = new();
    private readonly Dictionary<string, MaterialEntry> materials = [];
    private readonly SharedTexturePool<TextureEntry> textures = new();
    private long gpuBytes;
    internal long TextureBytes { get; private set; }
    private bool disposed;
    private readonly DefaultEffectsManager effects;
    private readonly byte[] normalPixelBytecode;
    private int geometryDeviceGeneration;

    public AssetViewportService(Dispatcher? dispatcher = null)
        : this(dispatcher ?? Dispatcher.CurrentDispatcher, false) { }

    internal static Task<AssetViewportService> CreateAsync(Dispatcher owner)
    {
        owner.VerifyAccess();
        // Device and static shader initialization touch no WPF objects. Bind
        // viewports and perform all subsequent uploads on the owning dispatcher.
        return Task.Run(() => new AssetViewportService(owner, true));
    }

    private AssetViewportService(Dispatcher dispatcher, bool initializingDevice)
    {
        this.dispatcher = dispatcher;
        if (!initializingDevice) dispatcher.VerifyAccess();
        using var timing = AssetLoadDiagnostics.Measure("ViewportDeviceCreation");
        effects = new DefaultEffectsManager();
        try { normalPixelBytecode = RegisterNormalShader(effects); }
        catch { effects.Dispose(); throw; }
        effects.DisposingResources += OnGeometryDeviceInvalidated;
        effects.Reinitialized += OnGeometryDeviceInvalidated;
    }

    public IEffectsManager EffectsManager => effects;
    public long GpuBytes => gpuBytes;
    internal int DeviceGeneration => Volatile.Read(ref geometryDeviceGeneration);
    public long GpuLimitBytes => ReadGpuLimit();
    public long ReportedGpuBudgetBytes => ReadGpuMemory().Budget;
    public long ReportedGpuUsageBytes => ReadGpuMemory().Usage;
    private (long Budget, long Usage, long Tracked) gpuSample;
    private long gpuSampleTime;
    private long gpuMaximum;
    internal event Action? GraphicsLimitChanged;

    public void SetGpuMaximum(long bytes)
    {
        dispatcher.VerifyAccess();
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (bytes == gpuMaximum) return;
        gpuMaximum = bytes;
        if (gpuBytes > 0)
        {
            long limit = ReadGpuLimit();
            unusedGeometries.TrimUntil(() => gpuBytes <= limit);
        }
        GraphicsLimitChanged?.Invoke();
    }

    public ViewportResourceCacheStatistics GeometryReturnCacheStatistics
    {
        get
        {
            dispatcher.VerifyAccess();
            var unused = geometries.Values.Where(entry => entry.References == 0).ToArray();
            var sizes = unused.Select(NativeGeometryBufferBytes).ToArray();
            return new(unusedGeometries.Count, unusedGeometries.CpuBytes, unusedGeometries.GpuBytes,
                sizes.Count(bytes => bytes > 0), sizes.Sum(), unusedGeometries.Hits, unusedGeometries.Evictions);
        }
    }

    public void EnsureResourceAdmission(AssetMemoryBudget budget, long requiredCpuBytes, long requiredGpuBytes = 0)
    {
        dispatcher.VerifyAccess(); ArgumentNullException.ThrowIfNull(budget);
        if (requiredCpuBytes < 0 || requiredGpuBytes < 0) throw new ArgumentOutOfRangeException(nameof(requiredCpuBytes));
        long limit = ReadGpuLimit();
        unusedGeometries.TrimUntil(() => requiredCpuBytes <= budget.MaximumBytes - budget.UsedBytes && requiredGpuBytes <= limit - gpuBytes);
    }

    public void ReleaseUnusedResources() { dispatcher.VerifyAccess(); unusedGeometries.Clear(); }

    public void DrainResourceCache()
    {
        dispatcher.VerifyAccess(); ReleaseUnusedResources();
        if (geometries.Count != 0 || materials.Count != 0 || textures.Count != 0 || graphTechniques.Count != 0)
            throw new InvalidOperationException("Close the asset viewports before draining their resources.");
    }

    private void OnGeometryDeviceInvalidated(object? sender, EventArgs args)
    {
        Interlocked.Exchange(ref gpuSampleTime, 0);
        Interlocked.Increment(ref geometryDeviceGeneration);
        if (dispatcher.CheckAccess()) ReleaseUnusedResources();
        else if (!dispatcher.HasShutdownStarted) dispatcher.BeginInvoke((Action)ReleaseUnusedResources, DispatcherPriority.Send);
    }

    private static byte[] RegisterNormalShader(DefaultEffectsManager manager)
    {
        using var stream = typeof(AssetViewportService).Assembly.GetManifestResourceStream("Deviant.Desktop.Rendering.NormalPhong.hlsl")
            ?? throw new InvalidOperationException("The normal shader is missing.");
        using var reader = new StreamReader(stream);
        string source = reader.ReadToEnd().Replace("// HIDDEN_GRID_HELPER", ReadShader("HiddenGrid"), StringComparison.Ordinal);
        using var compiled = ShaderBytecode.Compile(source, "main", "ps_5_0", ShaderFlags.OptimizationLevel3);
        var bytecode = compiled.Bytecode.Data;
        var pixel = new ShaderDescription("NormalPhong", ShaderStage.Pixel, new ShaderReflector(), bytecode);
        manager.RemoveTechnique(DefaultRenderTechniqueNames.InstancingMesh);
        manager.AddTechnique(new TechniqueDescription(DefaultRenderTechniqueNames.InstancingMesh)
        {
            InputLayoutDescription = new InputLayoutDescription(DefaultVSShaderByteCodes.VSMeshInstancing, DefaultInputLayout.VSInputInstancing),
            PassDescriptions = [new ShaderPassDescription(DefaultPassNames.Default)
            {
                ShaderList = [DefaultVSShaderDescriptions.VSMeshInstancing, pixel],
                BlendStateDescription = DefaultBlendStateDescriptions.BSAlphaBlend,
                DepthStencilStateDescription = DefaultDepthStencilDescriptions.DSSDepthLessEqual
            }]
        });
        return bytecode;
    }

    private long ReadGpuLimit()
    {
        var sample = ReadGpuMemory();
        // DXGI's process budget already reflects pressure from other applications.
        // Subtract only usage outside our tracked buffers at the time of sampling.
        long other = Math.Max(0, sample.Usage - sample.Tracked);
        long target = Math.Min(sample.Budget / 10 * 7, Math.Max(0, sample.Budget / 5 * 4 - other));
        return gpuMaximum > 0 ? Math.Min(gpuMaximum, target) : target;
    }

    private (long Budget, long Usage, long Tracked) ReadGpuMemory()
    {
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        var last = Interlocked.Read(ref gpuSampleTime);
        if (last != 0 && System.Diagnostics.Stopwatch.GetElapsedTime(last).TotalMilliseconds < 250)
            return gpuSample;
        // Query the adapter backing the actual Helix device, including OS pressure.
        using var dxgiDevice = effects.Device!.QueryInterface<SharpDX.DXGI.Device>();
        using var adapter = dxgiDevice.Adapter;
        using var adapter3 = adapter.QueryInterface<Adapter3>();
        var info = adapter3.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
        if (info.Budget <= 0) throw new InvalidOperationException("The graphics memory budget is unavailable.");
        gpuSample = (info.Budget, info.CurrentUsage, gpuBytes);
        Interlocked.Exchange(ref gpuSampleTime, System.Diagnostics.Stopwatch.GetTimestamp());
        return gpuSample;
    }

    internal IDisposable ReserveGpu(long bytes, string category)
    {
        dispatcher.VerifyAccess();
        long limit = ReadGpuLimit();
        if (bytes >= 0) unusedGeometries.TrimUntil(() => bytes <= limit - gpuBytes);
        if (bytes < 0 || bytes > limit - gpuBytes)
            throw new ViewportGpuBudgetException(category, bytes, gpuBytes, limit);
        gpuBytes = checked(gpuBytes + bytes);
        bool texture = category is "texture buffers" or "cube mip buffers";
        if (texture) TextureBytes += bytes;
        return new ActionLease(() =>
        {
            gpuBytes -= bytes;
            if (texture) TextureBytes -= bytes;
        });
    }

    internal async Task<GeometryLease> AcquireGeometryAsync(RenderAssetSnapshot snapshot, RenderMesh mesh,
        MeshPrimitive primitive, GeometrySubmesh submesh, int uvSet, bool normalMapped, CancellationToken token,
        bool allowRetention=true)
    {
        using var timing = AssetLoadDiagnostics.Measure("ViewportGeometry", primitive.Key);
        dispatcher.VerifyAccess();
        int deviceGeneration = Volatile.Read(ref geometryDeviceGeneration);
        var key = $"{snapshot.Revision}/{mesh.Key}/{mesh.Pose}/{primitive.Key}/{submesh.Key}/{uvSet}/{normalMapped}/device/{deviceGeneration}";
        bool geometryHit = geometries.TryGetValue(key, out var cached);
        AssetLoadDiagnostics.Cache("GeometryCache", key, geometryHit);
        if (geometryHit)
        {
            if (cached!.References == 0) unusedGeometries.Take(key);
            cached.References++; return new(this, key, cached);
        }
        bool colors = primitive.Colors?.Count == primitive.Positions.Count;
        long gpuSize = ViewportGeometry.GeometryBytes(primitive.Positions.Count, submesh.IndexCount, colors);
        long cpuSize = ViewportGeometry.RetainedConversionBytes(primitive.Positions.Count, submesh.IndexCount, colors);
        long uploadSize = checked((long)primitive.Positions.Count * HelixToolkit.SharpDX.DefaultVertex.SizeInBytes);
        EnsureResourceAdmission(snapshot.MemoryBudget, checked(cpuSize + uploadSize), gpuSize);
        var gpu = ReserveGpu(gpuSize, "mesh buffers");
        AssetMemoryBudget.Reservation? cpu = null;
        AssetMemoryBudget.Reservation? upload = null;
        ViewportMeshGeometry? preparedGeometry = null;
        IGeometryBufferModel? ownedBuffer = null;
        try
        {
            cpu = snapshot.MemoryBudget.Reserve(cpuSize, "mesh conversion");
            // Admission happens on the load task; hidden or unattached meshes retain this until their upload callback.
            upload = snapshot.MemoryBudget.Reserve(uploadSize, "vertex upload scratch");
            MeshGeometry3D ConvertGeometry()
            {
                using var conversion = AssetLoadDiagnostics.Measure("GeometryConversion");
                return ViewportGeometry.Convert(primitive, submesh, uvSet, normalMapped, token);
            }
            var geometry = primitive.Positions.Count <= 256 && submesh.IndexCount <= 1536
                ? ConvertGeometry() : await Task.Run(ConvertGeometry, token);
            preparedGeometry = (ViewportMeshGeometry)geometry;
            preparedGeometry.UploadBudget = snapshot.MemoryBudget;
            preparedGeometry.SetPendingUpload(upload); upload = null;
            token.ThrowIfCancellationRequested();
            dispatcher.VerifyAccess();
            if (deviceGeneration != Volatile.Read(ref geometryDeviceGeneration))
                throw new OperationCanceledException("The geometry device changed during preparation.", token);
            // Another viewport can have finished the same conversion while this one awaited.
            if (geometries.TryGetValue(key, out cached))
            { preparedGeometry.ReleasePendingUpload(); gpu.Dispose(); cpu.Dispose(); if (cached.References == 0) unusedGeometries.Take(key); cached.References++; return new(this, key, cached); }
            // Helix keys registrations by buffer type and Geometry.GUID. This independent reference
            // keeps the actual vertex/index proxies alive after a scene node releases its reference.
            ownedBuffer = effects.GeometryBufferManager?.Register<ViewportMeshBuffer>(Guid.NewGuid(), geometry)
                ?? throw new InvalidOperationException("The geometry buffer manager is unavailable.");
            var entry = new GeometryEntry(geometry, cpu, gpu, ownedBuffer, cpuSize, gpuSize, deviceGeneration,
                canRetain: allowRetention && mesh.Pose is null && !preparedGeometry.Animated);
            geometries.Add(key, entry);
            ownedBuffer = null;
            return new(this, key, entry);
        }
        catch { ownedBuffer?.Dispose(); preparedGeometry?.ReleasePendingUpload(); upload?.Dispose(); gpu.Dispose(); cpu?.Dispose(); throw; }
    }

    internal async Task<MaterialLease> AcquireMaterialAsync(RenderAssetSnapshot snapshot, RenderMaterial? source,
        MeshPrimitive primitive, CancellationToken token, bool deferred = false, TextureReadAhead? ahead = null,
        SceneMipReader? mipReader = null, int maximumEdge = 0, bool scenePreview = false, bool cinematic = false)
    {
        using var timing = AssetLoadDiagnostics.Measure("ViewportMaterial", source?.Asset.Identity.Key);
        dispatcher.VerifyAccess();
        if (source is not null && source.Asset.Revision != snapshot.Revision)
            throw new InvalidDataException("The material belongs to another source revision.");
        var inputs = new HashSet<MaterialInput> { MaterialInput.WorldPosition, MaterialInput.WorldNormal, MaterialInput.ViewDirection,
            MaterialInput.ViewNormal, MaterialInput.ViewDepth, MaterialInput.SceneViewDepth, MaterialInput.ViewSpaceEyeDirection,
            MaterialInput.WorldEyeDirection };
        if (primitive.TextureCoordinates is { } uv)
            for (var index = 0; index < Math.Min(4, uv.Count); index++)
                if (uv[index].Count == primitive.Positions.Count) inputs.Add((MaterialInput)((int)MaterialInput.Uv0 + index));
        if (primitive.Colors?.Count == primitive.Positions.Count) inputs.Add(MaterialInput.VertexColor);
        var primitiveNormalUvSets = primitive.TextureCoordinates is { } uvSets
            ? Enumerable.Range(0, uvSets.Count).Where(index => uvSets[index].Count == primitive.Positions.Count).ToHashSet()
            : new HashSet<int>();
        // The placeholder has no maps. Geometry conversion still validates the
        // vertex data and the final binding checks its actual normal requirements.
        bool normalsAvailable = deferred || ViewportGeometry.HasUsableNormals(primitive, token);
        bool normalFrameAvailable = !deferred && ViewportGeometry.HasUsableTangentFrame(primitive, token);
        if (normalFrameAvailable)
        {
            inputs.Add(MaterialInput.ViewTangent);
            inputs.Add(MaterialInput.ViewBinormal);
        }
        if (normalFrameAvailable && source?.Asset.Bindings.Any(binding => binding.Role == MaterialTextureRole.Normal &&
            binding.TextureCoordinateSet < 4 && primitiveNormalUvSets.Contains(binding.TextureCoordinateSet) &&
            source.TexturesBySlot.ContainsKey(binding.SlotOrdinal)) == true)
        {
            inputs.Add(MaterialInput.ViewShadingNormal);
            inputs.Add(MaterialInput.WorldShadingNormal);
        }
        bool refraction = source?.Asset.SurfaceGraph?.BaseColor?.Operation == MaterialExpressionOperation.SceneRefraction;
        var state = ViewportMaterialStates.Create(source?.Asset.NativeRenderParameters, refraction: refraction);
        bool opacityCoverageRequired = !scenePreview || OpacityAffectsCoverage(source);
        bool coveragePending = scenePreview && deferred && RequiresCoveragePreview(source);
        var key = deferred ? $"deferred/{snapshot.Revision}/{source?.Asset.NativeRenderParameters is not null}/{state.Key}" :
            $"{snapshot.Revision}/{source?.Asset.Identity.Key ?? "neutral"}/{string.Join(',', inputs.Order())}" +
            $"/normal-uv/{string.Join(',', primitiveNormalUvSets.Order())}/normals/{normalsAvailable}/tbn/{normalFrameAvailable}" +
            $"/samplers/{string.Join(';', source?.TexturesBySlot.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key}:{pair.Value.Sampling?.RawWord}:{pair.Value.Surface.MipIndex}:{pair.Value.RgbaSha256}") ?? [])}/state/{state.Key}/deferred/{deferred}";
        key += $"/scene/{scenePreview}/coverage-pending/{coveragePending}";
        bool weightDiffuse = cinematic && source is { OpacityWeightedDiffuse: true,
            Asset.NativeRenderParameters: { ProgramMode: 10, BlendSelector: 6, DrawSwitch: 0 } };
        if (weightDiffuse) key += "/opacity-weighted-diffuse";
        if (maximumEdge > 0) key += $"/preview-edge/{maximumEdge}";
        bool materialHit = materials.TryGetValue(key, out var cached);
        AssetLoadDiagnostics.Cache("MaterialCache", key, materialHit);
        if (materialHit) { TrackMaterialShaderUse(snapshot, cached!.GraphTechnique); cached.References++; return new(this, key, cached); }
        TextureLease? texture = null;
        GraphTechniqueLease? graphTechnique = null;
        var graphTextures = new List<TextureLease>();
        int reduced = 0, resized = 0;
        async Task<TextureLease> UploadAsync(RenderTexture original, bool normalMap)
        {
            SceneMip? mip = null;
            if (mipReader is not null && CanReduce(original, maximumEdge))
            {
                try { mip = await mipReader.ReadAsync(original, maximumEdge, token); }
                catch (IOException error) when (error is Deviant.Core.ArchiveException
                    { Code: "AssetMemoryLimit" or "TextureMetadataUnavailable" or "NativeContainerLimit" } ||
                    error is TextureFormatException { Code: "UnsupportedNativeMipPayload" or "NativeTextureDecodeBudget" })
                {
                    // The original verified texture remains usable if its optional
                    // level is unavailable. GPU admission still applies to it.
                    WorkflowDiagnostics.Failure("Viewport.SceneMip", error, original.NativeIdentity.Key, partial: true);
                }
                token.ThrowIfCancellationRequested();
                if (mip is not null)
                {
                    reduced++;
                    if (mip.Texture.PreviewWasResized) resized++;
                }
            }
            return await AcquireTextureAsync(snapshot, mip?.Texture ?? original, normalMap, token, ahead, mip);
        }
        try
        {
            var diagnostics = new List<string>();
            string? unavailableReason = null;
            if (!normalsAvailable)
                diagnostics.Add("Normal: Face normals used for display.");
            if (source?.Asset.NativeRenderParameters is { BlendSelector: >= 8 } unavailableState)
            {
                string message = $"Blend: Mode {unavailableState.BlendSelector} is unavailable.";
                diagnostics.Add(scenePreview && !deferred ? message + " Surface omitted from the material preview; geometry retained." : message);
                if (scenePreview && !deferred) unavailableReason = message;
            }
            if (!deferred && unavailableReason is null && source?.Asset.SurfaceGraph is { } graph)
            {
                try
                {
                    if (scenePreview) ValidateCoveragePreview(graph, opacityCoverageRequired);
                    var availableGraph = RestrictMissingTextures(graph, source.TexturesBySlot, diagnostics, out int nodes, scenePreview, opacityCoverageRequired);
                    if (refraction && (availableGraph.BaseColor is null ||
                        source.Asset.NativeRenderParameters is not { ProgramMode: 2, BlendSelector: 0, DrawSwitch: 0 }))
                        throw new UnsupportedMaterialPassException("The scene refraction inputs or render state are unavailable.");
                    var normalUv = source.Asset.Bindings.FirstOrDefault(binding => binding.Role == MaterialTextureRole.Normal)?.TextureCoordinateSet ?? 0;
                    graphTechnique = await AcquireGraphTechniqueAsync(snapshot, availableGraph, inputs, source.TexturesBySlot, state, diagnostics, normalUv, nodes, token, scenePreview, opacityCoverageRequired, weightDiffuse);
                }
                catch (Exception error) when (error is UnsupportedMaterialPassException || scenePreview && error is MaterialCoveragePreviewException)
                {
                    unavailableReason = error.Message;
                    diagnostics.Add(scenePreview ? error.Message + " Surface omitted from the material preview; geometry retained." : error.Message);
                    WorkflowDiagnostics.Failure("Viewport.Material", error, source.Asset.Identity.Key,
                        partial: true, phase: UnsupportedMaterialPassIssueCode);
                }
                token.ThrowIfCancellationRequested();
                if (graphTechnique is not null)
                {
                    foreach (int slot in graphTechnique.TextureSlots)
                        graphTextures.Add(await UploadAsync(source.TexturesBySlot[slot], normalMap: false));
                }
            }
            bool suppressCoverage = coveragePending || scenePreview && unavailableReason is not null;
            if (suppressCoverage)
                graphTechnique = AcquireNormalTechnique(snapshot, ViewportMaterialStates.SuppressedCoverage(), includeDepthPrepass: false);
            else if (unavailableReason is not null)
                graphTechnique = AcquireNormalTechnique(snapshot, state, includeDepthPrepass: false);
            else if (graphTechnique is null && source?.Asset.NativeRenderParameters is not null)
                graphTechnique = AcquireNormalTechnique(snapshot, state,
                    includeDepthPrepass: !state.IsTransparent && state.Depth.DepthWriteMask != SharpDX.Direct3D11.DepthWriteMask.Zero);
            var availableNormalUvSets = primitiveNormalUvSets.Where(index => graphTechnique?.IsSurfaceGraph != true || index < 4).ToHashSet();
            var normalTexture = unavailableReason is null && !deferred
                ? ViewportMaterials.FindUsableNormalTexture(source, availableNormalUvSets, normalFrameAvailable) : null;
            if (normalTexture is not null) texture = await UploadAsync(normalTexture, normalMap: true);
            var prepared = ViewportMaterials.Create(unavailableReason is null && !deferred ? source : null, surface =>
            {
                if (!ReferenceEquals(surface, normalTexture) || texture is null)
                    throw new InvalidDataException("The normal texture changed during material preparation.");
                return texture.Texture;
            }, availableNormalUvSets, normalFrameAvailable);
            diagnostics.AddRange(prepared.Diagnostics);
            PhongMaterial material = prepared.Material;
            if (unavailableReason is not null && !suppressCoverage)
            {
                material.DiffuseColor = new Color4(1, 0, 1, 1);
                material.AmbientColor = new Color4(1, 0, 1, 1);
                material.SpecularColor = new Color4(0, 0, 0, 1);
                material.RenderDiffuseMap = material.RenderNormalMap = false;
            }
            if (graphTechnique is not null)
            {
                material = new SurfacePhongMaterial(prepared.Material, graphTextures.Select(x => x.Texture).ToArray(),
                    graphTechnique.TextureSlots.Select(slot => SurfaceSampler(source!.TexturesBySlot[slot].Sampling)).ToArray(), graphTechnique.SamplerSlots,
                    graphTechnique.RequiresSceneDepth);
            }
            // The surface VS consumes raw UV0. The normal affine transform remains a PS uniform.
            int uvSet = graphTechnique?.IsSurfaceGraph == true ? 0 : prepared.TextureCoordinateSet;
            if (materials.TryGetValue(key, out cached))
            {
                foreach (var graphTexture in graphTextures) graphTexture.Dispose();
                graphTechnique?.Dispose(); texture?.Dispose(); cached.References++;
                TrackMaterialShaderUse(snapshot, cached.GraphTechnique);
                return new(this, key, cached);
            }
            var entry = new MaterialEntry(material, texture, graphTextures, graphTechnique, uvSet, prepared.NormalMapped, diagnostics)
            { UnavailableReason = unavailableReason, SuppressCoverage = suppressCoverage, ReducedTextures = reduced, ResizedTextures = resized };
            materials.Add(key, entry);
            return new(this, key, entry);
        }
        catch
        {
            foreach (var graphTexture in graphTextures) graphTexture.Dispose();
            graphTechnique?.Dispose(); texture?.Dispose(); throw;
        }
    }

    internal static bool CanReduce(RenderTexture texture, int maximumEdge) =>
        maximumEdge > 0 && texture.SourceIdentity is not null && texture.CatalogIdentity is not null &&
        texture.NativeIdentity.MemberPath is not null && texture.Surface.Revision is not null &&
        !texture.Surface.SourceIsHdr && texture.Surface.EncodedDds?.Info.IsCubeMap != true &&
        Math.Max(texture.Surface.Width, texture.Surface.Height) > maximumEdge;

    private async Task<TextureLease> AcquireTextureAsync(RenderAssetSnapshot snapshot, RenderTexture source,
        bool normalMap, CancellationToken token, TextureReadAhead? ahead, SceneMip? mip)
    {
        if (source.Surface.EncodedDds is { Info.IsCubeMap: true } cube)
        {
            if (normalMap) throw new InvalidDataException("A cube cannot be used as a tangent-space normal map.");
            return AcquireCubeTexture(snapshot, cube, token);
        }
        if (source.Surface.PixelSource is null) return AcquireTexture(snapshot, source, normalMap, mip);
        var surface = source.Surface;
        if (surface.IsHdr || surface.DisplayTransform is not null)
            throw new InvalidDataException("The material requires an RGBA8 texture.");
        bool srgb = !normalMap && surface.IsSrgb;
        var key = TextureContentKey.Create(source, snapshot.Revision, srgb);
        if (textures.TryAcquire(key, out var existing)) return new(this, existing!);
        var gpuSize = RgbaUploadBytes(surface.Width, surface.Height);
        EnsureResourceAdmission(snapshot.MemoryBudget, surface.PixelSource.ByteLength, gpuSize);
        IDisposable? gpu = ReserveGpu(gpuSize, "texture buffers");
        IDisposable? held = null;
        RawTextureLoader? loader = null;
        try
        {
            held = mip?.AcquireLease() ?? snapshot.AcquireLease();
            using (AssetLoadDiagnostics.Measure("ScenePixelWait", key.RgbaSha256, requestedBytes: surface.PixelSource.ByteLength))
                loader = await RawTextureLoader.CreateBackedAsync(surface, srgb, snapshot.MemoryBudget, token, ahead?.Take(key));
            token.ThrowIfCancellationRequested();
            var leased = textures.Acquire(key, () =>
            {
                try
                {
                    var model = new TextureModel(Guid.NewGuid(), loader);
                    var entry = new TextureEntry(model, loader, null, gpu!, held);
                    loader = null; held = null; gpu = null; return entry;
                }
                catch { gpu?.Dispose(); gpu = null; throw; }
            });
            return new(this, leased);
        }
        finally { loader?.Dispose(); held?.Dispose(); gpu?.Dispose(); }
    }

    private TextureLease AcquireTexture(RenderAssetSnapshot snapshot, RenderTexture source, bool normalMap, SceneMip? mip)
    {
        var s = source.Surface;
        bool srgb = !normalMap && s.IsSrgb;
        if (s.EncodedDds is { } encoded)
        {
            var encodedKey = TextureContentKey.CreateEncoded(source, snapshot.Revision, srgb);
            return new(this, textures.Acquire(encodedKey, () =>
            {
                var gpu = ReserveGpu(encoded.Info.EncodedLength, "texture buffers");
                IDisposable? sourceLease = null;
                RawTextureLoader? loader = null;
                try
                {
                    sourceLease = mip?.AcquireLease() ?? snapshot.AcquireLease();
                    loader = RawTextureLoader.CreateEncoded2D(encoded, snapshot.Revision, srgb, snapshot.MemoryBudget);
                    var model = new TextureModel(Guid.NewGuid(), loader);
                    return new TextureEntry(model, loader, null, gpu, sourceLease);
                }
                catch { loader?.Dispose(); sourceLease?.Dispose(); gpu.Dispose(); throw; }
            }));
        }
        if (s.IsHdr || s.DisplayTransform is not null || s.Width <= 0 || s.Height <= 0 ||
            (long)s.Width * s.Height * 4 != s.Rgba8.Length)
            throw new InvalidDataException("The material requires an RGBA8 texture.");
        if (s.Revision is not null && s.Revision != snapshot.Revision)
            throw new InvalidDataException("The texture belongs to another source revision.");
        var key = TextureContentKey.Create(source, snapshot.Revision, srgb);
        return new(this, textures.Acquire(key, () =>
        {
            var gpu = ReserveGpu(RgbaUploadBytes(s.Width, s.Height), "texture buffers");
            AssetMemoryBudget.Reservation? cpu = null;
            IDisposable? sourceLease = null;
            try
            {
                byte[] pixels;
                if (MemoryMarshal.TryGetArray(s.Rgba8, out var segment) && segment.Array is { } array &&
                    segment.Offset == 0 && segment.Count == array.Length)
                {
                    sourceLease = mip?.AcquireLease() ?? snapshot.AcquireLease();
                    pixels = array;
                }
                else
                {
                    EnsureResourceAdmission(snapshot.MemoryBudget, s.Rgba8.Length);
                    cpu = snapshot.MemoryBudget.Reserve(s.Rgba8.Length, "texture upload copy");
                    pixels = s.Rgba8.ToArray();
                }
                var loader = new RawTextureLoader(pixels, s.Width, s.Height, srgb);
                var model = new TextureModel(Guid.NewGuid(), loader);
                return new TextureEntry(model, loader, cpu, gpu, sourceLease);
            }
            catch { gpu.Dispose(); cpu?.Dispose(); sourceLease?.Dispose(); throw; }
        }));
    }

    internal static long RgbaUploadBytes(int width, int height)
    {
        long total = 0;
        while (true)
        {
            total = checked(total + (long)width * height * 4);
            if (width == 1 && height == 1) return total;
            width = Math.Max(1, width / 2);
            height = Math.Max(1, height / 2);
        }
    }

    private void ReleaseGeometry(string key)
    {
        dispatcher.VerifyAccess();
        if (geometries.TryGetValue(key, out var e) && --e.References == 0)
        {
            ((ViewportMeshGeometry)e.Geometry).ReleasePendingUpload();
            if (e.CanRetain && e.DeviceGeneration == Volatile.Read(ref geometryDeviceGeneration) &&
                e.Buffer is DisposeObject { IsDisposed: false } &&
                unusedGeometries.Retain(key, e.CpuBytes, e.GpuBytes, () => DestroyGeometry(key, e))) return;
            DestroyGeometry(key, e);
        }
    }

    private void DestroyGeometry(string key, GeometryEntry entry)
    {
        geometries.Remove(key);
        ((ViewportMeshGeometry)entry.Geometry).ReleasePendingUpload();
        try { entry.Buffer.Dispose(); } finally { entry.Cpu.Dispose(); entry.Gpu.Dispose(); }
    }

    private static long NativeGeometryBufferBytes(GeometryEntry entry)
    {
        if (entry.Buffer is not HelixToolkit.SharpDX.Core.GeometryBufferModel { IsDisposed: false } buffer) return 0;
        long bytes = 0;
        foreach (var proxy in buffer.VertexBuffer)
            if (proxy?.Buffer is { IsDisposed: false } value) bytes = checked(bytes + value.Description.SizeInBytes);
        if (buffer.IndexBuffer?.Buffer is { IsDisposed: false } index) bytes = checked(bytes + index.Description.SizeInBytes);
        return bytes;
    }
    private void ReleaseMaterial(string key)
    {
        dispatcher.VerifyAccess();
        if (materials.TryGetValue(key, out var e) && --e.References == 0)
        {
            materials.Remove(key); e.Material.NormalMap = null;
            foreach (var texture in e.GraphTextures) texture.Dispose();
            e.GraphTechnique?.Dispose(); e.Texture?.Dispose();
        }
    }
    public void Dispose()
    {
        dispatcher.VerifyAccess();
        if (disposed) return;
        DrainResourceCache();
        if (geometries.Count != 0 || materials.Count != 0 || textures.Count != 0 || graphTechniques.Count != 0)
            throw new InvalidOperationException("Close the asset viewports before disposing their shared service.");
        disposed = true;
        effects.DisposingResources -= OnGeometryDeviceInvalidated;
        effects.Reinitialized -= OnGeometryDeviceInvalidated;
        ReleaseShaderBytecodeCache();
        effects.Dispose();
    }

    internal sealed class RawTextureLoader(byte[] pixels, int width, int height, bool srgb) : ITextureInfoLoader, IDisposable
    {
        public static async Task<RawTextureLoader> CreateBackedAsync(TextureSurface surface, bool srgb,
            AssetMemoryBudget budget, CancellationToken token = default, Task<TextureSurfaceLease>? pending = null)
        {
            ArgumentNullException.ThrowIfNull(surface); ArgumentNullException.ThrowIfNull(budget);
            if (surface.PixelSource is null || surface.IsHdr || surface.DisplayTransform is not null)
                throw new InvalidDataException("The prepared RGBA texture is unavailable.");
            TextureSurfaceLease? prefetched = pending is null
                ? await surface.AcquireRgba8Async(token).ConfigureAwait(false)
                : await pending.ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                var loader = new RawTextureLoader([], surface.Width, surface.Height, srgb)
                { backing = surface, backingBudget = budget, firstPixels = prefetched, pixelLifetime = new() };
                prefetched = null; return loader;
            }
            finally { prefetched?.Dispose(); }
        }
        private byte[]? data = pixels;
        private bool compressedStream;
        private IDisposable? encodedCopyReservation;
        private readonly object uploadGate = new();
        private TextureSurface? backing;
        private AssetMemoryBudget? backingBudget;
        private TextureSurfaceLease? firstPixels;
        private CancellationTokenSource? pixelLifetime;
        private readonly Dictionary<Guid, (TextureSurfaceLease Pixels, IDisposable? Copy)> uploads = [];

        public static RawTextureLoader CreateEncoded2D(DdsTextureDocument document, SourceRevision revision,
            bool srgb, AssetMemoryBudget budget)
        {
            TextureContentKey.ValidateEncoded2D(document, revision);
            if (srgb && document.Info.Format is TextureStorageFormat.Bc4 or TextureStorageFormat.Bc5 or TextureStorageFormat.Luminance8)
                throw new InvalidDataException("The scalar texture requires linear sampling.");
            var rewrite = document.Info.IsSrgb != srgb;
            AssetMemoryBudget.Reservation? copy = null;
            try
            {
                byte[] bytes;
                if (!rewrite && MemoryMarshal.TryGetArray(document.OriginalBytes, out var segment) &&
                    segment.Array is { } backing && segment.Offset == 0 && segment.Count == backing.Length)
                    bytes = backing;
                else
                {
                    copy = budget.Reserve(document.OriginalBytes.Length, "encoded texture upload copy");
                    bytes = document.OriginalBytes.ToArray();
                }
                if (rewrite)
                {
                    if (document.Info.HeaderLength != 148 || !bytes.AsSpan(84, 4).SequenceEqual("DX10"u8))
                        throw new InvalidDataException("The encoded texture sampling header is unavailable.");
                    uint format = document.Info.Format switch
                    {
                        TextureStorageFormat.Bc1 => srgb ? 72u : 71u,
                        TextureStorageFormat.Bc3 => srgb ? 78u : 77u,
                        _ => throw new InvalidDataException("The encoded texture sampling format is unavailable.")
                    };
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(128, 4), format);
                    var alias = new DdsTextureReader().Read(bytes, document.Identity, document.Revision);
                    TextureContentKey.ValidateEncoded2D(alias, revision);
                    if (alias.Info.IsSrgb != srgb || alias.Info.Format != document.Info.Format ||
                        !alias.OriginalBytes.Span[148..].SequenceEqual(document.OriginalBytes.Span[148..]))
                        throw new InvalidDataException("The encoded texture sampling alias is invalid.");
                }
                var result = new RawTextureLoader(bytes, 0, 0, false)
                { compressedStream = true, encodedCopyReservation = copy };
                copy = null;
                return result;
            }
            finally { copy?.Dispose(); }
        }
        public static RawTextureLoader CreateCube(Deviant.Formats.Textures.DdsTextureDocument document,
            SourceRevision revision)
        {
            TextureContentKey.ValidateCube(document, revision);
            return new(document.OriginalBytes.ToArray(), 0, 0, false) { compressedStream = true };
        }
        public TextureInfo Load(Guid id)
        {
            lock (uploadGate)
            {
            var bytes = data ?? throw new ObjectDisposedException(nameof(RawTextureLoader));
            if (backing is not null)
            {
                if (uploads.ContainsKey(id)) throw new InvalidOperationException("The texture upload is already active.");
                TextureSurfaceLease? leased = firstPixels ?? backing.AcquireRgba8Async(pixelLifetime!.Token).GetAwaiter().GetResult();
                firstPixels = null;
                IDisposable? copy = null;
                try
                {
                    var rgba = leased.Surface.Rgba8;
                    if (MemoryMarshal.TryGetArray(rgba, out var segment) && segment.Array is { } array &&
                        segment.Offset == 0 && segment.Count == array.Length) bytes = array;
                    else
                    {
                        copy = backingBudget!.Reserve(rgba.Length, "backed texture upload copy");
                        bytes = rgba.ToArray();
                    }
                    var info = new TextureInfo(bytes, srgb ? Format.R8G8B8A8_UNorm_SRgb : Format.R8G8B8A8_UNorm,
                        width, height, generateMipMaps: true);
                    uploads.Add(id, (leased, copy)); leased = null; copy = null;
                    return info;
                }
                finally { leased?.Dispose(); copy?.Dispose(); }
            }
            return compressedStream
                ? new TextureInfo(new MemoryStream(bytes, writable: false), generateMipMaps: false)
                : new TextureInfo(bytes, srgb ? Format.R8G8B8A8_UNorm_SRgb : Format.R8G8B8A8_UNorm,
                    width, height, generateMipMaps: true);
            }
        }
        public void Complete(Guid id, TextureInfo? info, bool succeeded)
        {
            lock (uploadGate)
            {
                if (uploads.Remove(id, out var upload))
                { upload.Pixels.Dispose(); upload.Copy?.Dispose(); }
            }
            if (compressedStream) info?.Texture?.Dispose();
            if (!succeeded) throw new InvalidOperationException("The texture could not be uploaded.");
        }
        public void Dispose()
        {
            pixelLifetime?.Cancel();
            lock (uploadGate)
            {
            data = null;
            Interlocked.Exchange(ref encodedCopyReservation, null)?.Dispose();
                firstPixels?.Dispose(); firstPixels = null;
                foreach (var upload in uploads.Values) { upload.Pixels.Dispose(); upload.Copy?.Dispose(); }
                uploads.Clear(); backing = null;
                pixelLifetime?.Dispose(); pixelLifetime = null;
            }
        }
    }
    private sealed class ActionLease(Action release) : IDisposable
    {
        private Action? action = release;
        public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
    }
    internal sealed class GeometryEntry(MeshGeometry3D geometry, IDisposable cpu, IDisposable gpu,
        IGeometryBufferModel buffer, long cpuBytes, long gpuBytes, int deviceGeneration, bool canRetain)
    {
        public MeshGeometry3D Geometry { get; } = geometry; public IDisposable Cpu { get; } = cpu; public IDisposable Gpu { get; } = gpu;
        public IGeometryBufferModel Buffer { get; } = buffer; public long CpuBytes { get; } = cpuBytes; public long GpuBytes { get; } = gpuBytes;
        public int DeviceGeneration { get; } = deviceGeneration; public bool CanRetain { get; } = canRetain; public int References = 1;
    }
    internal sealed class MaterialEntry(PhongMaterial material, TextureLease? texture, IReadOnlyList<TextureLease> graphTextures,
        GraphTechniqueLease? graphTechnique, int uvSet, bool normalMapped, IReadOnlyList<string> diagnostics)
    {
        public PhongMaterial Material { get; } = material; public TextureLease? Texture { get; } = texture;
        public IReadOnlyList<TextureLease> GraphTextures { get; } = graphTextures;
        public GraphTechniqueLease? GraphTechnique { get; } = graphTechnique;
        public IReadOnlyList<string> Diagnostics { get; } = diagnostics;
        internal string? UnavailableReason { get; init; }
        internal bool SuppressCoverage { get; init; }
        internal int ReducedTextures { get; init; }
        internal int ResizedTextures { get; init; }
        public int UvSet { get; } = uvSet; public bool NormalMapped { get; } = normalMapped; public int References = 1;
    }
    internal sealed class TextureEntry(TextureModel texture, RawTextureLoader loader, IDisposable? cpu, IDisposable gpu,
        IDisposable? sourceLease) : IDisposable
    {
        public TextureModel Texture { get; } = texture;
        public void Dispose() { loader.Dispose(); cpu?.Dispose(); gpu.Dispose(); sourceLease?.Dispose(); }
    }
    internal sealed class GeometryLease(AssetViewportService owner, string key, GeometryEntry entry) : IDisposable
    { private AssetViewportService? current = owner; public MeshGeometry3D Geometry => entry.Geometry; public void Dispose() => Interlocked.Exchange(ref current, null)?.ReleaseGeometry(key); }
    internal sealed class MaterialLease(AssetViewportService owner, string key, MaterialEntry entry) : IDisposable
    {
        private AssetViewportService? current = owner; public PhongMaterial Material => entry.Material;
        public MaterialLease Retain()
        {
            var active = current ?? throw new ObjectDisposedException(nameof(MaterialLease));
            active.dispatcher.VerifyAccess(); entry.References++;
            return new(active, key, entry);
        }
        public int UvSet => entry.UvSet; public bool NormalMapped => entry.NormalMapped;
        public string TechniqueName => entry.GraphTechnique?.TechniqueName ?? DefaultRenderTechniqueNames.InstancingMesh;
        public IReadOnlyList<string> Diagnostics => entry.Diagnostics;
        internal bool IsUnavailable => entry.UnavailableReason is not null;
        internal bool SuppressCoverage => entry.SuppressCoverage;
        internal int ReducedTextures => entry.ReducedTextures;
        internal int ResizedTextures => entry.ResizedTextures;
        public bool SurfaceMapped => entry.GraphTechnique?.IsSurfaceGraph == true;
        internal bool SamplesSlot(int slot) => entry.GraphTechnique?.TextureSlots.Contains(slot) == true;
        public bool IsTransparent => entry.GraphTechnique?.IsTransparent ?? false;
        public bool RequiresSceneDepth => entry.GraphTechnique?.RequiresSceneDepth == true;
        public bool RequiresSceneColor => entry.GraphTechnique?.RequiresSceneColor == true;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.ReleaseMaterial(key);
    }
    internal sealed class TextureLease(AssetViewportService owner, SharedTexturePool<TextureEntry>.Lease lease) : IDisposable
    {
        private SharedTexturePool<TextureEntry>.Lease? current = lease;
        private readonly TextureModel texture = lease.Resource.Texture;
        public TextureModel Texture => texture;
        public void Dispose() { owner.dispatcher.VerifyAccess(); Interlocked.Exchange(ref current, null)?.Dispose(); }
    }
}

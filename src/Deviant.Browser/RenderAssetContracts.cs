using System.Numerics;
using Deviant.Assets;
using Deviant.Formats.Textures;
using Deviant.Formats.Models;

namespace Deviant.Browser;

public sealed record RenderMesh(ResourceIdentity Identity, int GroupIndex, GeometryAsset Geometry,
    IReadOnlyDictionary<string, ResourceIdentity>? MaterialsByPrimitive = null)
{
    public string Key => $"{Identity.Key}/group/{GroupIndex}";
    public RenderPoseIdentity? Pose { get; init; }
    public GeometryAsset? SkinSourceGeometry { get; init; }
    public NativeMeshDataDocument? SkinSourceMetadata { get; init; }
    public NativeSkinningAttributeDocument? SkinAttributes { get; init; }
    public ResourceIdentity? CatalogIdentity { get; init; }
}

public sealed record RenderPoseIdentity(ResourceIdentity RigIdentity, ulong Sequence,
    string MatrixRowsSha256, string CaptureEvidenceSha256, int? SerializedLodOrdinal = null);

public enum RenderPlacementOrigin { SceneOccurrence, ModelLocal }

public sealed record ModelLocalPlacement(ResourceIdentity MeshIdentity, int GroupIndex);
public sealed record RenderMeshSelection(string OccurrenceKey, string? PrimitiveKey = null);

public sealed record RenderOccurrence(string Key, ResourceIdentity Entity, ResourceIdentity Node,
    string Label, string GeometryKey, Matrix4x4 World, GeometryBounds WorldBounds,
    IReadOnlyList<ResourceIdentity> InstancePath)
{
    public RenderPlacementOrigin PlacementOrigin { get; init; } = RenderPlacementOrigin.SceneOccurrence;
    public ModelLocalPlacement? ModelPlacement { get; init; }
    public ResourceIdentity? ModelAnchorIdentity => PlacementOrigin == RenderPlacementOrigin.ModelLocal
        ? ModelPlacement?.MeshIdentity : null;
    public ResourceIdentity? SceneEntityIdentity => PlacementOrigin == RenderPlacementOrigin.SceneOccurrence ? Entity : null;
    public ResourceIdentity? SceneNodeIdentity => PlacementOrigin == RenderPlacementOrigin.SceneOccurrence ? Node : null;
    public bool SourceVisibilityKnown { get; init; } = true;
    public bool SourceVisible { get; init; } = true;
    public uint? NativeFlags { get; init; }
}

public sealed record RenderHierarchyNode(string Key, string? ParentKey, ResourceIdentity Node,
    string Label, Matrix4x4 Local, Matrix4x4 World, string? OccurrenceKey,
    IReadOnlyList<ResourceReference> References);

public sealed record RenderTexture(ResourceIdentity NativeIdentity, TextureSurface Surface, string RgbaSha256,
    ResourceIdentity? SourceIdentity = null, ResourceIdentity? CatalogIdentity = null)
{
    public bool PreviewWasResized { get; init; }
    public int? SmallestNativeEdge { get; init; }
    public NativeTextureSamplingProfile? Sampling { get; init; }
}

public sealed record RenderMaterial(MaterialAsset Asset, IReadOnlyDictionary<int, RenderTexture> TexturesBySlot)
{
    // Additional pass evidence from this exact shader package. Cached/exported graphs alone
    // cannot certify the lighting operation outside of the material expression tree.
    public bool OpacityWeightedDiffuse { get; internal init; }
    internal bool UsesHairDensity { get; init; }
    public bool PreparationComplete => !HasFallback(Asset) && HasRequiredSlots(Asset, TexturesBySlot.Keys,
        Asset.SurfaceGraph?.TextureSlots ?? Array.Empty<int>());

    private static bool HasFallback(MaterialAsset asset) => asset.Profile == "neutral" && asset.Diagnostics.Count > 0 ||
        asset.SurfaceGraph?.Diagnostics.Contains("MaterialBaseColorUnsupported") == true;

    // A parsed shader with an unsupported color expression is repeatable for this reader
    // version. Missing source records, failed reads and missing textures must be retried.
    internal static bool CanReuse(MaterialAsset asset, IEnumerable<int> slots, IEnumerable<int> graphSlots,
        IReadOnlyList<string>? graphDiagnostics) =>
        (!HasFallback(asset) || asset.NativeRenderParameters is not null &&
            graphDiagnostics?.Contains("MaterialBaseColorUnsupported") == true &&
            asset.Diagnostics.All(code => code is "MaterialNormalGraphUnsupported" or "MaterialNormalConsumerUnsupported")) &&
        HasRequiredSlots(asset, slots, graphSlots);

    internal static bool HasRequiredSlots(MaterialAsset asset, IEnumerable<int> slots, IEnumerable<int> graphSlots)
    {
        var available = slots.ToHashSet();
        return asset.Bindings.All(binding => binding.SlotOrdinal >= 0 && available.Contains(binding.SlotOrdinal)) &&
            graphSlots.All(slot => slot >= 0 && available.Contains(slot));
    }
}

public sealed record RenderIssue(ResourceIdentity Identity, string Code, string Message,
    string? OccurrenceKey = null)
{
    public string? SkippedGeometryKey { get; init; }
}

public sealed record RenderCoverage(int TestedOccurrences, int IncludedOccurrences, int OutsideOccurrences,
    int RenderedParts, int Containers, int CatalogInstances);

public sealed record RenderLoadProgress(string Stage, int Completed, int Total, long RetainedBytes);

public enum SceneRenderScope { Region, Branch, Scene }

public sealed record SceneRenderRegion(ResourceIdentity InstanceIdentity, string Label,
    GeometryBounds Bounds, GeometryBounds PreviewBounds, int OccurrenceCount)
{
    public int? VisibleOccurrenceCount { get; init; }
}

public sealed record SceneRegionDiscovery(IReadOnlyList<SceneRenderRegion> Regions,
    IReadOnlyList<RenderIssue> Issues);

public sealed record SceneRenderRequest(SceneLoadedSection Section, ResourceIdentity BranchInstance,
    GeometryBounds Region, SceneRenderScope Scope = SceneRenderScope.Region)
{
    public int MaximumPreviewDimension { get; init; } = 1024;
    public bool AllowLargeData { get; init; }
    /// <summary>Optional foreground approval for a resumable in-place large scene load.</summary>
    public Func<string, CancellationToken, Task<bool>>? ContinueLargeLoadAsync { get; init; }
    /// <summary>Optional current retained authored capture filter. Never changes geometry, cache identity, or source loading.</summary>
    public SceneAuthoredCaptureManifest? AuthoredCaptureManifest { get; init; }
}

/// <summary>A shared geometry/material result retained while scene or individual-model views use it.</summary>
public sealed class RenderAssetSnapshot : IDisposable
{
    private readonly object sync = new();
    private List<IDisposable>? resources;
    private int references = 1;
    private bool ownerDisposed;

    public RenderAssetSnapshot(SourceRevision revision, IReadOnlyDictionary<string, RenderMesh> meshes,
        IReadOnlyList<RenderOccurrence> occurrences, IReadOnlyDictionary<ResourceIdentity, RenderMaterial> materials,
        GeometryBounds region, IReadOnlyList<RenderIssue> issues, IReadOnlyList<RenderHierarchyNode> hierarchy,
        RenderCoverage coverage, IReadOnlyList<SourceExtent> sourceExtents, AssetMemoryBudget memoryBudget,
        IEnumerable<IDisposable>? resources = null)
    {
        Revision = revision;
        Meshes = meshes;
        Occurrences = occurrences;
        Materials = materials;
        var missingMaterial = meshes.Values.Any(mesh =>
            mesh.MaterialsByPrimitive?.Values.Any(identity => !materials.ContainsKey(identity)) == true);
        HasIncompleteMaterials = missingMaterial || materials.Values.Any(material => !material.PreparationComplete);
        CanReuseMaterials = !missingMaterial && (!HasIncompleteMaterials || materials.Values.All(material =>
            RenderMaterial.CanReuse(material.Asset, material.TexturesBySlot.Keys,
                material.Asset.SurfaceGraph?.TextureSlots ?? [], material.Asset.SurfaceGraph?.Diagnostics)));
        Region = region;
        Issues = issues;
        Hierarchy = hierarchy;
        Coverage = coverage;
        SourceExtents = sourceExtents;
        MemoryBudget = memoryBudget;
        this.resources = resources?.ToList() ?? [];
    }

    public SourceRevision Revision { get; }
    public IReadOnlyDictionary<string, RenderMesh> Meshes { get; }
    public IReadOnlyList<RenderOccurrence> Occurrences { get; }
    public SettledSceneCatalogEvidence? CatalogOccurrenceEvidence { get; internal init; }
    public IReadOnlyDictionary<ResourceIdentity, RenderMaterial> Materials { get; }
    public bool HasIncompleteMaterials { get; }
    public bool HasSkippedGeometry => Issues.Any(issue => issue.SkippedGeometryKey is not null);
    /// <summary>A viewport-only result not fully source-verified or exportable.</summary>
    public string? IncompletePreviewReason { get; init; }
    internal bool CanReuseMaterials { get; }
    public GeometryBounds Region { get; }
    public IReadOnlyList<RenderIssue> Issues { get; }
    public IReadOnlyList<RenderHierarchyNode> Hierarchy { get; }
    public RenderCoverage Coverage { get; }
    public IReadOnlyList<SourceExtent> SourceExtents { get; }
    public AssetMemoryBudget MemoryBudget { get; }
    internal NativeModelSession? MipSource { get; set; }
    internal bool AllowLargeMipSources { get; set; }
    public bool SupportsSceneMips => MipSource is not null;
    public SceneMipReader OpenSceneMips() => new(this,
        MipSource ?? throw new InvalidOperationException("No scene texture source is available."), AllowLargeMipSources);

    public IDisposable AcquireLease()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(resources is null, this);
            checked { references++; }
            return new SnapshotLease(this);
        }
    }

    internal void OwnPreparedResource(IDisposable resource)
    {
        lock (sync)
        {
            if (resources is null) { resource.Dispose(); throw new ObjectDisposedException(nameof(RenderAssetSnapshot)); }
            resources.Add(resource);
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (ownerDisposed) return;
            ownerDisposed = true;
        }
        Release();
    }

    private void Release()
    {
        List<IDisposable>? released = null;
        lock (sync)
        {
            if (--references == 0) { released = resources; resources = null; }
        }
        if (released is null) return;
        for (var index = released.Count - 1; index >= 0; index--) released[index].Dispose();
    }

    private sealed class SnapshotLease(RenderAssetSnapshot owner) : IDisposable
    {
        private RenderAssetSnapshot? current = owner;
        public void Dispose() => Interlocked.Exchange(ref current, null)?.Release();
    }
}

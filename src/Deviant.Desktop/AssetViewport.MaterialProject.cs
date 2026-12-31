using System.Collections.ObjectModel;
using System.IO;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Browser;
using Deviant.Formats.Textures;

namespace Deviant.Desktop;

public partial class AssetViewport
{
    private sealed record ProjectSlot(MaterialBinding Binding, RenderMaterial Original,
        RenderTexture Texture, MaterialTextureRole Role, MaterialSlotKey Key);

    internal MaterialTextureRole DescribeMaterialSlot(RenderAssetSnapshot model, MaterialSlotKey key) =>
        ReferenceEquals(snapshot, model) ? FindProjectSlot(model, key).Role :
            throw new InvalidDataException("The selected model changed.");

    internal async Task<MaterialSlotReceipt> PreviewDraftAsync(NativeTextureSession textures,
        MaterialSlotKey key, byte[] bytes, CancellationToken token) =>
        (await ShowMaterialAsync(textures, null, key, bytes, token)).Receipt!;

    /// <summary>Preview one exact project use on an already loaded standalone model.
    /// A null project restores the original material for that primitive.</summary>
    public async Task<MaterialTextureRole> PreviewMaterialAsync(NativeTextureSession textures,
        MaterialOverrideProject? project, MaterialSlotKey key, CancellationToken token = default) =>
        (await ShowMaterialAsync(textures, project, key, null, token)).Role;

    private async Task<(MaterialTextureRole Role, MaterialSlotReceipt? Receipt)> ShowMaterialAsync(
        NativeTextureSession textures, MaterialOverrideProject? project, MaterialSlotKey key,
        byte[]? draftBytes, CancellationToken token)
    {
        Dispatcher.VerifyAccess();
        ArgumentNullException.ThrowIfNull(key);
        ObjectDisposedException.ThrowIf(disposed, this);
        token.ThrowIfCancellationRequested();
        if (service == null || snapshot is not { } source || streamingSourceLease != null ||
            loadCancellation != null || !loadGate.Wait(0))
            throw new InvalidOperationException("Load a standalone model and wait for its preview to finish.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        long current = generation;
        loadCancellation = stop;
        try
        {
            var selected = FindProjectSlot(source, key);
            bool restore = project == null && draftBytes == null;
            using var scratch = restore ? null : source.MemoryBudget.Reserve(
                2L * MaterialOverrideManifest.MaximumReplacementBytes + (2L << 20), "project texture preview");
            var material = selected.Original;
            MaterialSlotReceipt? receipt = null;
            if (!restore)
                (material, receipt) = await Task.Run(() =>
                    PrepareProjectMaterialAsync(textures, source, project, selected, draftBytes, stop.Token), stop.Token);
            CheckMaterialGeneration(current, stop.Token);
            var lease = await service.AcquireMaterialAsync(source, material, selected.Binding.Primitive, stop.Token);
            bool transferred = false;
            try
            {
                CheckMaterialGeneration(current, stop.Token);
                var original = parts[selected.Binding.Index].MaterialLease!;
                if (!lease.SurfaceMapped || !lease.SamplesSlot(key.Slot) || lease.IsUnavailable ||
                    lease.TechniqueName != original.TechniqueName || lease.UvSet != original.UvSet ||
                    lease.NormalMapped != original.NormalMapped || lease.IsTransparent != original.IsTransparent)
                    throw new InvalidDataException("The viewport cannot use this slot with the original shader.");
                // Keep the current node and bindings intact until the replacement is fully admitted.
                transferred = true;
                await BindPartMaterialAsync(source, selected.Binding, lease, false, current, stop.Token);
                await FlushMaterialRetirementsAsync(CancellationToken.None);
                return (selected.Role, receipt);
            }
            finally { if (!transferred) lease.Dispose(); }
        }
        finally
        {
            if (ReferenceEquals(loadCancellation, stop)) loadCancellation = null;
            loadGate.Release();
        }
    }

    private ProjectSlot FindProjectSlot(RenderAssetSnapshot source, MaterialSlotKey key)
    {
        if (source.IncompletePreviewReason != null || source.Occurrences is not [var occurrence] ||
            occurrence.ModelPlacement is not { } placement || occurrence.PlacementOrigin != RenderPlacementOrigin.ModelLocal ||
            source.Meshes.Count != 1 || !source.Meshes.TryGetValue(occurrence.GeometryKey, out var mesh) ||
            mesh.Pose != null || mesh.CatalogIdentity == null || mesh.Identity != placement.MeshIdentity ||
            mesh.Identity.IndexContentId != source.Revision.IndexContentId ||
            mesh.CatalogIdentity.IndexContentId != source.Revision.IndexContentId ||
            mesh.Identity.MemberPath != key.MeshMember || mesh.Identity.Ordinal != key.Container ||
            mesh.GroupIndex != key.Group || placement.GroupIndex != key.Group ||
            (uint)key.Primitive >= mesh.Geometry.Primitives.Count)
            throw new InvalidDataException("Select a current model-local mesh group and primitive.");

        var primitive = mesh.Geometry.Primitives[key.Primitive];
        if (primitive.Key != $"{mesh.Key}/part/{key.Primitive}" ||
            mesh.MaterialsByPrimitive == null || !mesh.MaterialsByPrimitive.TryGetValue(primitive.Key, out var id) ||
            !source.Materials.TryGetValue(id, out var material) || material.Asset.Identity != id ||
            material.Asset.Revision != source.Revision || !material.PreparationComplete ||
            !material.TexturesBySlot.TryGetValue(key.Slot, out var texture) ||
            texture.CatalogIdentity != mesh.CatalogIdentity || texture.Surface.Identity != texture.NativeIdentity ||
            texture.Surface.Revision != source.Revision || texture.SourceIdentity == null ||
            id.Ordinal != key.Container || id.IndexContentId != source.Revision.IndexContentId ||
            texture.NativeIdentity.Ordinal != key.Container || texture.NativeIdentity.IndexContentId != source.Revision.IndexContentId ||
            texture.SourceIdentity.IndexContentId != source.Revision.IndexContentId || texture.SourceIdentity.MemberPath != null)
            throw new InvalidDataException("The original material or texture binding is incomplete.");
        if (texture.Surface.SourceIsHdr || texture.Surface.EncodedDds?.Info.IsCubeMap == true)
            throw new InvalidDataException("HDR and cube textures cannot use a 2D RGBA8 replacement.");
        var indices = Enumerable.Range(0, parts.Count).Where(i =>
            parts[i].GeometryKey == mesh.Key && parts[i].PrimitiveKey == primitive.Key).Take(2).ToArray();
        if (indices.Length != 1 || parts[indices[0]].MaterialLease is not { SurfaceMapped: true } active ||
            !active.SamplesSlot(key.Slot))
            throw new InvalidDataException("A unique rendered primitive sampling this slot is required.");
        var binding = new MaterialBinding(indices[0], mesh, primitive, material, -1) { WasResident = true };
        return new(binding, material, texture, ProjectRole(material, key.Slot), key);
    }

    private static MaterialTextureRole ProjectRole(RenderMaterial material, int slot)
    {
        if (material.Asset.SurfaceGraph is not { BaseColor: { } color, IsHighlightOverlay: false } graph ||
            color.Operation == MaterialExpressionOperation.SceneRefraction ||
            graph.RequiredInputs.Contains(MaterialInput.SceneViewDepth) || !graph.TextureSlots.Contains(slot) ||
            material.Asset.Bindings.Any(binding => binding.SlotOrdinal == slot) || Uses(graph.AlphaCutoff))
            throw new InvalidDataException("Scene-dependent, highlight, normal and cutoff bindings are not supported.");
        bool rgb = Uses(color), opacity = Uses(graph.Opacity);
        if (rgb && !opacity) return MaterialTextureRole.BaseColor;
        if (opacity && !rgb && material.Asset.NativeRenderParameters?.BlendSelector == 1)
            return MaterialTextureRole.Opacity;
        throw new InvalidDataException("Select a slot used exclusively by base color or blended opacity.");

        bool Uses(MaterialExpression? expression)
        {
            if (expression == null) return false;
            var samples = MaterialExpressionGraph.GetPostOrder(expression).Where(n => n.TextureSlot == slot).ToArray();
            if (samples.Any(n => n.Operation != MaterialExpressionOperation.TextureSample))
                throw new InvalidDataException("Only 2D shader texture samples are supported.");
            return samples.Length > 0;
        }
    }

    private static async Task<(RenderMaterial, MaterialSlotReceipt)> PrepareProjectMaterialAsync(NativeTextureSession textures,
        RenderAssetSnapshot source, MaterialOverrideProject? project, ProjectSlot selected,
        byte[]? draftBytes, CancellationToken token)
    {
        var key = selected.Key;
        var catalog = selected.Binding.Mesh.CatalogIdentity!;
        if (source.Revision != textures.Revision || source.MemoryBudget != textures.MemoryBudget)
            throw new InvalidDataException("The model no longer matches the current workspace.");
        byte[] bytes;
        if (project == null) bytes = draftBytes!;
        else
        {
            if (project.Journal.Active().Where(e => (e.Source.Key with { Slot=key.Slot }) == key).Take(2).ToArray()
                is not [{ Source: var saved }] || saved.Key != key || saved.Revision != source.Revision)
                throw new InvalidDataException("Expected one current project slot for this primitive.");
            bytes = project.Read(saved, token);
        }
        var document = new DdsTextureReader().Read(bytes);
        var info = document.Info;
        if (info is not { IsCubeMap: false, ArrayLayerCount: 1, MipCount: 1, Format: TextureStorageFormat.Rgba8,
                TrailingLength: 0, Width: <= 2048, Height: <= 2048 } ||
            info.IsSrgb != selected.Texture.Surface.IsSrgb || selected.Texture.Surface.SourceIsHdr)
            throw new InvalidDataException("Use one RGBA8 DDS image up to 2048 px matching the original color space.");
        var surface = new DdsTextureDecoder().ViewRgbaSubresource(document, document.DefaultSelection, token);
        using var container = await NativeContainerLease.OpenMetadataAsync(textures.Snapshot,
            new(source.Revision.IndexContentId, key.Container), source.MemoryBudget, token).ConfigureAwait(false);
        var receipt = await NativeMaterialSlotReader.CaptureAsync(textures, container, catalog, key, token).ConfigureAwait(false);
        if (receipt.MaterialMember != selected.Original.Asset.Identity.MemberPath ||
            receipt.TextureMember != selected.Texture.NativeIdentity.MemberPath ||
            receipt.TextureResource != selected.Texture.SourceIdentity!.Ordinal)
            throw new InvalidDataException("The original material binding changed.");
        project?.Journal.Validate(receipt, bytes);
        var texture = new RenderTexture(selected.Texture.NativeIdentity, surface,
            Convert.ToHexString(SHA256.HashData(surface.Rgba8.Span))) { Sampling = selected.Texture.Sampling };
        var map = new Dictionary<int, RenderTexture>(selected.Original.TexturesBySlot) { [key.Slot] = texture };
        return (selected.Original with { TexturesBySlot = new ReadOnlyDictionary<int, RenderTexture>(map) }, receipt);
    }
}

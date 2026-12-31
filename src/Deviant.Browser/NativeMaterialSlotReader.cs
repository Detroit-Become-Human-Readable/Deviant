using System.Globalization;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Models;
using Deviant.Formats.Textures;

namespace Deviant.Browser;

/// <summary>Opt-in proof for a single model-local SHADCUST slot. No shader role inference,
/// texture conversion, material mutation, or file writes.</summary>
public static class NativeMaterialSlotReader
{
    /// <summary>Re-read the original binding from the selected model. A receipt loaded from
    /// a project is never evidence that the current archive still contains that binding.</summary>
    public static async Task ValidateAsync(MaterialOverrideManifest project, NativeTextureSession textures,
        NativeContainerLease container, ResourceIdentity catalog, MaterialSlotKey key,
        ReadOnlyMemory<byte> replacement, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(project);
        var expected = project.Active().SingleOrDefault(edit => edit.Source.Key == key).Source;
        if (expected == null || expected.Revision != container.Revision || expected.Catalog != catalog.Ordinal)
            throw new InvalidDataException("No current material override at the selected slot.");
        project.Validate(expected, replacement.Span);
        var current = await CaptureAsync(textures, container, catalog, key, token).ConfigureAwait(false);
        project.Validate(current, replacement.Span);
        token.ThrowIfCancellationRequested();
    }

    public static Task<MaterialSlotReceipt> CaptureAsync(NativeTextureSession textures,
        NativeContainerLease container, ResourceIdentity catalog, MaterialSlotKey key,
        CancellationToken token = default) =>
        CaptureAsync(textures, container, catalog, key, static binding => Task.FromResult(binding.Receipt), token);

    // Borrowed only during projection. No payload or frame may escape the source reservations.
    internal sealed record Binding(MaterialSlotReceipt Receipt, NativeObjectFrame Mesh, NativeMeshPart Part,
        NativeObjectFrame Shader, TextureShaderSlot Slot, NativeObjectFrame Texture, NativeTextureSource Source);

    internal static async Task<T> CaptureAsync<T>(NativeTextureSession textures, NativeContainerLease container,
        ResourceIdentity catalog, MaterialSlotKey key, Func<Binding, Task<T>> project, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(key);
        var revision = container.Revision;
        if (textures.Revision != revision || textures.Snapshot != container.Snapshot ||
            textures.MemoryBudget != container.MemoryBudget || key.Container != container.Identity.Ordinal ||
            catalog.IndexContentId != revision.IndexContentId || catalog.MemberPath != null ||
            catalog.Ordinal < 0 || catalog.Ordinal >= container.Snapshot.Records.Count ||
            container.Snapshot.Records[(int)catalog.Ordinal].Type != 3)
            throw new InvalidDataException("Foreign material source, catalog or memory budget.");

        using var owner = container.AcquireLease();
        container.EnsureUnchanged();
        var budget = container.MemoryBudget;
        await using var session = ArchiveSourceSession.Acquire(container.Snapshot, (n, why) => budget.Reserve(n, why));
        var directory = container.Directory;
        using var scratch = budget.Reserve(NativeMeshDataReader.MaximumMetadataBytes +
            512L * directory.Objects.Count, "material slot provenance");
        var resolver = new NativeReferenceResolver(directory);
        var mesh = Frame(new ResourceIdentity(revision.IndexContentId, key.Container, key.MeshMember), 2130);
        if (!new NativeMeshDataReader().TryRead(mesh, out var data, out var error, token) || data == null)
            throw new InvalidDataException(error ?? "Unavailable native mesh.");
        if ((uint)key.Group >= data.Groups.Count || (uint)key.Primitive >= data.Groups[key.Group].Parts.Count)
            throw new InvalidDataException("Missing native mesh group or primitive.");

        // Part ordinal is the /part/{p} index used by NativeMeshGeometryDecoder.
        var part = data.Groups[key.Group].Parts[key.Primitive];
        var shader = Frame(Unique(part.Material), 2133);
        var adapter = new TextureContainerObjectFrame(shader.Identity, shader.DirectoryIndex,
            shader.NativeType, shader.NativeId, shader.DirectoryEntryExtent, shader.HeaderExtent,
            shader.PayloadExtent, shader.RawHeader, shader.RawPayload, shader.WrapperFlag,
            shader.WrapperCount, shader.WrapperKey, shader.ClassCount);
        var slots = new TextureUsageReader().ParseShaderSlots(adapter, revision, container.SourceExtents, token).Value;
        if (slots == null || (uint)key.Slot >= slots.Slots.Count)
            throw new InvalidDataException("Missing or unsupported stored shader slot.");
        var slot = slots.Slots[key.Slot];
        if (!slot.Reference.IsBound || slot.SlotOrdinal != key.Slot || slot.Reference.Type != 2137)
            throw new InvalidDataException("Unbound or non-texture shader reference.");
        var texture = Frame(Unique(new ResourceReference(IdentifierNamespace.Native,
            slot.Reference.Id.ToString(CultureInfo.InvariantCulture), shader.Identity, slot.Reference.Type)), 2137);

        // Resolve the complete stored texture, including all referenced mip payloads.
        var estimate = await textures.EstimateNativeSourceAsync(texture.Identity, catalog, container, token)
            .ConfigureAwait(false);
        using var held = budget.Reserve(estimate.RetainedSourceBytes, "original material texture");
        var read = await textures.ReadForNativeAsync(texture.Identity, catalog, container, token).ConfigureAwait(false);
        if (read.Source is not { PreviewDimension: null } source || source.NativeTextureIdentity != texture.Identity ||
            source.CatalogIdentity != catalog || source.Payloads.Count != estimate.RequiredPayloadCount ||
            source.RetainedSourceBytes != estimate.RetainedSourceBytes)
            throw new InvalidDataException(read.Reason ?? "Original texture proof is incomplete.");
        using (budget.Reserve(NativeTextureSession.MaximumResourceBytes, "material texture revalidation"))
            await textures.RevalidateAsync(source, token).ConfigureAwait(false);

        // Different primitive uses can share a shader, or even the same external texture resource.
        var digest = SourceIdentity.HashFields("deviant-material-slot-v1",
            [catalog.Key, mesh.Identity.Key, key.Group.ToString(CultureInfo.InvariantCulture),
             key.Primitive.ToString(CultureInfo.InvariantCulture), shader.Identity.Key,
             key.Slot.ToString(CultureInfo.InvariantCulture), texture.Identity.Key,
             Hash(directory.RawDirectory), Hash(mesh.RawPayload.Span), Hash(shader.RawPayload.Span),
             slot.Sha256, Hash(texture.RawPayload.Span), NativeTextureSession.SourceVersion(source)]);
        var receipt = new MaterialSlotReceipt(revision, key, catalog.Ordinal, shader.Identity.MemberPath!,
            texture.Identity.MemberPath!, source.SelectedIdentity.Ordinal, digest);
        receipt.Check();
        token.ThrowIfCancellationRequested();
        var result = await project(new(receipt, mesh, part, shader, slot, texture, source)).ConfigureAwait(false);
        container.EnsureUnchanged();
        token.ThrowIfCancellationRequested();
        return result;

        NativeObjectFrame Frame(ResourceIdentity identity, uint type)
        {
            var frames = directory.Objects.Where(f => f.Identity == identity && f.NativeType == type).Take(2).ToArray();
            if (frames.Length != 1 || directory.FindNative(type, frames[0].NativeId).Count != 1)
                throw new InvalidDataException("Missing or ambiguous native member.");
            return frames[0];
        }

        ResourceIdentity Unique(ResourceReference reference)
        {
            var resolution = resolver.Resolve(reference);
            if (resolution is not { Status: ReferenceStatus.Unique, Candidates.Count: 1 })
                throw new InvalidDataException("Missing or ambiguous material binding.");
            return resolution.Candidates[0];
        }

        static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}

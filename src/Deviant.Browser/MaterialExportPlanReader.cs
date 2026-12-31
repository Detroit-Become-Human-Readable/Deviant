using System.Collections.Immutable;
using System.Security.Cryptography;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Textures;

namespace Deviant.Browser;

/// <summary>Explicit, read-only inspection. Only the selected binding is revalidated.
/// Other active uses are journal observations, never an archive-wide dependency census.</summary>
public static class MaterialExportPlanReader
{
    public static async Task<MaterialExportPlan> InspectAsync(string projectDirectory,
        MaterialExportSelection selection, NativeTextureSession textures, NativeContainerLease container,
        ResourceIdentity catalog, MaterialSlotKey key, CancellationToken token = default, bool includeLocalUses = false)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(selection.Original);
        var snapshot = container.Snapshot;
        if (!snapshot.IndexStamp.Reliable || !snapshot.ReliableVolumeStamps ||
            selection.Original.Key != key || selection.Original.Revision != container.Revision ||
            selection.Original.Catalog != catalog.Ordinal)
            throw new InvalidDataException("Foreign or stale project selection.");
        selection.Original.Check();

        var budget = container.MemoryBudget;
        using var scratch = budget.Reserve(8L << 20, "material plan metadata and project inventory");
        return await NativeMaterialSlotReader.CaptureAsync(textures, container, catalog, key, ProjectAsync, token)
            .ConfigureAwait(false);

        async Task<MaterialExportPlan> ProjectAsync(NativeMaterialSlotReader.Binding binding)
        {
            if (binding.Receipt != selection.Original)
                throw new InvalidDataException("The original material binding changed.");
            var source = binding.Source;
            var plan = await textures.PlanExportAsync(binding.Texture.Identity, catalog, container, token)
                .ConfigureAwait(false);
            var evidence = textures.CaptureExportEvidence(plan, source, token);
            var catalogRow = snapshot.RequireRecord(catalog.Ordinal);
            var table = evidence.Plan.MetadataSources.Single(e => e.PayloadSha256 == source.CatalogSha256 &&
                e.Offset == catalogRow.Offset && e.RelativeSource == catalogRow.VolumeName);
            var directory = container.Directory;
            var metadata = source.Metadata;
            if (metadata.Identity.MemberPath == null || metadata.References.Any(r => r.CatalogReferenceIndices.Count != 1))
                throw new InvalidDataException("Expected one catalog row per FILETEXT reference.");

            // The standalone encoder is not an archive writer: certify that the typed record
            // still reconstructs the precise retained bytes and the consumed native member range.
            var fileText = Within(binding.Texture, metadata.ExactConsumedDecodedExtent);
            var roundTripDigest = Convert.ToHexStringLower(SHA256.HashData(
                TextureFileTextV24Writer.VerifyOriginal(metadata, source.MetadataBytes.Span, token)));
            if (roundTripDigest != source.MetadataSha256 || roundTripDigest != fileText.Sha256)
                throw new InvalidDataException("FILETEXT source and exact consumed member range disagree.");

            NativeMaterialLocalUseReport? localUses = null;
            string? localDiagnostic = null;
            if (includeLocalUses)
            {
                try
                {
                    localUses = await InspectLocalUsesAsync(container,catalog,table,key,
                        evidence.Payloads.Select(p => snapshot.RequireRecord(p.Identity.Ordinal)).ToArray(),token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (ArchiveException error) when (error.Code == "SourceChanged") { throw; }
                catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException or
                    NotSupportedException or OverflowException)
                {
                    localDiagnostic = "Local usage inspection unavailable: " + error.Message;
                }
            }
            var decoder = new NativeTextureDecoder();
            using var working = budget.Reserve(decoder.EstimateWorkingSetBytes(source), "material plan mip validation");
            var decoded = decoder.ReadDetailed(source, token);
            if (decoded.TotalMipCount != metadata.MipSizeCount ||
                !decoded.SupportedMips.Select(m => m.Identity).ToHashSet().SetEquals(evidence.Payloads.Select(p => p.Identity)))
                throw new InvalidDataException("Incomplete native texture coverage.");

            // Open the current head after native validation. Read rechecks the exact immutable revision and blob.
            var project = MaterialOverrideProject.Open(projectDirectory, token);
            if (MaterialExportSelection.FromProject(project, key) != selection)
                throw new InvalidDataException("The selected project revision changed.");
            using var held = budget.Reserve(MaterialOverrideManifest.MaximumReplacementBytes, "material replacement");
            var bytes = project.Read(binding.Receipt, token);
            var profile = InspectDds(decoded, bytes, budget, token);
            if (!profile.ColorSpaceMatches)
                throw new InvalidDataException("Replacement DDS color space differs from the original.");
            var others = project.Journal.Active().Select(e => e.Source).Where(s => s.Key != key).ToArray();
            token.ThrowIfCancellationRequested();
            return new(selection, Stored(catalog.Ordinal, table), Stored(key.Container, source.Container.Extent),
                directory.DataVersion, Range(directory.DirectoryExtent, directory.RawDirectory),
                Member(binding.Mesh), Within(binding.Mesh, binding.Part.Extent), Member(binding.Shader),
                Within(binding.Shader, binding.Slot.Extent), Within(binding.Shader, binding.Slot.Reference.Extent),
                Member(binding.Texture), metadata.Identity.MemberPath, fileText, roundTripDigest,
                metadata.References.Select(r => new MaterialTextureReference(r.Sequence, r.Resolution.Candidates.Single().Ordinal,
                    r.CatalogReferenceIndices.ToImmutableArray(), r.FollowingUInt32)).ToImmutableArray(),
                evidence.Payloads.Select(p => Stored(p.Identity.Ordinal, p.Extent)).ToImmutableArray(),
                decoded.SupportedMips.ToImmutableArray(), profile,
                new(metadata.FirstByte, metadata.PostSelectorBoolean || decoded.Conversion != null,
                    metadata.SizeGroupSelector, metadata.DescriptorCount, metadata.MipSizeCount,
                    metadata.Mip0Width, metadata.Mip0Height, NativeTextureDecoder.IsSrgb(source)),
                others.Count(s => (s.Key with { Slot = key.Slot }) == key),
                others.Count(s => s.TextureResource == binding.Receipt.TextureResource))
                { LocalUses = localUses, LocalUseDiagnostic = localDiagnostic };

            MaterialMemberSource Member(NativeObjectFrame frame) => new(frame.Identity.MemberPath!,
                Range(frame.DirectoryEntryExtent, directory.RawDirectory.AsSpan(
                    checked((int)frame.DirectoryEntryExtent.Offset), checked((int)frame.DirectoryEntryExtent.Length))),
                Range(frame.HeaderExtent, frame.RawHeader), Range(frame.PayloadExtent, frame.RawPayload.Span));
        }

        MaterialStoredSource Stored(long ordinal, SourceExtent extent)
        {
            var row = snapshot.RequireRecord(ordinal);
            if (row.Validity != ResourceValidity.Valid || extent.RelativeSource != row.VolumeName ||
                extent.Offset != row.Offset || extent.Length <= 0 || extent.Length > row.StoredSize ||
                row.Type is 2229 or 2230 && extent.Length != row.StoredSize ||
                !MaterialSlotReceipt.Digest(extent.PayloadSha256))
                throw new InvalidDataException("Invalid physical material source.");
            return new(row, extent);
        }
    }

    // Reuse the selected native directory; the only additional source read is the bounded
    // catalog header and table (20 + 9*n bytes). No additional container, texture or geometry reads.
    private static async Task<NativeMaterialLocalUseReport> InspectLocalUsesAsync(NativeContainerLease container,
        ResourceIdentity catalog, SourceExtent expected, MaterialSlotKey key, IReadOnlyList<ResourceRecord> payloads,
        CancellationToken token)
    {
        var budget = container.MemoryBudget;
        var snapshot = container.Snapshot;
        var directory = container.Directory;
        const int maxMetadata = 32 * 1024 * 1024;
        const int maxObservations = 10_000;
        long metadataBytes = (long)directory.RawDirectory.Length + directory.RawBody.Length;
        if (metadataBytes > maxMetadata || directory.Objects.Count > 16_384)
            throw new ArchiveException("LocalMaterialCensusLimit", "The native directory exceeds the local metadata inspection limit.");
        using var scratch = budget.Reserve(checked(metadataBytes * 3 + maxObservations * 2048L +
            4096L * directory.Objects.Count + 128 * 1024), "local material usage metadata");
        using var reader = new LocalizationReferenceReader();
        reader.TrackMemoryBudget(budget);
        var read = await reader.ReadForProviderAsync(snapshot,catalog,token).ConfigureAwait(false);
        using var rowMemory = read.Reservation;
        var table = read.Result;
        var catalogRow = snapshot.RequireRecord(catalog.Ordinal);
        if (table.Status != LocalizationReferenceReadStatus.Verified || table.Source != catalog ||
            table.Revision != container.Revision || table.ReferenceTableSha256 != expected.PayloadSha256 ||
            table.RelativeSource != expected.RelativeSource || expected.Offset != catalogRow.Offset ||
            expected.Length != 20L + 9L * table.Relationships.Count || expected.Length > catalogRow.StoredSize)
            throw new ArchiveException("SourceChanged", "The selected catalog table changed during material inspection.");
        var links = table.Relationships.Where(r => r.Reference.ResourceType == 29).ToArray();
        if (links.Length != 1 || links[0].NavigationTarget != container.Identity)
            throw new ArchiveException("SourceChanged", "The selected catalog no longer resolves to the same native container.");
        var membership = new TextureCatalogMembershipReader().Read(snapshot,catalog,container.Revision,table.Relationships);
        var context = new NativeMaterialCensusCatalog(membership,links[0]);
        var census = NativeMaterialBindingCensusReader.ReadDirectory(directory,container.SourceExtents,context,
            new(MaximumMetadataBytes: maxMetadata,MaximumObservations: maxObservations),token);
        var result = NativeMaterialLocalUseProjection.Project(census,context,key,payloads,token:token);
        // CaptureAsync owns this pinned source session through the projection. Fence the
        // distinct catalog package too; checking only the native container is not enough.
        using var pinned = ArchiveSourceSession.TryAcquire(snapshot)
            ?? throw new ArchiveException("SourceChanged", "The material source session was released during inspection.");
        pinned.Session.EnsureCurrent(catalogRow.Package);
        container.EnsureUnchanged();
        token.ThrowIfCancellationRequested();
        return result;
    }
    /// <summary>Only tests the 2D image profile. Shader role and scene context require the renderer.</summary>
    public static MaterialReplacementProfile InspectDds(NativeTextureDecodedDocument original,
        ReadOnlyMemory<byte> replacement, AssetMemoryBudget budget, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var info = original.Document.Info;
        if (info.IsCubeMap || info.IsHdr || info.ArrayLayerCount != 1)
            throw new NotSupportedException("Only a single 2D non-HDR original is supported.");
        if (original.OmittedMipIndices.Count != 0 || original.TotalMipCount != info.MipCount ||
            original.SupportedMips.Count != info.MipCount ||
            original.SupportedMips.Where((m, i) => m.MipIndex != i || m.Face != null ||
                m.MipExtent is not { Offset: >= 0, Length: > 0 } range || range.Container != m.Identity ||
                !MaterialSlotReceipt.Digest(m.OriginalSha256) || !MaterialSlotReceipt.Digest(m.DecodedSha256) ||
                m.Width != Math.Max(1, info.Width >> i) || m.Height != Math.Max(1, info.Height >> i)).Any())
            throw new InvalidDataException("Incomplete or ambiguous native mip chain.");
        if (replacement.Length is < 1 or > MaterialOverrideManifest.MaximumReplacementBytes)
            throw new InvalidDataException("Replacement exceeds the project limit.");
        using var scratch = budget.Reserve(replacement.Length + (1L << 20), "material DDS validation");
        var document = new DdsTextureReader().Read(replacement);
        if (document.Info is not { IsCubeMap: false, ArrayLayerCount: 1, MipCount: 1,
            Format: TextureStorageFormat.Rgba8, TrailingLength: 0, Width: <= 2048, Height: <= 2048 })
            throw new InvalidDataException("Expected one RGBA8 DDS image up to 2048 px.");
        _ = new DdsTextureDecoder().ViewRgbaSubresource(document, document.DefaultSelection, token);
        return new(Profile(info), Profile(document.Info), replacement.Length, info.IsSrgb == document.Info.IsSrgb);

        static MaterialImageProfile Profile(DdsTextureInfo value) =>
            new(value.Width, value.Height, value.MipCount, value.Format.ToString(), value.IsSrgb);
    }

    private static MaterialDecodedRange Within(NativeObjectFrame frame, DecodedExtent extent)
    {
        long start = checked(extent.Offset - frame.PayloadExtent.Offset);
        if (extent.Container != frame.PayloadExtent.Container ||
            !IndexLayout.InBounds(start, extent.Length, frame.RawPayload.Length))
            throw new InvalidDataException("Decoded range is outside its native member.");
        return Range(extent, frame.RawPayload.Span.Slice((int)start, (int)extent.Length));
    }

    private static MaterialDecodedRange Range(DecodedExtent extent, ReadOnlySpan<byte> bytes)
    {
        if (extent.Length != bytes.Length || bytes.IsEmpty)
            throw new InvalidDataException("Missing decoded range.");
        return new(extent, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }
}

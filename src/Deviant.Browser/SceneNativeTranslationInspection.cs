using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using Deviant.Archives;
using Deviant.Assets;
using Deviant.Core;
using Deviant.Formats.Scenes;

namespace Deviant.Browser;

/// <summary>Explicit, bounded source-native translation proof. No archive output or source mutation.</summary>
public static class SceneNativeTranslationInspection
{
    // Reserve the two decoded SEGS versions, compression/verification temporaries,
    // bounded directory/hierarchy metadata, and resource/owner copies before decoding.
    private const long ScratchBytes = 96L * 1024 * 1024;

    public static async Task<NodeTranslationValidationResult> InspectAsync(ArchiveSnapshot snapshot,
        ResourceIdentity node, SourceRevision revision, Vector3 localDelta, AssetMemoryBudget budget,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot); ArgumentNullException.ThrowIfNull(node);
        ArgumentNullException.ThrowIfNull(budget); token.ThrowIfCancellationRequested();
        if (revision != new SourceRevision(snapshot.IndexContentId, snapshot.PhysicalSourceStamp) ||
            node.IndexContentId != revision.IndexContentId || node.MemberPath is null ||
            snapshot.Version != IndexLayout.SupportedVersion || !snapshot.IndexStamp.Reliable)
            return Refuse("The selected source node or archive revision is not qualified.");
        if (!float.IsFinite(localDelta.X) || !float.IsFinite(localDelta.Y) || !float.IsFinite(localDelta.Z) ||
            MathF.Abs(localDelta.X) > 10000 || MathF.Abs(localDelta.Y) > 10000 || MathF.Abs(localDelta.Z) > 10000 || localDelta == Vector3.Zero)
            return Refuse("Enter a nonzero finite local translation within +/-10000 source units.");
        var row = snapshot.FindRecord(node.Ordinal);
        if (row is not { Type: 29, Flags: 1, Validity: ResourceValidity.Valid, StoredSize: >= 16 and <= NodeTranslationRecipeValidator.MaximumStoredBytes })
            return Refuse("The selected source container is outside the proven native NODE profile.");
        var revisions = new FileRevisionProvider();
        using var index = SourceIdentity.OpenPinned(snapshot.IndexPath);
        SourceIdentity.EnsureUnchanged(revisions, index, snapshot.IndexPath, snapshot.IndexStamp);
        var depPath = Path.ChangeExtension(snapshot.IndexPath, ".dep");
        var depStamp = revisions.Capture(depPath);
        if (!depStamp.Exists || !depStamp.Reliable || depStamp.Error is not null ||
            depStamp.Length < 28 || depStamp.Length > new SceneDependencyLimits().MaximumBytes)
            return Refuse("Complete, bounded dependency-table evidence is unavailable.");
        using var held = budget.Reserve(checked(depStamp.Length + ScratchBytes), "native translation proof");
        using var dep = SourceIdentity.OpenPinned(depPath);
        SourceIdentity.EnsureUnchanged(revisions, dep, depPath, depStamp);
        var dependencies = new byte[(int)depStamp.Length];
        await ArchiveReader.ReadExactlyAsync(dep, dependencies, 0, token).ConfigureAwait(false);
        var owners = await Task.Run(() => new SceneDependencyReader().FindExactOwners(dependencies,
            snapshot, [(29u, row.Id)], token), token).ConfigureAwait(false);
        if (owners.Matches is not [var ownerMatch] || ownerMatch.Count != 1 || ownerMatch.SingleOwnerOrdinal is not long ownerOrdinal ||
            snapshot.FindRecord(ownerOrdinal) is not { Type: 3, Validity: ResourceValidity.Valid, StoredSize: >= 20 } owner)
            return Refuse("The container does not have one exact stored CATALOG owner.");
        var resolver = new ArchiveResourceResolver(snapshot, revisions);
        var sourceIdentity = new ResourceIdentity(snapshot.IndexContentId, row.Ordinal);
        var ownerIdentity = new ResourceIdentity(snapshot.IndexContentId, owner.Ordinal);
        var ownerHeader = await resolver.ReadAsync(ownerIdentity, 0, 20, token).ConfigureAwait(false);
        var count = BinaryPrimitives.ReadUInt32LittleEndian(ownerHeader.AsSpan(16));
        if (!ownerHeader.AsSpan(0,8).SequenceEqual("COM_CONT"u8) || BinaryPrimitives.ReadUInt32LittleEndian(ownerHeader.AsSpan(8)) != 6 ||
            count > 4096 || 20 + count * 9L > owner.StoredSize)
            return Refuse("The exact CATALOG owner table is outside the supported COM_CONT profile.");
        var ownerBytes = await resolver.ReadAsync(ownerIdentity, 0, checked(20 + (int)count * 9), token).ConfigureAwait(false);
        if (!ownerBytes.AsSpan(0,20).SequenceEqual(ownerHeader)) throw new ArchiveException("SourceChanged", "The owner table changed during inspection.");
        var resource = await resolver.ReadAsync(sourceIdentity, 0, checked((int)row.StoredSize), token).ConfigureAwait(false);
        var result = await Task.Run(() => new NodeTranslationRecipeValidator().Create(snapshot, node, ownerOrdinal,
            resource, Extent(row, resource), ownerBytes, Extent(owner, ownerBytes), dependencies, localDelta, token), token).ConfigureAwait(false);
        SourceIdentity.EnsureUnchanged(revisions, dep, depPath, depStamp);
        SourceIdentity.EnsureUnchanged(revisions, index, snapshot.IndexPath, snapshot.IndexStamp);
        foreach (uint package in new[] { row.Package, owner.Package }.Distinct())
        {
            var volume = snapshot.Volumes.Single(v => v.Package == package);
            if (!volume.Stamp.Reliable || !SourceIdentity.SameStamp(volume.Stamp, revisions.Capture(volume.FilePath)))
                throw new ArchiveException("SourceChanged", "A selected archive volume changed during inspection.");
        }
        token.ThrowIfCancellationRequested();
        return result;
    }

    private static SourceExtent Extent(ResourceRecord row, byte[] bytes) =>
        new(row.VolumeName, row.Offset, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    private static NodeTranslationValidationResult Refuse(string message) => new(null, null, message);
}

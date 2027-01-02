using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Assets;
using Deviant.Formats.Textures;
using Store = Deviant.Browser.MaterialOverrideProject;

namespace Deviant.Browser;

/// <summary>The digest of the complete journal distinguishes different edits at the same revision.</summary>
public sealed record ProjectTextureCheckpoint(ProjectTextureVersion Texture, string OriginSha256, string JournalSha256);

/// <summary>
/// An editor-owned local folder for one isolated FILETEXT and ETF. Only the original is retained
/// in native form. Each edit adds a verified DDS blob and publishes its journal last. Undo appends
/// a clear, so a crash before publication leaves the preceding revision readable. Requires local
/// exclusive opens and atomic same-directory renames. No input archive paths are ever opened.
/// </summary>
public static class ProjectTextureStore
{
    private const string History = "edits";
    private const string Original = "original.etf";
    private const int HeaderLimit = 64 * 1024;
    private sealed record Header(int Version, string StoreIdentity, ProjectTextureVersion Initial,
        uint ContainerId, TextureFileTextV24Document Metadata);
    private enum Operation { Inspect, Read, Preview, OriginalPreview, ExportOverlay, Apply, Undo }

    public static ProjectTextureCheckpoint Create(string directory, Guid project,
        ReadOnlySpan<MaterialSlotReceipt> bindings, NativeTextureSource source, AssetMemoryBudget budget,
        long maximumBytes = Store.MaximumBytes, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (maximumBytes is < 1024 or > Store.MaximumBytes) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        string path = Store.Location(directory);
        string parent = Directory.GetParent(path)!.FullName;
        Store.CheckDirectory(parent);
        if (Path.Exists(path)) throw new IOException("Select a new texture project folder.");

        // Publish the directory only after verifying the bytes through a fresh read.
        var stage = Path.Combine(parent, $"texture-init-{Guid.NewGuid():N}");
        ProjectTextureVersion initial;
        using (var texture = ProjectTextureTransaction.CreatePrivateCopy(project, bindings, source, budget, token))
        {
            initial = texture.Current;
            using var staging = budget.Reserve(checked(initial.Stored.Length + (1L << 20)), "private texture staging");
            byte[] original = texture.Read(initial, token);
            // Reserve the immutable prefix up front. The journal enforces the
            // remaining budget under its writer lock, including abandoned blobs.
            long available = maximumBytes - original.Length - HeaderLimit;
            if (available < 1024) throw new IOException("Insufficient space for texture history.");
            Directory.CreateDirectory(stage);
            Store.CheckDirectory(stage);
            var history = Store.Create(Path.Combine(stage, History), available);
            var header = JsonSerializer.SerializeToUtf8Bytes(new Header(1, history.StoreIdentity, initial,
                source.Container.Id, source.Metadata));
            if (header.Length > HeaderLimit)
                throw new IOException("Private texture project exceeds its size limit.");
            Store.WriteNew(Path.Combine(stage, Original), original, token);
            Store.WriteNew(Path.Combine(stage, "origin-" + Hash(header) + ".json"), header, token);
        }
        var reopened = Open(stage, budget, token);
        if (reopened.Texture != initial) throw new InvalidDataException("Staged texture identity changed.");
        Store.CheckDirectory(stage);
        token.ThrowIfCancellationRequested();
        Directory.Move(stage, path);
        return reopened;
    }

    public static ProjectTextureCheckpoint Open(string directory, AssetMemoryBudget budget, CancellationToken token = default) =>
        Process(directory, null, budget, Operation.Inspect, [], token, out _);

    public static byte[] Read(string directory, ProjectTextureCheckpoint expected, AssetMemoryBudget budget,
        CancellationToken token = default)
    {
        Process(directory, expected, budget, Operation.Read, [], token, out var bytes);
        return bytes!;
    }

    public static ProjectTextureCheckpoint Apply(string directory, ProjectTextureCheckpoint expected,
        ReadOnlySpan<byte> replacementDds, AssetMemoryBudget budget, CancellationToken token = default) =>
        Process(directory, expected, budget, Operation.Apply, replacementDds, token, out _);

    /// <summary>Reopen the saved texture and optionally verify an unsaved edit. Never publishes a journal.</summary>
    public static byte[] PreviewBgra(string directory, ProjectTextureCheckpoint expected,
        AssetMemoryBudget budget, ReadOnlySpan<byte> replacementDds = default, CancellationToken token = default)
    {
        Process(directory, expected, budget, Operation.Preview, replacementDds, token, out var pixels);
        return pixels!;
    }

    /// <summary>Read the original under the same verified head as the saved replacement.</summary>
    public static byte[] PreviewOriginalBgra(string directory, ProjectTextureCheckpoint expected,
        AssetMemoryBudget budget, CancellationToken token = default)
    {
        Process(directory, expected, budget, Operation.OriginalPreview, [], token, out var pixels);
        return pixels!;
    }

    /// <summary>Export the exact reviewed saved or original private mip as straight-alpha PNG.
    /// The caller owns the output stream; this operation never changes project history.
    /// </summary>
    public static void ExportPng(string directory, ProjectTextureCheckpoint expected, Stream destination,
        AssetMemoryBudget budget, bool original = false, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(budget);
        if (!destination.CanWrite) throw new ArgumentException("The PNG destination is not writable.", nameof(destination));
        token.ThrowIfCancellationRequested();
        var mip = expected.Texture.Mip;
        long length = checked((long)mip.Width * mip.Height * 4);
        if (mip.Width <= 0 || mip.Height <= 0 || length > MaterialOverrideManifest.MaximumReplacementBytes)
            throw new InvalidDataException("Unexpected private texture bounds.");
        using var reservation = budget.Reserve(checked(length + (long)mip.Width * 4 + (256L << 10)),
            "private texture PNG export");
        byte[] pixels = original ? PreviewOriginalBgra(directory, expected, budget, token) :
            PreviewBgra(directory, expected, budget, token: token);
        if (pixels.LongLength != length) throw new InvalidDataException("Unexpected private texture export extent.");
        var pixelHash = Hash(pixels);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
        }
        var surface = TextureSurface.RestoreRgba8(mip.Width, mip.Height, pixels, false, expected.Texture.IsSrgb,
            0, TextureStorageFormat.Bgra8, "BGRA8", pixelHash, new TextureSubresourceSelection(), null, null);
        token.ThrowIfCancellationRequested();
        PngTextureWriter.Write(destination, surface, cancellationToken: token);
    }

    /// <summary>Export only the validated replacement DDS and detached source receipt.</summary>
    public static void ExportOverlay(string directory, ProjectTextureCheckpoint expected, Stream destination,
        AssetMemoryBudget budget, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(budget);
        if (!destination.CanWrite) throw new ArgumentException("The overlay destination is not writable.", nameof(destination));
        token.ThrowIfCancellationRequested();
        Process(directory, expected, budget, Operation.ExportOverlay, [], token, out var bytes);
        token.ThrowIfCancellationRequested();
        destination.Write(bytes!);
    }
    public static ProjectTextureCheckpoint Undo(string directory, ProjectTextureCheckpoint expected,
        AssetMemoryBudget budget, CancellationToken token = default) =>
        Process(directory, expected, budget, Operation.Undo, [], token, out _);

    private static ProjectTextureCheckpoint Process(string directory, ProjectTextureCheckpoint? expected,
        AssetMemoryBudget budget, Operation operation, ReadOnlySpan<byte> input, CancellationToken token, out byte[]? pixels)
    {
        pixels = null;
        ArgumentNullException.ThrowIfNull(budget);
        if (operation != Operation.Inspect) ArgumentNullException.ThrowIfNull(expected);
        token.ThrowIfCancellationRequested();
        bool replacing = operation == Operation.Apply || operation == Operation.Preview && !input.IsEmpty;
        if (replacing && input.Length is < 128 or > MaterialOverrideManifest.MaximumReplacementBytes)
            throw new InvalidDataException("Invalid DDS size.");
        var path = Store.Location(directory);
        Store.CheckDirectory(path);
        using var inventory = budget.Reserve(4L << 20, "private texture receipts");
        var entries = new DirectoryInfo(path).EnumerateFileSystemInfos().Take(4).ToArray();
        if (entries.Length != 3 || entries.Any(e => (e.Attributes & FileAttributes.ReparsePoint) != 0) ||
            !entries.Any(e => e is DirectoryInfo && e.Name == History) ||
            !entries.Any(e => e is FileInfo && e.Name == Original) ||
            entries.SingleOrDefault(e => e is FileInfo && e.Name != Original) is not FileInfo descriptor ||
            descriptor.Name.Length != 76 || !descriptor.Name.StartsWith("origin-", StringComparison.Ordinal) ||
            !descriptor.Name.EndsWith(".json", StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected private texture project inventory.");

        // Cooperating writers lock the same immutable descriptor for replay and publication.
        using var locked = Store.OpenFile(descriptor.FullName, HeaderLimit, FileShare.None);
        var raw = new byte[(int)locked.Length];
        locked.ReadExactly(raw);
        var originHash = Hash(raw);
        if (descriptor.Name != "origin-" + originHash + ".json") throw new InvalidDataException("Texture origin digest mismatch.");
        Header h;
        try { h = JsonSerializer.Deserialize<Header>(raw) ?? throw new InvalidDataException("Missing texture origin."); }
        catch (JsonException error) { throw new InvalidDataException("Malformed texture origin.", error); }
        if (h.Version != 1) throw new NotSupportedException("Unsupported texture project version.");
        if (h.Initial is not { Revision: 0, ReplacementSha256: null, Owner: { } owner, Stored: { } extent } initial ||
            initial.Copy == Guid.Empty || h.Metadata is null || !JsonSerializer.SerializeToUtf8Bytes(h).AsSpan().SequenceEqual(raw))
            throw new InvalidDataException("Invalid private texture origin.");
        owner.Check();
        var history = Store.OpenPrivateHistory(Path.Combine(path, History), owner, token);
        if (history.StoreIdentity != h.StoreIdentity)
            throw new InvalidDataException("Foreign, shared or unsupported texture history.");

        using var held = Store.OpenFile(Path.Combine(path, Original), TextureBufferPatternInspector.MaximumStoredBytes, FileShare.Read);
        if (extent.Length != held.Length || history.ByteLimit > Store.MaximumBytes - held.Length - HeaderLimit)
            throw new InvalidDataException("Unexpected texture project size.");
        long activeSize = history.Revision % 2 == 1 ? MaterialOverrideManifest.MaximumReplacementBytes : 0;
        using var buffers = budget.Reserve(checked(held.Length + activeSize + input.Length), "private texture replay");
        var original = new byte[(int)held.Length];
        held.ReadExactly(original);
        if (Hash(original) != extent.PayloadSha256) throw new InvalidDataException("Original ETF digest mismatch.");
        var metadata = TextureFileTextV24Writer.SerializeExact(h.Metadata, token);
        if (Hash(metadata) != initial.FileTextSha256 || h.Metadata.OriginalPhysicalExtents is not [var origin])
            throw new InvalidDataException("Original FILETEXT digest mismatch.");
        string index = owner.Revision.IndexContentId;
        var payload = new ResourceIdentity(index, owner.TextureResource);
        var source = new NativeTextureSource(payload, owner.Revision, new(index, owner.Catalog), initial.CatalogSha256,
            new(new(index, owner.Key.Container), 29, h.ContainerId, origin, metadata, initial.FileTextSha256),
            h.Metadata, metadata, initial.FileTextSha256,
            [new(payload, 2229, initial.PayloadId, extent, original, extent.PayloadSha256)])
            { NativeTextureIdentity = new(index, owner.Key.Container, owner.TextureMember) };
        using var copy = ProjectTextureTransaction.CreatePrivateCopy(initial.Project, [owner], source, budget, token);
        if ((copy.Current with { Copy = initial.Copy }) != initial)
            throw new InvalidDataException("Original texture provenance changed.");
        if (history.Revision % 2 == 1)
            copy.Apply(copy.Current, history.Journal, history.Read(owner, token), token);

        ProjectTextureCheckpoint Checkpoint(Store project) => new(
            copy.Current with { Copy = initial.Copy, Revision = project.Revision },
            originHash, Hash(project.Journal.ToUtf8()));
        var current = Checkpoint(history);
        if (expected != null && current != expected) throw new IOException("Stale texture revision. Reopen the project.");
        token.ThrowIfCancellationRequested();
        if (operation == Operation.Inspect) return current;
        if (operation == Operation.Read) { pixels = copy.Read(copy.Current, token); return current; }
        if (operation == Operation.ExportOverlay)
        {
            var edited = current.Texture;
            if (edited.ReplacementSha256 is not { } replacementHash)
                throw new InvalidOperationException("Save a replacement texture before exporting an overlay.");
            var active = history.Read(owner, token);
            var receipt = new TextureOverlayReceipt(1, owner, edited.Revision, initial.CatalogSha256,
                initial.FileTextSha256, initial.PayloadId, initial.Stored.PayloadSha256 ?? throw new InvalidDataException("Missing original ETF digest."),
                edited.Stored.PayloadSha256 ?? throw new InvalidDataException("Missing edited ETF digest."),
                initial.Mip.DecodedSha256, edited.Mip.DecodedSha256, edited.Mip.Width, edited.Mip.Height,
                edited.IsSrgb, replacementHash, active.Length);
            pixels = TextureOverlayPackage.Encode(receipt, active, budget, token);
            return current;
        }

        // Validate the edit in the private copy first. Commit checks the journal head
        // again under its own lock. Never publish on verification failure or cancellation.
        byte[] replacement = input.ToArray();
        if (replacing)
        {
            var next = history.Journal.Set(owner, replacement);
            copy.Apply(copy.Current, next, replacement, token);
        }
        else if (operation == Operation.Undo) copy.Undo(copy.Current, token);
        if (operation is Operation.Preview or Operation.OriginalPreview)
        {
            pixels = copy.PreviewBgra(copy.Current, token, operation == Operation.OriginalPreview);
            return current;
        }
        Store.CheckDirectory(path);
        token.ThrowIfCancellationRequested();
        var saved = operation == Operation.Apply ? history.Set(owner, replacement, token) : history.Clear(owner, token);
        return Checkpoint(saved);
    }

    private static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
}

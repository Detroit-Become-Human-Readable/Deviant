using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Manifest = Deviant.Browser.MaterialOverrideManifest;

namespace Deviant.Browser;

/// <summary>
/// An immutable project revision. Changes return a new revision. Each commit publishes the
/// asset first, then one numbered journal by same-directory rename. Existing files are never
/// replaced or removed. Use on a local filesystem with exclusive opens and atomic renames.
/// </summary>
public sealed class MaterialOverrideProject
{
    public const long MaximumBytes = 256L << 20;
    public const int MaximumFiles = 1024;
    private const string Marker = "deviant-materials.id";
    private const string Signature = "deviant-materials-v1";
    private readonly string path;
    private readonly string identity;
    internal string StoreIdentity => identity;
    private readonly string digest;
    public Manifest Journal { get; }
    public int Revision { get; }
    public bool IsReadOnly { get; }
    public int PendingFiles { get; }
    public long BytesUsed { get; }
    public long ByteLimit { get; }

    private MaterialOverrideProject(string path, Inventory files, int revision, string digest,
        Manifest journal, bool recovery)
    {
        this.path = path;
        identity = files.Identity;
        this.digest = digest;
        Revision = revision;
        Journal = journal;
        IsReadOnly = recovery || journal.IsReadOnly;
        PendingFiles = files.Pending;
        BytesUsed = files.Bytes;
        ByteLimit = files.Limit;
    }

    /// <summary>Requires an explicit, absent project directory under an existing parent.</summary>
    public static MaterialOverrideProject Create(string directory, long byteLimit = MaximumBytes)
    {
        if (byteLimit is < 1024 or > MaximumBytes) throw new ArgumentOutOfRangeException(nameof(byteLimit));
        string path = Location(directory);
        var parent = Directory.GetParent(path)!.FullName;
        CheckDirectory(parent);
        if (Path.Exists(path)) throw new IOException("Select a new project directory.");
        var staging = Path.Combine(parent, $"deviant-init-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        CheckDirectory(staging);
        var identity = FormattableString.Invariant($"{Signature}:{Guid.NewGuid():N}:{byteLimit}");
        var initial = Manifest.Empty.ToUtf8();
        WriteNew(Path.Combine(staging, Marker), Encoding.ASCII.GetBytes(identity), default);
        WriteNew(Path.Combine(staging, Name(0, Hash(initial))), initial, default);
        CheckDirectory(staging);
        Directory.Move(staging, path);
        return Open(path);
    }

    public static MaterialOverrideProject Open(string directory, CancellationToken token = default) =>
        Load(Location(directory), null, token);

    internal static MaterialOverrideProject OpenPrivateHistory(string directory, MaterialSlotReceipt slot, CancellationToken token) =>
        Load(Location(directory), null, token, slot);

    /// <summary>Read a specific preserved snapshot without rolling back or changing the project.</summary>
    public static MaterialOverrideProject Recover(string directory, int revision, CancellationToken token = default) =>
        Load(Location(directory), revision, token);

    private static MaterialOverrideProject Load(string path, int? recovery, CancellationToken token, MaterialSlotReceipt? slot = null)
    {
        token.ThrowIfCancellationRequested();
        using var owner = Lock(path);
        var files = Inspect(path, owner, token);
        int revision = recovery ?? files.Head;
        if (!files.Revisions.TryGetValue(revision, out string? digest))
            throw new InvalidDataException("Missing project revision.");
        var journal = Manifest.Parse(ReadChecked(Path.Combine(path, Name(revision, digest)), digest,
            Manifest.MaximumBytes, token));
        if (slot != null)
        {
            if (journal.IsReadOnly || revision != journal.ChangeCount)
                throw new InvalidDataException("Unexpected private texture history.");
            journal.CheckPrivateHistory(slot, (index, expected) =>
            {
                if (files.Revisions.GetValueOrDefault(index) != expected)
                    throw new InvalidDataException("Private texture revision chain mismatch.");
                if (index != revision) Verify(Path.Combine(path, Name(index, expected)), expected, Manifest.MaximumBytes, token);
            }, token);
        }
        if (!journal.IsReadOnly) VerifyHistory(path, journal, token);
        return new(path, files, revision, digest, journal, recovery.HasValue);
    }

    public MaterialOverrideProject Set(MaterialSlotReceipt current, ReadOnlySpan<byte> replacement,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var next = Journal.Set(current, replacement);
        return Commit(next, replacement, token);
    }

    public MaterialOverrideProject Clear(MaterialSlotReceipt current, CancellationToken token = default) =>
        Commit(Journal.Clear(current), [], token);

    public MaterialOverrideProject Undo(CancellationToken token = default) =>
        Commit(Journal.Undo(), [], token);

    /// <summary>Caller supplies a freshly captured receipt for the selected native use.</summary>
    public byte[] Read(MaterialSlotReceipt current, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var edit = Journal.Active().SingleOrDefault(e => e.Source.Key == current.Key);
        if (edit.Source != current) throw new InvalidDataException("Missing or stale material slot.");
        using var owner = Lock(path);
        CheckHead(Inspect(path, owner, token), requireLatest: false);
        var bytes = ReadChecked(Blob(path, edit.ReplacementSha256), edit.ReplacementSha256,
            Manifest.MaximumReplacementBytes, token);
        Journal.Validate(current, bytes);
        return bytes;
    }

    private MaterialOverrideProject Commit(Manifest next, ReadOnlySpan<byte> content, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsReadOnly) throw new NotSupportedException("This project revision is read-only.");
        using var owner = Lock(path);
        var files = Inspect(path, owner, token);
        CheckHead(files, requireLatest: true);
        VerifyHistory(path, Journal, token);
        if (ReferenceEquals(next, Journal)) return this;

        var bytes = next.ToUtf8();
        var hash = Hash(bytes);
        var added = next.HistoryHashes.Except(Journal.HistoryHashes).SingleOrDefault();
        bool writeAsset = added != null && !files.Assets.Contains(added);
        if (added != null && !writeAsset)
            Verify(Blob(path, added), added, Manifest.MaximumReplacementBytes, token);
        long cost = bytes.Length + (writeAsset ? content.Length : 0);
        if (cost > files.Limit - files.Bytes || files.Count + (writeAsset ? 2 : 1) > MaximumFiles)
            throw new IOException("Material project budget exceeded. No files were removed.");
        if (writeAsset) Publish(Blob(path, added!), content, added!, token);
        Publish(Path.Combine(path, Name(Revision + 1, hash)), bytes, hash, token);
        files.Bytes += cost;
        return new(path, files, Revision + 1, hash, next, false);
    }

    private void CheckHead(Inventory files, bool requireLatest)
    {
        if (identity != files.Identity || (requireLatest && files.Head != Revision) ||
            files.Revisions.GetValueOrDefault(Revision) != digest)
            throw new IOException("The project changed. Reopen it before continuing.");
        Verify(Path.Combine(path, Name(Revision, digest)), digest, Manifest.MaximumBytes, default);
    }

    private void Publish(string destination, ReadOnlySpan<byte> bytes, string hash, CancellationToken token)
    {
        string pending = Path.Combine(path, $"pending-{Guid.NewGuid():N}.tmp");
        CheckDirectory(path);
        WriteNew(pending, bytes, token);
        Verify(pending, hash, bytes.Length, token);
        CheckDirectory(path);
        token.ThrowIfCancellationRequested();
        File.Move(pending, destination, overwrite: false);
    }

    internal static void WriteNew(string file, ReadOnlySpan<byte> bytes, CancellationToken token)
    {
        using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(65536, bytes.Length);
            stream.Write(bytes[..length]);
            bytes = bytes[length..];
        }
        stream.Flush(flushToDisk: true);
    }

    private static void VerifyHistory(string path, Manifest journal, CancellationToken token)
    {
        foreach (var hash in journal.HistoryHashes)
            Verify(Blob(path, hash), hash, Manifest.MaximumReplacementBytes, token);
    }

    private static void Verify(string file, string hash, int limit, CancellationToken token)
    {
        using var stream = OpenFile(file, limit, FileShare.Read);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> buffer = stackalloc byte[8192];
        for (long left = stream.Length; left > 0;)
        {
            token.ThrowIfCancellationRequested();
            var part = buffer[..(int)Math.Min(buffer.Length, left)];
            stream.ReadExactly(part);
            digest.AppendData(part);
            left -= part.Length;
        }
        if (stream.ReadByte() != -1 || Convert.ToHexStringLower(digest.GetHashAndReset()) != hash)
            throw new InvalidDataException("Material project digest mismatch.");
    }

    private static byte[] ReadChecked(string file, string hash, int limit, CancellationToken token)
    {
        using var stream = OpenFile(file, limit, FileShare.Read);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        if (stream.ReadByte() != -1 || Hash(bytes) != hash) throw new InvalidDataException("Material project digest mismatch.");
        return bytes;
    }

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Name(int revision, string hash) => FormattableString.Invariant($"revision-{revision:D4}-{hash}.json");

    private static string Blob(string path, string hash) => MaterialSlotReceipt.Digest(hash)
        ? Path.Combine(path, hash + ".blob") : throw new InvalidDataException("Invalid project asset hash.");

    private sealed class Inventory(string identity, long limit)
    {
        public readonly string Identity = identity;
        public readonly long Limit = limit;
        public readonly Dictionary<int,string> Revisions = [];
        public readonly HashSet<string> Assets = new(StringComparer.Ordinal);
        public int Count, Pending;
        public long Bytes;
        public int Head => Revisions.Count - 1;
    }

    private static Inventory Inspect(string path, FileStream owner, CancellationToken token)
    {
        var raw = new byte[(int)owner.Length];
        owner.ReadExactly(raw);
        string identity = Encoding.ASCII.GetString(raw);
        if (identity.Split(':') is not [Signature, var id, var size] || !Guid.TryParseExact(id, "N", out _) ||
            !long.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out long limit) ||
            limit is < 1024 or > MaximumBytes)
            throw new InvalidDataException("Not an editor-owned material project.");
        var files = new Inventory(identity, limit);
        CheckDirectory(path);
        foreach (var file in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if (++files.Count > MaximumFiles || file is not FileInfo info ||
                (file.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > limit - files.Bytes)
                throw new InvalidDataException("Unexpected link, directory or project size.");
            files.Bytes += info.Length;
            string name = file.Name;
            if (name == Marker) continue;
            if (name.EndsWith(".blob", StringComparison.Ordinal) && MaterialSlotReceipt.Digest(name[..^5]) &&
                info.Length is > 0 and <= Manifest.MaximumReplacementBytes && files.Assets.Add(name[..^5])) continue;
            if (name.Length == 44 && name.StartsWith("pending-", StringComparison.Ordinal) &&
                name.EndsWith(".tmp", StringComparison.Ordinal) && Guid.TryParseExact(name[8..^4], "N", out _))
            { files.Pending++; continue; }
            if (name.Length == 83 && name.StartsWith("revision-", StringComparison.Ordinal) &&
                int.TryParse(name.AsSpan(9, 4), NumberStyles.None, CultureInfo.InvariantCulture, out int revision) &&
                name == Name(revision, name[14..^5]) && MaterialSlotReceipt.Digest(name[14..^5]) &&
                files.Revisions.TryAdd(revision, name[14..^5])) continue;
            throw new InvalidDataException("Unexpected file or duplicate revision in material project.");
        }
        if (files.Head < 0 || files.Revisions.Keys.Any(n => n > files.Head))
            throw new InvalidDataException("Missing material project history.");
        return files;
    }

    internal static string Location(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("Select an absolute project directory.");
        string path = Path.TrimEndingDirectorySeparator(directory.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar));
        if (path != Path.GetFullPath(path) || Directory.GetParent(path) == null ||
            OperatingSystem.IsWindows() && (path.StartsWith(@"\\", StringComparison.Ordinal) || path[2..].Contains(':')) ||
            path.Split(Path.DirectorySeparatorChar).Any(p => p.EndsWith('.') || p.EndsWith(' ')))
            throw new ArgumentException("Select a local project directory without aliases or traversal.");
        return path;
    }

    internal static void CheckDirectory(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (!dir.Exists || (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Project directories must exist and cannot be links.");
    }

    private static FileStream Lock(string path)
    {
        CheckDirectory(path);
        return OpenFile(Path.Combine(path, Marker), 128, FileShare.None);
    }

    internal static FileStream OpenFile(string file, int limit, FileShare sharing)
    {
        if ((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Expected an ordinary project file.");
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, sharing);
        if (stream.Length > 0 && stream.Length <= limit) return stream;
        stream.Dispose();
        throw new InvalidDataException("Project file size outside bounds.");
    }
}

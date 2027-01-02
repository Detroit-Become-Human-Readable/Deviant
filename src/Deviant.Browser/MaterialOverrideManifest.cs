using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Assets;
using Deviant.Formats.Containers;
using Deviant.Formats.Models;
using Deviant.Formats.Textures;

namespace Deviant.Browser;

/// <summary>One model-local primitive use of a texture slot. Shared shaders can have many uses.</summary>
public sealed record MaterialSlotKey(long Container, string MeshMember, int Group, int Primitive, int Slot);

/// <summary>Original native binding. The evidence digest covers all texture payloads, not preview pixels.</summary>
public sealed record MaterialSlotReceipt(SourceRevision Revision, MaterialSlotKey Key, long Catalog,
    string MaterialMember, string TextureMember, long TextureResource, string EvidenceSha256)
{
    internal void Check()
    {
        if (Revision is null || !Digest(Revision.IndexContentId) || !Digest(Revision.PhysicalSourceStamp) ||
            Key is null || Key.Container < 0 || Catalog < 0 || TextureResource < 0 ||
            Key.Container == Catalog || TextureResource == Key.Container || TextureResource == Catalog ||
            Key.Group is < 0 or >= NativeMeshDataReader.MaximumGroups ||
            Key.Primitive is < 0 or >= NativeMeshDataReader.MaximumParts ||
            Key.Slot is < 0 or >= TextureUsageReader.MaximumTextureSlots ||
            !Member(Key.MeshMember, "2130") || !Member(MaterialMember, "2133") ||
            !Member(TextureMember, "2137") || !Digest(EvidenceSha256))
            throw new InvalidDataException("Invalid native material slot receipt.");
    }

    internal static bool Digest(string? text) => text is { Length: 64 } &&
        text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool Member(string? path, string type)
    {
        if (path is not { Length: > 0 and <= 64 } ||
            path.Split('/') is not ["dc-object", var ordinal, var storedType, var id] || storedType != type)
            return false;
        return Canonical(ordinal, out var index) && index < NativeObjectDirectoryReader.MaximumObjects &&
            Canonical(id, out _);

        static bool Canonical(string text, out uint value) =>
            uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
            value.ToString(CultureInfo.InvariantCulture) == text;
    }
}

/// <summary>
/// Immutable project journal. A null after-hash restores the original slot. Replacement content
/// belongs in a separate project store. This class neither opens paths nor applies edits to assets.
/// </summary>
public sealed class MaterialOverrideManifest
{
    public const int MaximumBytes = 512 * 1024;
    public const int MaximumChanges = 256;
    public const int MaximumReplacementBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, RespectRequiredConstructorParameters = true
    };
    private sealed record Change(MaterialSlotReceipt Source, string? BeforeSha256, string? AfterSha256);
    private readonly byte[] document;
    private readonly Dictionary<MaterialSlotKey, Change> latest = [];
    private readonly HashSet<string> replacements = new(StringComparer.Ordinal);

    // Cleared and superseded assets are still reachable through undo.
    internal IEnumerable<string> HistoryHashes => replacements;

    // Only the private texture store has this closed schema. Check the exact
    // canonical journal at each publish boundary, including the empty origin.
    internal void CheckPrivateHistory(MaterialSlotReceipt owner, Action<int,string> verify, CancellationToken token)
    {
        RequireSupported();
        using var json = JsonDocument.Parse(document);
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("version", 1);
        writer.WriteStartArray("changes");
        int revision = 0;
        CheckPrefix();
        foreach (var element in json.RootElement.GetProperty("changes").EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var change = element.Deserialize<Change>(Json);
            if (change == null || change.Source != owner || (change.AfterSha256 != null) != (revision % 2 == 0))
                throw new InvalidDataException("Unexpected owner or edit order in private texture history.");
            JsonSerializer.Serialize(writer, change, Json);
            revision++;
            CheckPrefix();
        }

        void CheckPrefix()
        {
            writer.Flush();
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            digest.AppendData(buffer.WrittenSpan);
            digest.AppendData("]}"u8);
            verify(revision, Convert.ToHexStringLower(digest.GetHashAndReset()));
        }
    }

    public static MaterialOverrideManifest Empty { get; } = Parse("{\"version\":1,\"changes\":[]}"u8);
    public int ChangeCount { get; }
    public bool IsReadOnly { get; }
    public byte[] ToUtf8() => document.ToArray();

    public static MaterialOverrideManifest Parse(ReadOnlySpan<byte> utf8)
    {
        if (utf8.Length is 0 or > MaximumBytes) throw new InvalidDataException("Material manifest size limit.");
        try { return new(utf8.ToArray()); }
        catch (JsonException error) { throw new InvalidDataException("Invalid material manifest JSON.", error); }
    }

    private MaterialOverrideManifest(byte[] utf8)
    {
        document = utf8;
        using var json = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 16 });
        var root = json.RootElement;
        CheckNames(root);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int number) || number < 1)
            throw new InvalidDataException("Missing or invalid material manifest version.");
        if (number != 1) { IsReadOnly = true; return; }
        if (!root.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array ||
            changes.GetArrayLength() > MaximumChanges)
            throw new InvalidDataException("Invalid material change list.");
        ChangeCount = changes.GetArrayLength();
        SourceRevision? revision = null;
        foreach (var element in changes.EnumerateArray())
        {
            if (element.Deserialize<Change>(Json) is not { Source: { } source } change)
                throw new InvalidDataException("Missing original slot.");
            source.Check();
            revision ??= source.Revision;
            latest.TryGetValue(source.Key, out var previous);
            if (source.Revision != revision || previous != null && previous.Source != source ||
                previous?.AfterSha256 != change.BeforeSha256 || change.AfterSha256 == change.BeforeSha256 ||
                change.AfterSha256 != null && !MaterialSlotReceipt.Digest(change.AfterSha256))
                throw new InvalidDataException("Stale, conflicting or out-of-order material change.");
            latest[source.Key] = change;
            if (change.AfterSha256 != null) replacements.Add(change.AfterSha256);
        }
    }

    private static void CheckNames(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Array)
            foreach (var child in node.EnumerateArray()) CheckNames(child);
        if (node.ValueKind != JsonValueKind.Object) return;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in node.EnumerateObject())
        {
            if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate manifest field.");
            CheckNames(property.Value);
        }
    }

    public IEnumerable<(MaterialSlotReceipt Source, string ReplacementSha256)> Active()
    {
        RequireSupported();
        return latest.Values.Where(c => c.AfterSha256 != null).Select(c => (c.Source, c.AfterSha256!));
    }

    /// <summary>Compare with a freshly captured native receipt and the project blob before use.</summary>
    public void Validate(MaterialSlotReceipt current, ReadOnlySpan<byte> replacement)
    {
        if (Lookup(current) is not { } expected || expected != Hash(replacement))
            throw new InvalidDataException("Missing override or replacement content mismatch.");
    }

    public MaterialOverrideManifest Set(MaterialSlotReceipt current, ReadOnlySpan<byte> replacement) =>
        Rewrite(new(current, Lookup(current), Hash(replacement)));

    public MaterialOverrideManifest Clear(MaterialSlotReceipt current) =>
        Rewrite(new(current, Lookup(current), null));

    public MaterialOverrideManifest Undo()
    {
        RequireSupported();
        return ChangeCount == 0 ? this : Rewrite(null);
    }

    private string? Lookup(MaterialSlotReceipt current)
    {
        RequireSupported();
        ArgumentNullException.ThrowIfNull(current);
        current.Check();
        if (!latest.TryGetValue(current.Key, out var edit)) return null;
        if (current != edit.Source) throw new InvalidDataException("Original material binding changed.");
        return edit.AfterSha256;
    }

    private static string Hash(ReadOnlySpan<byte> content)
    {
        if (content.Length is 0 or > MaximumReplacementBytes)
            throw new InvalidDataException("Invalid project replacement size.");
        return Convert.ToHexStringLower(SHA256.HashData(content));
    }

    private void RequireSupported()
    {
        if (IsReadOnly) throw new NotSupportedException("This manifest version is preserved read-only.");
    }

    // Copy old JSON values including additive fields unknown to this reader. Changing a slot
    // appends a new record, so undo after reload also retains the prior record's extensions.
    private MaterialOverrideManifest Rewrite(Change? append)
    {
        if (append != null && append.BeforeSha256 == append.AfterSha256) return this;
        if (append != null && ChangeCount == MaximumChanges)
            throw new InvalidOperationException("Material history limit reached.");
        using var json = JsonDocument.Parse(document);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (!property.NameEquals("changes")) { property.WriteTo(writer); continue; }
                writer.WriteStartArray("changes");
                int retain = append == null ? ChangeCount - 1 : ChangeCount;
                foreach (var change in property.Value.EnumerateArray().Take(retain)) change.WriteTo(writer);
                if (append != null) JsonSerializer.Serialize(writer, append, Json);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return Parse(buffer.WrittenSpan);
    }
}

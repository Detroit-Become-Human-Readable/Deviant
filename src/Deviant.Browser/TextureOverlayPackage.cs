using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Deviant.Assets;
using Deviant.Formats.Textures;

namespace Deviant.Browser;

/// <summary>Exact source and edit evidence, without filesystem locations or retail payloads.
/// This is not a claim that the retail slot is exclusive or writable.</summary>
public sealed record TextureOverlayReceipt(int Version, MaterialSlotReceipt Owner, int Revision,
    string CatalogSha256, string FileTextSha256, uint PayloadId,
    string OriginalEtfSha256, string EditedEtfSha256, string OriginalMipSha256, string EditedMipSha256,
    int Width, int Height, bool IsSrgb, string ReplacementSha256, int ReplacementLength);

/// <summary>Portable detached edit. The format contains only a bounded manifest and one authored DDS.
/// A future consumer must independently revalidate the source receipt against the installed game.</summary>
public sealed class TextureOverlayPackage
{
    private const int HeaderLength = 44;
    private const int ManifestLimit = 64 * 1024;
    private const int PayloadLimit = MaterialOverrideManifest.MaximumReplacementBytes;
    private static readonly JsonSerializerOptions Json = new()
    { RespectRequiredConstructorParameters = true, MaxDepth = 16 };
    public TextureOverlayReceipt Receipt { get; }
    public ReadOnlyMemory<byte> ReplacementDds { get; }
    // Keep additive metadata bytes available for future lossless handling.
    public ReadOnlyMemory<byte> Manifest { get; }

    private TextureOverlayPackage(TextureOverlayReceipt receipt, byte[] manifest, byte[] replacement)
    { Receipt = receipt; Manifest = manifest; ReplacementDds = replacement; }

    internal static byte[] Encode(TextureOverlayReceipt receipt, byte[] replacement, AssetMemoryBudget budget,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var scratch = budget.Reserve(checked(6L * replacement.Length + (1L << 20)), "detached texture overlay");
        Validate(receipt, replacement, token);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(receipt, Json);
        if (manifest.Length > ManifestLimit) throw new InvalidDataException("Texture overlay manifest limit.");
        var output = new byte[checked(HeaderLength + manifest.Length + replacement.Length)];
        "DTXOVL01"u8.CopyTo(output);
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(8), manifest.Length);
        SHA256.HashData(manifest).CopyTo(output, 12);
        manifest.CopyTo(output, HeaderLength);
        replacement.CopyTo(output, HeaderLength + manifest.Length);
        token.ThrowIfCancellationRequested();
        return output;
    }

    public static TextureOverlayPackage Read(Stream source, AssetMemoryBudget budget, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);
        token.ThrowIfCancellationRequested();
        if (!source.CanRead || !source.CanSeek) throw new ArgumentException("A seekable texture overlay is required.", nameof(source));
        long size = source.Length - source.Position;
        if (size < HeaderLength + 128 || size > HeaderLength + ManifestLimit + PayloadLimit)
            throw new InvalidDataException("Texture overlay size limit.");
        Span<byte> header = stackalloc byte[HeaderLength];
        source.ReadExactly(header);
        int manifestLength = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        long payloadLength = size - HeaderLength - manifestLength;
        if (!header[..8].SequenceEqual("DTXOVL01"u8) || manifestLength is < 1 or > ManifestLimit ||
            payloadLength is < 128 or > PayloadLimit)
            throw new InvalidDataException("Invalid texture overlay header.");
        using var scratch = budget.Reserve(checked(6 * payloadLength + (1L << 20)), "detached texture overlay verification");
        var manifest = new byte[manifestLength];
        source.ReadExactly(manifest);
        if (!SHA256.HashData(manifest).AsSpan().SequenceEqual(header[12..]))
            throw new InvalidDataException("Texture overlay manifest digest mismatch.");
        TextureOverlayReceipt receipt;
        try
        {
            using var doc = JsonDocument.Parse(manifest, new JsonDocumentOptions { MaxDepth = 16 });
            CheckNames(doc.RootElement);
            receipt = doc.RootElement.Deserialize<TextureOverlayReceipt>(Json) ??
                throw new InvalidDataException("Missing texture overlay receipt.");
        }
        catch (JsonException error) { throw new InvalidDataException("Malformed texture overlay manifest.", error); }
        var bytes = new byte[checked((int)payloadLength)];
        source.ReadExactly(bytes);
        Validate(receipt, bytes, token);
        return new(receipt, manifest, bytes);
    }

    private static void CheckNames(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var member in node.EnumerateObject())
            {
                if (!names.Add(member.Name)) throw new InvalidDataException("Duplicate overlay manifest property.");
                CheckNames(member.Value);
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var item in node.EnumerateArray()) CheckNames(item);
    }

    private static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));
    private static void Validate(TextureOverlayReceipt receipt, byte[] replacement, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (receipt.Version != 1 || receipt.Owner is null || receipt.Revision <= 0 || receipt.Revision % 2 != 1 ||
            receipt.Width is < 1 or > 2048 || receipt.Height is < 1 or > 2048 ||
            receipt.ReplacementLength != replacement.Length || replacement.Length is < 128 or > PayloadLimit ||
            !new[] { receipt.CatalogSha256, receipt.FileTextSha256, receipt.OriginalEtfSha256,
                receipt.EditedEtfSha256, receipt.OriginalMipSha256, receipt.EditedMipSha256,
                receipt.ReplacementSha256 }.All(MaterialSlotReceipt.Digest) ||
            receipt.OriginalMipSha256 == receipt.EditedMipSha256 ||
            receipt.OriginalEtfSha256 == receipt.EditedEtfSha256 || Hash(replacement) != receipt.ReplacementSha256)
            throw new InvalidDataException("Invalid texture overlay receipt or replacement digest.");
        receipt.Owner.Check();
        var texture = new DdsTextureReader().Read(replacement);
        var info = texture.Info;
        if (info.Format != TextureStorageFormat.Rgba8 || info.MipCount != 1 || info.ArrayLayerCount != 1 ||
            info.IsCubeMap || info.IsHdr || info.TrailingLength != 0 || info.Width != receipt.Width ||
            info.Height != receipt.Height || info.IsSrgb != receipt.IsSrgb || texture.Subresources.Count != 1)
            throw new InvalidDataException("Unexpected texture overlay DDS layout.");
        var rgba = new DdsTextureDecoder().ViewRgbaSubresource(texture, texture.DefaultSelection, token).Rgba8.Span;
        if (rgba.Length != checked(receipt.Width * receipt.Height * 4))
            throw new InvalidDataException("Unexpected replacement mip size.");
        var bgra = rgba.ToArray();
        for (int i = 0; i < bgra.Length; i += 4)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
        }
        if (Hash(bgra) != receipt.EditedMipSha256) throw new InvalidDataException("Replacement pixel digest mismatch.");
        token.ThrowIfCancellationRequested();
    }
}

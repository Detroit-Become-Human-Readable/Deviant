using System.Buffers.Binary;
using System.IO.Compression;

namespace Deviant.Formats.Textures;

/// <summary>One bounded, non-interlaced 8-bit PNG to a single DX10 RGBA8 DDS.
/// Keep straight alpha and RGB even at alpha zero. Never color-convert material data.</summary>
public static class ProjectPngTexture
{
    private const int Header = 148, Limit = 16 << 20;
    private static ReadOnlySpan<byte> Signature => [137,80,78,71,13,10,26,10];

    public static byte[] ToDds(ReadOnlySpan<byte> png, bool slotIsSrgb, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (png.Length > Limit || !png.StartsWith(Signature))
            throw new InvalidDataException("Select an 8-bit PNG or RGBA8 DDS up to 16 MiB.");

        int width = 0, height = 0, channels = 0, chunks = 0, count = 0;
        byte color = 0;
        bool dataStarted = false, dataEnded = false, srgb = false, chroma = false;
        uint? gamma = null;
        ReadOnlySpan<byte> palette = default, transparency = default;
        var encoded = new byte[png.Length];
        var rest = png[Signature.Length..];
        while (rest.Length >= 12)
        {
            token.ThrowIfCancellationRequested();
            uint length = Big(rest);
            if (++chunks > 4096 || length > rest.Length - 12) throw Invalid();
            var type = rest.Slice(4, 4);
            var data = rest.Slice(8, (int)length);
            if (PngTextureWriter.Crc32(type, data) != Big(rest[(8 + data.Length)..])) throw Invalid();
            rest = rest[(12 + data.Length)..];
            foreach (byte letter in type)
                if ((letter | 32) is < 'a' or > 'z') throw Invalid();
            if ((type[2] & 32) != 0) throw Invalid();

            if (chunks == 1)
            {
                if (!type.SequenceEqual("IHDR"u8) || length != 13) throw Invalid();
                if (Big(data) is 0 or > 2048 || Big(data[4..]) is 0 or > 2048)
                    throw new InvalidDataException("PNG dimensions must be 1–2048 pixels per edge.");
                width = (int)Big(data); height = (int)Big(data[4..]);
                if (Header + width * height * 4 > Limit)
                    throw new InvalidDataException("The converted DDS exceeds 16 MiB. Reduce the PNG dimensions.");
                color = data[9];
                if (data[8] != 8 || color is not (0 or 2 or 3 or 4 or 6) || data[10] != 0 || data[11] != 0 || data[12] != 0)
                    throw new InvalidDataException("Use a non-interlaced 8-bit PNG.");
                channels = color switch { 0 or 3 => 1, 2 => 3, 4 => 2, _ => 4 };
                continue;
            }
            if (type.SequenceEqual("IDAT"u8))
            {
                if (dataEnded || color == 3 && palette.IsEmpty) throw Invalid();
                dataStarted = true;
                data.CopyTo(encoded.AsSpan(count));
                count += data.Length;
                continue;
            }
            dataEnded |= dataStarted;
            if (type.SequenceEqual("IEND"u8))
            {
                if (length != 0 || count < 6 || !rest.IsEmpty) throw Invalid();
                if (srgb && !slotIsSrgb || gamma.HasValue && gamma != (slotIsSrgb ? 45455u : 100000u))
                    throw new InvalidDataException($"PNG color profile conflicts with the {(slotIsSrgb ? "sRGB" : "linear")} slot.");
                return Decode(encoded, count, width, height, channels, color, palette, transparency, slotIsSrgb, token);
            }
            if (type.SequenceEqual("PLTE"u8))
            {
                if (dataStarted || !palette.IsEmpty || !transparency.IsEmpty || color is 0 or 4 ||
                    length is 0 or > 768 || length % 3 != 0) throw Invalid();
                palette = data;
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                if (dataStarted || !transparency.IsEmpty || length == 0 || color is 4 or 6) throw Invalid();
                if (color == 3) { if (length > palette.Length / 3) throw Invalid(); }
                else
                {
                    if (length != channels * 2) throw Invalid();
                    for (int i = 0; i < length; i += 2) if (data[i] != 0) throw Invalid();
                }
                transparency = data;
            }
            else if (type.SequenceEqual("sRGB"u8))
            {
                if (dataStarted || !palette.IsEmpty || srgb || length != 1 || data[0] > 3) throw Invalid();
                srgb = true;
            }
            else if (type.SequenceEqual("gAMA"u8))
            {
                if (dataStarted || !palette.IsEmpty || gamma.HasValue || length != 4) throw Invalid();
                gamma = Big(data);
            }
            else if (type.SequenceEqual("cHRM"u8))
            {
                if (dataStarted || !palette.IsEmpty || chroma || length != 32) throw Invalid();
                ReadOnlySpan<uint> standard = [31270,32900,64000,33000,30000,60000,15000,6000];
                for (int i = 0; i < standard.Length; i++)
                    if (Big(data[(i * 4)..]) != standard[i]) throw new InvalidDataException("Unsupported PNG primaries.");
                chroma = true;
            }
            else if ((type[0] & 32) == 0 || type.SequenceEqual("iCCP"u8) || type.SequenceEqual("cICP"u8) ||
                type.SequenceEqual("mDCv"u8) || type.SequenceEqual("cLLi"u8) || type.SequenceEqual("acTL"u8) ||
                type.SequenceEqual("fcTL"u8) || type.SequenceEqual("fdAT"u8))
                throw new InvalidDataException("Unsupported PNG profile, animation or critical chunk.");
            // Other ancillary data, including compressed text, never enters a decoder.
        }
        throw Invalid();
    }

    private static byte[] Decode(byte[] encoded, int count, int width, int height, int channels, byte color,
        ReadOnlySpan<byte> palette, ReadOnlySpan<byte> transparency, bool srgb, CancellationToken token)
    {
        var dds = new byte[Header + width * height * 4];
        void Word(int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(dds.AsSpan(offset), value);
        "DDS "u8.CopyTo(dds);
        Word(4,124); Word(8,0x100f); Word(12,(uint)height); Word(16,(uint)width); Word(20,(uint)width * 4);
        Word(76,32); Word(80,4); "DX10"u8.CopyTo(dds.AsSpan(84)); Word(108,0x1000);
        Word(128,srgb ? 29u : 28u); Word(132,3); Word(140,1);

        using var compressed = new SingleStreamInput(encoded, count);
        using var input = new ZLibStream(compressed, CompressionMode.Decompress);
        var current = new byte[width * channels + 1];
        var prior = new byte[current.Length];
        int output = Header;
        uint a = 1, b = 0;
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            try { input.ReadExactly(current); }
            catch (EndOfStreamException) { throw Invalid(); }
            foreach (byte value in current) { a = (a + value) % 65521; b = (b + a) % 65521; }
            for (int i = 1; i < current.Length; i++)
            {
                int left = i > channels ? current[i - channels] : 0;
                int top = prior[i], corner = i > channels ? prior[i - channels] : 0;
                int prediction = current[0] switch
                {
                    0 => 0, 1 => left, 2 => top, 3 => (left + top) >> 1,
                    4 => Paeth(left, top, corner), _ => throw Invalid()
                };
                current[i] = unchecked((byte)(current[i] + prediction));
            }
            for (int i = 1; i < current.Length; i += channels)
            {
                int first = current[i];
                if (color == 3)
                {
                    if (first >= palette.Length / 3) throw Invalid();
                    palette.Slice(first * 3, 3).CopyTo(dds.AsSpan(output));
                    dds[output + 3] = first < transparency.Length ? transparency[first] : (byte)255;
                }
                else
                {
                    dds[output] = (byte)first;
                    dds[output + 1] = color is 0 or 4 ? (byte)first : current[i + 1];
                    dds[output + 2] = color is 0 or 4 ? (byte)first : current[i + 2];
                    bool clear = !transparency.IsEmpty && first == transparency[1] &&
                        (color == 0 || current[i + 1] == transparency[3] && current[i + 2] == transparency[5]);
                    dds[output + 3] = clear ? (byte)0 : color is 4 or 6 ? current[i + channels - 1] : (byte)255;
                }
                output += 4;
            }
            (prior, current) = (current, prior);
        }
        if (input.ReadByte() != -1 || compressed.Position != count || Big(encoded.AsSpan(count - 4)) != ((b << 16) | a))
            throw Invalid();
        token.ThrowIfCancellationRequested();
        return dds;
    }

    // ZLibStream can buffer past its end marker. Supply the final byte separately:
    // a complete stream followed by junk cannot consume the entire declared IDAT extent.
    private sealed class SingleStreamInput(byte[] bytes, int length) : MemoryStream(bytes, 0, length, false)
    {
        private int LimitRead(int requested) => (int)Math.Min(requested, Math.Max(1, Length - Position - 1));
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, LimitRead(count));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..LimitRead(buffer.Length)]);
    }

    private static int Paeth(int left, int top, int corner)
    {
        int p = left + top - corner;
        int x = Math.Abs(p - left), y = Math.Abs(p - top), z = Math.Abs(p - corner);
        return x <= y && x <= z ? left : y <= z ? top : corner;
    }

    private static uint Big(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt32BigEndian(data);
    private static InvalidDataException Invalid() => new("Invalid or incomplete PNG image.");
}

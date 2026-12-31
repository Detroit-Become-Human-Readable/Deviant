using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Deviant.Formats.Textures;

internal static class ProjectPngChecks
{
    public static byte[] FromDds(byte[] dds)
    {
        var document = new DdsTextureReader().Read(dds);
        var surface = new DdsTextureDecoder().ViewRgbaSubresource(document, document.DefaultSelection);
        using var png = new MemoryStream();
        PngTextureWriter.Write(png, surface);
        return png.ToArray();
    }

    private static byte[] Word(uint value)
    {
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(data, value);
        return data;
    }

    private static byte[] Chunk(string tag, byte[] data)
    {
        byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(tag), .. data];
        uint crc = uint.MaxValue;
        foreach (byte b in body)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0u);
        }
        return [.. Word((uint)data.Length), .. body, .. Word(~crc)];
    }

    private static byte[] Compress(byte[] scanlines)
    {
        using var bytes = new MemoryStream();
        using (var stream = new ZLibStream(bytes, CompressionLevel.Fastest, true)) stream.Write(scanlines);
        return bytes.ToArray();
    }

    private static byte[] Png(byte[] data, uint width = 1, uint height = 1, byte type = 6,
        byte[]? extra = null, byte depth = 8, byte interlace = 0, byte[]? compressed = null)
    {
        var header = Chunk("IHDR", [.. Word(width), .. Word(height), depth, type, 0, 0, interlace]);
        var encoded = compressed ?? Compress(data);
        int half = encoded.Length / 2;
        return [137,80,78,71,13,10,26,10, ..header, ..extra ?? [],
            ..Chunk("IDAT", encoded[..half]), ..Chunk("IDAT", encoded[half..]), ..Chunk("IEND", [])];
    }

    public static void Run()
    {
        int positive = 0, negative = 0;
        void Check(byte[] png, byte[] rgba, bool srgb = false)
        {
            byte[] bytes = ProjectPngTexture.ToDds(png, srgb);
            var doc = new DdsTextureReader().Read(bytes);
            var pixels = new DdsTextureDecoder().ViewRgbaSubresource(doc, doc.DefaultSelection);
            if (bytes.Length != 148 + rgba.Length || doc.Info.IsSrgb != srgb ||
                doc.Info.MipCount != 1 || doc.Info.TrailingLength != 0 || pixels.IsSrgb != srgb ||
                !pixels.Rgba8.Span.SequenceEqual(rgba) || !ProjectPngTexture.ToDds(FromDds(bytes), srgb).SequenceEqual(bytes))
                throw new InvalidOperationException("PNG samples, metadata or canonical DDS round trip changed.");
            positive++;
        }
        void Reject(byte[] bytes, bool srgb = false)
        {
            try { ProjectPngTexture.ToDds(bytes, srgb); }
            catch (InvalidDataException) { negative++; return; }
            throw new InvalidOperationException($"Expected PNG refusal at case {negative+1}.");
        }

        byte[] rgba = [230,11,79,0, 20,60,255,127, 9,21,91,255];
        Check(Png([0,..rgba],3),rgba);
        Check(Png([0,..rgba],3),rgba,true);
        Check(Png([0,1,2,3],type:2),[1,2,3,255]);
        Check(Png([0,44],type:0),[44,44,44,255]);
        Check(Png([0,89,39],type:4),[89,89,89,39]);
        Check(Png([0,12,23,34],type:2,extra:Chunk("tRNS",[0,12,0,23,0,34])),[12,23,34,0]);
        Check(Png([0,0,1],2,type:3,extra:[..Chunk("PLTE",[4,5,6,7,8,9]),..Chunk("tRNS",[11])]),[4,5,6,11,7,8,9,255]);
        // Independent, hand-filtered grayscale scanlines exercising filters 0–4.
        byte[] filtered = [0,10,20,30, 1,10,10,10, 2,0,0,0, 3,5,5,5, 4,0,0,0];
        byte[] expected = Enumerable.Repeat(new byte[]{10,10,10,255,20,20,20,255,30,30,30,255},5).SelectMany(x=>x).ToArray();
        Check(Png(filtered,3,5,0),expected);
        var wic = new PngBitmapEncoder();
        wic.Frames.Add(BitmapFrame.Create(BitmapSource.Create(3,1,96,96,PixelFormats.Bgra32,null,
            new byte[]{79,11,230,0,255,60,20,127,91,21,9,255},12)));
        using var independent = new MemoryStream();
        wic.Save(independent);
        Check(independent.ToArray(),rgba,true);
        byte[] row = [0,1,2,3,4];
        Check(Png(row,extra:[..Chunk("sRGB",[0]),..Chunk("gAMA",Word(45455))]),row[1..],true);
        Check(Png(row,extra:Chunk("gAMA",Word(100000))),row[1..]);
        Check(Png(new byte[2048*4+1],2048),new byte[2048*4]);
        Console.WriteLine($"PASS {positive} PNG conversions including WPF, alpha 0/127/255, five filters, palette and both slot spaces.");

        Reject(Png(row,extra:Chunk("sRGB",[0])));
        Reject(Png(row,extra:Chunk("gAMA",Word(100000))),true);
        Reject(Png(row,extra:[..Chunk("sRGB",[0]),..Chunk("gAMA",Word(100000))]),true);
        Reject(Png(row,extra:Chunk("gAMA",Word(22000))));
        Reject(Png(row,extra:[..Chunk("sRGB",[0]),..Chunk("sRGB",[1])]),true);
        foreach(string name in new[]{"iCCP","cICP","acTL","fcTL","fdAT","cHRM","ABCD"})
            Reject(Png(row,extra:Chunk(name,new byte[32])));
        Reject(Png(row,2049)); Reject(Png(row,0)); Reject(Png(row,2048,2048));
        Reject(Png(row,depth:16)); Reject(Png(row,interlace:1)); Reject(Png(row,type:3));
        Reject(Png([0,3],type:3,extra:Chunk("PLTE",[1,2,3])));
        Reject(Png([5,1,2,3,4])); Reject(Png([0,1,2])); Reject(Png(new byte[1<<20]));
        Reject(new byte[(16<<20)+1]); Reject(Png(row)[..^1]); Reject([..Png(row),0]);
        byte[] corrupt=Png(row); corrupt[30]^=1; Reject(corrupt);
        byte[] z=Compress(row);
        Reject(Png(row,compressed:z[..^1]));
        Reject(Png(row,compressed:[..z,..z]));
        try { ProjectPngTexture.ToDds(Png(row),true,new CancellationToken(true)); throw new Exception("Cancellation ignored."); }
        catch (OperationCanceledException) {}
        Console.WriteLine($"PASS {negative} unsupported, conflicting, malformed or over-limit PNGs refused and cancellation observed.");
    }
}

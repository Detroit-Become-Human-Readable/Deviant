namespace Deviant.Formats.Textures;

/// <summary>
/// Exact byte-order conversion only, not a native texture encoder. A caller must independently
/// establish that the selected native allocation stores unconverted BGRA8 and is safe to modify.
/// </summary>
public static class TextureBgra8Channels
{
    public const int MaximumBytes = 16 * 1024 * 1024;

    public static byte[] ReorderRgba8ForBgra8(DdsTextureDocument referenceBgra, DdsTextureDocument replacementRgba,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(referenceBgra);
        ArgumentNullException.ThrowIfNull(replacementRgba);
        token.ThrowIfCancellationRequested();
        var source = referenceBgra.Info;
        var replacement = replacementRgba.Info;
        if (!SingleSurface(source, TextureStorageFormat.Bgra8) || !SingleSurface(replacement, TextureStorageFormat.Rgba8) ||
            source.Width != replacement.Width || source.Height != replacement.Height || source.IsSrgb != replacement.IsSrgb ||
            referenceBgra.Encoding is not { BytesPerPixel: 4, RedMask: 0xff0000, GreenMask: 0xff00, BlueMask: 0xff, AlphaMask: 0xff000000 } ||
            referenceBgra.Subresources.Count != 1 || replacementRgba.Subresources.Count != 1 ||
            referenceBgra.Subresources[0].EncodedLength != checked((long)source.Width * source.Height * 4))
            throw new TextureFormatException("DetachedBgraLayoutUnsupported", "Expected a matching, complete single-mip BGRA8 original and RGBA8 replacement.");
        var rgba = new DdsTextureDecoder().ViewRgbaSubresource(replacementRgba, replacementRgba.DefaultSelection, token).Rgba8.Span;
        var output = new byte[rgba.Length];
        for (int i = 0; i < output.Length; i += 4)
        {
            if ((i & 0xffff) == 0) token.ThrowIfCancellationRequested();
            output[i] = rgba[i + 2];
            output[i + 1] = rgba[i + 1];
            output[i + 2] = rgba[i];
            output[i + 3] = rgba[i + 3];
        }
        token.ThrowIfCancellationRequested();
        return output;
    }

    private static bool SingleSurface(DdsTextureInfo info, TextureStorageFormat format) =>
        info.Format == format && info.MipCount == 1 && info.ArrayLayerCount == 1 &&
        !info.IsCubeMap && !info.IsHdr && info.TrailingLength == 0 &&
        info.Width is >= 1 and <= 2048 && info.Height is >= 1 and <= 2048 &&
        (long)info.Width * info.Height * 4 <= MaximumBytes;
}

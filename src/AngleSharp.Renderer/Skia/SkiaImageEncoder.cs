using System.Runtime.InteropServices;

using AngleSharp.Renderer.Rendering;

using SkiaSharp;

namespace AngleSharp.Renderer.Skia;

/// <summary>
/// Encodes rasterized pixels (premultiplied RGBA) as an image file.
/// </summary>
internal static class SkiaImageEncoder
{
    public static RenderedImage Encode(RenderedPixels pixels, RenderImageFormat format, int quality)
    {
        ArgumentNullException.ThrowIfNull(pixels);

        var info = new SKImageInfo(pixels.Width, pixels.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var handle = GCHandle.Alloc(pixels.Data, GCHandleType.Pinned);

        try
        {
            using var source = SKImage.FromPixels(info, handle.AddrOfPinnedObject(), pixels.RowBytes)
                ?? throw new InvalidOperationException("Unable to read the rendered pixels.");

            if (format == RenderImageFormat.Jpeg)
            {
                // JPEG has no alpha: what is transparent shows the white a browser would show
                using var surface = SKSurface.Create(info)
                    ?? throw new InvalidOperationException("Unable to create a Skia surface.");
                surface.Canvas.Clear(SKColors.White);
                surface.Canvas.DrawImage(source, 0f, 0f, new SKSamplingOptions(SKFilterMode.Linear));
                using var opaque = surface.Snapshot();
                return Encode(opaque, SKEncodedImageFormat.Jpeg, quality, "image/jpeg");
            }

            if (format == RenderImageFormat.Webp)
            {
                return Encode(source, SKEncodedImageFormat.Webp, quality, "image/webp");
            }

            using var pixmap = new SKPixmap(info, handle.AddrOfPinnedObject(), pixels.RowBytes);
            return EncodePng(pixmap);
        }
        finally
        {
            handle.Free();
        }
    }

    /// <summary>
    /// Encodes pixels (premultiplied RGBA) as PNG. Skia's defaults try every row filter on each
    /// row and compress at level 6, which took most of the time of rendering a page. Rendered
    /// pages are mostly flat areas and text repeating from row to row, where the Up filter alone
    /// compresses about as well; see BASELINE.md for the numbers. An opaque image (nearly every
    /// page) is written without its alpha channel, a quarter less to filter and compress.
    /// </summary>
    public static RenderedImage EncodePng(SKPixmap pixels)
    {
        using var opaque = IsOpaque(pixels) ? pixels.WithAlphaType(SKAlphaType.Opaque) : null;
        using var data = (opaque ?? pixels).Encode(s_pngOptions)
            ?? throw new InvalidOperationException("Unable to encode the rendered image as PNG.");
        return new RenderedImage(data.ToArray(), pixels.Width, pixels.Height, "image/png");
    }

    private static readonly SKPngEncoderOptions s_pngOptions = new(SKPngEncoderFilterFlags.Up, 5);

    // the alpha of an RGBA pixel is the highest byte of a little-endian integer
    private static bool IsOpaque(SKPixmap pixels) =>
        BitConverter.IsLittleEndian && !MemoryMarshal.Cast<byte, uint>(pixels.GetPixelSpan()).ContainsAnyExceptInRange(0xFF000000u, 0xFFFFFFFFu);

    private static RenderedImage Encode(SKImage image, SKEncodedImageFormat format, int quality, string mimeType)
    {
        using var data = image.Encode(format, quality)
            ?? throw new InvalidOperationException($"Unable to encode the rendered image as {mimeType}.");
        return new RenderedImage(data.ToArray(), image.Width, image.Height, mimeType);
    }
}

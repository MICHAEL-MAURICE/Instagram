using SkiaSharp;

namespace Instagram.Media.Processing;

public sealed record ImageVariantSpec(string Name, int MaxEdge, string Format, int Quality, bool SquareCrop = false);

public sealed class ImageOptions
{
    /// <summary>Five display resolutions + thumbnails; WebP primary, JPEG fallback for legacy clients.</summary>
    public List<ImageVariantSpec> Variants { get; set; } =
    [
        new("w1440", 1440, "webp", 80),
        new("w1080", 1080, "webp", 80),
        new("w720", 720, "webp", 78),
        new("w480", 480, "webp", 75),
        new("w320", 320, "webp", 75),
        new("thumb", 150, "webp", 70, SquareCrop: true),
        new("w1080-jpg", 1080, "jpeg", 82),
        new("thumb-jpg", 150, "jpeg", 75, SquareCrop: true)
    ];
    /// <summary>Decompression-bomb guard, checked from the header before any pixel allocation.</summary>
    public long MaxPixels { get; set; } = 100_000_000;
    public int MaxEdge { get; set; } = 20_000;
}

public sealed record ImageInfo(int Width, int Height, string Codec, bool HadMetadataOrientation);

public sealed record EncodedVariant(string Name, string Format, int Width, int Height, byte[] Bytes)
{
    public string ContentType => Format == "jpeg" ? "image/jpeg" : "image/webp";
    public string Extension => Format == "jpeg" ? "jpg" : "webp";
}

/// <summary>
/// Decodes untrusted images with SkiaSharp and re-encodes every derivative from pixels.
/// Re-encoding is what removes EXIF/GPS/XMP/ICC metadata: the encoders emit pixel data only.
/// EXIF orientation is applied to the pixels first, so stripping it does not rotate photos.
/// </summary>
public sealed class ImagePipeline(ImageOptions options)
{
    public ImageInfo Probe(Stream input)
    {
        using var codec = SKCodec.Create(input) ?? throw new InvalidMediaException("not a decodable image");
        Validate(codec.Info.Width, codec.Info.Height);
        var (w, h) = Oriented(codec.Info.Width, codec.Info.Height, codec.EncodedOrigin);
        return new ImageInfo(w, h, codec.EncodedFormat.ToString(), codec.EncodedOrigin != SKEncodedOrigin.TopLeft);
    }

    /// <summary>Decode once, upright, and return the bitmap for repeated resizing.</summary>
    public SKBitmap DecodeUpright(Stream input)
    {
        using var codec = SKCodec.Create(input) ?? throw new InvalidMediaException("not a decodable image");
        Validate(codec.Info.Width, codec.Info.Height);
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var bitmap = new SKBitmap(info);
        var result = codec.GetPixels(info, bitmap.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            bitmap.Dispose();
            throw new InvalidMediaException($"decode failed: {result}");
        }
        return ApplyOrientation(bitmap, codec.EncodedOrigin);
    }

    /// <summary>Never upscale; but guarantee at least one display variant per format (small originals are emitted at native size).</summary>
    public IEnumerable<ImageVariantSpec> VariantsFor(int width, int height)
    {
        var longest = Math.Max(width, height);
        foreach (var v in options.Variants)
        {
            if (v.SquareCrop || v.MaxEdge <= longest) { yield return v; continue; }
            var sameFormat = options.Variants.Where(x => !x.SquareCrop && x.Format == v.Format).ToList();
            if (sameFormat.All(x => x.MaxEdge > longest) && v.MaxEdge == sameFormat.Min(x => x.MaxEdge))
                yield return v with { MaxEdge = longest };
        }
    }

    public EncodedVariant Render(SKBitmap source, ImageVariantSpec spec)
    {
        SKBitmap? resized = null;
        try
        {
            if (spec.SquareCrop)
            {
                var side = Math.Min(source.Width, source.Height);
                var rect = SKRectI.Create((source.Width - side) / 2, (source.Height - side) / 2, side, side);
                using var cropped = new SKBitmap(side, side, source.ColorType, source.AlphaType);
                source.ExtractSubset(cropped, rect);
                var edge = Math.Min(spec.MaxEdge, side);
                resized = cropped.Resize(new SKImageInfo(edge, edge, source.ColorType, source.AlphaType), new SKSamplingOptions(SKCubicResampler.Mitchell))
                          ?? throw new InvalidMediaException("resize failed");
            }
            else
            {
                var scale = Math.Min(1.0, (double)spec.MaxEdge / Math.Max(source.Width, source.Height));
                var w = Math.Max(1, (int)Math.Round(source.Width * scale));
                var h = Math.Max(1, (int)Math.Round(source.Height * scale));
                resized = scale >= 1.0 ? source.Copy() : source.Resize(new SKImageInfo(w, h, source.ColorType, source.AlphaType), new SKSamplingOptions(SKCubicResampler.Mitchell));
                if (resized is null) throw new InvalidMediaException("resize failed");
            }

            using var image = SKImage.FromBitmap(resized);
            var format = spec.Format == "jpeg" ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Webp;
            SKBitmap? flattened = null;
            SKImage? encodeFrom = image;
            if (format == SKEncodedImageFormat.Jpeg && resized.AlphaType != SKAlphaType.Opaque)
            {
                // JPEG has no alpha: composite onto white so transparent PNGs do not turn black.
                flattened = new SKBitmap(resized.Width, resized.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
                using (var canvas = new SKCanvas(flattened)) { canvas.Clear(SKColors.White); canvas.DrawBitmap(resized, 0, 0); }
                encodeFrom = SKImage.FromBitmap(flattened);
            }
            using var data = encodeFrom.Encode(format, spec.Quality) ?? throw new InvalidMediaException($"encode {spec.Format} failed");
            if (!ReferenceEquals(encodeFrom, image)) encodeFrom.Dispose();
            flattened?.Dispose();
            return new EncodedVariant(spec.Name, spec.Format, resized.Width, resized.Height, data.ToArray());
        }
        finally { resized?.Dispose(); }
    }

    private void Validate(int w, int h)
    {
        if (w <= 0 || h <= 0) throw new InvalidMediaException("invalid dimensions");
        if (w > options.MaxEdge || h > options.MaxEdge || (long)w * h > options.MaxPixels)
            throw new InvalidMediaException($"image too large ({w}x{h})");
    }

    private static (int, int) Oriented(int w, int h, SKEncodedOrigin o) =>
        o is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom ? (h, w) : (w, h);

    /// <summary>
    /// Maps source pixel (x, y) into the upright image per the EXIF orientation tag (1-8), using an
    /// explicit affine matrix: x' = sx*x + kx*y + tx, y' = ky*x + sy*y + ty.
    /// </summary>
    internal static SKMatrix OrientationMatrix(SKEncodedOrigin origin, int srcW, int srcH) => origin switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, srcW, 0, 1, 0, 0, 0, 1),       // 2: mirror horizontal
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, srcW, 0, -1, srcH, 0, 0, 1), // 3: rotate 180
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, srcH, 0, 0, 1),      // 4: mirror vertical
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),             // 5: transpose
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, srcH, 1, 0, 0, 0, 0, 1),        // 6: rotate 90 CW
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, srcH, -1, 0, srcW, 0, 0, 1), // 7: transverse
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, srcW, 0, 0, 1),      // 8: rotate 90 CCW
        _ => SKMatrix.Identity
    };

    private static SKBitmap ApplyOrientation(SKBitmap src, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft) return src;
        var (w, h) = Oriented(src.Width, src.Height, origin);
        var dst = new SKBitmap(new SKImageInfo(w, h, src.ColorType, src.AlphaType));
        using (var c = new SKCanvas(dst))
        {
            c.SetMatrix(OrientationMatrix(origin, src.Width, src.Height));
            c.DrawBitmap(src, 0, 0);
        }
        src.Dispose();
        return dst;
    }
}

public sealed class InvalidMediaException(string message) : Exception(message);

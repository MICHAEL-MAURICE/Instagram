using Instagram.Media.Processing;
using SkiaSharp;

namespace Instagram.UnitTests;

public class ImagePipelineTests
{
    private readonly ImagePipeline _p = new(new ImageOptions());

    private static byte[] Jpeg(int w, int h)
    {
        using var bmp = new SKBitmap(w, h);
        using (var canvas = new SKCanvas(bmp)) { canvas.Clear(SKColors.CornflowerBlue); canvas.DrawRect(0, 0, w / 2, h / 2, new SKPaint { Color = SKColors.Red }); }
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray();
    }

    /// <summary>Inserts an APP1 EXIF segment with an Orientation tag and a fake GPS IFD pointer + marker text.</summary>
    private static byte[] WithExif(byte[] jpeg, ushort orientation)
    {
        var tiff = new List<byte>();
        tiff.AddRange("MM\0*"u8.ToArray()); tiff.AddRange(new byte[] { 0, 0, 0, 8 });
        tiff.AddRange(new byte[] { 0, 2 }); // 2 entries
        tiff.AddRange(new byte[] { 0x01, 0x12, 0, 3, 0, 0, 0, 1, (byte)(orientation >> 8), (byte)orientation, 0, 0 }); // Orientation SHORT
        tiff.AddRange(new byte[] { 0x88, 0x25, 0, 4, 0, 0, 0, 1, 0, 0, 0, 38 });  // GPS IFD pointer
        tiff.AddRange(new byte[] { 0, 0, 0, 0 });
        tiff.AddRange(new byte[] { 0, 0, 0, 0, 0, 0 });
        tiff.AddRange("GPS-SECRET-LOCATION"u8.ToArray());
        var payload = "Exif\0\0"u8.ToArray().Concat(tiff).ToArray();
        var len = payload.Length + 2;
        var seg = new byte[] { 0xFF, 0xE1, (byte)(len >> 8), (byte)len }.Concat(payload).ToArray();
        return jpeg.Take(2).Concat(seg).Concat(jpeg.Skip(2)).ToArray();
    }

    [Fact]
    public void ProducesAllVariantsWithoutUpscaling()
    {
        using var src = _p.DecodeUpright(new MemoryStream(Jpeg(2000, 1000)));
        var variants = _p.VariantsFor(src.Width, src.Height).Select(v => _p.Render(src, v)).ToList();
        Assert.Contains(variants, v => v.Name == "w1440" && v.Width == 1440 && v.Height == 720);
        Assert.Contains(variants, v => v.Name == "thumb" && v.Width == v.Height);
        Assert.All(variants, v => Assert.True(v.Width <= 2000));
        Assert.All(variants.Where(v => v.Format == "webp"), v => Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(v.Bytes, 0, 4)));
    }

    [Fact]
    public void SmallOriginalIsNotUpscaledButStillHasDisplayVariant()
    {
        using var src = _p.DecodeUpright(new MemoryStream(Jpeg(400, 300)));
        var variants = _p.VariantsFor(src.Width, src.Height).ToList();
        Assert.DoesNotContain(variants, v => v.Name == "w1440");
        var rendered = variants.Select(v => _p.Render(src, v)).ToList();
        Assert.All(rendered.Where(v => v.Name != "thumb" && v.Name != "thumb-jpg"), v => Assert.True(v.Width <= 400));
        Assert.Contains(rendered, v => v.Format == "webp" && v.Name != "thumb");
    }

    [Fact]
    public void ReencodingStripsExifAndGps()
    {
        var input = WithExif(Jpeg(800, 600), orientation: 1);
        Assert.True(Contains(input, "GPS-SECRET-LOCATION"u8.ToArray()));
        using var src = _p.DecodeUpright(new MemoryStream(input));
        foreach (var v in _p.VariantsFor(src.Width, src.Height).Select(s => _p.Render(src, s)))
        {
            Assert.False(Contains(v.Bytes, "GPS-SECRET-LOCATION"u8.ToArray()), v.Name);
            Assert.False(Contains(v.Bytes, "Exif\0\0"u8.ToArray()), v.Name);
        }
    }

    [Fact]
    public void ExifOrientationIsAppliedToPixels()
    {
        // Orientation 6 = rotate 90° CW for display: an 800x600 sensor image is shown as 600x800.
        var input = WithExif(Jpeg(800, 600), orientation: 6);
        var info = _p.Probe(new MemoryStream(input));
        Assert.Equal((600, 800), (info.Width, info.Height));
        using var upright = _p.DecodeUpright(new MemoryStream(input));
        Assert.Equal((600, 800), (upright.Width, upright.Height));
        // Red quadrant was top-left in sensor space; after 90° CW rotation it is top-right.
        var px = upright.GetPixel(upright.Width - 10, 10);
        Assert.True(px.Red > 200 && px.Blue < 80, $"expected red at top-right, got {px}");
    }

    [Fact]
    public void RejectsDecompressionBombsBeforeDecoding()
    {
        var p = new ImagePipeline(new ImageOptions { MaxPixels = 1_000_000 });
        Assert.Throws<InvalidMediaException>(() => p.Probe(new MemoryStream(Jpeg(2000, 1000))));
    }

    [Fact]
    public void RejectsNonImages() => Assert.Throws<InvalidMediaException>(() => _p.Probe(new MemoryStream("not an image at all"u8.ToArray())));

    private static bool Contains(byte[] hay, byte[] needle) => hay.AsSpan().IndexOf(needle) >= 0;
}

public class ScanningTests
{
    private static async Task<ScanResult> Scan(byte[] bytes)
    {
        var f = Path.GetTempFileName();
        await File.WriteAllBytesAsync(f, bytes);
        try { return await new DemoSignatureScanner().ScanAsync(f, CancellationToken.None); } finally { File.Delete(f); }
    }

    [Fact]
    public async Task DetectsEicarTestSignature() =>
        Assert.Equal(ScanVerdict.Infected, (await Scan(System.Text.Encoding.ASCII.GetBytes(@"X5O!P%@AP[4\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*"))).Verdict);

    [Fact]
    public async Task DetectsEmbeddedExecutableInsideImage()
    {
        // JPEG header, a decoy "MZ", then a real DOS header whose e_lfanew (0x3C) points at "PE\0\0".
        var dos = new byte[0x80];
        dos[0] = (byte)'M'; dos[1] = (byte)'Z';
        BitConverter.GetBytes(0x40).CopyTo(dos, 0x3C);
        "PE\0\0"u8.CopyTo(dos.AsSpan(0x40));
        var bytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.Concat(new byte[100]).Concat("MZ"u8.ToArray()).Concat(new byte[100]).Concat(dos).ToArray();
        var r = await Scan(bytes);
        Assert.NotEqual(ScanVerdict.Clean, r.Verdict);
    }

    [Fact]
    public async Task CleanImagePasses()
    {
        using var bmp = new SKBitmap(64, 64);
        var jpeg = SKImage.FromBitmap(bmp).Encode(SKEncodedImageFormat.Jpeg, 80).ToArray();
        Assert.Equal(ScanVerdict.Clean, (await Scan(jpeg)).Verdict);
    }

    [Fact]
    public async Task DemoModerationIsLabelledAsNonProduction()
    {
        var m = new DemoKeywordModerationProvider(["review-me"], ["block-me"]);
        Assert.Equal(ModerationAction.Block, (await m.ModerateAsync([], "holiday-block-me.jpg", CancellationToken.None)).Action);
        Assert.Equal(ModerationAction.Review, (await m.ModerateAsync([], "review-me.jpg", CancellationToken.None)).Action);
        var allow = await m.ModerateAsync([], "cat.jpg", CancellationToken.None);
        Assert.Equal(ModerationAction.Allow, allow.Action);
        Assert.Contains("demo", allow.Provider, StringComparison.OrdinalIgnoreCase);
    }
}

public class VideoPipelineTests
{
    [Fact]
    public void MasterPlaylistListsRenditionsWithBandwidthAndResolution()
    {
        var m = VideoPipeline.MasterPlaylist([("720p", 1280, 720, 2500), ("360p", 640, 360, 800)]);
        Assert.StartsWith("#EXTM3U", m);
        Assert.Contains("BANDWIDTH=2500000", m);
        Assert.Contains("RESOLUTION=640x360", m);
        Assert.Contains("720p/index.m3u8", m);
    }
}

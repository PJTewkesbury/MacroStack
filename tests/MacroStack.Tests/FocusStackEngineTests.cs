using ExifLibrary;
using SkiaSharp;
using MacroStack.Imaging.Stacking;

namespace MacroStack.Tests;

public sealed class FocusStackEngineTests
{
    [Fact]
    public async Task MergeAsync_SelectsInFocusRegionsAcrossTiles_AndPreservesExif()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"macrostack_merge_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            // Size > 256x256 to exercise multi-tile stitching and overlap blending!
            const int w = 640;
            const int h = 384;

            using SKBitmap sharpBase = CreateHighContrastTarget(w, h);
            using SKBitmap blurred = BlurBitmap(sharpBase, 6f);

            // Frame 0: Left half sharp, right half blurry
            string frame0Path = Path.Combine(tempDir, "frame_0000.jpg");
            using (var f0 = CreateHalfSharpFrame(sharpBase, blurred, leftSharp: true))
            {
                SaveJpeg(f0, frame0Path, 98);
            }

            // Frame 1 (middle): Right half sharp, left half blurry + EXIF Model tag
            string frame1Path = Path.Combine(tempDir, "frame_0001.jpg");
            using (var f1 = CreateHalfSharpFrame(sharpBase, blurred, leftSharp: false))
            {
                SaveJpeg(f1, frame1Path, 98);
                ImageFile exifImg = ImageFile.FromFile(frame1Path);
                exifImg.Properties.Add(ExifTag.Model, "Canon EOS 7D Mark II");
                exifImg.Save(frame1Path);
            }

            string outPath = Path.Combine(tempDir, "stacked.jpg");
            var engine = new FocusStackEngine();
            var result = await engine.MergeAsync(
                [frame0Path, frame1Path],
                outPath,
                new FocusStackOptions
                {
                    TileSize = 256,
                    TileOverlap = 32,
                    AlignFrames = true,
                    AutoCropValidBorders = true,
                    OutputJpegQuality = 97
                });

            Assert.True(File.Exists(result.OutputPath));
            using SKBitmap merged = SKBitmap.Decode(result.OutputPath);

            // EXIF model should be preserved from reference frame
            ImageFile mergedExif = ImageFile.FromFile(result.OutputPath);
            var modelProp = mergedExif.Properties.FirstOrDefault(p => p.Tag == ExifTag.Model) as ExifAscii;
            Assert.NotNull(modelProp);
            Assert.Equal("Canon EOS 7D Mark II", modelProp!.Value);

            // Both left half and right half of merged image must have high gradient energy
            double leftSharpness = ComputeRegionSharpness(merged, 20, 20, merged.Width / 2 - 40, merged.Height - 40);
            double rightSharpness = ComputeRegionSharpness(merged, merged.Width / 2 + 20, 20, merged.Width / 2 - 40, merged.Height - 40);
            double blurredSharpness = ComputeRegionSharpness(blurred, 20, 20, w / 2 - 40, h - 40);

            Assert.True(leftSharpness > blurredSharpness * 2.5, $"Left sharpness {leftSharpness} should greatly exceed blurred {blurredSharpness}");
            Assert.True(rightSharpness > blurredSharpness * 2.5, $"Right sharpness {rightSharpness} should greatly exceed blurred {blurredSharpness}");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static SKBitmap CreateHighContrastTarget(int w, int h)
    {
        var bmp = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);
        Span<byte> pixels = bmp.GetPixelSpan();
        int stride = bmp.RowBytes;

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                bool checker = ((x / 12) + (y / 12)) % 2 == 0;
                int p = row + x * 4;
                pixels[p] = checker ? (byte)230 : (byte)30;
                pixels[p + 1] = checker ? (byte)220 : (byte)40;
                pixels[p + 2] = checker ? (byte)210 : (byte)55;
                pixels[p + 3] = 255;
            }
        }
        return bmp;
    }

    private static SKBitmap BlurBitmap(SKBitmap src, float sigma)
    {
        var dst = new SKBitmap(src.Width, src.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(dst);
        using var img = SKImage.FromBitmap(src);
        using var paint = new SKPaint
        {
            ImageFilter = SKImageFilter.CreateBlur(sigma, sigma)
        };
        canvas.DrawImage(img, 0, 0, SKSamplingOptions.Default, paint);
        canvas.Flush();
        return dst;
    }

    private static SKBitmap CreateHalfSharpFrame(SKBitmap sharp, SKBitmap blurred, bool leftSharp)
    {
        int w = sharp.Width;
        int h = sharp.Height;
        int mid = w / 2;
        var dst = new SKBitmap(w, h, SKColorType.Rgba8888, SKAlphaType.Opaque);

        ReadOnlySpan<byte> sPx = sharp.GetPixelSpan();
        ReadOnlySpan<byte> bPx = blurred.GetPixelSpan();
        Span<byte> dPx = dst.GetPixelSpan();
        int stride = dst.RowBytes;

        for (int y = 0; y < h; y++)
        {
            int row = y * stride;
            for (int x = 0; x < w; x++)
            {
                bool useSharp = leftSharp ? x < mid : x >= mid;
                ReadOnlySpan<byte> src = useSharp ? sPx : bPx;
                int p = row + x * 4;
                dPx[p] = src[p];
                dPx[p + 1] = src[p + 1];
                dPx[p + 2] = src[p + 2];
                dPx[p + 3] = 255;
            }
        }
        return dst;
    }

    private static void SaveJpeg(SKBitmap bmp, string path, int quality)
    {
        using SKImage img = SKImage.FromBitmap(bmp);
        using SKData data = img.Encode(SKEncodedImageFormat.Jpeg, quality);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        data.SaveTo(fs);
    }

    private static double ComputeRegionSharpness(SKBitmap bmp, int x0, int y0, int rw, int rh)
    {
        ReadOnlySpan<byte> px = bmp.GetPixelSpan();
        int stride = bmp.RowBytes;
        double sum = 0;
        int count = 0;

        for (int y = y0; y < y0 + rh - 1; y++)
        {
            int r0 = y * stride;
            int r1 = (y + 1) * stride;
            for (int x = x0; x < x0 + rw - 1; x++)
            {
                byte g = px[r0 + x * 4 + 1];
                byte gr = px[r0 + (x + 1) * 4 + 1];
                byte gd = px[r1 + x * 4 + 1];
                sum += Math.Abs(g - gr) + Math.Abs(g - gd);
                count++;
            }
        }
        return sum / Math.Max(1, count);
    }
}

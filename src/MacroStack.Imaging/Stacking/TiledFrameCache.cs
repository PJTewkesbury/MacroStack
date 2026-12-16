using System.Buffers;
using SkiaSharp;
using MacroStack.Imaging.Alignment;

namespace MacroStack.Imaging.Stacking;

/// <summary>
/// Ingests JPEG frames one at a time via SkiaSharp, generates small grayscale alignment proxies,
/// and stores raw RGB24 pixel data on disk so tiled focus-stacking reads only
/// small patches into RAM (keeping peak memory well below 512 MB on Pi Zero 2W).
/// </summary>
public sealed class TiledFrameCache : IDisposable
{
    private readonly string _cacheDir;
    private readonly List<string> _rawFiles = [];
    private readonly List<float[]> _proxies = [];

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int ProxyWidth { get; private set; }
    public int ProxyHeight { get; private set; }
    public float ProxyToFullScale { get; private set; } = 1f;
    public IReadOnlyList<float[]> Proxies => _proxies;
    public int FrameCount => _rawFiles.Count;

    public TiledFrameCache(string? cacheDirectory = null)
    {
        _cacheDir = cacheDirectory ?? Path.Combine(Path.GetTempPath(), $"macrostack_cache_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_cacheDir);
    }

    public Task IngestFramesAsync(
        IReadOnlyList<string> jpegPaths,
        int proxyLongEdge = 960,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (jpegPaths.Count == 0)
        {
            throw new ArgumentException("At least one JPEG frame is required.", nameof(jpegPaths));
        }

        return Task.Run(() =>
        {
            for (int i = 0; i < jpegPaths.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string path = jpegPaths[i];
                progress?.Report($"Ingesting frame {i + 1}/{jpegPaths.Count}: {Path.GetFileName(path)}...");

                using SKBitmap img = DecodeAutoOrientedRgba(path);

                if (i == 0)
                {
                    Width = img.Width;
                    Height = img.Height;
                    int maxDim = Math.Max(Width, Height);
                    float downScale = maxDim > proxyLongEdge ? (float)proxyLongEdge / maxDim : 1f;
                    ProxyWidth = Math.Max(32, (int)MathF.Round(Width * downScale));
                    ProxyHeight = Math.Max(32, (int)MathF.Round(Height * downScale));
                    ProxyToFullScale = (float)Width / ProxyWidth;
                }
                else if (img.Width != Width || img.Height != Height)
                {
                    throw new InvalidOperationException(
                        $"Frame '{path}' dimensions ({img.Width}x{img.Height}) do not match first frame ({Width}x{Height}).");
                }

                string rawPath = Path.Combine(_cacheDir, $"frame_{i:D5}.rgb24");
                WriteRawRgb24AndProxy(img, rawPath, out float[] proxy);
                _rawFiles.Add(rawPath);
                _proxies.Add(proxy);
            }
        }, cancellationToken);
    }

    private static SKBitmap DecodeAutoOrientedRgba(string path)
    {
        using var codec = SKCodec.Create(path)
            ?? throw new InvalidDataException($"Unable to decode JPEG image '{path}'.");

        SKEncodedOrigin origin = codec.EncodedOrigin;
        var decodeInfo = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Opaque);
        SKBitmap decoded = SKBitmap.Decode(codec, decodeInfo)
            ?? throw new InvalidDataException($"Failed to decode pixel data from '{path}'.");

        if (origin == SKEncodedOrigin.TopLeft || origin == SKEncodedOrigin.Default)
        {
            return decoded;
        }

        try
        {
            bool swapDims = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
            int outW = swapDims ? decoded.Height : decoded.Width;
            int outH = swapDims ? decoded.Width : decoded.Height;

            var oriented = new SKBitmap(outW, outH, SKColorType.Rgba8888, SKAlphaType.Opaque);
            using var canvas = new SKCanvas(oriented);
            switch (origin)
            {
                case SKEncodedOrigin.TopRight:
                    canvas.Scale(-1, 1, outW * 0.5f, outH * 0.5f);
                    break;
                case SKEncodedOrigin.BottomRight:
                    canvas.RotateDegrees(180, outW * 0.5f, outH * 0.5f);
                    break;
                case SKEncodedOrigin.BottomLeft:
                    canvas.Scale(1, -1, outW * 0.5f, outH * 0.5f);
                    break;
                case SKEncodedOrigin.RightTop:
                    canvas.Translate(outW, 0);
                    canvas.RotateDegrees(90);
                    break;
                case SKEncodedOrigin.LeftBottom:
                    canvas.Translate(0, outH);
                    canvas.RotateDegrees(270);
                    break;
                case SKEncodedOrigin.LeftTop:
                    canvas.Translate(outW, 0);
                    canvas.RotateDegrees(90);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.RightBottom:
                    canvas.Translate(0, outH);
                    canvas.RotateDegrees(270);
                    canvas.Scale(1, -1);
                    break;
            }
            using var img = SKImage.FromBitmap(decoded);
            canvas.DrawImage(img, 0, 0, SKSamplingOptions.Default);
            canvas.Flush();
            return oriented;
        }
        finally
        {
            decoded.Dispose();
        }
    }

    private void WriteRawRgb24AndProxy(SKBitmap img, string rawPath, out float[] proxy)
    {
        int rowBytes = Width * 3;
        byte[] rowBuf = ArrayPool<byte>.Shared.Rent(rowBytes);
        ReadOnlySpan<byte> rgbaPixels = img.GetPixelSpan();
        int srcStride = img.RowBytes;

        try
        {
            using var fs = new FileStream(rawPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536);
            for (int y = 0; y < Height; y++)
            {
                ReadOnlySpan<byte> srcRow = rgbaPixels.Slice(y * srcStride, Width * 4);
                for (int x = 0; x < Width; x++)
                {
                    int s = x * 4;
                    int d = x * 3;
                    rowBuf[d] = srcRow[s];
                    rowBuf[d + 1] = srcRow[s + 1];
                    rowBuf[d + 2] = srcRow[s + 2];
                }
                fs.Write(rowBuf, 0, rowBytes);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rowBuf);
        }

        var proxyInfo = new SKImageInfo(ProxyWidth, ProxyHeight, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using SKBitmap small = img.Resize(proxyInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            ?? throw new InvalidOperationException("Failed to downscale proxy image.");

        ReadOnlySpan<byte> smallPixels = small.GetPixelSpan();
        int smallStride = small.RowBytes;
        float[] gray = new float[ProxyWidth * ProxyHeight];

        for (int y = 0; y < ProxyHeight; y++)
        {
            ReadOnlySpan<byte> row = smallPixels.Slice(y * smallStride, ProxyWidth * 4);
            int dstRow = y * ProxyWidth;
            for (int x = 0; x < ProxyWidth; x++)
            {
                int s = x * 4;
                gray[dstRow + x] = (0.299f * row[s] + 0.587f * row[s + 1] + 0.114f * row[s + 2]) * (1f / 255f);
            }
        }

        proxy = gray;
    }

    /// <summary>
    /// Reads only the warped bounding sub-rectangle for a tile from frameIndex's raw disk file
    /// and bilinearly samples RGB values into dstR, dstG, dstB (length = tileW * tileH).
    /// </summary>
    public void ReadWarpedTile(
        int frameIndex,
        SimilarityTransform refToFrame,
        int tileX,
        int tileY,
        int tileW,
        int tileH,
        Span<float> dstR,
        Span<float> dstG,
        Span<float> dstB)
    {
        (float x00, float y00) = refToFrame.Apply(tileX, tileY);
        (float x10, float y10) = refToFrame.Apply(tileX + tileW - 1, tileY);
        (float x01, float y01) = refToFrame.Apply(tileX, tileY + tileH - 1);
        (float x11, float y11) = refToFrame.Apply(tileX + tileW - 1, tileY + tileH - 1);

        int minX = Math.Clamp((int)MathF.Floor(MathF.Min(MathF.Min(x00, x10), MathF.Min(x01, x11))) - 1, 0, Width - 1);
        int maxX = Math.Clamp((int)MathF.Ceiling(MathF.Max(MathF.Max(x00, x10), MathF.Max(x01, x11))) + 1, 0, Width - 1);
        int minY = Math.Clamp((int)MathF.Floor(MathF.Min(MathF.Min(y00, y10), MathF.Min(y01, y11))) - 1, 0, Height - 1);
        int maxY = Math.Clamp((int)MathF.Ceiling(MathF.Max(MathF.Max(y00, y10), MathF.Max(y01, y11))) + 1, 0, Height - 1);

        int boxW = maxX - minX + 1;
        int boxH = maxY - minY + 1;
        int boxRowBytes = boxW * 3;
        byte[] patchBuf = ArrayPool<byte>.Shared.Rent(boxH * boxRowBytes);

        try
        {
            long strideBytes = (long)Width * 3;
            using (var fs = new FileStream(_rawFiles[frameIndex], FileMode.Open, FileAccess.Read, FileShare.Read, 32768))
            {
                for (int r = 0; r < boxH; r++)
                {
                    long offset = (long)(minY + r) * strideBytes + (long)minX * 3;
                    fs.Seek(offset, SeekOrigin.Begin);
                    fs.ReadExactly(patchBuf.AsSpan(r * boxRowBytes, boxRowBytes));
                }
            }

            float a = refToFrame.A;
            float b = refToFrame.B;
            float tx = refToFrame.Tx;
            float ty = refToFrame.Ty;

            for (int py = 0; py < tileH; py++)
            {
                float ry = tileY + py;
                int dstRow = py * tileW;
                float baseX = -b * ry + tx;
                float baseY = a * ry + ty;

                for (int px = 0; px < tileW; px++)
                {
                    float rx = tileX + px;
                    float sx = Math.Clamp(a * rx + baseX - minX, 0f, boxW - 1.0001f);
                    float sy = Math.Clamp(b * rx + baseY - minY, 0f, boxH - 1.0001f);

                    int ix0 = (int)sx;
                    int iy0 = (int)sy;
                    int ix1 = Math.Min(ix0 + 1, boxW - 1);
                    int iy1 = Math.Min(iy0 + 1, boxH - 1);
                    float fx = sx - ix0;
                    float fy = sy - iy0;

                    int o00 = iy0 * boxRowBytes + ix0 * 3;
                    int o10 = iy0 * boxRowBytes + ix1 * 3;
                    int o01 = iy1 * boxRowBytes + ix0 * 3;
                    int o11 = iy1 * boxRowBytes + ix1 * 3;

                    float w00 = (1f - fx) * (1f - fy);
                    float w10 = fx * (1f - fy);
                    float w01 = (1f - fx) * fy;
                    float w11 = fx * fy;

                    int outIdx = dstRow + px;
                    dstR[outIdx] = patchBuf[o00] * w00 + patchBuf[o10] * w10 + patchBuf[o01] * w01 + patchBuf[o11] * w11;
                    dstG[outIdx] = patchBuf[o00 + 1] * w00 + patchBuf[o10 + 1] * w10 + patchBuf[o01 + 1] * w01 + patchBuf[o11 + 1] * w11;
                    dstB[outIdx] = patchBuf[o00 + 2] * w00 + patchBuf[o10 + 2] * w10 + patchBuf[o01 + 2] * w01 + patchBuf[o11 + 2] * w11;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(patchBuf);
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_cacheDir))
            {
                Directory.Delete(_cacheDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cache cleanup
        }
    }
}

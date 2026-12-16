using System.Text.Json;
using System.Text.Json.Serialization;
using SkiaSharp;
using MacroStack.Imaging.Alignment;
using MacroStack.Imaging.Metadata;

namespace MacroStack.Imaging.Stacking;

public sealed record FocusStackOptions
{
    public int TileSize { get; init; } = 512;
    public int TileOverlap { get; init; } = 64;
    public int ProxyLongEdge { get; init; } = 960;
    public int FocusSmoothRadius { get; init; } = 3;
    public int MaskFeatherRadius { get; init; } = 4;
    public int PyramidLevels { get; init; } = 5;
    public int OutputJpegQuality { get; init; } = 95;
    public bool AlignFrames { get; init; } = true;
    public bool AutoCropValidBorders { get; init; } = true;
    public string? TempCacheDirectory { get; init; }
    public bool WriteProvenance { get; init; } = true;
}

public sealed record FocusStackResult(
    string OutputPath,
    int InputFrameCount,
    int OutputWidth,
    int OutputHeight,
    IReadOnlyList<SimilarityTransform> FrameTransforms,
    string? ProvenancePath = null);

public sealed record MergeProvenance(
    [property: JsonPropertyName("outputFile")] string OutputFile,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("tileSize")] int TileSize,
    [property: JsonPropertyName("frames")] IReadOnlyList<ProvenanceFrame> Frames,
    [property: JsonPropertyName("tiles")] IReadOnlyList<ProvenanceTile> Tiles);

public sealed record ProvenanceFrame(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("path")] string Path);

public sealed record ProvenanceTile(
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("dominantFrameIndex")] int DominantFrameIndex,
    [property: JsonPropertyName("contributions")] IReadOnlyList<ProvenanceContribution> Contributions);

public sealed record ProvenanceContribution(
    [property: JsonPropertyName("frameIndex")] int FrameIndex,
    [property: JsonPropertyName("frameName")] string FrameName,
    [property: JsonPropertyName("pixelCount")] int PixelCount,
    [property: JsonPropertyName("fractionPercent")] double FractionPercent);

/// <summary>
/// Out-of-core focus-stacking engine designed for 512 MB Raspberry Pi Zero 2W:
/// 1. Ingests JPEGs one at a time -> proxy + disk RGB24 cache
/// 2. Aligns proxies via multi-scale ECC similarity (focus breathing compensation)
/// 3. Processes output canvas in overlapping 512x512 tiles via SML focus map + 5-level Laplacian pyramid
/// 4. Auto-crops warped borders and preserves EXIF from the middle reference frame
/// </summary>
public sealed class FocusStackEngine
{
    public async Task<FocusStackResult> MergeAsync(
        IReadOnlyList<string> jpegPaths,
        string outputPath,
        FocusStackOptions? options = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jpegPaths);
        if (jpegPaths.Count == 0)
        {
            throw new ArgumentException("At least one input JPEG is required.", nameof(jpegPaths));
        }

        options ??= new FocusStackOptions();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);

        using var cache = new TiledFrameCache(options.TempCacheDirectory);
        await cache.IngestFramesAsync(jpegPaths, options.ProxyLongEdge, progress, cancellationToken).ConfigureAwait(false);

        int n = cache.FrameCount;
        int fullW = cache.Width;
        int fullH = cache.Height;

        IReadOnlyList<SimilarityTransform> transforms;
        if (options.AlignFrames && n > 1)
        {
            var aligner = new PyramidEccAligner();
            transforms = aligner.AlignSequence(
                cache.Proxies,
                cache.ProxyWidth,
                cache.ProxyHeight,
                cache.ProxyToFullScale,
                progress);
        }
        else
        {
            transforms = Enumerable.Repeat(SimilarityTransform.Identity, n).ToArray();
        }

        int cropX = 0, cropY = 0, outW = fullW, outH = fullH;
        if (options.AutoCropValidBorders && options.AlignFrames && n > 1)
        {
            (cropX, cropY, outW, outH) = SimilarityTransform.ComputeCommonValidBounds(transforms, fullW, fullH);
        }

        progress?.Report($"Merging {n} frames into {outW}x{outH} output (tile={options.TileSize}, overlap={options.TileOverlap})...");

        using var outputBitmap = new SKBitmap(outW, outH, SKColorType.Rgba8888, SKAlphaType.Opaque);
        Span<byte> outPixels = outputBitmap.GetPixelSpan();
        int outStride = outputBitmap.RowBytes;

        int coreSize = options.TileSize;
        int pad = options.TileOverlap;
        int workDim = coreSize + 2 * pad;

        var blender = new LaplacianPyramidBlender { Levels = options.PyramidLevels };
        var accumPyr = blender.AllocateColorPyramid(workDim, workDim);
        var weightSumPyr = blender.AllocateGrayPyramid(workDim, workDim);
        var workGaussPyr = blender.AllocateColorPyramid(workDim, workDim);
        var workUpPyr = blender.AllocateColorPyramid(workDim, workDim);
        var workMaskPyr = blender.AllocateGrayPyramid(workDim, workDim);

        int workLen = workDim * workDim;
        float[] patchR = new float[workLen];
        float[] patchG = new float[workLen];
        float[] patchB = new float[workLen];
        float[] luma = new float[workLen];
        float[] energy = new float[workLen];
        float[] energyScratch = new float[workLen];
        float[] bestEnergy = new float[workLen];
        ushort[] rawWinners = new ushort[workLen];
        ushort[] cleanWinners = new ushort[workLen];
        float[] rawMask = new float[workLen];
        float[] smoothMask = new float[workLen];
        float[] collapsedR = new float[workLen];
        float[] collapsedG = new float[workLen];
        float[] collapsedB = new float[workLen];
        bool[] frameUsedInTile = new bool[n];

        int tilesX = (outW + coreSize - 1) / coreSize;
        int tilesY = (outH + coreSize - 1) / coreSize;
        int totalTiles = tilesX * tilesY;
        int tileNum = 0;

        List<ProvenanceTile>? provenanceTiles = options.WriteProvenance ? new(totalTiles) : null;
        int[]? tileFrameCounts = options.WriteProvenance ? new int[n] : null;

        for (int ty = 0; ty < tilesY; ty++)
        {
            int coreY = ty * coreSize;
            int coreH = Math.Min(coreSize, outH - coreY);
            int workY = cropY + coreY - pad;

            for (int tx = 0; tx < tilesX; tx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                tileNum++;

                int coreX = tx * coreSize;
                int coreW = Math.Min(coreSize, outW - coreX);
                int workX = cropX + coreX - pad;

                progress?.Report($"Fusing tile {tileNum}/{totalTiles} ({coreX},{coreY})...");

                Array.Fill(bestEnergy, -1f);
                Array.Clear(rawWinners);

                for (int i = 0; i < n; i++)
                {
                    cache.ReadWarpedTile(i, transforms[i], workX, workY, workDim, workDim, patchR, patchG, patchB);
                    FocusMeasure.ComputeLuminance(patchR, patchG, patchB, luma);
                    FocusMeasure.ComputeModifiedLaplacianEnergy(luma, workDim, workDim, energy, energyScratch, options.FocusSmoothRadius);

                    for (int p = 0; p < workLen; p++)
                    {
                        if (energy[p] > bestEnergy[p])
                        {
                            bestEnergy[p] = energy[p];
                            rawWinners[p] = (ushort)i;
                        }
                    }
                }

                FocusMeasure.CleanupDepthMap(rawWinners, cleanWinners, workDim, workDim, n);

                Array.Clear(frameUsedInTile);
                for (int p = 0; p < workLen; p++)
                {
                    frameUsedInTile[cleanWinners[p]] = true;
                }

                for (int l = 0; l < blender.Levels; l++)
                {
                    accumPyr[l].Clear();
                    weightSumPyr[l].Clear();
                }

                for (int i = 0; i < n; i++)
                {
                    if (!frameUsedInTile[i])
                    {
                        continue;
                    }

                    for (int p = 0; p < workLen; p++)
                    {
                        rawMask[p] = cleanWinners[p] == i ? 1f : 0f;
                    }

                    if (options.MaskFeatherRadius > 0)
                    {
                        FocusMeasure.BoxBlurSeparable(rawMask, smoothMask, workDim, workDim, options.MaskFeatherRadius);
                    }
                    else
                    {
                        rawMask.CopyTo(smoothMask, 0);
                    }

                    cache.ReadWarpedTile(i, transforms[i], workX, workY, workDim, workDim, patchR, patchG, patchB);

                    blender.AccumulateFrame(
                        patchR, patchG, patchB, smoothMask,
                        accumPyr, weightSumPyr, workGaussPyr, workUpPyr, workMaskPyr);
                }

                blender.Collapse(accumPyr, weightSumPyr, workUpPyr, collapsedR, collapsedG, collapsedB);

                // Copy central core [pad .. pad + coreH, pad .. pad + coreW] to output bitmap
                for (int y = 0; y < coreH; y++)
                {
                    int dstRowOffset = (coreY + y) * outStride + coreX * 4;
                    int srcRow = (pad + y) * workDim + pad;
                    for (int x = 0; x < coreW; x++)
                    {
                        int sIdx = srcRow + x;
                        int dIdx = dstRowOffset + x * 4;
                        outPixels[dIdx] = (byte)Math.Clamp(MathF.Round(collapsedR[sIdx]), 0f, 255f);
                        outPixels[dIdx + 1] = (byte)Math.Clamp(MathF.Round(collapsedG[sIdx]), 0f, 255f);
                        outPixels[dIdx + 2] = (byte)Math.Clamp(MathF.Round(collapsedB[sIdx]), 0f, 255f);
                        outPixels[dIdx + 3] = 255;
                    }
                }

                if (provenanceTiles is not null && tileFrameCounts is not null)
                {
                    // Count winners over the central core only — padded border pixels never
                    // reach the output, so they must not influence the provenance.
                    Array.Clear(tileFrameCounts);
                    for (int y = 0; y < coreH; y++)
                    {
                        int srcRow = (pad + y) * workDim + pad;
                        for (int x = 0; x < coreW; x++)
                        {
                            tileFrameCounts[cleanWinners[srcRow + x]]++;
                        }
                    }

                    int totalCorePixels = coreW * coreH;
                    var contributions = new List<ProvenanceContribution>();
                    int dominant = -1;
                    int dominantCount = -1;
                    for (int i = 0; i < n; i++)
                    {
                        int c = tileFrameCounts[i];
                        if (c <= 0) continue;
                        if (c > dominantCount) { dominantCount = c; dominant = i; }
                        contributions.Add(new ProvenanceContribution(
                            FrameIndex: i,
                            FrameName: Path.GetFileName(jpegPaths[i]),
                            PixelCount: c,
                            FractionPercent: Math.Round(100.0 * c / totalCorePixels, 3)));
                    }
                    contributions.Sort((a, b) => b.PixelCount.CompareTo(a.PixelCount));

                    provenanceTiles.Add(new ProvenanceTile(
                        X: coreX,
                        Y: coreY,
                        Width: coreW,
                        Height: coreH,
                        DominantFrameIndex: dominant,
                        Contributions: contributions));
                }
            }
        }

        using (SKImage encodedImg = SKImage.FromBitmap(outputBitmap))
        using (SKData encodedData = encodedImg.Encode(SKEncodedImageFormat.Jpeg, options.OutputJpegQuality))
        using (var fs = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            encodedData.SaveTo(fs);
        }

        string refJpeg = jpegPaths[n / 2];
        await ExifCopier.CopyExifAsync(refJpeg, outputPath, outW, outH, cancellationToken).ConfigureAwait(false);

        string? provenancePath = null;
        if (provenanceTiles is not null)
        {
            provenancePath = Path.ChangeExtension(outputPath, ".provenance.json");
            var frames = new List<ProvenanceFrame>(n);
            for (int i = 0; i < n; i++)
            {
                frames.Add(new ProvenanceFrame(i, jpegPaths[i]));
            }
            var provenance = new MergeProvenance(
                OutputFile: Path.GetFileName(outputPath),
                Width: outW,
                Height: outH,
                TileSize: options.TileSize,
                Frames: frames,
                Tiles: provenanceTiles);

            string json = JsonSerializer.Serialize(provenance, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(provenancePath, json, cancellationToken).ConfigureAwait(false);
            progress?.Report($"Saved tile provenance: {provenancePath}");
        }

        progress?.Report($"Saved stacked image: {outputPath} ({outW}x{outH})");
        return new FocusStackResult(outputPath, n, outW, outH, transforms, provenancePath);
    }
}

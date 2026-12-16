using System.Numerics;

namespace MacroStack.Imaging.Stacking;

/// <summary>
/// Computes per-pixel sharpness/focus energy using Nayar & Nakagawa's Sum-Modified-Laplacian (SML)
/// combined with Sobel gradient magnitude and separable local smoothing.
/// </summary>
public static class FocusMeasure
{
    public static void ComputeLuminance(
        ReadOnlySpan<float> r,
        ReadOnlySpan<float> g,
        ReadOnlySpan<float> b,
        Span<float> luma)
    {
        int i = 0;
        int vecLen = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && luma.Length >= vecLen)
        {
            var vr = new Vector<float>(0.299f);
            var vg = new Vector<float>(0.587f);
            var vb = new Vector<float>(0.114f);
            for (; i <= luma.Length - vecLen; i += vecLen)
            {
                var v = new Vector<float>(r.Slice(i, vecLen)) * vr
                      + new Vector<float>(g.Slice(i, vecLen)) * vg
                      + new Vector<float>(b.Slice(i, vecLen)) * vb;
                v.CopyTo(luma.Slice(i, vecLen));
            }
        }

        for (; i < luma.Length; i++)
        {
            luma[i] = 0.299f * r[i] + 0.587f * g[i] + 0.114f * b[i];
        }
    }

    /// <summary>
    /// Computes smoothed focus energy for a tile of size width x height.
    /// </summary>
    public static void ComputeModifiedLaplacianEnergy(
        ReadOnlySpan<float> luma,
        int width,
        int height,
        Span<float> energyOut,
        Span<float> scratch,
        int smoothRadius = 3)
    {
        energyOut.Clear();

        for (int y = 1; y < height - 1; y++)
        {
            int row = y * width;
            for (int x = 1; x < width - 1; x++)
            {
                int idx = row + x;
                float c2 = 2f * luma[idx];
                float lapX = MathF.Abs(c2 - luma[idx - 1] - luma[idx + 1]);
                float lapY = MathF.Abs(c2 - luma[idx - width] - luma[idx + width]);

                // Add small first-order gradient term to stabilize low-contrast edges
                float gx = MathF.Abs(luma[idx + 1] - luma[idx - 1]);
                float gy = MathF.Abs(luma[idx + width] - luma[idx - width]);

                scratch[idx] = lapX + lapY + 0.35f * (gx + gy);
            }
        }

        if (smoothRadius <= 0)
        {
            scratch.CopyTo(energyOut);
            return;
        }

        // Separable box sum smoothing (fast O(1) per pixel regardless of radius)
        BoxBlurSeparable(scratch, energyOut, width, height, smoothRadius);
    }

    /// <summary>
    /// Applies a 3x3 or 5x5 spatial majority/median cleanup on integer winner indices
    /// to eliminate isolated single-pixel noise specks in flat/out-of-focus regions.
    /// </summary>
    public static void CleanupDepthMap(
        ReadOnlySpan<ushort> rawWinners,
        Span<ushort> cleaned,
        int width,
        int height,
        int frameCount)
    {
        rawWinners.CopyTo(cleaned);
        if (width < 5 || height < 5 || frameCount <= 1)
        {
            return;
        }

        // 3x3 mode filter (fast, preserves fine macro edges while suppressing isolated pixel noise)
        Span<ushort> window = stackalloc ushort[9];
        for (int y = 1; y < height - 1; y++)
        {
            int row = y * width;
            for (int x = 1; x < width - 1; x++)
            {
                int k = 0;
                for (int dy = -1; dy <= 1; dy++)
                {
                    int r = (y + dy) * width;
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        window[k++] = rawWinners[r + x + dx];
                    }
                }

                // Insertion sort 9 elements -> median index 4 (good spatial regularizer for monotonic focus planes)
                for (int a = 1; a < 9; a++)
                {
                    ushort key = window[a];
                    int b = a - 1;
                    while (b >= 0 && window[b] > key)
                    {
                        window[b + 1] = window[b];
                        b--;
                    }
                    window[b + 1] = key;
                }

                cleaned[row + x] = window[4];
            }
        }
    }

    public static void BoxBlurSeparable(
        ReadOnlySpan<float> src,
        Span<float> dst,
        int width,
        int height,
        int radius)
    {
        float[] tmp = new float[width * height];
        float invWindow = 1f / (2 * radius + 1);

        // Horizontal pass
        for (int y = 0; y < height; y++)
        {
            int row = y * width;
            float sum = src[row] * (radius + 1);
            for (int dx = 1; dx <= radius; dx++)
            {
                sum += src[row + Math.Min(dx, width - 1)];
            }

            for (int x = 0; x < width; x++)
            {
                tmp[row + x] = sum * invWindow;
                int addX = Math.Min(x + radius + 1, width - 1);
                int subX = Math.Max(x - radius, 0);
                sum += src[row + addX] - src[row + subX];
            }
        }

        // Vertical pass
        for (int x = 0; x < width; x++)
        {
            float sum = tmp[x] * (radius + 1);
            for (int dy = 1; dy <= radius; dy++)
            {
                sum += tmp[Math.Min(dy, height - 1) * width + x];
            }

            for (int y = 0; y < height; y++)
            {
                dst[y * width + x] = sum * invWindow;
                int addY = Math.Min(y + radius + 1, height - 1);
                int subY = Math.Max(y - radius, 0);
                sum += tmp[addY * width + x] - tmp[subY * width + x];
            }
        }
    }
}

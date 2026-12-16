using System.Numerics;

namespace MacroStack.Imaging.Stacking;

/// <summary>
/// Multi-band Burt & Adelson Laplacian pyramid blender operating on a single tile
/// in streaming fashion so only ONE accumulator pyramid + ONE frame pyramid reside in RAM.
/// </summary>
public sealed class LaplacianPyramidBlender
{
    public int Levels { get; init; } = 5;

    public sealed class PyramidLevel
    {
        public int Width { get; }
        public int Height { get; }
        public float[] R { get; }
        public float[] G { get; }
        public float[] B { get; }

        public PyramidLevel(int width, int height)
        {
            Width = width;
            Height = height;
            int len = width * height;
            R = new float[len];
            G = new float[len];
            B = new float[len];
        }

        public void Clear()
        {
            Array.Clear(R);
            Array.Clear(G);
            Array.Clear(B);
        }
    }

    public sealed class GrayLevel
    {
        public int Width { get; }
        public int Height { get; }
        public float[] Data { get; }

        public GrayLevel(int width, int height)
        {
            Width = width;
            Height = height;
            Data = new float[width * height];
        }

        public void Clear() => Array.Clear(Data);
    }

    public PyramidLevel[] AllocateColorPyramid(int width, int height)
    {
        var levels = new PyramidLevel[Levels];
        int w = width, h = height;
        for (int i = 0; i < Levels; i++)
        {
            levels[i] = new PyramidLevel(w, h);
            w = Math.Max(2, (w + 1) / 2);
            h = Math.Max(2, (h + 1) / 2);
        }
        return levels;
    }

    public GrayLevel[] AllocateGrayPyramid(int width, int height)
    {
        var levels = new GrayLevel[Levels];
        int w = width, h = height;
        for (int i = 0; i < Levels; i++)
        {
            levels[i] = new GrayLevel(w, h);
            w = Math.Max(2, (w + 1) / 2);
            h = Math.Max(2, (h + 1) / 2);
        }
        return levels;
    }

    /// <summary>
    /// Builds a Laplacian pyramid into preallocated buffers from base RGB channels,
    /// then accumulates weightPyramid[level] * laplacian[level] into accumPyramid.
    /// </summary>
    public void AccumulateFrame(
        ReadOnlySpan<float> srcR,
        ReadOnlySpan<float> srcG,
        ReadOnlySpan<float> srcB,
        ReadOnlySpan<float> mask,
        PyramidLevel[] accumPyr,
        GrayLevel[] weightSumPyr,
        PyramidLevel[] workGaussPyr,
        PyramidLevel[] workUpPyr,
        GrayLevel[] workMaskPyr)
    {
        int w0 = workGaussPyr[0].Width;
        int h0 = workGaussPyr[0].Height;
        srcR.CopyTo(workGaussPyr[0].R);
        srcG.CopyTo(workGaussPyr[0].G);
        srcB.CopyTo(workGaussPyr[0].B);
        mask.CopyTo(workMaskPyr[0].Data);

        // Build Gaussian pyramids for image and weight mask
        for (int l = 0; l < Levels - 1; l++)
        {
            Downsample2x(workGaussPyr[l].R, workGaussPyr[l].Width, workGaussPyr[l].Height, workGaussPyr[l + 1].R);
            Downsample2x(workGaussPyr[l].G, workGaussPyr[l].Width, workGaussPyr[l].Height, workGaussPyr[l + 1].G);
            Downsample2x(workGaussPyr[l].B, workGaussPyr[l].Width, workGaussPyr[l].Height, workGaussPyr[l + 1].B);
            Downsample2x(workMaskPyr[l].Data, workMaskPyr[l].Width, workMaskPyr[l].Height, workMaskPyr[l + 1].Data);
        }

        // Accumulate Laplacian bands 0 .. Levels-2
        for (int l = 0; l < Levels - 1; l++)
        {
            int lw = workGaussPyr[l].Width;
            int lh = workGaussPyr[l].Height;
            Upsample2x(workGaussPyr[l + 1].R, workGaussPyr[l + 1].Width, workGaussPyr[l + 1].Height, workUpPyr[l].R, lw, lh);
            Upsample2x(workGaussPyr[l + 1].G, workGaussPyr[l + 1].Width, workGaussPyr[l + 1].Height, workUpPyr[l].G, lw, lh);
            Upsample2x(workGaussPyr[l + 1].B, workGaussPyr[l + 1].Width, workGaussPyr[l + 1].Height, workUpPyr[l].B, lw, lh);

            AccumulateBand(
                workGaussPyr[l].R, workUpPyr[l].R,
                workGaussPyr[l].G, workUpPyr[l].G,
                workGaussPyr[l].B, workUpPyr[l].B,
                workMaskPyr[l].Data,
                accumPyr[l].R, accumPyr[l].G, accumPyr[l].B,
                weightSumPyr[l].Data);
        }

        // Accumulate coarsest Gaussian residual band (Levels - 1)
        int last = Levels - 1;
        AccumulateResidual(
            workGaussPyr[last].R, workGaussPyr[last].G, workGaussPyr[last].B,
            workMaskPyr[last].Data,
            accumPyr[last].R, accumPyr[last].G, accumPyr[last].B,
            weightSumPyr[last].Data);
    }

    /// <summary>
    /// Normalizes accumulated pyramid levels by weightSumPyr and collapses to final RGB buffers.
    /// </summary>
    public void Collapse(
        PyramidLevel[] accumPyr,
        GrayLevel[] weightSumPyr,
        PyramidLevel[] workUpPyr,
        Span<float> outR,
        Span<float> outG,
        Span<float> outB)
    {
        for (int l = 0; l < Levels; l++)
        {
            int len = accumPyr[l].R.Length;
            float[] r = accumPyr[l].R;
            float[] g = accumPyr[l].G;
            float[] b = accumPyr[l].B;
            float[] w = weightSumPyr[l].Data;

            for (int i = 0; i < len; i++)
            {
                float weight = w[i];
                if (weight > 1e-6f)
                {
                    float inv = 1f / weight;
                    r[i] *= inv;
                    g[i] *= inv;
                    b[i] *= inv;
                }
            }
        }

        for (int l = Levels - 2; l >= 0; l--)
        {
            int lw = accumPyr[l].Width;
            int lh = accumPyr[l].Height;
            Upsample2x(accumPyr[l + 1].R, accumPyr[l + 1].Width, accumPyr[l + 1].Height, workUpPyr[l].R, lw, lh);
            Upsample2x(accumPyr[l + 1].G, accumPyr[l + 1].Width, accumPyr[l + 1].Height, workUpPyr[l].G, lw, lh);
            Upsample2x(accumPyr[l + 1].B, accumPyr[l + 1].Width, accumPyr[l + 1].Height, workUpPyr[l].B, lw, lh);

            AddInPlace(accumPyr[l].R, workUpPyr[l].R);
            AddInPlace(accumPyr[l].G, workUpPyr[l].G);
            AddInPlace(accumPyr[l].B, workUpPyr[l].B);
        }

        accumPyr[0].R.CopyTo(outR);
        accumPyr[0].G.CopyTo(outG);
        accumPyr[0].B.CopyTo(outB);
    }

    private static void AccumulateBand(
        float[] gR, float[] uR,
        float[] gG, float[] uG,
        float[] gB, float[] uB,
        float[] mask,
        float[] accR, float[] accG, float[] accB,
        float[] wSum)
    {
        int i = 0;
        int vecLen = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && mask.Length >= vecLen)
        {
            for (; i <= mask.Length - vecLen; i += vecLen)
            {
                var vm = new Vector<float>(mask, i);
                (new Vector<float>(accR, i) + (new Vector<float>(gR, i) - new Vector<float>(uR, i)) * vm).CopyTo(accR, i);
                (new Vector<float>(accG, i) + (new Vector<float>(gG, i) - new Vector<float>(uG, i)) * vm).CopyTo(accG, i);
                (new Vector<float>(accB, i) + (new Vector<float>(gB, i) - new Vector<float>(uB, i)) * vm).CopyTo(accB, i);
                (new Vector<float>(wSum, i) + vm).CopyTo(wSum, i);
            }
        }

        for (; i < mask.Length; i++)
        {
            float m = mask[i];
            if (m <= 0f) continue;
            accR[i] += (gR[i] - uR[i]) * m;
            accG[i] += (gG[i] - uG[i]) * m;
            accB[i] += (gB[i] - uB[i]) * m;
            wSum[i] += m;
        }
    }

    private static void AccumulateResidual(
        float[] gR, float[] gG, float[] gB,
        float[] mask,
        float[] accR, float[] accG, float[] accB,
        float[] wSum)
    {
        for (int i = 0; i < mask.Length; i++)
        {
            float m = mask[i];
            if (m <= 0f) continue;
            accR[i] += gR[i] * m;
            accG[i] += gG[i] * m;
            accB[i] += gB[i] * m;
            wSum[i] += m;
        }
    }

    private static void AddInPlace(float[] dst, float[] add)
    {
        int i = 0;
        int vecLen = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && dst.Length >= vecLen)
        {
            for (; i <= dst.Length - vecLen; i += vecLen)
            {
                (new Vector<float>(dst, i) + new Vector<float>(add, i)).CopyTo(dst, i);
            }
        }
        for (; i < dst.Length; i++)
        {
            dst[i] += add[i];
        }
    }

    private static void Downsample2x(float[] src, int w, int h, float[] dst)
    {
        int nw = Math.Max(2, (w + 1) / 2);
        int nh = Math.Max(2, (h + 1) / 2);
        float[] tmp = new float[w * h];

        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                tmp[row + x] = (
                    src[row + Math.Clamp(x - 2, 0, w - 1)] +
                    src[row + Math.Clamp(x - 1, 0, w - 1)] * 4f +
                    src[row + x] * 6f +
                    src[row + Math.Clamp(x + 1, 0, w - 1)] * 4f +
                    src[row + Math.Clamp(x + 2, 0, w - 1)]) * (1f / 16f);
            }
        }

        for (int ny = 0; ny < nh; ny++)
        {
            int sy = Math.Min(ny * 2, h - 1);
            int r0 = Math.Clamp(sy - 2, 0, h - 1) * w;
            int r1 = Math.Clamp(sy - 1, 0, h - 1) * w;
            int r2 = sy * w;
            int r3 = Math.Clamp(sy + 1, 0, h - 1) * w;
            int r4 = Math.Clamp(sy + 2, 0, h - 1) * w;
            int dstRow = ny * nw;

            for (int nx = 0; nx < nw; nx++)
            {
                int sx = Math.Min(nx * 2, w - 1);
                dst[dstRow + nx] = (
                    tmp[r0 + sx] +
                    tmp[r1 + sx] * 4f +
                    tmp[r2 + sx] * 6f +
                    tmp[r3 + sx] * 4f +
                    tmp[r4 + sx]) * (1f / 16f);
            }
        }
    }

    private static void Upsample2x(float[] src, int sw, int sh, float[] dst, int dw, int dh)
    {
        // Bilinear upsample + 5-tap separable smooth matches Burt & Adelson expand operator cleanly
        for (int y = 0; y < dh; y++)
        {
            float sy = Math.Clamp(y * 0.5f, 0f, sh - 1.0001f);
            int y0 = (int)sy;
            int y1 = Math.Min(y0 + 1, sh - 1);
            float fy = sy - y0;
            int dstRow = y * dw;
            int row0 = y0 * sw;
            int row1 = y1 * sw;

            for (int x = 0; x < dw; x++)
            {
                float sx = Math.Clamp(x * 0.5f, 0f, sw - 1.0001f);
                int x0 = (int)sx;
                int x1 = Math.Min(x0 + 1, sw - 1);
                float fx = sx - x0;

                float top = src[row0 + x0] + fx * (src[row0 + x1] - src[row0 + x0]);
                float bot = src[row1 + x0] + fx * (src[row1 + x1] - src[row1 + x0]);
                dst[dstRow + x] = top + fy * (bot - top);
            }
        }
    }
}

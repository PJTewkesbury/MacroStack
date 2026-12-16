namespace MacroStack.Imaging.Alignment;

/// <summary>
/// Multi-scale Gaussian pyramid Inverse-Compositional Gauss-Newton (Lucas-Kanade / ECC)
/// aligner for 4-DOF similarity transforms (tx, ty, scale, rotation).
/// Compensates for macro focus breathing and tripod micro-shifts using small grayscale proxies.
/// </summary>
public sealed class PyramidEccAligner
{
    public int PyramidLevels { get; init; } = 3;
    public int MaxIterationsPerLevel { get; init; } = 25;

    /// <summary>
    /// Computes transforms mapping the middle reference frame -> each frame i at full resolution.
    /// </summary>
    public IReadOnlyList<SimilarityTransform> AlignSequence(
        IReadOnlyList<float[]> grayProxies,
        int proxyWidth,
        int proxyHeight,
        float proxyToFullScale,
        IProgress<string>? progress = null)
    {
        int n = grayProxies.Count;
        if (n == 0)
        {
            return [];
        }

        if (n == 1)
        {
            return [SimilarityTransform.Identity];
        }

        // Align adjacent pairs: T_{i -> i+1}
        var adjacent = new SimilarityTransform[n - 1];
        for (int i = 0; i < n - 1; i++)
        {
            progress?.Report($"Aligning proxy pair {i + 1}/{n - 1}...");
            adjacent[i] = EstimatePairwise(
                grayProxies[i],
                grayProxies[i + 1],
                proxyWidth,
                proxyHeight);
        }

        int refIdx = n / 2;
        var refToFrameProxy = new SimilarityTransform[n];
        refToFrameProxy[refIdx] = SimilarityTransform.Identity;

        // Chain forward from refIdx -> n-1
        for (int i = refIdx + 1; i < n; i++)
        {
            refToFrameProxy[i] = SimilarityTransform.Compose(adjacent[i - 1], refToFrameProxy[i - 1]);
        }

        // Chain backward from refIdx -> 0
        for (int i = refIdx - 1; i >= 0; i--)
        {
            refToFrameProxy[i] = SimilarityTransform.Compose(adjacent[i].Invert(), refToFrameProxy[i + 1]);
        }

        var result = new SimilarityTransform[n];
        for (int i = 0; i < n; i++)
        {
            result[i] = refToFrameProxy[i].WithScaledTranslation(proxyToFullScale);
        }

        return result;
    }

    /// <summary>
    /// Estimates 4-DOF similarity transform mapping template (fromFrame) -> target (toFrame).
    /// </summary>
    public SimilarityTransform EstimatePairwise(
        float[] template,
        float[] target,
        int width,
        int height)
    {
        List<(float[] Data, int W, int H)> tplPyr = BuildGaussianPyramid(template, width, height, PyramidLevels);
        List<(float[] Data, int W, int H)> tgtPyr = BuildGaussianPyramid(target, width, height, PyramidLevels);

        SimilarityTransform current = SimilarityTransform.Identity;

        for (int level = tplPyr.Count - 1; level >= 0; level--)
        {
            (float[] tpl, int w, int h) = tplPyr[level];
            (float[] tgt, _, _) = tgtPyr[level];

            current = RefineLevel(tpl, tgt, w, h, current);

            if (level > 0)
            {
                // Propagate translation up to next finer pyramid level (2x)
                (_, int nextW, _) = tplPyr[level - 1];
                float scaleFactor = (float)nextW / w;
                current = current.WithScaledTranslation(scaleFactor);
            }
        }

        // Sanity guard: reject wild divergence (> 15% scale change or > 20% frame shift)
        float s = current.Scale;
        if (!float.IsFinite(s) || s < 0.85f || s > 1.15f ||
            !float.IsFinite(current.Tx) || MathF.Abs(current.Tx) > width * 0.2f ||
            !float.IsFinite(current.Ty) || MathF.Abs(current.Ty) > height * 0.2f)
        {
            return SimilarityTransform.Identity;
        }

        return current;
    }

    private SimilarityTransform RefineLevel(
        float[] tpl,
        float[] tgt,
        int w,
        int h,
        SimilarityTransform initial)
    {
        if (w < 16 || h < 16)
        {
            return initial;
        }

        // Work in centered coordinates (xc = x - cx, yc = y - cy) for well-conditioned Hessian
        float cx = (w - 1) * 0.5f;
        float cy = (h - 1) * 0.5f;
        SimilarityTransform centeredTransform = ToCentered(initial, cx, cy);

        int marginX = Math.Max(2, w / 16);
        int marginY = Math.Max(2, h / 16);

        // Normalize template zero-mean unit-std over interior ROI
        float[] tplNorm = NormalizeInterior(tpl, w, h, marginX, marginY);

        // Compute template gradients & inverse-compositional Hessian (4x4)
        float[] gx = new float[w * h];
        float[] gy = new float[w * h];
        ComputeGradients(tplNorm, w, h, gx, gy);

        double[] hessian = new double[16];
        for (int y = marginY; y < h - marginY; y++)
        {
            float yc = y - cy;
            int row = y * w;
            for (int x = marginX; x < w - marginX; x++)
            {
                float xc = x - cx;
                int idx = row + x;
                double j0 = gx[idx] * xc + gy[idx] * yc;
                double j1 = -gx[idx] * yc + gy[idx] * xc;
                double j2 = gx[idx];
                double j3 = gy[idx];

                hessian[0] += j0 * j0; hessian[1] += j0 * j1; hessian[2] += j0 * j2; hessian[3] += j0 * j3;
                hessian[5] += j1 * j1; hessian[6] += j1 * j2; hessian[7] += j1 * j3;
                hessian[10] += j2 * j2; hessian[11] += j2 * j3;
                hessian[15] += j3 * j3;
            }
        }
        hessian[4] = hessian[1];
        hessian[8] = hessian[2]; hessian[9] = hessian[6];
        hessian[12] = hessian[3]; hessian[13] = hessian[7]; hessian[14] = hessian[11];

        // Small Levenberg-Marquardt damping for flat-region stability
        for (int d = 0; d < 4; d++)
        {
            hessian[d * 4 + d] += 1e-3;
        }

        if (!Invert4x4(hessian, out double[] invHessian))
        {
            return initial;
        }

        float[] warpedBuf = new float[w * h];
        float prevError = ComputeWarpedError(tplNorm, tgt, w, h, cx, cy, marginX, marginY, centeredTransform, warpedBuf);
        SimilarityTransform bestCentered = centeredTransform;
        float bestError = prevError;

        for (int iter = 0; iter < MaxIterationsPerLevel; iter++)
        {
            // Warp target into template grid and normalize mean/std
            ComputeWarpedError(tplNorm, tgt, w, h, cx, cy, marginX, marginY, centeredTransform, warpedBuf);

            double b0 = 0, b1 = 0, b2 = 0, b3 = 0;
            for (int y = marginY; y < h - marginY; y++)
            {
                float yc = y - cy;
                int row = y * w;
                for (int x = marginX; x < w - marginX; x++)
                {
                    int idx = row + x;
                    double err = warpedBuf[idx] - tplNorm[idx];
                    if (float.IsNaN((float)err))
                    {
                        continue;
                    }

                    float xc = x - cx;
                    b0 += (gx[idx] * xc + gy[idx] * yc) * err;
                    b1 += (-gx[idx] * yc + gy[idx] * xc) * err;
                    b2 += gx[idx] * err;
                    b3 += gy[idx] * err;
                }
            }

            double da = invHessian[0] * b0 + invHessian[1] * b1 + invHessian[2] * b2 + invHessian[3] * b3;
            double db = invHessian[4] * b0 + invHessian[5] * b1 + invHessian[6] * b2 + invHessian[7] * b3;
            double dtx = invHessian[8] * b0 + invHessian[9] * b1 + invHessian[10] * b2 + invHessian[11] * b3;
            double dty = invHessian[12] * b0 + invHessian[13] * b1 + invHessian[14] * b2 + invHessian[15] * b3;

            var delta = new SimilarityTransform(1f + (float)da, (float)db, (float)dtx, (float)dty);
            SimilarityTransform nextCentered = SimilarityTransform.Compose(centeredTransform, delta.Invert());

            float nextError = ComputeWarpedError(tplNorm, tgt, w, h, cx, cy, marginX, marginY, nextCentered, warpedBuf);
            if (nextError < bestError)
            {
                bestError = nextError;
                bestCentered = nextCentered;
            }

            centeredTransform = nextCentered;

            if (Math.Abs(dtx) < 0.015 && Math.Abs(dty) < 0.015 &&
                Math.Abs(da) < 1e-4 && Math.Abs(db) < 1e-4)
            {
                break;
            }
        }

        return FromCentered(bestCentered, cx, cy);
    }

    private static float ComputeWarpedError(
        float[] tplNorm,
        float[] tgt,
        int w,
        int h,
        float cx,
        float cy,
        int marginX,
        int marginY,
        SimilarityTransform centeredTransform,
        float[] warpedBuf)
    {
        double sum = 0;
        double sumSq = 0;
        int count = 0;

        for (int y = marginY; y < h - marginY; y++)
        {
            float yc = y - cy;
            int row = y * w;
            for (int x = marginX; x < w - marginX; x++)
            {
                float xc = x - cx;
                (float wx, float wy) = centeredTransform.Apply(xc, yc);
                float sx = wx + cx;
                float sy = wy + cy;

                if (sx >= 0 && sx < w - 1 && sy >= 0 && sy < h - 1)
                {
                    float val = SampleBilinear(tgt, w, h, sx, sy);
                    warpedBuf[row + x] = val;
                    sum += val;
                    sumSq += val * val;
                    count++;
                }
                else
                {
                    warpedBuf[row + x] = float.NaN;
                }
            }
        }

        if (count < 16)
        {
            return float.MaxValue;
        }

        double mean = sum / count;
        double variance = Math.Max(1e-8, (sumSq / count) - mean * mean);
        double invStd = 1.0 / Math.Sqrt(variance);

        double mse = 0;
        for (int y = marginY; y < h - marginY; y++)
        {
            int row = y * w;
            for (int x = marginX; x < w - marginX; x++)
            {
                int idx = row + x;
                float v = warpedBuf[idx];
                if (!float.IsNaN(v))
                {
                    float norm = (float)((v - mean) * invStd);
                    warpedBuf[idx] = norm;
                    double d = norm - tplNorm[idx];
                    mse += d * d;
                }
            }
        }

        return (float)(mse / count);
    }

    private static float[] NormalizeInterior(float[] img, int w, int h, int marginX, int marginY)
    {
        double sum = 0;
        double sumSq = 0;
        int count = 0;

        for (int y = marginY; y < h - marginY; y++)
        {
            int row = y * w;
            for (int x = marginX; x < w - marginX; x++)
            {
                float v = img[row + x];
                sum += v;
                sumSq += v * v;
                count++;
            }
        }

        double mean = count > 0 ? sum / count : 0;
        double std = count > 0 ? Math.Sqrt(Math.Max(1e-8, sumSq / count - mean * mean)) : 1.0;
        float invStd = (float)(1.0 / std);

        float[] norm = new float[w * h];
        for (int i = 0; i < img.Length; i++)
        {
            norm[i] = (img[i] - (float)mean) * invStd;
        }
        return norm;
    }

    private static void ComputeGradients(float[] img, int w, int h, float[] gx, float[] gy)
    {
        for (int y = 1; y < h - 1; y++)
        {
            int row = y * w;
            for (int x = 1; x < w - 1; x++)
            {
                int idx = row + x;
                gx[idx] = 0.5f * (img[idx + 1] - img[idx - 1]);
                gy[idx] = 0.5f * (img[idx + w] - img[idx - w]);
            }
        }
    }

    private static float SampleBilinear(float[] img, int w, int h, float x, float y)
    {
        int x0 = (int)x;
        int y0 = (int)y;
        int x1 = Math.Min(x0 + 1, w - 1);
        int y1 = Math.Min(y0 + 1, h - 1);
        float fx = x - x0;
        float fy = y - y0;

        float v00 = img[y0 * w + x0];
        float v10 = img[y0 * w + x1];
        float v01 = img[y1 * w + x0];
        float v11 = img[y1 * w + x1];

        float top = v00 + fx * (v10 - v00);
        float bot = v01 + fx * (v11 - v01);
        return top + fy * (bot - top);
    }

    private static SimilarityTransform ToCentered(SimilarityTransform t, float cx, float cy)
    {
        // W(x) = A x - B y + Tx -> in centered coords xc = x - cx, yc = y - cy:
        // x' - cx = A xc - B yc + (A cx - B cy + Tx - cx)
        float txC = t.A * cx - t.B * cy + t.Tx - cx;
        float tyC = t.B * cx + t.A * cy + t.Ty - cy;
        return new SimilarityTransform(t.A, t.B, txC, tyC);
    }

    private static SimilarityTransform FromCentered(SimilarityTransform tC, float cx, float cy)
    {
        float tx = tC.Tx + cx - (tC.A * cx - tC.B * cy);
        float ty = tC.Ty + cy - (tC.B * cx + tC.A * cy);
        return new SimilarityTransform(tC.A, tC.B, tx, ty);
    }

    private static List<(float[] Data, int W, int H)> BuildGaussianPyramid(float[] baseImg, int w, int h, int levels)
    {
        var pyr = new List<(float[] Data, int W, int H)>(levels) { (baseImg, w, h) };
        float[] cur = baseImg;
        int cw = w, ch = h;

        for (int l = 1; l < levels; l++)
        {
            if (cw < 32 || ch < 32)
            {
                break;
            }

            (float[] next, int nw, int nh) = Downsample2x(cur, cw, ch);
            pyr.Add((next, nw, nh));
            cur = next;
            cw = nw;
            ch = nh;
        }

        return pyr;
    }

    internal static (float[] Data, int W, int H) Downsample2x(float[] src, int w, int h)
    {
        // 5-tap separable Gaussian blur [1, 4, 6, 4, 1] / 16 then 2x decimate
        float[] tmp = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                float s =
                    src[row + Math.Clamp(x - 2, 0, w - 1)] * 1f +
                    src[row + Math.Clamp(x - 1, 0, w - 1)] * 4f +
                    src[row + x] * 6f +
                    src[row + Math.Clamp(x + 1, 0, w - 1)] * 4f +
                    src[row + Math.Clamp(x + 2, 0, w - 1)] * 1f;
                tmp[row + x] = s * (1f / 16f);
            }
        }

        int nw = w / 2;
        int nh = h / 2;
        float[] dst = new float[nw * nh];
        for (int ny = 0; ny < nh; ny++)
        {
            int sy = ny * 2;
            int r0 = Math.Clamp(sy - 2, 0, h - 1) * w;
            int r1 = Math.Clamp(sy - 1, 0, h - 1) * w;
            int r2 = sy * w;
            int r3 = Math.Clamp(sy + 1, 0, h - 1) * w;
            int r4 = Math.Clamp(sy + 2, 0, h - 1) * w;

            int dstRow = ny * nw;
            for (int nx = 0; nx < nw; nx++)
            {
                int sx = nx * 2;
                dst[dstRow + nx] = (
                    tmp[r0 + sx] * 1f +
                    tmp[r1 + sx] * 4f +
                    tmp[r2 + sx] * 6f +
                    tmp[r3 + sx] * 4f +
                    tmp[r4 + sx] * 1f) * (1f / 16f);
            }
        }

        return (dst, nw, nh);
    }

    private static bool Invert4x4(double[] m, out double[] inv)
    {
        inv = new double[16];
        double[,] aug = new double[4, 8];
        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                aug[r, c] = m[r * 4 + c];
            }
            aug[r, 4 + r] = 1.0;
        }

        for (int col = 0; col < 4; col++)
        {
            int pivot = col;
            double maxVal = Math.Abs(aug[col, col]);
            for (int r = col + 1; r < 4; r++)
            {
                double val = Math.Abs(aug[r, col]);
                if (val > maxVal)
                {
                    maxVal = val;
                    pivot = r;
                }
            }

            if (maxVal < 1e-12)
            {
                return false;
            }

            if (pivot != col)
            {
                for (int c = 0; c < 8; c++)
                {
                    (aug[col, c], aug[pivot, c]) = (aug[pivot, c], aug[col, c]);
                }
            }

            double diag = aug[col, col];
            for (int c = 0; c < 8; c++)
            {
                aug[col, c] /= diag;
            }

            for (int r = 0; r < 4; r++)
            {
                if (r == col) continue;
                double factor = aug[r, col];
                for (int c = 0; c < 8; c++)
                {
                    aug[r, c] -= factor * aug[col, c];
                }
            }
        }

        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
            {
                inv[r * 4 + c] = aug[r, 4 + c];
            }
        }

        return true;
    }
}

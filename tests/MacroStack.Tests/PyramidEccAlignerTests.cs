using MacroStack.Imaging.Alignment;

namespace MacroStack.Tests;

public sealed class PyramidEccAlignerTests
{
    [Fact]
    public void EstimatePairwise_RecoversSubpixelTranslationAndScale()
    {
        const int w = 240;
        const int h = 180;
        float[] tpl = CreateTexturedPattern(w, h);

        // Ground-truth transform from template -> target (simulate focus breathing + slight shift)
        float trueScale = 1.02f;
        float trueTx = 2.4f;
        float trueTy = -1.7f;
        var truth = new SimilarityTransform(trueScale, 0f, trueTx, trueTy);

        float[] tgt = WarpImage(tpl, w, h, truth.Invert());

        var aligner = new PyramidEccAligner { PyramidLevels = 3, MaxIterationsPerLevel = 30 };
        SimilarityTransform estimated = aligner.EstimatePairwise(tpl, tgt, w, h);

        Assert.InRange(estimated.Scale, trueScale - 0.005f, trueScale + 0.005f);
        Assert.InRange(estimated.Tx, trueTx - 0.35f, trueTx + 0.35f);
        Assert.InRange(estimated.Ty, trueTy - 0.35f, trueTy + 0.35f);
    }

    [Fact]
    public void ComputeCommonValidBounds_ShrinksToValidInterior()
    {
        var transforms = new[]
        {
            SimilarityTransform.Identity,
            new SimilarityTransform(1.03f, 0f, -10f, -6f),
            new SimilarityTransform(0.98f, 0f, 8f, 4f)
        };

        (int x, int y, int w, int h) = SimilarityTransform.ComputeCommonValidBounds(transforms, 1000, 800, safetyMargin: 2);
        Assert.True(x > 0);
        Assert.True(y > 0);
        Assert.True(w < 1000);
        Assert.True(h < 800);
    }

    private static float[] CreateTexturedPattern(int w, int h)
    {
        float[] img = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                float gx = (x - w * 0.5f) / 35f;
                float gy = (y - h * 0.5f) / 35f;
                float env = MathF.Exp(-(gx * gx + gy * gy) * 0.25f);
                float val = 0.5f + 0.3f * env * (MathF.Sin(x * 0.23f) * MathF.Cos(y * 0.19f) + 0.5f * MathF.Sin((x + y) * 0.13f));
                img[y * w + x] = Math.Clamp(val, 0f, 1f);
            }
        }
        return img;
    }

    private static float[] WarpImage(float[] src, int w, int h, SimilarityTransform dstToSrc)
    {
        float[] dst = new float[w * h];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                (float sx, float sy) = dstToSrc.Apply(x, y);
                int x0 = Math.Clamp((int)MathF.Floor(sx), 0, w - 2);
                int y0 = Math.Clamp((int)MathF.Floor(sy), 0, h - 2);
                float fx = Math.Clamp(sx - x0, 0f, 1f);
                float fy = Math.Clamp(sy - y0, 0f, 1f);

                float v00 = src[y0 * w + x0];
                float v10 = src[y0 * w + x0 + 1];
                float v01 = src[(y0 + 1) * w + x0];
                float v11 = src[(y0 + 1) * w + x0 + 1];

                dst[y * w + x] = (v00 * (1 - fx) + v10 * fx) * (1 - fy) + (v01 * (1 - fx) + v11 * fx) * fy;
            }
        }
        return dst;
    }
}

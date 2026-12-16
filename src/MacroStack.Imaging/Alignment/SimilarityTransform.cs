namespace MacroStack.Imaging.Alignment;

/// <summary>
/// 2D similarity transform (isotropic scale + rotation + translation) mapping
/// reference coordinates (x, y) -> target frame coordinates (x', y'):
///   x' = A * x - B * y + Tx
///   y' = B * x + A * y + Ty
/// where A = s * cos(theta), B = s * sin(theta).
/// </summary>
public readonly record struct SimilarityTransform(float A, float B, float Tx, float Ty)
{
    public static readonly SimilarityTransform Identity = new(1f, 0f, 0f, 0f);

    public float Scale => MathF.Sqrt(A * A + B * B);
    public float RotationRadians => MathF.Atan2(B, A);

    public (float X, float Y) Apply(float x, float y)
        => (A * x - B * y + Tx, B * x + A * y + Ty);

    /// <summary>
    /// Returns the composition outer(inner(p)).
    /// </summary>
    public static SimilarityTransform Compose(SimilarityTransform outer, SimilarityTransform inner)
    {
        float a = outer.A * inner.A - outer.B * inner.B;
        float b = outer.B * inner.A + outer.A * inner.B;
        float tx = outer.A * inner.Tx - outer.B * inner.Ty + outer.Tx;
        float ty = outer.B * inner.Tx + outer.A * inner.Ty + outer.Ty;
        return new SimilarityTransform(a, b, tx, ty);
    }

    public SimilarityTransform Invert()
    {
        float det = A * A + B * B;
        if (det < 1e-10f)
        {
            return Identity;
        }

        float invA = A / det;
        float invB = -B / det;
        float invTx = -(invA * Tx - invB * Ty);
        float invTy = -(invB * Tx + invA * Ty);
        return new SimilarityTransform(invA, invB, invTx, invTy);
    }

    /// <summary>
    /// Scales translation components when moving between proxy resolution and full resolution.
    /// </summary>
    public SimilarityTransform WithScaledTranslation(float scaleFactor)
        => new(A, B, Tx * scaleFactor, Ty * scaleFactor);

    /// <summary>
    /// Computes the largest axis-aligned rectangle in reference space that remains inside
    /// valid bounds [0..width-1, 0..height-1] across every warped frame.
    /// </summary>
    public static (int X, int Y, int Width, int Height) ComputeCommonValidBounds(
        IReadOnlyList<SimilarityTransform> refToFrameTransforms,
        int width,
        int height,
        int safetyMargin = 2)
    {
        float minX = safetyMargin;
        float minY = safetyMargin;
        float maxX = width - 1 - safetyMargin;
        float maxY = height - 1 - safetyMargin;

        foreach (SimilarityTransform refToFrame in refToFrameTransforms)
        {
            SimilarityTransform frameToRef = refToFrame.Invert();
            // Project frame's 4 edges back to reference space and take conservative inner rect
            (float x00, float y00) = frameToRef.Apply(0, 0);
            (float x10, float y10) = frameToRef.Apply(width - 1, 0);
            (float x01, float y01) = frameToRef.Apply(0, height - 1);
            (float x11, float y11) = frameToRef.Apply(width - 1, height - 1);

            float left = MathF.Max(x00, x01) + safetyMargin;
            float right = MathF.Min(x10, x11) - safetyMargin;
            float top = MathF.Max(y00, y10) + safetyMargin;
            float bottom = MathF.Min(y01, y11) - safetyMargin;

            minX = MathF.Max(minX, left);
            minY = MathF.Max(minY, top);
            maxX = MathF.Min(maxX, right);
            maxY = MathF.Min(maxY, bottom);
        }

        int ix = (int)MathF.Ceiling(minX);
        int iy = (int)MathF.Ceiling(minY);
        int iw = (int)MathF.Floor(maxX) - ix + 1;
        int ih = (int)MathF.Floor(maxY) - iy + 1;

        if (iw <= 0 || ih <= 0)
        {
            return (0, 0, width, height);
        }

        return (ix, iy, iw, ih);
    }
}

using ExifLibrary;

namespace MacroStack.Imaging.Metadata;

/// <summary>
/// Copies EXIF metadata (camera model, lens, ISO, aperture, shutter speed, timestamps)
/// from the middle reference JPEG to the merged focus-stacked output JPEG.
/// </summary>
public static class ExifCopier
{
    public static Task CopyExifAsync(
        string sourceReferenceJpeg,
        string destinationJpegPath,
        int outputWidth,
        int outputHeight,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            ImageFile src = ImageFile.FromFile(sourceReferenceJpeg);
            if (src.Properties.Count == 0)
            {
                return;
            }

            ImageFile dst = ImageFile.FromFile(destinationJpegPath);
            dst.Properties.Clear();
            foreach (ExifProperty prop in src.Properties)
            {
                // Skip orientation since pixels are already auto-oriented during ingest,
                // and skip thumbnail dimensions so it doesn't show stale single-plane metadata
                if (prop.Tag is ExifTag.Orientation or ExifTag.ThumbnailImageWidth or ExifTag.ThumbnailImageLength)
                {
                    continue;
                }

                dst.Properties.Add(prop);
            }

            ReplaceTag(dst, ExifTag.Orientation, Orientation.Normal);
            ReplaceTag(dst, ExifTag.PixelXDimension, (uint)outputWidth);
            ReplaceTag(dst, ExifTag.PixelYDimension, (uint)outputHeight);
            ReplaceTag(dst, ExifTag.Software, "MacroStack (C# Tiled Laplacian Focus Stacker)");

            string tempOut = destinationJpegPath + ".exif.tmp";
            dst.Save(tempOut);
            File.Move(tempOut, destinationJpegPath, overwrite: true);
        }, cancellationToken);
    }

    private static void ReplaceTag<T>(ImageFile file, ExifTag tag, T value)
    {
        for (int i = file.Properties.Count - 1; i >= 0; i--)
        {
            if (file.Properties[i].Tag == tag)
            {
                file.Properties.RemoveAt(i);
            }
        }

        if (value is Orientation orient)
        {
            file.Properties.Add(tag, orient);
        }
        else if (value is uint uVal)
        {
            file.Properties.Add(tag, uVal);
        }
        else if (value is string sVal)
        {
            file.Properties.Add(tag, sVal);
        }
    }
}

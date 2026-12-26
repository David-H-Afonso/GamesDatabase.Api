using SkiaSharp;

namespace GamesDatabase.Api.Application.Services;

internal sealed record ArtworkQuality(int Width, int Height, long VisiblePixels, bool Transparent, byte[]? CoverColors)
{
    private const int Columns = 12;
    private const int Rows = 18;

    public static ArtworkQuality? Measure(string role, SKBitmap bitmap)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        var ratio = (double)width / height;
        return role switch
        {
            "cover" when width >= 200 && ratio is >= 0.45 and <= 0.95 => new(width, height, (long)width * height, false, SampleColors(bitmap)),
            "hero" when width >= 600 && ratio >= 1.4 => new(width, height, (long)width * height, false, null),
            "logo" when width >= 200 && height >= 60 => MeasureLogo(bitmap),
            "icon" when width >= 16 && height >= 16 => MeasureLogo(bitmap),
            _ => null
        };
    }

    /// <summary>The same size rules for a catalog that publishes dimensions. Transparency stays unknown.</summary>
    public static ArtworkQuality? Published(string role, int width, int height)
    {
        if (width <= 0 || height <= 0) return null;
        var ratio = (double)width / height;
        var valid = role switch
        {
            "cover" => width >= 200 && ratio is >= 0.45 and <= 0.95,
            "hero" => width >= 600 && ratio >= 1.4,
            "logo" => width >= 200 && height >= 60,
            "icon" => width >= 16 && height >= 16,
            _ => false
        };
        return valid ? new(width, height, (long)width * height, false, null) : null;
    }

    private static ArtworkQuality? MeasureLogo(SKBitmap bitmap)
    {
        var pixels = bitmap.GetPixelSpan();
        var left = bitmap.Width;
        var top = bitmap.Height;
        var right = -1;
        var bottom = -1;
        var transparent = false;
        for (var y = 0; y < bitmap.Height; y++)
        {
            var row = pixels.Slice(y * bitmap.RowBytes, bitmap.Width * 4);
            for (var x = 0; x < bitmap.Width; x++)
            {
                if (row[x * 4 + 3] < 16) { transparent = true; continue; }
                left = Math.Min(left, x);
                right = Math.Max(right, x);
                top = Math.Min(top, y);
                bottom = y;
            }
        }
        if (right < left) return null;
        return new(bitmap.Width, bitmap.Height, (long)(right - left + 1) * (bottom - top + 1), transparent, null);
    }

    public bool BetterThan(ArtworkQuality other) =>
        Transparent != other.Transparent ? Transparent : VisiblePixels > other.VisiblePixels;

    private static byte[] SampleColors(SKBitmap bitmap)
    {
        // A small box-sampled color grid is enough for comparison. Cache no image bytes.
        const int steps = 8;
        var colors = new byte[Columns * Rows * 3];
        var pixels = bitmap.GetPixelSpan();
        for (var y = 0; y < Rows; y++)
            for (var x = 0; x < Columns; x++)
            {
                var blue = 0;
                var green = 0;
                var red = 0;
                for (var sy = 0; sy < steps; sy++)
                    for (var sx = 0; sx < steps; sx++)
                    {
                        var py = ((y * steps + sy) * 2 + 1) * bitmap.Height / (Rows * steps * 2);
                        var px = ((x * steps + sx) * 2 + 1) * bitmap.Width / (Columns * steps * 2);
                        var offset = py * bitmap.RowBytes + px * 4;
                        blue += pixels[offset]; green += pixels[offset + 1]; red += pixels[offset + 2];
                    }
                var cell = (y * Columns + x) * 3;
                colors[cell] = (byte)(blue / (steps * steps));
                colors[cell + 1] = (byte)(green / (steps * steps));
                colors[cell + 2] = (byte)(red / (steps * steps));
            }
        return colors;
    }

    public bool MatchesCover(ArtworkQuality original)
    {
        if (CoverColors is not { } candidate || original.CoverColors is not { } reference
            || Math.Abs((double)Width / Height - (double)original.Width / original.Height) > 0.08) return false;

        // Allow small crops and repositioning of the same art, while rejecting
        // different compositions (including other editions on the same game page).
        for (var step = -2; step <= 2; step++)
            for (var dy = -2; dy <= 2; dy++)
                for (var dx = -2; dx <= 2; dx++)
                {
                    var scale = 1 + step * 0.04;
                    var error = 0d;
                    var count = 0;
                    for (var y = 2; y < Rows - 2; y++)
                        for (var x = 2; x < Columns - 2; x++)
                        {
                            var tx = (x - (Columns - 1) / 2d + dx) / scale + (Columns - 1) / 2d;
                            var ty = (y - (Rows - 1) / 2d + dy) / scale + (Rows - 1) / 2d;
                            if (tx < 0 || tx >= Columns - 1 || ty < 0 || ty >= Rows - 1) continue;
                            var ix = (int)tx;
                            var iy = (int)ty;
                            var fx = tx - ix;
                            var fy = ty - iy;
                            var desired = (y * Columns + x) * 3;
                            var actual = (iy * Columns + ix) * 3;
                            for (var channel = 0; channel < 3; channel++)
                            {
                                var top = candidate[actual + channel] * (1 - fx) + candidate[actual + channel + 3] * fx;
                                var bottom = candidate[actual + channel + Columns * 3] * (1 - fx) + candidate[actual + channel + (Columns + 1) * 3] * fx;
                                error += Math.Abs(reference[desired + channel] - (top * (1 - fy) + bottom * fy));
                            }
                            count += 3;
                        }
                    if (count >= 300 && error / count <= 20) return true;
                }
        return false;
    }
}

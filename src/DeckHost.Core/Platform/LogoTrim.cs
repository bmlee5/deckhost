using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace DeckHost.Core.Platform;

/// <summary>
/// Store apps hand out their Start-tile logo: a small glyph centred in a mostly transparent square (Calculator and
/// Outlook use ~35% of the width), so next to desktop exe icons they look tiny. This crops to the visible pixels and
/// re-centres them so every app's mark fills about the same share of its tile.
/// </summary>
public static class LogoTrim
{
    /// <summary>Share of the output square the visible mark should span (desktop icons are about this full).</summary>
    public const double Fill = 0.88;
    private const byte AlphaThreshold = 16;

    /// <summary>
    /// The square region of the source to scale into the output, centred on the visible pixels; may extend past the
    /// image (that part is transparent). Null when nothing is visible.
    /// </summary>
    public static (double X, double Y, double Side)? ContentSquare(byte[] bgra, int width, int height, double fill = Fill)
    {
        int minX = width, minY = height, maxX = -1, maxY = -1;
        for (var y = 0; y < height; y++)
        {
            var row = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                if (bgra[row + x * 4 + 3] <= AlphaThreshold) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        if (maxX < 0) return null;
        double w = maxX - minX + 1, h = maxY - minY + 1;
        var side = Math.Max(w, h) / fill;
        var cx = minX + w / 2;
        var cy = minY + h / 2;
        return (cx - side / 2, cy - side / 2, side);
    }

    /// <summary>
    /// Scales the square region of a straight-alpha BGRA image to size×size (straight alpha out), averaging 4×4
    /// bilinear taps per output pixel in premultiplied space so edges don't get dark fringes.
    /// </summary>
    public static byte[] Resample(byte[] bgra, int width, int height, (double X, double Y, double Side) square, int size)
    {
        var output = new byte[size * size * 4];
        var scale = square.Side / size;
        const int Taps = 4;
        for (var oy = 0; oy < size; oy++)
        for (var ox = 0; ox < size; ox++)
        {
            double b = 0, g = 0, r = 0, a = 0;
            for (var ty = 0; ty < Taps; ty++)
            for (var tx = 0; tx < Taps; tx++)
            {
                var sx = square.X + (ox + (tx + 0.5) / Taps) * scale - 0.5;
                var sy = square.Y + (oy + (ty + 0.5) / Taps) * scale - 0.5;
                Bilinear(bgra, width, height, sx, sy, ref b, ref g, ref r, ref a);
            }
            const double N = Taps * Taps;
            a /= N;
            var o = (oy * size + ox) * 4;
            if (a <= 0.5) continue;
            output[o] = Clamp(b / N * 255 / a);
            output[o + 1] = Clamp(g / N * 255 / a);
            output[o + 2] = Clamp(r / N * 255 / a);
            output[o + 3] = Clamp(a);
        }
        return output;
    }

    private static void Bilinear(byte[] src, int w, int h, double x, double y, ref double b, ref double g, ref double r, ref double a)
    {
        var x0 = (int)Math.Floor(x);
        var y0 = (int)Math.Floor(y);
        var fx = x - x0;
        var fy = y - y0;
        Tap(src, w, h, x0, y0, (1 - fx) * (1 - fy), ref b, ref g, ref r, ref a);
        Tap(src, w, h, x0 + 1, y0, fx * (1 - fy), ref b, ref g, ref r, ref a);
        Tap(src, w, h, x0, y0 + 1, (1 - fx) * fy, ref b, ref g, ref r, ref a);
        Tap(src, w, h, x0 + 1, y0 + 1, fx * fy, ref b, ref g, ref r, ref a);
    }

    private static void Tap(byte[] src, int w, int h, int x, int y, double weight, ref double b, ref double g, ref double r, ref double a)
    {
        if (weight <= 0 || x < 0 || y < 0 || x >= w || y >= h) return;   // outside the image: transparent
        var i = (y * w + x) * 4;
        var alpha = src[i + 3] * weight;
        a += alpha;
        b += src[i] / 255.0 * alpha;
        g += src[i + 1] / 255.0 * alpha;
        r += src[i + 2] / 255.0 * alpha;
    }

    private static byte Clamp(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);

    /// <summary>PNG in, trimmed and re-centred size×size PNG out; the input unchanged if it can't be read.</summary>
    public static byte[] Normalize(byte[] png, int size)
    {
        try
        {
            using var input = new InMemoryRandomAccessStream();
            input.WriteAsync(png.AsBuffer()).AsTask().GetAwaiter().GetResult();
            input.Seek(0);
            var decoder = BitmapDecoder.CreateAsync(input).AsTask().GetAwaiter().GetResult();
            int width = (int)decoder.PixelWidth, height = (int)decoder.PixelHeight;
            if (width is < 1 or > 1024 || height is < 1 or > 1024) return png;
            var pixels = decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult().DetachPixelData();
            if (ContentSquare(pixels, width, height) is not { } square) return png;
            var scaled = Resample(pixels, width, height, square, size);

            using var output = new InMemoryRandomAccessStream();
            var encoder = BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output).AsTask().GetAwaiter().GetResult();
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)size, (uint)size, 96, 96, scaled);
            encoder.FlushAsync().AsTask().GetAwaiter().GetResult();
            var bytes = new byte[output.Size];
            output.Seek(0);
            output.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None).AsTask().GetAwaiter().GetResult();
            return bytes;
        }
        catch (Exception)
        {
            return png;
        }
    }
}

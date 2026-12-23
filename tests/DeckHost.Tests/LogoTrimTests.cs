using System.Runtime.InteropServices.WindowsRuntime;
using DeckHost.Core.Platform;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace DeckHost.Tests;

public sealed class LogoTrimTests
{
    /// <summary>A transparent canvas with an opaque red block, like a Start-tile logo.</summary>
    private static byte[] Canvas(int size, int x, int y, int w, int h)
    {
        var px = new byte[size * size * 4];
        for (var yy = y; yy < y + h; yy++)
            for (var xx = x; xx < x + w; xx++)
            {
                var i = (yy * size + xx) * 4;
                px[i + 2] = 255;
                px[i + 3] = 255;
            }
        return px;
    }

    private static (int W, int H) Visible(byte[] px, int size)
    {
        int minX = size, minY = size, maxX = -1, maxY = -1;
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
                if (px[(y * size + x) * 4 + 3] > 128) { minX = Math.Min(minX, x); maxX = Math.Max(maxX, x); minY = Math.Min(minY, y); maxY = Math.Max(maxY, y); }
        return (maxX - minX + 1, maxY - minY + 1);
    }

    [Fact]
    public void Square_is_centred_on_the_visible_pixels_with_the_fill_margin()
    {
        var sq = LogoTrim.ContentSquare(Canvas(150, 50, 40, 44, 66), 150, 150)!.Value;
        Assert.Equal(66 / LogoTrim.Fill, sq.Side, 3);
        Assert.Equal(50 + 22 - sq.Side / 2, sq.X, 3);
        Assert.Equal(40 + 33 - sq.Side / 2, sq.Y, 3);
        Assert.Null(LogoTrim.ContentSquare(new byte[10 * 10 * 4], 10, 10));
    }

    [Fact]
    public void A_small_centred_mark_is_enlarged_to_fill_the_output_and_stays_opaque_red()
    {
        var src = Canvas(150, 50, 50, 50, 50);                        // 33% of the width, like Outlook's tile
        var sq = LogoTrim.ContentSquare(src, 150, 150)!.Value;
        var outPx = LogoTrim.Resample(src, 150, 150, sq, 96);
        var (w, h) = Visible(outPx, 96);
        Assert.InRange(w, 82, 87);                                     // 0.88 × 96 ≈ 84
        Assert.InRange(h, 82, 87);
        var centre = (48 * 96 + 48) * 4;
        Assert.Equal([0, 0, 255, 255], outPx[centre..(centre + 4)]);
        Assert.Equal(0, outPx[3]);                                     // corner stays transparent
    }

    [Fact]
    public void A_mark_touching_the_edge_is_padded_not_cut()
    {
        var src = Canvas(64, 0, 0, 64, 64);                            // full-bleed square
        var sq = LogoTrim.ContentSquare(src, 64, 64)!.Value;
        var outPx = LogoTrim.Resample(src, 64, 64, sq, 96);
        var (w, _) = Visible(outPx, 96);
        Assert.InRange(w, 82, 87);
        Assert.Equal(0, outPx[3]);
    }

    [Fact]
    public void Normalize_round_trips_through_png_and_leaves_garbage_alone()
    {
        var png = Encode(Canvas(150, 55, 55, 40, 40), 150);
        var result = LogoTrim.Normalize(png, 96);
        var (px, size) = Decode(result);
        Assert.Equal(96, size);
        var (w, _) = Visible(px, 96);
        Assert.InRange(w, 82, 87);

        byte[] junk = [0x89, (byte)'P', 1, 2, 3];
        Assert.Same(junk, LogoTrim.Normalize(junk, 96));
    }

    private static byte[] Encode(byte[] bgra, int size)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream).AsTask().GetAwaiter().GetResult();
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)size, (uint)size, 96, 96, bgra);
        encoder.FlushAsync().AsTask().GetAwaiter().GetResult();
        var bytes = new byte[stream.Size];
        stream.Seek(0);
        stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None).AsTask().GetAwaiter().GetResult();
        return bytes;
    }

    private static (byte[] Pixels, int Size) Decode(byte[] png)
    {
        using var stream = new InMemoryRandomAccessStream();
        stream.WriteAsync(png.AsBuffer()).AsTask().GetAwaiter().GetResult();
        stream.Seek(0);
        var decoder = BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
        var px = decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask().GetAwaiter().GetResult().DetachPixelData();
        return (px, (int)decoder.PixelWidth);
    }
}

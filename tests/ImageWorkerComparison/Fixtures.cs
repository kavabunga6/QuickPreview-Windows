using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal sealed record Fixture(string Path, string Name, int Width, int Height, IReadOnlyList<PixelSample>? Samples = null);
internal sealed record PixelSample(int X, int Y, byte B, byte G, byte R, byte A);

// Original generators retained from PngPerformanceSmoke, so the input shape is
// identical to the existing C# PNG regression. No user images are accessed.
internal static class Fixtures
{
    internal static Fixture[] Create(string root) => new[]
    {
        WriteScreenshot(System.IO.Path.Combine(root, "Screenshot-like-302x380.png"), 302, 380),
        WriteScreenshot(System.IO.Path.Combine(root, "Screenshot-like-1920x1080.png"), 1920, 1080),
        WritePixels(System.IO.Path.Combine(root, "Detailed-alpha-1920x1080.png"), 1920, 1080, detailed: true),
        WritePixels(System.IO.Path.Combine(root, "Gradient-alpha-4000x3000.png"), 4000, 3000, detailed: false)
    };

    internal static Fixture WriteScreenshot(string path, int width, int height)
    {
        var drawing = new DrawingVisual();
        using (var context = drawing.RenderOpen())
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromRgb(242, 242, 246)), null, new Rect(0, 0, width, height));
            var scale = Math.Max(0.01, Math.Min(width / 302d, height / 380d));
            context.PushTransform(new ScaleTransform(scale, scale));
            context.DrawRoundedRectangle(Brushes.White, new Pen(new SolidColorBrush(Color.FromRgb(216, 216, 222)), 1), new Rect(12, 12, 278, 356), 14, 14);
            context.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(232, 232, 237)), null, new Rect(28, 29, 246, 36), 8, 8);
            context.DrawText(new FormattedText("Preview screenshot", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 14, Brushes.Black, 1), new Point(43, 36));
            for (var row = 0; row < 7; row++)
            {
                var y = 86 + row * 32;
                context.DrawRoundedRectangle(new SolidColorBrush(row % 2 == 0 ? Color.FromRgb(228, 230, 238) : Color.FromRgb(246, 246, 249)),
                    null, new Rect(28, y, 246, 25), 5, 5);
                context.DrawText(new FormattedText("Original row " + (row + 1), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface("Segoe UI"), 10, Brushes.DimGray, 1), new Point(38, y + 5));
            }
            context.DrawRoundedRectangle(new SolidColorBrush(Color.FromRgb(0, 122, 255)), null, new Rect(183, 327, 90, 26), 6, 6);
            context.Pop();
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(drawing);
        WritePng(bitmap, path);
        return new Fixture(path, System.IO.Path.GetFileNameWithoutExtension(path), width, height);
    }

    private static Fixture WritePixels(string path, int width, int height, bool detailed)
    {
        var pixels = new byte[width * height * 4];
        uint state = 0xC0FFEEu;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            var grain = detailed ? (int)(state & 31) : 0;
            var offset = (y * width + x) * 4;
            pixels[offset] = (byte)(48 + x * 96 / width + grain);
            pixels[offset + 1] = (byte)(32 + y * 144 / height + grain);
            pixels[offset + 2] = (byte)(64 + (x + y) * 96 / (width + height) + grain);
            pixels[offset + 3] = detailed ? (byte)255 : (byte)(64 + x * 191 / (width - 1));
        }
        var samples = new[]
        {
            new PixelSample(0, 0, 37, 94, 231, 255),
            new PixelSample(width / 4, height / 3, 236, 144, 22, 128),
            new PixelSample(width / 2, height / 2, 200, 60, 80, 64),
            new PixelSample(width - 1, height - 1, 255, 255, 255, 0)
        };
        foreach (var sample in samples)
        {
            var offset = (sample.Y * width + sample.X) * 4;
            pixels[offset] = sample.B; pixels[offset + 1] = sample.G;
            pixels[offset + 2] = sample.R; pixels[offset + 3] = sample.A;
        }
        WritePng(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4), path);
        return new Fixture(path, System.IO.Path.GetFileNameWithoutExtension(path), width, height, samples);
    }

    internal static Fixture WritePalette(string root)
    {
        var path = System.IO.Path.Combine(root, "Palette-alpha.png");
        WritePng(BitmapSource.Create(3, 1, 96, 96, PixelFormats.Indexed8,
            new BitmapPalette(new[] { Colors.Red, Color.FromArgb(128, 0, 255, 0), Color.FromArgb(0, 0, 0, 255) }),
            new byte[] { 0, 1, 2 }, 3), path);
        return new(path, "Palette-alpha", 3, 1, new[]
        {
            new PixelSample(0,0,0,0,255,255), new PixelSample(1,0,0,255,0,128), new PixelSample(2,0,255,0,0,0)
        });
    }

    internal static Fixture WriteGray16(string root)
    {
        var path = System.IO.Path.Combine(root, "Gray16.png");
        var pixels = new byte[6];
        BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(2), 32768);
        BinaryPrimitives.WriteUInt16LittleEndian(pixels.AsSpan(4), 65535);
        WritePng(BitmapSource.Create(3, 1, 96, 96, PixelFormats.Gray16, null, pixels, 6), path);
        return new(path, "Gray16", 3, 1, new[] { new PixelSample(0,0,0,0,0,255), new PixelSample(2,0,255,255,255,255) });
    }

    internal static Fixture WriteRotated(string root, ushort orientation)
    {
        var path = System.IO.Path.Combine(root, $"EXIF-{orientation} С ПРОБЕЛАМИ.png");
        var sourceSamples = new[]
        {
            new PixelSample(0,0,0,0,255,255), new PixelSample(1,0,255,255,0,128),
            new PixelSample(2,0,0,255,0,255), new PixelSample(0,1,255,0,0,255),
            new PixelSample(1,1,255,0,255,0), new PixelSample(2,1,0,255,255,255)
        };
        var pixels = sourceSamples.SelectMany(sample => new[] { sample.B, sample.G, sample.R, sample.A }).ToArray();
        WritePng(BitmapSource.Create(3, 2, 96, 96, PixelFormats.Bgra32, null, pixels, 12), path);
        var source = File.ReadAllBytes(path);
        var tiff = new byte[] { 73,73,42,0,8,0,0,0,1,0,18,1,3,0,1,0,0,0,6,0,0,0,0,0,0,0 };
        tiff[18] = (byte)orientation;
        var chunk = new byte[tiff.Length + 12];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)tiff.Length);
        new byte[] { 101,88,73,102 }.CopyTo(chunk, 4);
        tiff.CopyTo(chunk.AsSpan(8));
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + tiff.Length), Crc(chunk.AsSpan(4, 4 + tiff.Length)));
        using (var output = File.Create(path)) { output.Write(source.AsSpan(0,33)); output.Write(chunk); output.Write(source.AsSpan(33)); }
        var mapped = sourceSamples.Select(sample =>
        {
            var (x, y) = orientation switch
            {
                2 => (2-sample.X, sample.Y), 3 => (2-sample.X, 1-sample.Y), 4 => (sample.X, 1-sample.Y),
                5 => (sample.Y, sample.X), 6 => (1-sample.Y, sample.X),
                7 => (1-sample.Y, 2-sample.X), 8 => (sample.Y, 2-sample.X),
                _ => (sample.X, sample.Y)
            };
            return sample with { X=x, Y=y };
        }).ToArray();
        return new(path, "EXIF " + orientation + " Unicode", orientation >= 5 ? 2 : 3, orientation >= 5 ? 3 : 2, mapped);
    }

    internal static string WriteDownsampled(string root)
    {
        var fixture = WritePixels(System.IO.Path.Combine(root, "Original-24MP.png"), 6000, 4000, detailed: false);
        return fixture.Path;
    }

    internal static string WriteThin(string root)
    {
        var path = System.IO.Path.Combine(root, "Original-thin.png");
        WritePng(BitmapSource.Create(1, 32768, 96, 96, PixelFormats.Bgra32, null, new byte[32768 * 4], 4), path);
        return path;
    }

    internal static string WriteOversized(string root)
    {
        var path = System.IO.Path.Combine(root, "Oversize-400MP.png");
        _ = WriteScreenshot(path, 1, 1);
        var bytes = File.ReadAllBytes(path);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16), 20_000);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), 20_000);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29), Crc(bytes.AsSpan(12,17)));
        File.WriteAllBytes(path, bytes);
        return path;
    }

    internal static void WritePng(BitmapSource source, string path)
    {
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(source));
        using var output = File.Create(path); encoder.Save(output);
    }

    internal static void CheckPixels(BitmapSource bitmap, Fixture fixture)
    {
        if (bitmap.PixelWidth != fixture.Width || bitmap.PixelHeight != fixture.Height || !bitmap.IsFrozen)
            throw new InvalidDataException($"Wrong or mutable bitmap for {fixture.Name}");
        if (fixture.Samples is null) return;
        BitmapSource converted = bitmap.Format == PixelFormats.Pbgra32 ? bitmap : new FormatConvertedBitmap(bitmap, PixelFormats.Pbgra32, null, 0);
        var pixel = new byte[4];
        foreach (var sample in fixture.Samples)
        {
            converted.CopyPixels(new Int32Rect(sample.X, sample.Y, 1, 1), pixel, 4, 0);
            var expected = new[] { sample.B * sample.A / 255d, sample.G * sample.A / 255d, sample.R * sample.A / 255d };
            if (pixel[3] != sample.A || Enumerable.Range(0, 3).Any(channel => Math.Abs(pixel[channel] - expected[channel]) > 1))
                throw new InvalidDataException($"Color/alpha differs at {fixture.Name} {sample.X},{sample.Y}: {string.Join(',', pixel)}");
        }
    }

    internal static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static uint Crc(ReadOnlySpan<byte> bytes)
    {
        var value = uint.MaxValue;
        foreach (var item in bytes)
        {
            value ^= item;
            for (var bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
        }
        return ~value;
    }
}

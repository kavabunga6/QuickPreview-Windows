using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QuickPreview;

/// <summary>Transfers bounded, decoded pixels without compressing and decoding another PNG.</summary>
internal static class PreviewBitmapTransport
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("QPBGR01\0");
    private const int HeaderBytes = 32;
    internal const long MaximumFileBytes = HeaderBytes + 16_000_000L * 4;

    internal static void Write(BitmapSource image, string directory)
    {
        var (stride, length) = BufferSize(image.PixelWidth, image.PixelHeight);
        BitmapSource pixels = image.Format == PixelFormats.Pbgra32 ? image :
            new FormatConvertedBitmap(image, PixelFormats.Pbgra32, null, 0);
        var bytes = new byte[length];
        pixels.CopyPixels(bytes, stride, 0);
        using var output = new FileStream(Path.Combine(directory, "preview.bgra"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 64 * 1024);
        using var writer = new BinaryWriter(output);
        writer.Write(Magic);
        writer.Write(image.PixelWidth); writer.Write(image.PixelHeight);
        // The previous stripped PNG transport used screen DPI. Preserve that
        // presentation while carrying premultiplied alpha explicitly.
        writer.Write(96d); writer.Write(96d);
        writer.Write(bytes);
    }

    internal static BitmapSource Read(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.SequentialScan);
        if (input.Length < HeaderBytes || input.Length > MaximumFileBytes)
            throw new InvalidDataException("Некорректный размер изображения предпросмотра.");
        using var reader = new BinaryReader(input);
        if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
            throw new InvalidDataException("Некорректный формат изображения предпросмотра.");
        var width = reader.ReadInt32(); var height = reader.ReadInt32();
        var dpiX = reader.ReadDouble(); var dpiY = reader.ReadDouble();
        var (stride, length) = BufferSize(width, height);
        if (!double.IsFinite(dpiX) || !double.IsFinite(dpiY) ||
            dpiX <= 0 || dpiY <= 0 || dpiX > 9600 || dpiY > 9600 ||
            input.Length != HeaderBytes + (long)length)
            throw new InvalidDataException("Некорректные данные изображения предпросмотра.");
        // BitmapSource.Create copies into WIC. Map the verified read-only payload
        // directly so a 10 MP camera JPEG does not also allocate a 40 MB LOH array.
        token.ThrowIfCancellationRequested();
        using var mapped = MemoryMappedFile.CreateFromFile(input, null, 0, MemoryMappedFileAccess.Read,
            HandleInheritability.None, leaveOpen: true);
        using var view = mapped.CreateViewAccessor(0, input.Length, MemoryMappedFileAccess.Read);
        var data = IntPtr.Add(view.SafeMemoryMappedViewHandle.DangerousGetHandle(), HeaderBytes);
        var bitmap = BitmapSource.Create(width, height, dpiX, dpiY, PixelFormats.Pbgra32, null, data, length, stride);
        GC.KeepAlive(view);
        bitmap.Freeze();
        token.ThrowIfCancellationRequested();
        return bitmap;
    }

    private static (int Stride, int Length) BufferSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384 ||
            (long)width * height > 16_000_000)
            throw new NotSupportedException("Изображение превышает предел памяти предпросмотра.");
        return (checked(width * 4), checked(width * height * 4));
    }
}

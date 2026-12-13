using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QuickPreview;

/// <summary>Transfers bounded, decoded pixels without compressing and decoding another PNG.</summary>
internal static class PreviewBitmapTransport
{
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("QPBGR01\0");
    private const int HeaderBytes = 32;
    internal const long MaximumFileBytes = HeaderBytes + 16_000_000L * 4;

    // WIC can write directly into the section that WPF will display. The child
    // receives only a handle to this single, exact-sized anonymous mapping.
    internal sealed class PixelSection : IDisposable
    {
        private MemoryMappedFile? _mapping;
        private int _width, _height;

        [DllImport("kernel32.dll")]
        private static extern bool DuplicateHandle(IntPtr source, SafeMemoryMappedFileHandle mapping,
            SafeProcessHandle target, out IntPtr handle, uint access, bool inherit, uint options);

        internal long Offer(Process child, int width, int height)
        {
            // A WIC decoder may fail mid-copy. A fallback can request a fresh
            // mapping with different dimensions, never reuse incomplete pixels.
            Dispose();
            _width = width;
            _height = height;
            var (_, length) = BufferSize(width, height);
            var handle = IntPtr.Zero;
            try
            {
                _mapping = MemoryMappedFile.CreateNew(null, length, MemoryMappedFileAccess.ReadWrite);
                const uint sectionMapWrite = 2;
                if (!DuplicateHandle(new IntPtr(-1), _mapping.SafeMemoryMappedFileHandle,
                    child.SafeHandle, out handle, sectionMapWrite, false, 0))
                    handle = IntPtr.Zero;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A zero reply requests a bounded binary transfer over the same pipe.
            }
            if (handle == IntPtr.Zero) Dispose();
            return handle.ToInt64();
        }

        // Only called after successful exit and explicit confirmation of CopyPixels.
        internal BitmapSource Read()
        {
            var mapping = _mapping ?? throw new InvalidDataException("Нет буфера декодированного изображения.");
            var (stride, length) = BufferSize(_width, _height);
            BitmapSource bitmap;
            try
            {
                bitmap = Imaging.CreateBitmapSourceFromMemorySection(mapping.SafeMemoryMappedFileHandle.DangerousGetHandle(),
                    _width, _height, PixelFormats.Pbgra32, stride, 0);
                // The native bitmap owns its view independently of the mapping handle.
                GC.KeepAlive(mapping);
            }
            catch (Exception ex) when (ex is NotSupportedException or COMException or ArgumentException)
            {
                using var view = mapping.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
                bitmap = BitmapSource.Create(_width, _height, 96, 96, PixelFormats.Pbgra32, null,
                    view.SafeMemoryMappedViewHandle.DangerousGetHandle(), length, stride);
                GC.KeepAlive(view);
            }
            bitmap.Freeze();
            return bitmap;
        }

        public void Dispose()
        {
            _mapping?.Dispose();
            _mapping = null;
        }
    }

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

    internal static (int Stride, int Length) BufferSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384 ||
            (long)width * height > 16_000_000)
            throw new NotSupportedException("Изображение превышает предел памяти предпросмотра.");
        return (checked(width * 4), checked(width * height * 4));
    }
}

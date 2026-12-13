using System.IO;
using System.IO.Compression;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using ImageMagick;
using ImageMagick.Configuration;
using ImageMagick.Formats;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QuickPreview;

internal static class PreviewWorker
{
    public static int Run(string[] arguments)
    {
        if (arguments.Length != 3 || arguments[0] is not ("image" or "native-image" or "thumbnail" or "artwork" or "system-thumbnail" or "drawing")) return 2;
        var outputDirectory = Path.GetFullPath(arguments[2]);
        if (!Directory.Exists(outputDirectory)) return 2;
        PreviewWorkerResult result;
        try
        {
            var path = Path.GetFullPath(arguments[1]);
            if (arguments[0] is not ("thumbnail" or "artwork" or "system-thumbnail") && new FileInfo(path).Length > 256L * 1024 * 1024)
                throw new NotSupportedException("Файл больше 256 МБ. Откройте его в профильном приложении.");
            result = arguments[0] switch
            {
                "drawing" => CadDrawingRenderer.Render(path, Path.Combine(outputDirectory, "preview.png")),
                "thumbnail" => RenderThumbnail(path, outputDirectory, 256, thumbnailOnly: false),
                "artwork" => RenderThumbnail(path, outputDirectory, 512, thumbnailOnly: true),
                "system-thumbnail" => RenderThumbnail(path, outputDirectory, 900, thumbnailOnly: true),
                _ => RenderImage(path, outputDirectory, arguments[0] == "native-image")
            };
        }
        catch (Exception exception)
        {
            result = new PreviewWorkerResult(false, string.Empty,
                exception is NotSupportedException ? exception.Message : "Не удалось прочитать изображение или чертёж. Файл может быть повреждён или использовать неподдерживаемую версию формата.");
        }
        File.WriteAllText(Path.Combine(outputDirectory, "result.json"), JsonSerializer.Serialize(result));
        return result.Success ? 0 : 1;
    }

    private static PreviewWorkerResult RenderImage(string path, string outputDirectory, bool preserveResolution)
    {
        // A regular PNG needs neither ImageMagick startup nor another expensive
        // lossless compression pass. Keep decoding in the same contained child.
        if (preserveResolution && Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            return RenderNativePng(path, outputDirectory);
        return RenderMagickImage(path, outputDirectory, preserveResolution);
    }

    // Do not let the fast PNG branch JIT/load the general-purpose native engine.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PreviewWorkerResult RenderMagickImage(string path, string outputDirectory, bool preserveResolution)
    {
        var configuration = ConfigurationFiles.Default;
        configuration.Policy.Data = @"
            <policymap>
              <policy domain=""delegate"" rights=""none"" pattern=""*"" />
              <policy domain=""filter"" rights=""none"" pattern=""*"" />
              <policy domain=""path"" rights=""none"" pattern=""@*"" />
              <policy domain=""coder"" rights=""none"" pattern=""*"" />
              <policy domain=""coder"" rights=""read|write"" pattern=""{PNG,APNG,JPEG,JPG,JPE,GIF,BMP,BMP2,BMP3,TIFF,TIF,WEBP,ICO,CUR,ICON,ICNS,PSD,PSB,HEIC,HEIF,AVIF,TGA,DDS,EXR,HDR,JXL,JP2,J2K,JPC,PCX,PBM,PGM,PPM,PNM,PAM,QOI,DNG,CR2,CR3,NEF,ARW,RAF,ORF,RW2,PEF,SRW,XCF,JXR,WDP,DCM}"" />
            </policymap>
            ";
        var configurationPath = Path.Combine(outputDirectory, "decoder-config");
        Directory.CreateDirectory(configurationPath);
        MagickNET.Initialize(configuration, configurationPath);
        ResourceLimits.Memory = (preserveResolution ? 512UL : 256UL) * 1024 * 1024;
        ResourceLimits.Disk = 0;
        ResourceLimits.Width = 32768;
        ResourceLimits.Height = 32768;
        ResourceLimits.ListLength = 256;
        ResourceLimits.Thread = 2;
        var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };
        // These raster formats have weak/no magic signatures; identify by the selected
        // file's extension while still passing a stream rather than a Magick filename.
        var extension = Path.GetExtension(path).TrimStart('.');
        if (extension.Equals("tga", StringComparison.OrdinalIgnoreCase)) settings.Format = MagickFormat.Tga;
        if (preserveResolution)
        {
            try { return RenderNativeImage(path, outputDirectory, settings); }
            catch (MagickException)
            {
                // Windows WIC codecs (including ICO/DIB/JPEG-XR) remain usable inside the
                // same disposable, memory/time-limited decoder process.
                return RenderNativeWic(path, outputDirectory);
            }
        }
        using var stream = OpenImageStream(path);
        using var image = new MagickImage(stream, settings);
        image.AutoOrient();
        var width = image.Width; var height = image.Height;
        if (width == 0 || height == 0) throw new NotSupportedException("Изображение не содержит пикселей.");
        image.Resize(new MagickGeometry(2400, 2400) { Greater = true });
        image.Strip();
        image.Format = MagickFormat.Png;
        image.Write(Path.Combine(outputDirectory, "preview.png"));
        return new PreviewWorkerResult(true, $"{width} × {height} · {Path.GetExtension(path).TrimStart('.').ToUpperInvariant()}");
    }

    private static PreviewWorkerResult RenderNativeImage(string path, string directory, MagickReadSettings settings)
    {
        using var input = OpenImageStream(path);
        using var headers = new MagickImageCollection();
        // Ping does not allocate the full raster. It also bounds multi-frame
        // containers before selecting the first frame (or the largest ICO).
        var headerSettings = new MagickReadSettings();
        if (Path.GetExtension(path).Equals(".ico", StringComparison.OrdinalIgnoreCase))
            headerSettings.Format = settings.Format = MagickFormat.Ico;
        headers.Ping(input, headerSettings);
        if (headers.Count is 0 or > 256) throw new NotSupportedException("В изображении слишком много кадров для быстрого предпросмотра.");
        var index = Path.GetExtension(path).Equals(".ico", StringComparison.OrdinalIgnoreCase)
            ? Enumerable.Range(0, headers.Count).OrderByDescending(i => (ulong)headers[i].Width * headers[i].Height).First() : 0;
        var header = headers[index];
        ValidateNativeDimensions(header.Width, header.Height);
        var originalWidth = header.Width; var originalHeight = header.Height;
        var pixels = (ulong)originalWidth * originalHeight;
        settings.FrameIndex = (uint)index; settings.FrameCount = 1;
        if (header.Format == MagickFormat.Jpeg && pixels > 16_000_000)
        {
            var scale = Math.Sqrt(16_000_000d / pixels);
            settings.Defines = new JpegReadDefines { Size = new MagickGeometry((uint)(originalWidth * scale), (uint)(originalHeight * scale)) };
        }
        input.Position = 0;
        using var image = new MagickImage(input, settings);
        image.AutoOrient();
        ValidateNativeDimensions(image.Width, image.Height);
        var orientedWidth = image.Width; var orientedHeight = image.Height;
        var ratio = Math.Min(1, Math.Min(Math.Sqrt(16_000_000d / ((double)image.Width * image.Height)),
            16384d / Math.Max(image.Width, image.Height)));
        if (ratio < 1) image.Resize((uint)Math.Max(1, Math.Floor(image.Width * ratio)), (uint)Math.Max(1, Math.Floor(image.Height * ratio)));
        image.Strip(); image.Format = MagickFormat.Png;
        image.Write(Path.Combine(directory, "preview.png"));
        var reduced = pixels > 16_000_000 || ratio < 1;
        return new PreviewWorkerResult(true, $"{(reduced ? originalWidth : orientedWidth)} × {(reduced ? originalHeight : orientedHeight)}" +
            (reduced ? $" · уменьшено для предпросмотра до {image.Width} × {image.Height}" : string.Empty));
    }

    private static void ValidateNativeDimensions(uint width, uint height)
    {
        if (width == 0 || height == 0 || width > 32768 || height > 32768 || (ulong)width * height > 64_000_000)
            throw new NotSupportedException("Изображение слишком большое для быстрого предпросмотра (более 64 Мп или 32768 пикселей по стороне).");
    }

    private static PreviewWorkerResult RenderNativePng(string path, string directory)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var information = ReadPngInformation(input);
        input.Position = 0;
        var decoder = new PngBitmapDecoder(input, BitmapCreateOptions.DelayCreation | BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.None);
        if (decoder.Frames.Count is 0 or > 256)
            throw new NotSupportedException("В изображении слишком много кадров для быстрого предпросмотра.");
        var frame = decoder.Frames[0];
        ValidateNativeDimensions((uint)frame.PixelWidth, (uint)frame.PixelHeight);
        if (frame.PixelWidth != information.Width || frame.PixelHeight != information.Height)
            throw new NotSupportedException("Размеры изображения изменились во время чтения.");

        var transforms = new TransformGroup();
        switch (information.Orientation)
        {
            case 2: transforms.Children.Add(new ScaleTransform(-1, 1)); break;
            case 3: transforms.Children.Add(new RotateTransform(180)); break;
            case 4: transforms.Children.Add(new ScaleTransform(1, -1)); break;
            case 5: transforms.Children.Add(new ScaleTransform(-1, 1)); transforms.Children.Add(new RotateTransform(270)); break;
            case 6: transforms.Children.Add(new RotateTransform(90)); break;
            case 7: transforms.Children.Add(new ScaleTransform(-1, 1)); transforms.Children.Add(new RotateTransform(90)); break;
            case 8: transforms.Children.Add(new RotateTransform(270)); break;
        }
        BitmapSource oriented = transforms.Children.Count == 0 ? frame : new TransformedBitmap(frame, transforms);
        var ratio = Math.Min(1, Math.Min(Math.Sqrt(16_000_000d / ((double)oriented.PixelWidth * oriented.PixelHeight)),
            16384d / Math.Max(oriented.PixelWidth, oriented.PixelHeight)));
        if (ratio < 1) ratio *= 0.9999; // WIC rounds transformed dimensions up.
        BitmapSource image = ratio < 1 ? new TransformedBitmap(oriented, new ScaleTransform(ratio, ratio)) : oriented;
        PreviewBitmapTransport.Write(image, directory);
        return new PreviewWorkerResult(true, $"{oriented.PixelWidth} × {oriented.PixelHeight}" +
            (ratio < 1 ? $" · уменьшено для предпросмотра до {image.PixelWidth} × {image.PixelHeight}" : string.Empty));
    }

    private static (uint Width, uint Height, ushort Orientation) ReadPngInformation(Stream input)
    {
        Span<byte> header = stackalloc byte[33];
        ReadPngBytes(input, header);
        if (BinaryPrimitives.ReadUInt64BigEndian(header) != 0x89504E470D0A1A0A ||
            BinaryPrimitives.ReadUInt32BigEndian(header[8..]) != 13 ||
            BinaryPrimitives.ReadUInt32BigEndian(header[12..]) != 0x49484452) // IHDR
            throw new NotSupportedException("Файл не содержит корректного изображения PNG.");
        var width = BinaryPrimitives.ReadUInt32BigEndian(header[16..]);
        var height = BinaryPrimitives.ReadUInt32BigEndian(header[20..]);
        // Reject hostile dimensions before WIC creates/decodes a full pixel buffer.
        ValidateNativeDimensions(width, height);

        ushort orientation = 1;
        Span<byte> chunk = stackalloc byte[8];
        Span<byte> count = stackalloc byte[4];
        while (input.Position < input.Length)
        {
            ReadPngBytes(input, chunk);
            var length = BinaryPrimitives.ReadUInt32BigEndian(chunk);
            var type = BinaryPrimitives.ReadUInt32BigEndian(chunk[4..]);
            if (input.Length - input.Position < 4 || length > input.Length - input.Position - 4)
                throw new NotSupportedException("Данные изображения PNG повреждены.");
            var end = input.Position + length + 4; // Includes the chunk CRC.
            if (type == 0x6163544C) // acTL: bound declared APNG frames as well.
            {
                if (length != 8) throw new NotSupportedException("Данные изображения PNG повреждены.");
                ReadPngBytes(input, count);
                if (BinaryPrimitives.ReadUInt32BigEndian(count) is 0 or > 256)
                    throw new NotSupportedException("В изображении слишком много кадров для быстрого предпросмотра.");
            }
            else if (type == 0x65584966) // eXIf contains a TIFF IFD, not JPEG's /app1 path.
                orientation = ReadPngExifOrientation(input, length);
            input.Position = end;
            if (type == 0x49454E44) break; // IEND
        }
        return (width, height, orientation);
    }

    private static ushort ReadPngExifOrientation(Stream input, long length)
    {
        if (length < 8) return 1;
        var start = input.Position;
        Span<byte> header = stackalloc byte[8];
        ReadPngBytes(input, header);
        var littleEndian = header[0] == 0x49 && header[1] == 0x49;
        if (!littleEndian && !(header[0] == 0x4D && header[1] == 0x4D)) return 1;
        if (PngExifUInt16(header[2..], littleEndian) != 42) return 1;
        var offset = PngExifUInt32(header[4..], littleEndian);
        if (offset < 8 || offset > length - 2) return 1;
        input.Position = start + offset;
        Span<byte> entry = stackalloc byte[12];
        ReadPngBytes(input, entry[..2]);
        var entries = PngExifUInt16(entry, littleEndian);
        if (entries * 12L > start + length - input.Position) return 1;
        for (var index = 0; index < entries; index++)
        {
            ReadPngBytes(input, entry);
            if (PngExifUInt16(entry, littleEndian) != 0x112) continue;
            if (PngExifUInt16(entry[2..], littleEndian) != 3 || PngExifUInt32(entry[4..], littleEndian) != 1) return 1;
            var value = PngExifUInt16(entry[8..], littleEndian);
            return value is >= 1 and <= 8 ? value : (ushort)1;
        }
        return 1;
    }

    private static ushort PngExifUInt16(ReadOnlySpan<byte> bytes, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt16BigEndian(bytes);
    private static uint PngExifUInt32(ReadOnlySpan<byte> bytes, bool littleEndian) => littleEndian
        ? BinaryPrimitives.ReadUInt32LittleEndian(bytes) : BinaryPrimitives.ReadUInt32BigEndian(bytes);
    private static void ReadPngBytes(Stream input, Span<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            var read = input.Read(bytes);
            if (read == 0) throw new NotSupportedException("Данные изображения PNG повреждены.");
            bytes = bytes[read..];
        }
    }

    private static PreviewWorkerResult RenderNativeWic(string path, string directory)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        if (decoder.Frames.Count is 0 or > 256) throw new NotSupportedException("В изображении слишком много кадров для быстрого предпросмотра.");
        var frame = decoder.Frames.OrderByDescending(item => (long)item.PixelWidth * item.PixelHeight).First();
        ValidateNativeDimensions((uint)frame.PixelWidth, (uint)frame.PixelHeight);
        ushort orientation = 1;
        if (frame.Metadata is BitmapMetadata metadata)
            try { if (metadata.GetQuery("/app1/ifd/{ushort=274}") is { } value) orientation = Convert.ToUInt16(value); }
            catch (Exception error) when (error is NotSupportedException or InvalidOperationException or FormatException) { }
        var transforms = new TransformGroup();
        switch (orientation)
        {
            case 2: transforms.Children.Add(new ScaleTransform(-1, 1)); break;
            case 3: transforms.Children.Add(new RotateTransform(180)); break;
            case 4: transforms.Children.Add(new ScaleTransform(1, -1)); break;
            case 5: transforms.Children.Add(new ScaleTransform(-1, 1)); transforms.Children.Add(new RotateTransform(270)); break;
            case 6: transforms.Children.Add(new RotateTransform(90)); break;
            case 7: transforms.Children.Add(new ScaleTransform(-1, 1)); transforms.Children.Add(new RotateTransform(90)); break;
            case 8: transforms.Children.Add(new RotateTransform(270)); break;
        }
        BitmapSource oriented = transforms.Children.Count == 0 ? frame : new TransformedBitmap(frame, transforms);
        var ratio = Math.Min(1, Math.Min(Math.Sqrt(16_000_000d / ((double)oriented.PixelWidth * oriented.PixelHeight)),
            16384d / Math.Max(oriented.PixelWidth, oriented.PixelHeight)));
        if (ratio < 1) ratio *= 0.9999; // WIC rounds transformed dimensions up.
        BitmapSource image = ratio < 1 ? new TransformedBitmap(oriented, new ScaleTransform(ratio, ratio)) : oriented;
        WritePng(image, Path.Combine(directory, "preview.png"));
        return new PreviewWorkerResult(true, $"{oriented.PixelWidth} × {oriented.PixelHeight}" +
            (ratio < 1 ? $" · уменьшено для предпросмотра до {image.PixelWidth} × {image.PixelHeight}" : string.Empty));
    }

    private static PreviewWorkerResult RenderThumbnail(string path, string directory, int size, bool thumbnailOnly)
    {
        var image = ShellThumbnailService.TryGetThumbnail(path, size, thumbnailOnly);
        if (image is null) return new PreviewWorkerResult(false, string.Empty, "Эскиз недоступен.");
        if ((long)image.PixelWidth * image.PixelHeight > 1_000_000) throw new NotSupportedException("Эскиз слишком большой.");
        WritePng(image, Path.Combine(directory, "preview.png"));
        return new PreviewWorkerResult(true, thumbnailOnly ? "Системный эскиз" : "Эскиз папки");
    }

    private static void WritePng(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path); encoder.Save(output);
    }

    private static Stream OpenImageStream(string path)
    {
        if (Path.GetExtension(path).ToLowerInvariant() is not (".kra" or ".ora"))
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var file = File.OpenRead(path);
        using var package = new ZipArchive(file, ZipArchiveMode.Read);
        var entry = package.GetEntry("mergedimage.png") ?? package.GetEntry("Thumbnails/thumbnail.png");
        if (entry is null || entry.Length > 32 * 1024 * 1024)
            throw new NotSupportedException("В документе нет доступного объединённого изображения.");
        using var input = entry.Open();
        var data = new MemoryStream(); input.CopyTo(data); data.Position = 0;
        return data;
    }
}

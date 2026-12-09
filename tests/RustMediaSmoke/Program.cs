using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using QuickPreview;

internal static class Program
{
    private static readonly Type Backend = typeof(App).Assembly.GetType("QuickPreview.RustPreviewBackend", true)!;
    private static readonly Type PdfType = typeof(App).Assembly.GetType("QuickPreview.RustPdfPreview", true)!;
    private const BindingFlags Methods = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static int _checks;

    [STAThread] private static int Main(string[] args)
    {
        try { RunAsync(args).GetAwaiter().GetResult(); return 0; }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    private static async Task RunAsync(string[] args)
    {
        var repository = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var worker = args.FirstOrDefault() ?? Path.Combine(repository, "native/image-worker-rust/target/release/quickpreview-image-worker.exe");
        if (!File.Exists(worker)) throw new FileNotFoundException("Build the Rust worker before running media smoke.", worker);
        var previous = Environment.GetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER");
        Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", Path.GetFullPath(worker));
        var root = Path.Combine(AppContext.BaseDirectory, "fixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var png = Path.Combine(root, "Original alpha.png");
            WritePng(png, Color.FromArgb(128, 200, 80, 40));
            var before = Hash(png);
            var first = await ImageAsync("native-image", png);
            Check(first.PixelWidth == 32 && first.PixelHeight == 16 && first.IsFrozen, "Native PNG returns original frozen dimensions.");
            CheckPixel(first, 0, 0, 20, 40, 100, 128, "PNG alpha and premultiplied color are preserved.");
            var cached = await ImageAsync("native-image", png);
            Check(ReferenceEquals(first, cached), "C# Rust bridge reuses the same decoded image on a cache hit.");
            Check(Hash(png) == before, "Rendering and cache hits leave source PNG bytes unchanged.");
            using (var exclusive = new FileStream(png, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(exclusive.Length > 0, "Cached image holds no source-file handle.");
            using (var cancel = new CancellationTokenSource())
            {
                cancel.Cancel();
                await ExpectAsync<OperationCanceledException>(() => CallAsync(Backend, null, "TryImageAsync", "native-image", png, cancel.Token),
                    "Canceled image lookup cannot return cached pixels.");
            }
            WritePng(png, Color.FromArgb(255, 0, 180, 60));
            File.SetLastWriteTimeUtc(png, DateTime.UtcNow.AddSeconds(3));
            var replaced = await ImageAsync("native-image", png);
            Check(!ReferenceEquals(first, replaced), "Changing the same image path invalidates the bridge cache.");
            CheckPixel(replaced, 0, 0, 60, 180, 0, 255, "Replaced image returns its new pixels.");

            foreach (var extension in new[] { "bmp", "gif", "tiff", "webp" })
            {
                var path = Path.Combine(root, "Original image." + extension);
                using (var image = new MagickImage(MagickColors.Blue, 32, 16)) image.Write(path);
                var rendered = await ImageAsync(extension == "webp" ? "image" : "native-image", path);
                Check(rendered.PixelWidth == 32 && rendered.PixelHeight == 16 && rendered.IsFrozen, extension + " produces a real frozen image.");
                CheckPixel(rendered, 0, 0, 255, 0, 0, 255, extension + " preserves visible source color.", tolerance: 4);
            }

            var jpeg = Path.Combine(root, "Original rotated.jpg");
            using (var image = new MagickImage(MagickColors.Red, 32, 16))
            {
                var exif = new ExifProfile(); exif.SetValue(ExifTag.Orientation, (ushort)6);
                image.SetProfile(exif); image.Orientation = Orientation.RightTop; image.Write(jpeg);
            }
            var rotated = await ImageAsync("native-image", jpeg);
            Check(rotated.PixelWidth == 16 && rotated.PixelHeight == 32, "JPEG WIC path applies EXIF orientation.");

            var icon = Path.Combine(root, "Original sizes.ico");
            using (var images = new MagickImageCollection())
            {
                images.Add(new MagickImage(MagickColors.Blue, 16, 16));
                images.Add(new MagickImage(MagickColors.Red, 64, 64)); images.Write(icon);
            }
            var largest = await ImageAsync("native-image", icon);
            Check(largest.PixelWidth == 64 && largest.PixelHeight == 64, "ICO selects the largest available frame.");
            CheckPixel(largest, 0, 0, 0, 0, 255, 255, "ICO returns the largest frame's actual pixels.");

            foreach (var extension in new[] { "kra", "ora" })
            {
                var path = Path.Combine(root, "Original merged." + extension);
                using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
                using (var stream = archive.CreateEntry("mergedimage.png").Open())
                    await stream.WriteAsync(await File.ReadAllBytesAsync(png));
                var merged = await ImageAsync("image", path);
                CheckPixel(merged, 0, 0, 60, 180, 0, 255, extension + " renders the embedded merged image.");
            }
            await CheckSvgAsync(root, png);
            await CheckPdfAsync(root);
            Check((bool)Backend.GetProperty("IsAvailable", Methods)!.GetValue(null)!, "Rust backend remains available after media checks.");
            Console.WriteLine($"PASS Rust media: {_checks} assertions; own fixtures only, no UI windows or installed process changes.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER", previous);
            var fixtureRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "fixtures")) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(root).StartsWith(fixtureRoot, StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, true);
        }
    }

    private static async Task CheckSvgAsync(string root, string embeddedPng)
    {
        var path = Path.Combine(root, "Original vector.svg");
        const string vector = "<svg xmlns='http://www.w3.org/2000/svg' width='64' height='32'><rect width='64' height='32' fill='#ff0000'/></svg>";
        await File.WriteAllTextAsync(path, vector);
        var svg = await ImageAsync("image", path);
        Check(svg.PixelWidth == 64 && svg.PixelHeight == 32, "SVG uses its real viewport dimensions.");
        CheckPixel(svg, 4, 4, 0, 0, 255, 255, "SVG rasterizes vector content.");
        var svgz = Path.Combine(root, "Original vector.svgz");
        using (var file = File.Create(svgz)) using (var gzip = new GZipStream(file, CompressionMode.Compress))
            await gzip.WriteAsync(Encoding.UTF8.GetBytes(vector));
        CheckPixel(await ImageAsync("image", svgz), 4, 4, 0, 0, 255, 255, "SVGZ renders the same vector content.");

        var data = Convert.ToBase64String(await File.ReadAllBytesAsync(embeddedPng));
        var embedded = Path.Combine(root, "Original embedded.svg");
        await File.WriteAllTextAsync(embedded, $"<svg xmlns='http://www.w3.org/2000/svg' width='32' height='16'><image width='32' height='16' href='data:image/png;base64,{data}'/></svg>");
        CheckPixel(await ImageAsync("image", embedded), 4, 4, 60, 180, 0, 255, "SVG renders embedded raster pixels.");
        var external = Path.Combine(root, "Original external.svg");
        await File.WriteAllTextAsync(external, $"<svg xmlns='http://www.w3.org/2000/svg' width='32' height='16'><image width='32' height='16' href='{new Uri(embeddedPng).AbsoluteUri}'/></svg>");
        CheckPixel(await ImageAsync("image", external), 4, 4, 0, 0, 0, 0, "SVG cannot import pixels from an external local file.");
        var dtd = Path.Combine(root, "Original DTD.svg");
        await File.WriteAllTextAsync(dtd, "<!DOCTYPE svg [<!ENTITY x 'unsafe'>]>" + vector);
        await ExpectAsync<NotSupportedException>(() => ImageAsync("image", dtd), "SVG DTD is rejected before rendering.");
        var deep = Path.Combine(root, "Original deep.svg");
        await File.WriteAllTextAsync(deep, "<svg xmlns='http://www.w3.org/2000/svg'>" + string.Concat(Enumerable.Repeat("<g>", 130)) + string.Concat(Enumerable.Repeat("</g>", 130)) + "</svg>");
        await ExpectAsync<NotSupportedException>(() => ImageAsync("image", deep), "Deep SVG XML is rejected before rendering.");
    }

    private static async Task CheckPdfAsync(string root)
    {
        var path = Path.Combine(root, "Original pages.pdf");
        WritePdf(path, "alpha", false);
        var bytes = new FileInfo(path).Length;
        var originalHash = Hash(path);
        var document = await CallAsync(PdfType, null, "TryOpenAsync", path, CancellationToken.None)
            ?? throw new InvalidOperationException("PDF backend returned Unsupported for an original basic PDF.");
        Check((uint)PdfType.GetProperty("PageCount", Methods)!.GetValue(document)! == 2, "PDF returns the actual two-page count.");
        var page0 = (BitmapSource)(await CallAsync(PdfType, document, "RenderAsync", 0u, CancellationToken.None))!;
        var page0Again = (BitmapSource)(await CallAsync(PdfType, document, "RenderAsync", 0u, CancellationToken.None))!;
        Check(ReferenceEquals(page0, page0Again) && page0.IsFrozen, "PDF page-cache reuses its frozen first-page pixels.");
        CheckPixel(page0, 5, 5, 0, 0, 255, 255, "PDF first page is actually rendered.");
        var page1 = (BitmapSource)(await CallAsync(PdfType, document, "RenderAsync", 1u, CancellationToken.None))!;
        CheckPixel(page1, 5, 5, 255, 0, 0, 255, "PDF second-page request renders distinct page pixels.");
        Check(Hash(path) == originalHash, "PDF rendering leaves source bytes unchanged.");
        using (var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Check(exclusive.Length == bytes, "PDF page cache does not retain a source file handle.");
        var uncachedDocument = await CallAsync(PdfType, null, "TryOpenAsync", path, CancellationToken.None)
            ?? throw new InvalidOperationException("Second PDF open failed.");
        WritePdf(path, "bravo", true);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(4));
        Check(new FileInfo(path).Length == bytes, "PDF modification fixture preserves file length and page count.");
        await ExpectAsync<InvalidOperationException>(() => CallAsync(PdfType, document, "RenderAsync", 0u, CancellationToken.None),
            "Same-page-count modification rejects previously cached PDF pixels.");
        await ExpectAsync<InvalidOperationException>(() => CallAsync(PdfType, uncachedDocument, "RenderAsync", 1u, CancellationToken.None),
            "Same-page-count modification also rejects an uncached page in an old PDF session.");
        var reopened = await CallAsync(PdfType, null, "TryOpenAsync", path, CancellationToken.None)
            ?? throw new InvalidOperationException("Modified PDF reopen failed.");
        Check((uint)PdfType.GetProperty("PageCount", Methods)!.GetValue(reopened)! == 2, "Modified PDF still has the same page count.");
        var changed = (BitmapSource)(await CallAsync(PdfType, reopened, "RenderAsync", 0u, CancellationToken.None))!;
        CheckPixel(changed, 5, 5, 0, 255, 0, 255, "Reopening modified PDF returns its new first-page pixels.");
    }

    private static async Task<BitmapSource> ImageAsync(string kind, string path)
    {
        var result = await CallAsync(Backend, null, "TryImageAsync", kind, path, CancellationToken.None)
            ?? throw new InvalidOperationException("Image unexpectedly reported Unsupported: " + Path.GetExtension(path));
        return (BitmapSource)result.GetType().GetProperty("Image")!.GetValue(result)!;
    }

    private static async Task<object?> CallAsync(Type type, object? instance, string method, params object?[] arguments)
    {
        Task task;
        try { task = (Task)type.GetMethod(method, Methods)!.Invoke(instance, arguments)!; }
        catch (TargetInvocationException error) when (error.InnerException is not null) { throw error.InnerException; }
        await task.WaitAsync(TimeSpan.FromSeconds(25));
        return task.GetType().GetProperty("Result")?.GetValue(task);
    }

    private static async Task ExpectAsync<T>(Func<Task> action, string label) where T : Exception
    {
        try { await action(); }
        catch (T) { Check(true, label); return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + label);
    }

    private static void CheckPixel(BitmapSource source, int x, int y, byte b, byte g, byte r, byte a, string label, int tolerance = 1)
    {
        BitmapSource bitmap = source.Format == PixelFormats.Pbgra32 ? source : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        var pixel = new byte[4]; bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        var expected = new[] { b, g, r, a };
        Check(Enumerable.Range(0, 4).All(index => Math.Abs(pixel[index] - expected[index]) <= tolerance), label + " BGRA=" + string.Join(',', pixel));
    }

    private static void WritePng(string path, Color color)
    {
        var pixels = new byte[32 * 16 * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        { pixels[index] = color.B; pixels[index + 1] = color.G; pixels[index + 2] = color.R; pixels[index + 3] = color.A; }
        var bitmap = BitmapSource.Create(32, 16, 96, 96, PixelFormats.Bgra32, null, pixels, 32 * 4);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path); encoder.Save(output);
    }

    private static void WritePdf(string path, string label, bool changed)
    {
        var first = changed ? "0 1 0" : "1 0 0";
        var streams = new[] { $"q {first} rg 0 0 200 140 re f Q BT /F1 14 Tf 20 60 Td ({label} page one) Tj ET", $"q 0 0 1 rg 0 0 200 140 re f Q BT /F1 14 Tf 20 60 Td ({label} page two) Tj ET" };
        var objects = new[] {
            "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R 5 0 R] /Count 2 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 140] /Resources << /Font << /F1 7 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length {streams[0].Length} >>\nstream\n{streams[0]}\nendstream",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 140] /Resources << /Font << /F1 7 0 R >> >> /Contents 6 0 R >>",
            $"<< /Length {streams[1].Length} >>\nstream\n{streams[1]}\nendstream", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>" };
        using var file = File.Create(path);
        void Write(string value) => file.Write(Encoding.ASCII.GetBytes(value));
        Write("%PDF-1.4\n"); var offsets = new List<long> { 0 };
        for (var index = 0; index < objects.Length; index++) { offsets.Add(file.Position); Write($"{index + 1} 0 obj\n{objects[index]}\nendobj\n"); }
        var xref = file.Position; Write($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets.Skip(1)) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException("FAIL: " + label);
        _checks++; Console.WriteLine("PASS: " + label);
    }
}

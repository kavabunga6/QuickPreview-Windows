using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace QuickPreview;

internal sealed record RustTextPreview(string Text, string Summary, bool IsTruncated = false, bool IsMonospaced = true);
internal sealed record RustPdfFrame(BitmapSource Image, uint PageCount, uint PageIndex, string Summary);

/// <summary>Optional native backend. Unsupported handlers retain their existing preview path.</summary>
internal static partial class RustPreviewBackend
{
    internal static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
    internal static string? Executable
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("QUICKPREVIEW_RUST_WORKER");
            if (string.Equals(configured, "off", StringComparison.OrdinalIgnoreCase)) return null;
            var path = string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(AppContext.BaseDirectory, "QuickPreview.ImageWorker.exe") : Path.GetFullPath(configured);
            return File.Exists(path) ? path : null;
        }
    }
    internal static bool IsAvailable => Executable is not null;

    internal static Task<JsonDocument?> TryPayloadAsync(string kind, string path, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<JsonDocument?>(token);
        return !IsAvailable ? Task.FromResult<JsonDocument?>(null) :
            NativePayloadCache.Shared.GetOrCreateBytesAsync(kind, path,
                cancellation => RunAsync(kind, path, null, (directory, _) => ReadPayloadBytes(directory), cancellation), token);
    }

    internal static async Task<RustTextPreview?> TryTextAsync(string kind, string path, CancellationToken token)
    {
        using var payload = await TryPayloadAsync(kind, path, token);
        if (payload is null) return null;
        var result = payload.RootElement.Deserialize<RustTextPreview>(JsonOptions)
            ?? throw new InvalidDataException("Некорректные текстовые данные предпросмотра.");
        if (result.Text is null || result.Text.Length > 2 * 1024 * 1024)
            throw new InvalidDataException("Превышен бюджет текста предпросмотра.");
        token.ThrowIfCancellationRequested();
        return result;
    }

    internal static Task<RenderedPreview?> TryImageAsync(string kind, string path, CancellationToken token) =>
        TryImageCoreAsync(kind, path, token, prefetch: false);

    internal static Task<RustPdfFrame?> TryPdfAsync(string path, uint pageIndex, CancellationToken token) =>
        RunAsync("pdf", path, new { PageIndex = pageIndex }, (directory, status) =>
        {
            using var payload = ReadPayload(directory);
            var root = payload.RootElement;
            var count = root.GetProperty("PageCount").GetUInt32();
            var page = root.GetProperty("PageIndex").GetUInt32();
            if (count == 0 || count > 100_000 || page != pageIndex || page >= count)
                throw new InvalidDataException("Некорректные данные PDF-предпросмотра.");
            return new RustPdfFrame(PreviewBitmapTransport.Read(Path.Combine(directory, "preview.bgra"), token), count, page, status.Summary);
        }, token);

    private static Task<T?> RunAsync<T>(string kind, string path, object? request,
        Func<string, PreviewWorkerResult, T> read, CancellationToken token, bool prefetch = false) where T : class
    {
        if (token.IsCancellationRequested) return Task.FromCanceled<T?>(token);
        var executable = Executable;
        return executable is null ? Task.FromResult<T?>(null) :
            WorkerProcess.RunAsync(executable, kind, path, true, WorkerProcess.DecodeBudget(kind, path, prefetch),
                request, read, token, prefetch);
    }

    private static JsonDocument ReadPayload(string directory)
    {
        var path = Path.Combine(directory, "payload.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("Rust-модуль не вернул допустимые данные предпросмотра.");
        using var stream = File.OpenRead(path);
        return JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 64 });
    }

    private static byte[] ReadPayloadBytes(string directory)
    {
        var path = Path.Combine(directory, "payload.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024)
            throw new InvalidDataException("Rust-модуль не вернул допустимые данные предпросмотра.");
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length > 16 * 1024 * 1024)
            throw new InvalidDataException("Превышен бюджет данных предпросмотра.");
        return bytes;
    }
}

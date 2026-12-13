using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace QuickPreview;

internal sealed record RustPreviewStatus(bool Success, string Summary, string? Error, bool Unsupported = false,
    int ProtocolVersion = 0, string? Kind = null);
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
        Func<string, RustPreviewStatus, T> read, CancellationToken token, bool prefetch = false) where T : class =>
        Task.Run(() => RunCoreAsync(kind, path, request, read, token, prefetch), token);

    private static async Task<T?> RunCoreAsync<T>(string kind, string path, object? request,
        Func<string, RustPreviewStatus, T> read, CancellationToken token, bool prefetch) where T : class
    {
        token.ThrowIfCancellationRequested();
        var executable = Executable;
        if (executable is null) return null;
        using var priority = prefetch ? null : PreviewDecodePriority.EnterForeground();
        if (prefetch)
        {
            if (PreviewDecodePriority.HasForeground || !IsolatedPreviewWorker.WorkerGate.Wait(0)) return null;
        }
        else await IsolatedPreviewWorker.WorkerGate.WaitAsync(token).ConfigureAwait(false);
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "QuickPreview", "rust-renders"));
        var directory = Path.GetFullPath(Path.Combine(root, Guid.NewGuid().ToString("N")));
        try
        {
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(directory);
            if (request is not null)
                await File.WriteAllTextAsync(Path.Combine(directory, "request.json"), JsonSerializer.Serialize(request), token).ConfigureAwait(false);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardInput = true, WorkingDirectory = Path.GetDirectoryName(executable)!
            };
            foreach (var argument in new[] { "--preview-worker-contained", kind, Path.GetFullPath(path), directory })
                start.ArgumentList.Add(argument);
            using var job = new IsolatedPreviewWorker.PreviewJob();
            using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить Rust-модуль предпросмотра.");
            try
            {
                job.Assign(process);
                token.ThrowIfCancellationRequested();
                await process.StandardInput.WriteLineAsync("QuickPreview-job-ready").ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(20), token).ConfigureAwait(false);
                var resultPath = Path.Combine(directory, "result.json");
                if (!File.Exists(resultPath) || new FileInfo(resultPath).Length > 64 * 1024)
                    throw new NotSupportedException("Rust-модуль не смог обработать файл в пределах бюджета предпросмотра.");
                var status = JsonSerializer.Deserialize<RustPreviewStatus>(await File.ReadAllTextAsync(resultPath, token).ConfigureAwait(false), JsonOptions);
                if (status?.ProtocolVersion != 1 || !string.Equals(status.Kind, kind, StringComparison.Ordinal))
                    throw new InvalidDataException("Несовместимая версия Rust-модуля предпросмотра.");
                if (status is { Unsupported: true, Success: false }) return null;
                if (status is not { Success: true } || process.ExitCode != 0)
                    throw new NotSupportedException(status?.Error ?? "Не удалось прочитать файл предпросмотра.");
                token.ThrowIfCancellationRequested();
                var result = read(directory, status);
                token.ThrowIfCancellationRequested();
                return result;
            }
            catch (TimeoutException)
            {
                throw new NotSupportedException("Файл слишком сложный для быстрого предпросмотра. Откройте его в профильном приложении.");
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
                job.Dispose();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
        }
        finally
        {
            if (directory.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            IsolatedPreviewWorker.WorkerGate.Release();
        }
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

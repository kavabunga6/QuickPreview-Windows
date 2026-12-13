using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Text.Json;

namespace QuickPreview;

internal sealed record PreviewWorkerResult(bool Success, string Summary, string? Error = null,
    bool Unsupported = false, int ProtocolVersion = 0, string? Kind = null, bool InfrastructureFailure = false,
    bool SharedPixels = false)
{
    internal byte[]? Payload { get; init; }
    internal System.Windows.Media.Imaging.BitmapSource? SharedImage { get; init; }
}

internal sealed class WorkerUnavailableException : IOException
{
    internal WorkerUnavailableException(Exception? cause = null) : base("Не удалось запустить модуль предпросмотра.", cause) { }
}

#if DEBUG
// Each asynchronous request carries its own timings, even if a newer request
// replaces it or an unrelated speculative worker is running on another thread.
internal sealed class DecodeTiming
{
    internal static readonly AsyncLocal<DecodeTiming?> Current = new();
    public string Stage = "";
    public long Queued, Acquired, Started, Exited, Transferred;
    public bool CacheHit;
    public bool Joined;
    public bool SharedPixels;
    public static double? Duration(long start, long end) => start > 0 && end >= start
        ? Math.Round((end - start) * 1000d / Stopwatch.Frequency, 2) : null;
}
#endif

/// <summary>Both backends acquire the same slot and run under the same Windows job and startup barrier.</summary>
internal static class WorkerProcess
{
#if DEBUG || WORKER_TEST
    private sealed class RequestSample : IDisposable
    {
        public RequestSample() => Pending[this] = Environment.TickCount64;
        public void Dispose() => Pending.TryRemove(this, out _);
    }

    private sealed class ActiveWorkerSample : IDisposable
    {
        public ActiveWorkerSample() => Interlocked.Increment(ref _active);
        public void Dispose() => Interlocked.Decrement(ref _active);
    }

    private static readonly ConcurrentDictionary<RequestSample, long> Pending = new();
    private static int _active;
    internal static int ActiveCount => Volatile.Read(ref _active);
    internal static TimeSpan OldestRequestAge
    {
        get
        {
            var now = Environment.TickCount64;
            return TimeSpan.FromMilliseconds(Math.Max(0, now - Pending.Values.DefaultIfEmpty(now).Min()));
        }
    }

#endif

    internal static TimeSpan DecodeBudget(string kind, string path, bool prefetch = false)
    {
        if (prefetch) return TimeSpan.FromSeconds(1);
        // Keep the original allowance for complex formats and slow network drives.
        var photo = kind is "native-image" or "image" &&
            Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".jpe" or ".jfif";
        return TimeSpan.FromSeconds(photo && FolderPreviewService.IsLocalPath(path) ? 3 : 20);
    }

    internal static Task<T?> RunAsync<T>(string executable, string kind, string path, bool rust, TimeSpan timeout,
        uint? pageIndex, Func<string, PreviewWorkerResult, T> read, CancellationToken token,
        bool prefetch = false, Func<Task<T?>>? checkCache = null, Func<T, Task>? store = null) where T : class =>
        Task.Run(async () =>
        {
#if DEBUG || WORKER_TEST
            using var requestSample = new RequestSample();
#endif
#if DEBUG
            var timing = prefetch ? null : DecodeTiming.Current.Value;
            if (timing is not null) { timing.Stage = "очередь"; timing.Queued = Stopwatch.GetTimestamp(); }
#endif
            using var priority = prefetch ? null : PreviewDecodePriority.EnterForeground();
            var gate = IsolatedPreviewWorker.WorkerGate;
            if (prefetch)
            {
                if (PreviewDecodePriority.HasForeground || !gate.Wait(0)) return null;
            }
            else if (!await gate.WaitAsync(timeout, token).ConfigureAwait(false))
                throw new TimeoutException("Обработчик ещё занят. Нажмите F5, чтобы повторить.");
#if DEBUG
            if (timing is not null) { timing.Stage = "запуск"; timing.Acquired = Stopwatch.GetTimestamp(); }
#endif
            WorkerWorkspace? workspace = null;
            try
            {
                token.ThrowIfCancellationRequested();
                if (checkCache is not null && await checkCache().ConfigureAwait(false) is { } hit) return hit;
                token.ThrowIfCancellationRequested();
                using var pipe = rust ? new WorkerPipe() : null;
                var directory = string.Empty;
#if DEBUG
                if (timing is not null) { timing.Stage = "декодер"; timing.Started = Stopwatch.GetTimestamp(); }
#endif
                var exitCode = pipe is null ? 0 :
                    await ExecuteAsync(executable, kind, path, null, timeout, pipe, pageIndex, token).ConfigureAwait(false);
                // Old workers reject the new command before reading the startup marker.
                // Never retry after a response, timeout, failed decode or cancellation.
                var legacy = pipe is null || (exitCode == 2 && !pipe.ReceivedData);
                if (legacy)
                {
                    token.ThrowIfCancellationRequested();
                    workspace = new WorkerWorkspace(rust);
                    directory = workspace.Location;
                    if (pageIndex.HasValue)
                        await File.WriteAllTextAsync(Path.Combine(directory, "request.json"),
                            JsonSerializer.Serialize(new { PageIndex = pageIndex.Value }), token).ConfigureAwait(false);
                    exitCode = await ExecuteAsync(executable, kind, path, directory, timeout, null, null, token).ConfigureAwait(false);
                }
#if DEBUG
                if (timing is not null) { timing.Stage = "чтение"; timing.Exited = Stopwatch.GetTimestamp(); }
#endif
                token.ThrowIfCancellationRequested();
                if (LoaderFailure(exitCode)) throw new WorkerUnavailableException();
                var status = legacy ? await ReadFileStatusAsync(directory, token).ConfigureAwait(false) : pipe!.Result;
                token.ThrowIfCancellationRequested();
                if (status is null) throw new NotSupportedException("Обработчик не вернул результат предпросмотра.");
                if (!ValidateStatus(status, kind, rust, exitCode)) return null;
                if (!legacy)
                {
                    status = pipe!.Complete(status);
#if DEBUG
                    if (timing is not null) timing.SharedPixels = status.SharedPixels;
#endif
                }
                var preview = read(directory, status);
#if DEBUG
                if (timing is not null) { timing.Stage = "показ"; timing.Transferred = Stopwatch.GetTimestamp(); }
#endif
                if (store is not null) await store(preview).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return preview;
            }
            finally
            {
                // A slow TEMP deletion cannot hold up the next requested file.
                gate.Release();
                workspace?.Dispose();
            }
        }, token);

    private static async Task<int> ExecuteAsync(string executable, string kind, string path, string? directory,
        TimeSpan timeout, WorkerPipe? pipe, uint? pageIndex, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        start.Environment.Remove("QUICKPREVIEW_WIC_SECTION");
        start.RedirectStandardOutput = pipe is not null;
        start.ArgumentList.Add(pipe is null ? "--preview-worker-contained" : "--preview-worker-memory-v1");
        start.ArgumentList.Add(kind);
        start.ArgumentList.Add(Path.GetFullPath(path));
        if (pipe is null) start.ArgumentList.Add(directory!);
        else if (pageIndex.HasValue) start.ArgumentList.Add(pageIndex.Value.ToString(CultureInfo.InvariantCulture));
        using var job = new IsolatedPreviewWorker.PreviewJob();
        token.ThrowIfCancellationRequested();
        using var process = Start(start);
#if DEBUG || WORKER_TEST
        using var activeSample = new ActiveWorkerSample();
#endif
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            try
            {
                job.Assign(process);
                token.ThrowIfCancellationRequested();
                try
                {
                    using var input = process.StandardInput;
                    await input.WriteLineAsync("QuickPreview-job-ready").ConfigureAwait(false);
                    if (pipe is not null)
                        await pipe.ReceiveAsync(process, kind, deadline.Token).ConfigureAwait(false);
                }
                catch (IOException error) when (pipe is { ReceivedData: false } && (error.HResult & 0xFFFF) is 109 or 232)
                {
                    // Older workers may close stdin before the parent can write the marker.
                    // The exit code below distinguishes unsupported CLI from a loader error.
                }
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when ((ex is Win32Exception or IOException) && process.HasExited && LoaderFailure(process.ExitCode))
            {
                token.ThrowIfCancellationRequested();
                throw new WorkerUnavailableException(ex);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new NotSupportedException(kind is "native-image" or "image"
                    ? "Обработчик не успел подготовить изображение. Нажмите F5 для повторной попытки."
                    : "Файл слишком сложный для быстрого предпросмотра. Откройте его в профильном приложении.");
            }
            return process.ExitCode;
        }
        finally
        {
            // The one-child job terminates its member on close. A child still
            // waiting for assignment has no descendants. Never enumerate every
            // process in Windows for a superseded photo.
            job.Dispose();
            try { if (!process.HasExited) process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            if (!process.HasExited)
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
    }

    private static Process Start(ProcessStartInfo start)
    {
        try { return Process.Start(start) ?? throw new WorkerUnavailableException(); }
        // Only module/loader failures permit retry through another backend.
        // Never translate access, policy, cancellation or resource errors.
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3 or 11 or 126 or 127 or 193 or 216 or 1114 or 14001)
        { throw new WorkerUnavailableException(error); }
    }

    private static bool LoaderFailure(int exitCode) =>
        (uint)exitCode is 0xc0000135 or 0xc0000139 or 0xc000007b or 0xc0000142;

    private static async Task<PreviewWorkerResult?> ReadFileStatusAsync(string directory, CancellationToken token)
    {
        var path = Path.Combine(directory, "result.json");
        if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024)
            throw new NotSupportedException("Обработчик не смог прочитать файл в пределах бюджета предпросмотра.");
        return JsonSerializer.Deserialize<PreviewWorkerResult>(await File.ReadAllTextAsync(path, token).ConfigureAwait(false));
    }

    private static bool ValidateStatus(PreviewWorkerResult status, string kind, bool rust, int exitCode)
    {
        if (rust && (status.ProtocolVersion != 1 || status.Kind != kind))
            throw new InvalidDataException("Несовместимая версия модуля предпросмотра.");
        if (rust && !status.Success && exitCode == 1)
        {
            if (status.Unsupported) return false;
            if (status.InfrastructureFailure) throw new WorkerUnavailableException();
        }
        if (!status.Success || exitCode != 0)
            throw new NotSupportedException(status.Error ?? "Не удалось прочитать файл предпросмотра.");
        return true;
    }
}

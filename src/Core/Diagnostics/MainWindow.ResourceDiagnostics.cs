using System.Diagnostics;
#if DEBUG
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
#endif

namespace QuickPreview;

public partial class MainWindow
{
    [Conditional("DEBUG")]
    private void RecordResourceSample(string stage)
    {
#if DEBUG
        if (PreviewDebugLog.Enabled) QueueResourceSample(stage);
#endif
    }

#if DEBUG
    private void QueueResourceSample(string stage)
    {
        var depth = NavigationQueueDepth;
        var peak = PeakNavigationQueueDepth;
        if (Interlocked.CompareExchange(ref _samplingResources, 1, 0) != 0) return;
        var previewAge = _debugPreviewTiming is { Finished: false } timing
            ? DebugMilliseconds(timing.StartedAt, Stopwatch.GetTimestamp()) : 0;
        int? browserProcesses = null;
        if (stage != "opening")
        {
            try { browserProcesses = _budgetEnvironment?.GetProcessInfos().Count ?? 0; }
            catch (Exception error) when (BrowserHost.IsBrowserFailure(error)) { }
        }
        _ = Task.Run(() =>
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                var sample = new
                {
                    TimestampUtc = DateTime.UtcNow, Stage = stage, OwnerPid = process.Id,
                    Handles = process.HandleCount,
                    HandleTypes = stage is "opening" or "hidden" ? null : SnapshotHandleTypes(process.Handle),
                    Gdi = GetGuiResources(process.Handle, 0), User = GetGuiResources(process.Handle, 1),
                    Threads = process.Threads.Count, PrivateBytes = process.PrivateMemorySize64,
                    ManagedBytes = GC.GetTotalMemory(false), WorkingSetBytes = process.WorkingSet64,
                    WorkerChildren = WorkerProcess.ActiveCount, BrowserProcesses = browserProcesses,
                    PreviewAgeMs = previewAge, OldestWorkerMs = WorkerProcess.OldestRequestAge.TotalMilliseconds,
                    ImageCacheBytes = RenderedPreviewCache.Shared.Bytes, PayloadCacheBytes = NativePayloadCache.Shared.Bytes,
                    TemporaryBytes = WorkerWorkspace.GetTemporaryBytes(), WorkerWorkspace.CleanupFailures,
                    NavigationQueueDepth = depth, PeakNavigationQueueDepth = peak
                };
                using var file = new FileStream(Path.Combine(AppContext.BaseDirectory, "preview-resources.jsonl"),
                    FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
                if (file.Length > 512 * 1024) file.SetLength(0);
                file.Position = file.Length;
                JsonSerializer.Serialize(file, sample);
                file.WriteByte(10);
            }
            catch (Exception ex) { Debug.WriteLine($"Resource sample: {ex.GetType().Name}"); }
            finally { Volatile.Write(ref _samplingResources, 0); }
        });
    }

    // Debug only, x64. Snapshot the current process's handle table without querying
    // object names. Type indices vary by boot, so label known types via live probes.
    private static Dictionary<string, int>? SnapshotHandleTypes(IntPtr process)
    {
        if (IntPtr.Size != 8) return null;
        const int processHandleInformation = 51, header = 16, entry = 40, typeOffset = 28;
        using var sample = File.OpenHandle(Environment.ProcessPath!, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var signal = new ManualResetEvent(false);
        var known = new Dictionary<long, string>
        {
            [sample.DangerousGetHandle().ToInt64()] = "File",
            [signal.SafeWaitHandle.DangerousGetHandle().ToInt64()] = "Event",
            [process.ToInt64()] = "Process"
        };
        var data = new byte[128 * 1024];
        var status = NtQueryInformationProcess(process, processHandleInformation, data, data.Length, out var length);
        if (status != 0 && length > data.Length && length <= 4 * 1024 * 1024)
        {
            data = new byte[length + 4096];
            status = NtQueryInformationProcess(process, processHandleInformation, data, data.Length, out length);
        }
        if (status != 0 || length < header || length > data.Length) return null;
        var count = BitConverter.ToInt64(data, 0);
        if (count < 0 || count > (length - header) / entry) return null;
        var counts = new Dictionary<int, int>();
        var labels = new Dictionary<int, string>();
        for (var i = 0; i < count; i++)
        {
            var offset = header + i * entry;
            var type = BitConverter.ToInt32(data, offset + typeOffset);
            if (known.TryGetValue(BitConverter.ToInt64(data, offset), out var label))
                labels[type] = label; // exclude probes, including the diagnostic process handle
            else counts[type] = counts.GetValueOrDefault(type) + 1;
        }
        return labels.Count == known.Count
            ? counts.ToDictionary(pair => labels.GetValueOrDefault(pair.Key, $"Type{pair.Key}"), pair => pair.Value)
            : null;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass,
        [Out] byte[] data, int length, out int returnedLength);

    private static int _samplingResources;
    [DllImport("user32.dll")] private static extern uint GetGuiResources(IntPtr process, uint flags);
#endif
}

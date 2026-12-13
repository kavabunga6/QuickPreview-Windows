#if DEBUG
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text.Json;
using System.Threading.Channels;

namespace QuickPreview;

internal sealed record PreviewDebugTimingEntry(DateTime TimestampUtc, string FileId, string Status,
    double ElapsedMs, double? PreparationMs, double WaitMs, double FileMs, double ProcessingMs,
    double? FrameMs, double? PostPreparationFrameMs, double? ExplorerToFrameMs,
    string FrameObservation = "WPF CompositionTarget.Rendering proxy",
    double? ExplorerToRequestMs = null, double? QueueMs = null, double? StartMs = null,
    double? WorkerMs = null, double? TransferMs = null, bool CacheHit = false, bool JoinedPrefetch = false,
    bool SharedPixels = false);

/// <summary>Debug-only, bounded diagnostics. File I/O and JSON run away from WPF.</summary>
internal static class PreviewDebugLog
{
    private const int MaximumBytes = 2 * 1024 * 1024;
    private static readonly ChannelWriter<PreviewDebugTimingEntry>? Pending;

    internal static bool Enabled => Pending is not null;

    static PreviewDebugLog()
    {
        if (Environment.GetEnvironmentVariable("QUICKPREVIEW_DEBUG_LOGS") != "1") return;

        var queue = Channel.CreateBounded<PreviewDebugTimingEntry>(new BoundedChannelOptions(64)
        {
            SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest
        });
        Pending = queue.Writer;
        _ = Task.Run(() => WriteLoopAsync(queue.Reader));
    }

    internal static void Write(PreviewDebugTimingEntry entry) => Pending?.TryWrite(entry);

    private static async Task WriteLoopAsync(ChannelReader<PreviewDebugTimingEntry> reader)
    {
        byte[] newline = { (byte)'\n' };
        await foreach (var entry in reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                var line = JsonSerializer.SerializeToUtf8Bytes(entry);
                if (line.Length + newline.Length > MaximumBytes) continue;
                var path = Path.Combine(AppContext.BaseDirectory, "preview-timings.jsonl");
                await using var output = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read,
                    4096, FileOptions.Asynchronous);
                if (output.Length > MaximumBytes - line.Length - newline.Length) output.SetLength(0);
                output.Position = output.Length;
                await output.WriteAsync(line.AsMemory()).ConfigureAwait(false);
                await output.WriteAsync(newline.AsMemory()).ConfigureAwait(false);
                await output.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or SecurityException or JsonException)
            {
                // A locked/read-only log must never fail previewing or block input.
                Debug.WriteLine($"QuickPreview timing log unavailable: {error.GetType().Name}");
            }
        }
    }
}
#endif

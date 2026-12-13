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
    private static readonly byte[] Newline = { (byte)'\n' };
    private static readonly Channel<PreviewDebugTimingEntry> Pending = Channel.CreateBounded<PreviewDebugTimingEntry>(
        new BoundedChannelOptions(64) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.DropOldest });

    static PreviewDebugLog() => _ = Task.Run(WriteLoopAsync);
    internal static void Write(PreviewDebugTimingEntry entry) => Pending.Writer.TryWrite(entry);

    private static async Task WriteLoopAsync()
    {
        await foreach (var entry in Pending.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                var line = JsonSerializer.SerializeToUtf8Bytes(entry);
                if (line.Length + Newline.Length > MaximumBytes) continue;
                var path = Path.Combine(AppContext.BaseDirectory, "preview-timings.jsonl");
                await using var output = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read,
                    4096, FileOptions.Asynchronous);
                if (output.Length > MaximumBytes - line.Length - Newline.Length) output.SetLength(0);
                output.Position = output.Length;
                await output.WriteAsync(line.AsMemory()).ConfigureAwait(false);
                await output.WriteAsync(Newline.AsMemory()).ConfigureAwait(false);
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

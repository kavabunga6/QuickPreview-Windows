using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;

namespace QuickPreview;

internal sealed record RenderedPreview(BitmapSource Image, string Summary);

// Complex native decoders run in a disposable process. A corrupt drawing or image
// cannot retain the preview UI, and selection changes terminate outstanding work.
internal static class IsolatedPreviewWorker
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    internal static SemaphoreSlim WorkerGate => Gate;
    public static Task<RenderedPreview> RenderAsync(string kind, string path, CancellationToken token) =>
        RenderCoreAsync(kind, path, WorkerProcess.DecodeBudget(kind, path), token);

    internal static async Task<BitmapSource?> TryGetThumbnailAsync(string path, int size, CancellationToken token)
    {
        if (size is not (512 or 900)) throw new ArgumentOutOfRangeException(nameof(size));
        try
        {
            var kind = size == 512 ? "artwork" : "system-thumbnail";
            return (await RenderCoreAsync(kind, path, TimeSpan.FromSeconds(2), token).ConfigureAwait(false)).Image;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            // Artwork and Shell previews are optional.
            return null;
        }
    }

    private static async Task<RenderedPreview> RenderCoreAsync(string kind, string path, TimeSpan timeout, CancellationToken token)
    {
        var key = await RenderedPreviewCache.CreateKeyAsync(kind, path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (key is not null && RenderedPreviewCache.Shared.TryGet(key, out var cached)) return cached!;

        async Task<RenderedPreview?> CheckCacheAsync()
        {
            // An earlier request may have populated the cache while we waited.
            if (key is null) return null;
            key = await RenderedPreviewCache.CreateKeyAsync(kind, path, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return key is not null && RenderedPreviewCache.Shared.TryGet(key, out var found) ? found : null;
        }

        var executable = Path.Combine(AppContext.BaseDirectory, "QuickPreview.exe");
        var result = await WorkerProcess.RunAsync(executable, kind, path, false, timeout, null,
            (directory, status) =>
            {
                var rawPath = Path.Combine(directory, "preview.bgra");
                var imagePath = File.Exists(rawPath) ? rawPath : Path.Combine(directory, "preview.png");
                var maximumBytes = imagePath == rawPath ? PreviewBitmapTransport.MaximumFileBytes : 80L * 1024 * 1024;
                if (!File.Exists(imagePath) || new FileInfo(imagePath).Length > maximumBytes)
                    throw new IOException("Обработчик не вернул изображение предпросмотра.");
                return new RenderedPreview(DecodeTransport(imagePath, token), status.Summary);
            }, token, checkCache: CheckCacheAsync,
            store: preview => RenderedPreviewCache.Shared.StoreIfCurrentAsync(key, preview, token)).ConfigureAwait(false)
            ?? throw new NotSupportedException("Формат файла не поддерживается.");
        token.ThrowIfCancellationRequested();
        return result;
    }

    internal static BitmapSource DecodeTransport(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (Path.GetExtension(path).Equals(".bgra", StringComparison.OrdinalIgnoreCase))
            return PreviewBitmapTransport.Read(path, token);
        using var file = File.OpenRead(path);
        var decoder = BitmapDecoder.Create(file, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        var frame = decoder.Frames[0];
        if (frame.PixelWidth <= 0 || frame.PixelHeight <= 0 ||
            (long)frame.PixelWidth * frame.PixelHeight > 16_000_000 ||
            frame.PixelWidth > 16384 || frame.PixelHeight > 16384)
            throw new NotSupportedException("Изображение превышает предел памяти предпросмотра.");
        file.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit(); bitmap.CacheOption = BitmapCacheOption.OnLoad; bitmap.StreamSource = file; bitmap.EndInit();
        bitmap.Freeze();
        token.ThrowIfCancellationRequested();
        return bitmap;
    }

    internal sealed class PreviewJob : IDisposable
    {
        private readonly SafeFileHandle _handle;
        public PreviewJob()
        {
            _handle = CreateJobObject(IntPtr.Zero, null);
            try
            {
                if (_handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                Configure();
            }
            catch
            {
                _handle.Dispose();
                throw;
            }
        }
        private void Configure()
        {
            var limits = new ExtendedLimits
            {
                Basic = new BasicLimits { Flags = 0x2000 | 0x100 | 0x8 | 0x20, ActiveProcessLimit = 1, PriorityClass = 0x4000 },
                ProcessMemoryLimit = (UIntPtr)(1024UL * 1024 * 1024)
            };
            if (!SetInformationJobObject(_handle, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            // At most one decoder, below-normal priority, with a 25% system CPU
            // ceiling. Memory/time/cancellation limits remain independent.
            var cpu = new CpuRateLimits { Flags = 0x1 | 0x4, Rate = 2500 };
            if (!SetCpuInformationJobObject(_handle, 15, ref cpu, (uint)Marshal.SizeOf<CpuRateLimits>()))
                Debug.WriteLine($"QuickPreview decoder CPU cap unavailable: {Marshal.GetLastWin32Error()}");
        }
        public void Assign(Process process)
        {
            if (!AssignProcessToJobObject(_handle, process.Handle))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        public void Dispose() => _handle.Dispose();
        [StructLayout(LayoutKind.Sequential)] private struct BasicLimits
        {
            public long ProcessUserTime, JobUserTime; public uint Flags;
            public UIntPtr MinimumWorkingSet, MaximumWorkingSet; public uint ActiveProcessLimit;
            public UIntPtr Affinity; public uint PriorityClass, SchedulingClass;
        }
        [StructLayout(LayoutKind.Sequential)] private struct IoCounters
        { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
        [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits
        {
            public BasicLimits Basic; public IoCounters Io;
            public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
        }
        [StructLayout(LayoutKind.Sequential)] private struct CpuRateLimits { public uint Flags, Rate; }
        [DllImport("kernel32.dll", EntryPoint = "SetInformationJobObject", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetCpuInformationJobObject(SafeFileHandle job, int informationClass, ref CpuRateLimits limits, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimits limits, uint size);
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    }
}

using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

// Test-only observation. Only workers at the explicitly supplied test path are
// counted. Explorer CPU belongs to its whole process, including other windows.
internal sealed class BrowseTelemetry : IDisposable
{
    private readonly string _worker;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<int, Process> _children = new();
    private readonly Process _host = Process.GetCurrentProcess();
    private readonly Process? _explorer;
    private readonly double _hostCpu, _explorerCpu;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Task _poll;
    private long _hostPeak, _childPeak;
    private int _memorySamples;

    internal BrowseTelemetry(string worker, IntPtr explorer)
    {
        _worker = Path.GetFullPath(worker);
        _hostCpu = Cpu(_host);
        if (explorer != IntPtr.Zero)
        {
            GetWindowThreadProcessId(explorer, out var id);
            _explorer = Process.GetProcessById((int)id);
            _explorerCpu = Cpu(_explorer);
        }
        _poll = Task.Run(PollAsync);
    }

    private async Task PollAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(_worker)))
            {
                try
                {
                    if (!_children.ContainsKey(process.Id) &&
                        string.Equals(process.MainModule?.FileName, _worker, StringComparison.OrdinalIgnoreCase))
                    { _ = process.SafeHandle; _children.Add(process.Id, process); continue; }
                }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                process.Dispose();
            }
            Observe(_host, ref _hostPeak);
            long simultaneousChildren = 0;
            foreach (var child in _children.Values)
            {
                long resident = 0; Observe(child, ref resident);
                simultaneousChildren += resident;
            }
            _childPeak = Math.Max(_childPeak, simultaneousChildren);
            try { await Task.Delay(50, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    private void Observe(Process process, ref long peak)
    {
        try
        {
            if (GetProcessMemoryInfo(process.SafeHandle, out var counters, (uint)Marshal.SizeOf<MemoryCounters>()))
            { peak = Math.Max(peak, (long)counters.WorkingSetSize); _memorySamples++; }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    internal async Task<object> FinishAsync()
    {
        _stop.Cancel(); await _poll.ConfigureAwait(false);
        return new
        {
            ElapsedMs = _clock.Elapsed.TotalMilliseconds,
            HostCpuMs = Cpu(_host) - _hostCpu,
            ExplorerWholeProcessCpuMs = _explorer is null ? (double?)null : Cpu(_explorer) - _explorerCpu,
            ObservedWorkers = _children.Count,
            ObservedWorkerCpuMs = _children.Values.Sum(Cpu),
            HostSampledPeakWorkingSetMiB = _hostPeak / 1048576d,
            WorkersSampledPeakWorkingSetMiB = _childPeak / 1048576d,
            MemorySamples = _memorySamples,
            Scope = "50ms sampled RSS; short workers may be missed. Worker CPU uses retained process handles. Host includes monitor overhead. Explorer CPU includes all windows in its process. CPU accounting is quantized; no cold OS-cache claim."
        };
    }

    private static double Cpu(Process process) =>
        GetProcessTimes(process.SafeHandle, out _, out _, out var kernel, out var user) ? (kernel + user) / 10000d : 0;

    public void Dispose()
    {
        _stop.Cancel(); _poll.GetAwaiter().GetResult();
        foreach (var child in _children.Values) child.Dispose();
        _explorer?.Dispose(); _host.Dispose(); _stop.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)] private struct MemoryCounters
    {
        public uint Size, PageFaultCount;
        public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
            QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("psapi.dll")] private static extern bool GetProcessMemoryInfo(SafeProcessHandle process, out MemoryCounters counters, uint size);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
}

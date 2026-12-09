using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using QuickPreview;

internal sealed class ProductionJob : IDisposable
{
    private static readonly Type JobType = typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker+PreviewJob", true)!;
    private readonly IDisposable _job = (IDisposable)Activator.CreateInstance(JobType, nonPublic: true)!;
    private readonly SafeFileHandle _handle;
    internal ProductionJob()
    {
        _handle = (SafeFileHandle)JobType.GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_job)!;
        var limits = Limits();
        if (limits.ProcessMemoryLimit.ToUInt64() != 1024UL * 1024 * 1024 ||
            limits.Basic.ActiveProcessLimit != 1 || limits.Basic.PriorityClass != 0x4000 ||
            (limits.Basic.Flags & 0x2000) == 0)
            throw new InvalidOperationException("Production job policy changed; review comparison before continuing.");
        if (!Native.QueryCpuJob(_handle, 15, out var cpu, (uint)Marshal.SizeOf<Native.CpuRate>(), IntPtr.Zero) ||
            (cpu.Flags & 0x5) != 0x5 || cpu.Rate != 2500)
            throw new InvalidOperationException("The production 25% system CPU ceiling is not active.");
    }

    internal void Assign(Process process) => JobType.GetMethod("Assign", BindingFlags.Instance | BindingFlags.Public)!.Invoke(_job, new object[] { process });
    internal ulong PeakProcessMemoryBytes() => Limits().PeakProcessMemory.ToUInt64();
    private Native.ExtendedLimits Limits()
    {
        if (!Native.QueryExtendedJob(_handle, 9, out var limits, (uint)Marshal.SizeOf<Native.ExtendedLimits>(), IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return limits;
    }
    public void Dispose() => _job.Dispose();
}

internal sealed record MemoryObservation(ulong PeakWorkingSetBytes, ulong PeakPrivateCommitBytes,
    int SuccessfulSamples, bool PostExitPeakAvailable);
internal sealed record CpuObservation(double UserCpuMs, double KernelCpuMs, double TotalCpuMs, ulong CpuCycles);

internal static class NativeMetrics
{
    internal static void Prime()
    {
        using var current = Process.GetCurrentProcess();
        _ = Cpu(current);
        _ = Native.GetProcessMemoryInfo(current.SafeHandle, out _, (uint)Marshal.SizeOf<Native.MemoryCounters>());
        using var job = new ProductionJob();
        _ = job.PeakProcessMemoryBytes();
    }

    internal static CpuObservation Cpu(Process process)
    {
        if (!Native.GetProcessTimes(process.SafeHandle, out _, out _, out var kernel, out var user))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!Native.QueryProcessCycleTime(process.SafeHandle, out var cycles))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return new(user / 10_000d, kernel / 10_000d, (user + kernel) / 10_000d, cycles);
    }

    // PSAPI peak counters are sampled independently of child lifetime. The job
    // peak below is the primary memory metric: Windows tracks it continuously,
    // including very short workers that could fit between sampling intervals.
    internal static async Task<MemoryObservation> ObserveMemoryAsync(Process process, CancellationToken token)
    {
        ulong peakWorking = 0, peakCommit = 0;
        var samples = 0;
        var afterExit = false;
        while (true)
        {
            var exited = process.HasExited;
            if (Native.GetProcessMemoryInfo(process.SafeHandle, out var memory, (uint)Marshal.SizeOf<Native.MemoryCounters>()))
            {
                peakWorking = Math.Max(peakWorking, memory.PeakWorkingSet.ToUInt64());
                peakCommit = Math.Max(peakCommit, memory.PeakPagefileUsage.ToUInt64());
                samples++;
                if (exited && memory.PeakWorkingSet.ToUInt64() != 0) afterExit = true;
            }
            if (exited || token.IsCancellationRequested) break;
            try { await Task.Delay(2, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        return new(peakWorking, peakCommit, samples, afterExit);
    }
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] internal struct BasicLimits
    {
        public long ProcessUserTime, JobUserTime;
        public uint Flags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct IoCounters
    {
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct CpuRate { public uint Flags, Rate; }
    [StructLayout(LayoutKind.Sequential)] internal struct MemoryCounters
    {
        public uint Size, PageFaultCount;
        public UIntPtr PeakWorkingSet, WorkingSet, QuotaPeakPagedPool, QuotaPagedPool,
            QuotaPeakNonPagedPool, QuotaNonPagedPool, PagefileUsage, PeakPagefileUsage, PrivateUsage;
    }

    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool QueryExtendedJob(SafeFileHandle job, int informationClass, out ExtendedLimits limits, uint size, IntPtr returnLength);
    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool QueryCpuJob(SafeFileHandle job, int informationClass, out CpuRate limits, uint size, IntPtr returnLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool QueryProcessCycleTime(SafeProcessHandle process, out ulong cycles);
    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetProcessMemoryInfo(SafeProcessHandle process, out MemoryCounters counters, uint size);
}

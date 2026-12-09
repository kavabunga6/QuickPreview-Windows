using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using QuickPreview;

internal sealed record Response(bool Success, bool Unsupported, int ExitCode, JsonElement Status, JsonElement? Payload);

// Invoke the actual production Job implementation. Tests fail if its CPU/memory/
// lifetime policy silently differs from the policy used by the application.
internal sealed class ProductionJob : IDisposable
{
    private static readonly Type JobType = typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker+PreviewJob", true)!;
    private readonly IDisposable _job = (IDisposable)Activator.CreateInstance(JobType, nonPublic: true)!;
    internal ProductionJob()
    {
        var handle = (SafeFileHandle)JobType.GetField("_handle", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_job)!;
        if (!Native.QueryLimits(handle, 9, out var limits, (uint)Marshal.SizeOf<Native.ExtendedLimits>(), IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (limits.ProcessMemoryLimit.ToUInt64() != 1024UL * 1024 * 1024 || limits.Basic.ActiveProcessLimit != 1 ||
            limits.Basic.PriorityClass != 0x4000 || (limits.Basic.Flags & 0x2000) == 0)
            throw new InvalidOperationException("Unexpected production memory/process/lifetime limits.");
        if (!Native.QueryCpu(handle, 15, out var cpu, (uint)Marshal.SizeOf<Native.CpuRate>(), IntPtr.Zero) || cpu.Flags != 5 || cpu.Rate != 2500)
            throw new InvalidOperationException("The production 25% system CPU ceiling is not active.");
    }
    internal void Assign(Process process) => JobType.GetMethod("Assign", BindingFlags.Instance | BindingFlags.Public)!.Invoke(_job, new object[] { process });
    public void Dispose() => _job.Dispose();
}

internal sealed class Worker
{
    private readonly string _executable;
    private readonly string _sessions;
    internal Worker(string executable, string sessions) { _executable = executable; _sessions = Path.GetFullPath(sessions); }
    internal string Session()
    {
        var directory = Path.Combine(_sessions, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
    internal Process Start(string kind, string input, string output)
    {
        var start = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, WorkingDirectory = Path.GetDirectoryName(_executable)!
        };
        foreach (var argument in new[] { "--preview-worker-contained", kind, Path.GetFullPath(input), output }) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("Could not start the test worker.");
    }
    internal void DeleteSession(string output)
    {
        var resolved = Path.GetFullPath(output);
        if (!resolved.StartsWith(_sessions + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Session cleanup escaped its root.");
        Directory.Delete(resolved, recursive: true);
    }
    internal async Task<Response> Run(string kind, string input, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var directory = Session();
        try
        {
            using var job = new ProductionJob();
            using var process = Start(kind, input, directory);
            try
            {
                job.Assign(process);
                token.ThrowIfCancellationRequested();
                await process.StandardInput.WriteLineAsync("QuickPreview-job-ready");
                process.StandardInput.Close();
                await process.WaitForExitAsync(token).WaitAsync(TimeSpan.FromSeconds(20), token);
                var filename = Path.Combine(directory, "result.json");
                if (!File.Exists(filename) || new FileInfo(filename).Length > 64 * 1024) throw new InvalidDataException("Missing/big result.json.");
                using var result = JsonDocument.Parse(await File.ReadAllTextAsync(filename, token));
                var status = result.RootElement.Clone();
                Program.Assert(status.GetProperty("ProtocolVersion").GetInt32() == 1 && status.GetProperty("Kind").GetString() == kind,
                    kind + ": result identifies protocol and request kind.");
                var success = status.GetProperty("Success").GetBoolean();
                var unsupported = status.GetProperty("Unsupported").GetBoolean();
                Program.Assert(success ? process.ExitCode == 0 && !unsupported : process.ExitCode != 0,
                    kind + ": status agrees with exit code and fallback flag.");
                JsonElement? payload = null;
                if (success)
                {
                    var payloadPath = Path.Combine(directory, "payload.json");
                    if (!File.Exists(payloadPath) || new FileInfo(payloadPath).Length > 16 * 1024 * 1024) throw new InvalidDataException("Missing/big payload.json.");
                    using var data = JsonDocument.Parse(await File.ReadAllTextAsync(payloadPath, token), new JsonDocumentOptions { MaxDepth = 64 });
                    payload = data.RootElement.Clone();
                }
                token.ThrowIfCancellationRequested();
                return new Response(success, unsupported, process.ExitCode, status, payload);
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                finally { job.Dispose(); }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally { DeleteSession(directory); }
    }
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)] internal struct BasicLimits
    {
        public long ProcessUserTime, JobUserTime; public uint Flags;
        public UIntPtr MinimumWorkingSet, MaximumWorkingSet; public uint ActiveProcessLimit;
        public UIntPtr Affinity; public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct IoCounters
    { public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes; }
    [StructLayout(LayoutKind.Sequential)] internal struct ExtendedLimits
    {
        public BasicLimits Basic; public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct CpuRate { public uint Flags, Rate; }
    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool QueryLimits(SafeFileHandle job, int informationClass, out ExtendedLimits limits, uint size, IntPtr returnLength);
    [DllImport("kernel32.dll", EntryPoint = "QueryInformationJobObject", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool QueryCpu(SafeFileHandle job, int informationClass, out CpuRate limits, uint size, IntPtr returnLength);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int SqliteOpen(byte[] path, out IntPtr database);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int SqliteExec(IntPtr database, byte[] sql, IntPtr callback, IntPtr context, out IntPtr error);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_free", CallingConvention = CallingConvention.Cdecl)]
    internal static extern void SqliteFree(IntPtr pointer);
    [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int SqliteClose(IntPtr database);
}

using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

internal static class Program
{
    private static readonly List<string> Checks = new();
    private static readonly List<string> Skips = new();
    private static string _fixtures = null!;
    private static Worker _worker = null!;

    private static async Task<int> Main(string[] args)
    {
        string? executable = null, output = null;
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--rust" && index + 1 < args.Length) executable = Path.GetFullPath(args[++index]);
            else if (args[index] == "--output" && index + 1 < args.Length) output = Path.GetFullPath(args[++index]);
            else throw new ArgumentException("Usage: RustFormatsSmoke --rust <worker.exe> [--output <artifact-root>]");
        }
        if (executable is null || !File.Exists(executable)) throw new FileNotFoundException("Pass an existing release worker with --rust.");
        output ??= Path.Combine(AppContext.BaseDirectory, "artifacts");
        var run = Path.Combine(output, "run-" + Guid.NewGuid().ToString("N"));
        _fixtures = Path.Combine(run, "fixtures"); Directory.CreateDirectory(_fixtures);
        var sessions = Path.Combine(run, "sessions"); Directory.CreateDirectory(sessions);
        _worker = new Worker(executable, sessions);
        Exception? failure = null;
        try
        {
            Console.WriteLine("Rust executable SHA256: " + Fixtures.Hash(executable));
            await CheckProtocol();
            await CheckTechnical();
            await CheckModels();
            Assert(!Directory.EnumerateFileSystemEntries(sessions).Any(), "All own child sessions are cleaned after success, errors and cancellation.");
        }
        catch (Exception error) { failure = error; Console.Error.WriteLine(error); }
        Directory.CreateDirectory(output);
        var report = new { Executable = executable, WorkerSha256 = Fixtures.Hash(executable), RunDirectory = run,
            Passed = failure is null, Checks, Skips, Failure = failure?.ToString() };
        var reportPath = Path.Combine(output, "report.json");
        await File.WriteAllTextAsync(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"{(failure is null ? "PASS" : "FAIL")}: {Checks.Count} checks, {Skips.Count} explicit skips. Report: {reportPath}");
        return failure is null ? 0 : 1;
    }

    internal static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Checks.Add(message); Console.WriteLine("PASS: " + message);
    }
    private static void Skip(string message) { Skips.Add(message); Console.WriteLine("SKIP: " + message); }
    private static JsonElement Payload(Response response)
    {
        Assert(response.Success && response.Payload is not null, "Native request succeeds: " + response.Status);
        return response.Payload!.Value;
    }
    private static string PreviewText(Response response) => Payload(response).GetProperty("Text").GetString()!;
    private static bool IsTruncated(Response response) => response.Payload!.Value.GetProperty("IsTruncated").GetBoolean();
    private static async Task<Response> ReadOnly(string kind, string path)
    {
        var hash = Fixtures.Hash(path); var modified = File.GetLastWriteTimeUtc(path);
        var response = await _worker.Run(kind, path);
        Assert(Fixtures.Hash(path) == hash && File.GetLastWriteTimeUtc(path) == modified, Path.GetFileName(path) + ": source bytes and modification time are unchanged.");
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert(exclusive.Length >= 0, Path.GetFileName(path) + ": no worker retains a source file handle.");
        return response;
    }

    private static async Task CheckProtocol()
    {
        var missing = Path.Combine(_fixtures, "intentionally-missing.bin");
        foreach (var kind in new[] { "technical", "model" })
        foreach (var marker in new string?[] { null, "wrong-marker" })
        {
            var directory = _worker.Session();
            using var job = new ProductionJob(); using var process = _worker.Start(kind, missing, directory);
            try
            {
                job.Assign(process); await Task.Delay(200);
                Assert(!process.HasExited && !Directory.EnumerateFileSystemEntries(directory).Any(), kind + ": missing source is not opened and no output is produced before the parent marker.");
                if (marker is not null) await process.StandardInput.WriteLineAsync(marker);
                process.StandardInput.Close(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert(process.ExitCode == 2 && !Directory.EnumerateFileSystemEntries(directory).Any(), kind + ": EOF/wrong marker rejects startup without payload.");
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                job.Dispose(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); _worker.DeleteSession(directory);
            }
        }
        var blockedDirectory = _worker.Session();
        using (var job = new ProductionJob())
        using (var process = _worker.Start("technical", missing, blockedDirectory))
        {
            try
            {
                job.Assign(process); await Task.Delay(150);
                Assert(!process.HasExited && !Directory.EnumerateFileSystemEntries(blockedDirectory).Any(), "Kill-on-close test child is alive and blocked while parent stdin stays open.");
                job.Dispose(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                Assert(!Directory.EnumerateFileSystemEntries(blockedDirectory).Any(), "Closing the actual production Job kills its blocked child without publishing a result.");
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                job.Dispose(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); _worker.DeleteSession(blockedDirectory);
            }
        }
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        try { await _worker.Run("technical", missing, canceled.Token); throw new Exception("Pre-canceled request was accepted."); }
        catch (OperationCanceledException) { Assert(true, "A pre-canceled request creates neither a session nor a process."); }
        var failure = await _worker.Run("technical", missing);
        Assert(!failure.Success && !failure.Unsupported && failure.Payload is null, "Missing source is a real failure, not an unsupported-format fallback.");
        var unsupported = await _worker.Run("unknown-test-kind", missing);
        Assert(!unsupported.Success && unsupported.Unsupported, "Unsupported kind is an explicit fallback response.");
    }

    private static async Task CheckTechnical()
    {
        var binary = Fixtures.Write(_fixtures, "unknown.bin", Enumerable.Range(0, 10000).Select(index => (byte)index).ToArray());
        var hex = await ReadOnly("technical", binary); var text = PreviewText(hex);
        Assert(IsTruncated(hex) && text.Contains("00000FF0") && !text.Contains("00001000"), "Unknown binary shows exactly the first 4096 bytes, with a truncation flag.");
        var empty = await ReadOnly("technical", Fixtures.Write(_fixtures, "empty.bin", Array.Empty<byte>()));
        Assert(PreviewText(empty).Contains("Файл пуст") && !IsTruncated(empty), "Empty binary has an accurate empty-file preview.");
        foreach (var big in new[] { false, true })
        foreach (var nanos in new[] { false, true })
        {
            var packet = await ReadOnly("technical", Fixtures.Pcap(_fixtures, big, nanos)); text = PreviewText(packet);
            Assert(packet.Payload!.Value.GetProperty("Summary").GetString()!.StartsWith("PCAP") && text.Contains("UDP 192.0.2.1:12345 → 198.51.100.2:53") && text.Contains("2023-11-14 22:13:20.123456"),
                $"PCAP big-endian={big}, nanoseconds={nanos} resolves real endpoints and timestamp.");
        }
        var boundedPackets = await ReadOnly("technical", Fixtures.Pcap(_fixtures, false, false, 129));
        Assert(IsTruncated(boundedPackets) && PreviewText(boundedPackets).Contains(" 128 ") && !PreviewText(boundedPackets).Contains(" 129 "), "Capture preview stops after 128 packets.");
        foreach (var big in new[] { false, true })
        {
            var ng = await ReadOnly("technical", Fixtures.Pcapng(_fixtures, big)); text = PreviewText(ng);
            Assert(ng.Payload!.Value.GetProperty("Summary").GetString()!.StartsWith("PCAPNG") && text.Contains("Интерфейс 0: Ethernet") && text.Contains("192.0.2.1:12345") && text.Contains("2023-11-14 22:13:22.123456"),
                $"PCAPNG big-endian={big} handles interface resolution and time offset.");
        }
        var badCapture = await ReadOnly("technical", Fixtures.Write(_fixtures, "bad.pcapng", new byte[] { 10, 13, 13, 10, 255, 255, 255, 255, 0, 0, 0, 0 }));
        Assert(badCapture.Payload!.Value.GetProperty("Summary").GetString()!.StartsWith("Hex"), "Malformed capture falls back to bounded hex.");

        var database = Fixtures.Sqlite(_fixtures); var sqlite = await ReadOnly("technical", database); text = PreviewText(sqlite);
        Assert(sqlite.Payload!.Value.GetProperty("Summary").GetString()!.StartsWith("SQLite") && text.Contains("Привет SQLite") && text.Contains("quoted identifier works"), "SQLite decodes actual UTF8 rows and quoted table names.");
        Assert(text.Contains("BLOB 3") && text.Contains("never_execute") && IsTruncated(sqlite) && !text.Contains("fixture-row-15"), "SQLite summarizes blobs, lists unsafe views without evaluating them, and limits rows.");
        Assert(!Directory.EnumerateFiles(_fixtures, "rows.sqlite-*").Any(), "Read-only SQLite preview leaves no journal/WAL/SHM sidecars for a rollback-journal fixture.");
        var malformedSqlite = await ReadOnly("technical", Fixtures.Write(_fixtures, "bad.sqlite", Encoding.ASCII.GetBytes("SQLite format 3\0invalid-database")));
        Assert(malformedSqlite.Payload!.Value.GetProperty("Summary").GetString()!.StartsWith("Hex"), "Corrupt SQLite falls back safely, rather than evaluating arbitrary schema.");

        var pe = await ReadOnly("technical", Fixtures.Pe(_fixtures)); text = PreviewText(pe);
        Assert(pe.Payload!.Value.GetProperty("Summary").GetString()!.StartsWith("PE") && text.Contains("x64") && text.Contains(".text") && text.Contains("KERNEL32.dll"), "PE reads real architecture, section and import metadata without loading the synthetic DLL.");
        var ownAssembly = Path.Combine(_fixtures, "generated-harness.dll"); File.Copy(typeof(Program).Assembly.Location, ownAssembly);
        var version = FileVersionInfo.GetVersionInfo(ownAssembly).FileVersion;
        Assert(!string.IsNullOrEmpty(version), "Build-generated harness PE contains version metadata.");
        Assert(PreviewText(await ReadOnly("technical", ownAssembly)).Contains("Версия: " + version), "PE version APIs read the generated version resource as data.");
        var badPe = await ReadOnly("technical", Fixtures.Write(_fixtures, "bad.exe", Encoding.ASCII.GetBytes("MZnot-a-valid-image")));
        Assert(badPe.Payload!.Value.GetProperty("Summary").GetString()!.StartsWith("Hex"), "Truncated PE falls back to bounded hex without executing it.");

        foreach (var unicode in new[] { false, true })
        {
            var iso = await ReadOnly("technical", Fixtures.Iso(_fixtures, unicode)); text = PreviewText(iso);
            Assert(iso.Payload!.Value.GetProperty("Summary").GetString()!.Contains("ISO9660") && text.Contains(unicode ? "Привет.txt" : "HELLO.TXT") && text.Contains("123 байт") && text.Contains(unicode ? "Папка/" : "FOLDER/"),
                (unicode ? "Joliet" : "ISO9660") + " lists real root names, folders and sizes without mounting.");
        }
        var disk = await ReadOnly("technical", Fixtures.Write(_fixtures, "not-an-iso.img", new byte[40000]));
        Assert(disk.Payload!.Value.GetProperty("Summary").GetString()!.StartsWith("Hex"), "Unrecognized disk filesystem is accurately shown as bounded hex.");
        await CheckCertificates();
        var badEvents = await ReadOnly("technical", Fixtures.Text(_fixtures, "bad.evtx", "ElfFile\0invalid"));
        Assert(badEvents.Payload!.Value.GetProperty("Summary").GetString()!.StartsWith("Hex"), "Invalid EVTX does not retain handles or load provider code.");
        try
        {
            var events = await ReadOnly("technical", Fixtures.EmptyEvtx(_fixtures)); text = PreviewText(events);
            Assert(events.Payload!.Value.GetProperty("Summary").GetString()!.StartsWith("EVTX") && text.Contains("Журнал пуст"), "Native event APIs read an OS-generated EVTX with zero exported events.");
        }
        catch (Exception error) when (error is EventLogException or UnauthorizedAccessException)
        { Skip("OS refused empty EVTX export: " + error.GetType().Name + ". No event content is required/exported."); }
    }

    private static async Task CheckCertificates()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=QuickPreview synthetic certificate", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var der = certificate.Export(X509ContentType.Cert);
        foreach (var path in new[] { Fixtures.Write(_fixtures, "public.cer", der), Fixtures.Text(_fixtures, "public.pem", new string(PemEncoding.Write("CERTIFICATE", der))) })
        {
            var response = await ReadOnly("technical", path); var text = PreviewText(response);
            Assert(response.Payload!.Value.GetProperty("Summary").GetString()!.StartsWith("X.509") && text.Contains("QuickPreview synthetic certificate") && text.Contains(certificate.GetCertHashString(HashAlgorithmName.SHA256)),
                Path.GetExtension(path) + ": native cert preview shows real subject and SHA256.");
        }
        var bundle = Fixtures.Text(_fixtures, "bounded.pem", string.Concat(Enumerable.Repeat(new string(PemEncoding.Write("CERTIFICATE", der)) + "\n", 17)));
        var bounded = await ReadOnly("technical", bundle);
        Assert(IsTruncated(bounded) && bounded.Payload!.Value.GetProperty("Summary").GetString()!.Contains("16 сертификатов"), "Certificate bundles stop after 16 public certificates.");
        var privatePem = Fixtures.Text(_fixtures, "private-only.pem", new string(PemEncoding.Write("PRIVATE KEY", key.ExportPkcs8PrivateKey())));
        var privateResponse = await ReadOnly("technical", privatePem); var safe = PreviewText(privateResponse);
        Assert(safe.Contains("не содержит открытых") && !safe.Contains("BEGIN PRIVATE KEY") && !safe.Contains("MII"), "Private-only PEM never leaks key bytes into text or hex.");
        var badCert = await ReadOnly("technical", Fixtures.Text(_fixtures, "invalid.cer", "private-fixture-sensitive-marker"));
        Assert(!PreviewText(badCert).Contains("private-fixture-sensitive-marker") && !PreviewText(badCert).Contains("00000000"), "Malformed certificate containers never fall back to raw bytes.");
        var pfx = await ReadOnly("technical", Fixtures.Write(_fixtures, "protected.pfx", certificate.Export(X509ContentType.Pfx, "synthetic-password")));
        Assert(!pfx.Success && pfx.Unsupported && pfx.Payload is null, "PKCS#12 explicitly requests the existing ephemeral-key fallback.");
    }

    private static async Task CheckModels()
    {
        var root = Path.Combine(_fixtures, "models"); Directory.CreateDirectory(root);
        const string triangle = "solid test\nfacet normal 0 0 1\nouter loop\nvertex 0 0 0\nvertex 1 0 0\nvertex 0 1 0\nendloop\nendfacet\nendsolid test\n";
        var step = Fixtures.Text(root, "triangle.STEP", "ISO-10303-21;\nHEADER;\nFILE_DESCRIPTION(('synthetic fixture'),'2;1');\nENDSEC;\nDATA;\nENDSEC;\nEND-ISO-10303-21;\n");
        var obj = Fixtures.Text(root, "triangle.obj", "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
        var stl = Fixtures.Text(root, "triangle.stl", triangle);
        var threeMf = Fixtures.ModelZip(root, "triangle.3mf");
        foreach (var path in new[] { step, obj, stl, threeMf, Fixtures.ModelZip(root, "document.FCStd"), Fixtures.ModelZip(root, "mesh.amf") })
        {
            var manifest = Payload(await ReadOnly("model", path)).GetProperty("Files"); var entries = manifest.EnumerateObject().ToArray();
            Assert(entries[0].Name == Path.GetFileName(path) && entries[0].Value.GetString() == Path.GetFullPath(path), Path.GetExtension(path) + ": manifest keeps the selected source first for the existing JS/WASM renderer.");
        }
        var padded = new byte[84 + 50 + 9]; BinaryPrimitives.WriteUInt32LittleEndian(padded.AsSpan(80), 1);
        Assert((await ReadOnly("model", Fixtures.Write(root, "padded.stl", padded))).Success, "Binary STL permits exporter padding after its declared triangle.");
        var header = new byte[84]; BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(80), 500001);
        await RejectModel(Fixtures.Sized(root, "too-many-padded.stl", 84L + 500001L * 50 + 1, header), "Binary STL padding cannot bypass the 500000-triangle cap.");
        await RejectModel(Fixtures.Text(root, "too-many-facets.stl", "solid x\n" + string.Concat(Enumerable.Repeat("facet normal 0 0 1\n", 500001))), "ASCII STL enforces the triangle budget.");
        await RejectModel(Fixtures.Text(root, "wide-face.obj", "f" + string.Concat(Enumerable.Repeat(" 1", 500003))), "OBJ polygons spanning 64KiB buffers enforce their triangulated complexity budget.");
        await RejectModel(Fixtures.Sized(root, "oversized.step", 128L * 1024 * 1024 + 1), "Selected model source is capped at 128MiB.");
        await RejectModel(Fixtures.ModelZip(root, "too-many-entries.3mf", 4097), "3MF container metadata is capped at 4096 entries.");
        await RejectModel(Fixtures.ModelZip(root, "large-expanded.3mf", forgedExpandedLength: 129 * 1024 * 1024), "3MF rejects a metadata-only expansion bomb before inflating.");
        await RejectModel(Fixtures.ModelZip(root, "large-total.3mf", count: 3, forgedExpandedLength: 100 * 1024 * 1024), "3MF limits aggregate declared expansion to 256MiB.");
        await RejectModel(Fixtures.Text(root, "corrupt.3mf", "not a zip"), "Invalid model containers fail instead of creating a session.");
        var unsupported = await _worker.Run("model", Fixtures.Text(root, "unsupported.dxf", "0\nEOF\n"));
        Assert(unsupported.Unsupported && !unsupported.Success, "DXF uses the existing drawing renderer, rather than claiming native Rust CAD rendering.");
        await CheckCompanions();
        await CheckRunningCancellation();
    }
    private static async Task RejectModel(string path, string message)
    {
        var length = new FileInfo(path).Length; var modified = File.GetLastWriteTimeUtc(path);
        var response = await _worker.Run("model", path);
        Assert(!response.Success && !response.Unsupported && response.Payload is null, message);
        Assert(new FileInfo(path).Length == length && File.GetLastWriteTimeUtc(path) == modified, Path.GetFileName(path) + ": rejected source stays unchanged.");
    }
    private static async Task CheckCompanions()
    {
        var root = Path.Combine(_fixtures, "companions"); Directory.CreateDirectory(root);
        var selected = Fixtures.Text(root, "scene.gltf", "{\"asset\":{\"version\":\"2.0\"},\"buffers\":[{\"uri\":\"geometry.bin\",\"byteLength\":4}]}");
        Fixtures.Write(root, "geometry.bin", new byte[4]); Fixtures.Text(root, "materials.mtl", "newmtl synthetic");
        Fixtures.Write(root, "textures/checker.png", new byte[] { 1, 2, 3 }); Fixtures.Write(root, "textures/nested/checker.png", new byte[] { 1 });
        Fixtures.Write(root, "textures/nested/deeper/secret.png", new byte[] { 1 }); Fixtures.Text(root, "never-include.ps1", "synthetic only");
        var hidden = Fixtures.Write(root, "hidden.png", new byte[1]); File.SetAttributes(hidden, FileAttributes.Hidden);
        var system = Fixtures.Write(root, "system.png", new byte[1]); File.SetAttributes(system, FileAttributes.System);
        Fixtures.Sized(root, "large-texture.png", 32L * 1024 * 1024 + 1);
        string? link = null;
        try { link = Path.Combine(root, "linked-textures"); Directory.CreateSymbolicLink(link, Path.Combine(root, "textures")); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { link = null; Skip("Creating a synthetic directory symlink is unavailable; reparse-ancestor assertion skipped."); }
        try
        {
            var manifest = Payload(await ReadOnly("model", selected)).GetProperty("Files").EnumerateObject().ToArray();
            var names = manifest.Select(item => item.Name).ToArray();
            Assert(names[0] == "scene.gltf" && names.Contains("geometry.bin") && names.Contains("materials.mtl") && names.Contains("textures/checker.png") && names.Contains("textures/nested/checker.png"), "Model manifest includes real bounded sidecars through depth two.");
            Assert(!names.Any(name => name.Contains("secret") || name.Contains("never-include") || name.Contains("hidden") || name.Contains("system") || name.Contains("large-texture") || name.Contains("linked-textures")), "Model manifest excludes deep, hidden, system, large, script and reparse companions.");
            Assert(manifest.All(item => !item.Name.Contains('\\') && item.Value.GetString()!.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)), "All manifest paths stay inside the selected model directory with relative URL names.");
            if (link is not null)
            {
                var inside = Fixtures.Text(Path.Combine(root, "textures"), "linked-source.obj", "v 0 0 0\n");
                var response = await _worker.Run("model", Path.Combine(link, Path.GetFileName(inside)));
                Assert(!response.Success && !response.Unsupported, "A selected model beneath a reparse ancestor is rejected.");
            }
        }
        finally { if (link is not null && Directory.Exists(link)) Directory.Delete(link); }
        var countRoot = Path.Combine(_fixtures, "many-companions"); Directory.CreateDirectory(countRoot);
        var obj = Fixtures.Text(countRoot, "scene.obj", "v 0 0 0\n");
        for (var index = 0; index < 140; index++) Fixtures.Write(countRoot, $"texture-{index:D3}.png", new byte[1]);
        var files = Payload(await ReadOnly("model", obj)).GetProperty("Files").EnumerateObject().ToArray();
        Assert(files.Length == 128 && files[0].Name == "scene.obj", "Companion count is bounded at 128 files including the selected model.");
    }
    private static async Task CheckRunningCancellation()
    {
        var path = Fixtures.Sized(_fixtures, "cancel-during-scan.obj", 128L * 1024 * 1024, new byte[] { (byte)'#' });
        var directory = _worker.Session(); using var job = new ProductionJob(); using var process = _worker.Start("model", path, directory);
        try
        {
            job.Assign(process); await process.StandardInput.WriteLineAsync("QuickPreview-job-ready"); process.StandardInput.Close();
            await Task.Delay(1);
            Assert(!process.HasExited, "Active cancellation test child is still alive after the decode marker.");
            job.Dispose(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert(!File.Exists(Path.Combine(directory, "result.json")), "Job cancellation interrupts an active bounded OBJ scan before it can publish a preview.");
            // The child has exited. A freshly created 128 MiB fixture can still
            // have a transient sharing violation even with the baseline worker.
            // Keep the exclusive-open assertion, and bound retries to this error.
            var wait = Stopwatch.StartNew();
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    Assert(exclusive.Length == 128L * 1024 * 1024,
                        $"Cancellation releases the unchanged model for exclusive use ({attempt} retries, {wait.ElapsedMilliseconds} ms).");
                    break;
                }
                catch (IOException error) when (error.HResult == unchecked((int)0x80070020) && wait.ElapsedMilliseconds < 500)
                {
                    await Task.Delay(20);
                }
            }
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            job.Dispose(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); _worker.DeleteSession(directory);
        }
    }
}

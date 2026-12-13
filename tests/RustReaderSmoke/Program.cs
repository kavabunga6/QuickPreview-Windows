using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenMcdf;
using QuickPreview;

internal static class Program
{
    private static readonly List<string> Checks = new();
    private static string _root = "", _worker = "", _output = "", _fixtures = "";
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            _root = Path.GetFullPath(args.Length > 0 ? args[0] : Path.Combine(AppContext.BaseDirectory, "../../../../.."));
            _worker = Path.GetFullPath(args.Length > 1 ? args[1] : Path.Combine(_root, "native/image-worker-rust/target/release/quickpreview-image-worker.exe"));
            _output = Path.Combine(_root, "artifacts/rust-reader-smoke");
            _fixtures = Path.Combine(_output, "fixtures");
            Directory.CreateDirectory(_fixtures);
            Run().GetAwaiter().GetResult();
            File.WriteAllText(Path.Combine(_output, "result.json"), JsonSerializer.Serialize(new { Passed = true, Checks }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"PASS Rust readers: {Checks.Count} checks.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            if (Directory.Exists(_output)) File.WriteAllText(Path.Combine(_output, "result.json"), JsonSerializer.Serialize(new { Passed = false, Checks, Error = error.ToString() }, new JsonSerializerOptions { WriteIndented = true }));
            return 1;
        }
    }

    private static async Task Run()
    {
        foreach (var encoding in new Encoding[] { new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32, new UTF32Encoding(true, true) })
        {
            var input = WriteText($"encoding-{encoding.CodePage}.txt", "Привет, инженер! 😀\nline two", encoding);
            var encoded = await Load("text", input);
            Check(encoded.GetProperty("Text").GetString()!.Contains("Привет, инженер! 😀"), $"BOM text decodes correctly: {encoding.CodePage}.");
        }
        var json = await Load("text", WriteText("example.json", "{\"safe\":\"<script>\",\"n\":1}"));
        Check(json.GetProperty("Text").GetString()!.Contains("\n") && json.GetProperty("Text").GetString()!.Contains("<script>"), "JSON is formatted and markup remains source text.");
        var xml = await Load("text", WriteText("example.xml", "<root><child>value</child></root>"));
        Check(xml.GetProperty("Text").GetString()!.Contains("\n"), "XML source is formatted.");
        var longText = await Load("text", WriteText("bounded.txt", new string('a', 2 * 1024 * 1024 + 128)));
        Check(longText.GetProperty("IsTruncated").GetBoolean() && longText.GetProperty("Text").GetString()!.Length <= 2 * 1024 * 1024, "Text payload is bounded and marked truncated.");
        var csv = await Load("table", WriteText("quoted.csv", "Name;Note;Count\r\n\"Деталь;A\";\"line one\nline two\";3\r\n\"quote \"\"safe\"\"\";x;4"));
        Check(csv.GetProperty("Columns").GetArrayLength() == 3 && csv.GetProperty("Rows")[0][0].GetString() == "Деталь;A" && csv.GetProperty("Rows")[0][1].GetString()!.Contains('\n'), "CSV quotes, delimiters and embedded newlines retain a real grid.");
        var wide = await Load("table", WriteText("wide.csv", string.Join(",", Enumerable.Range(1, 51))));
        Check(wide.GetProperty("IsTruncated").GetBoolean() && wide.GetProperty("Columns").GetArrayLength() == 50,
            "CSV marks an omitted final field even with no trailing newline.");
        var tsv = await Load("table", WriteText("example.tsv", "key\tvalue\nserver\tlocalhost"));
        Check(tsv.GetProperty("Rows")[0][1].GetString() == "localhost", "TSV uses tab columns.");

        var zip = Package("unicode.zip", new() { ["nested/привет.txt"] = "hello", ["../display-only.txt"] = "not extracted" });
        var archive = await Load("archive", zip);
        Check(archive.GetProperty("Entries").EnumerateArray().Any(e => e.GetProperty("Path").GetString() == "nested/привет.txt" && e.GetProperty("Size").GetInt64() == 5), "ZIP metadata preserves Unicode and uncompressed sizes.");
        Check(!File.Exists(Path.Combine(_output, "display-only.txt")), "Archive listing never extracts traversal names.");
        var manyZip = Path.Combine(_fixtures, "bounded.zip");
        if (File.Exists(manyZip)) File.Delete(manyZip);
        using (var z = ZipFile.Open(manyZip, ZipArchiveMode.Create)) for (var i = 0; i < 1002; i++) z.CreateEntry($"{i}.txt");
        archive = await Load("archive", manyZip);
        Check(archive.GetProperty("Entries").GetArrayLength() == 1000 && archive.GetProperty("IsTruncated").GetBoolean(), "Archive list is bounded to 1000 entries.");
        foreach (var path in Directory.EnumerateFiles(Path.Combine(_root, "tests/ArchiveSmoke/fixtures/archives")))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith("encrypted-headers"))
            {
                await Failure("archive", path, unsupported: true);
                Check(true, name + ": encrypted headers request the existing fallback.");
            }
            else
            {
                archive = await Load("archive", path);
                Check(archive.GetProperty("Entries").GetArrayLength() > 0, name + ": genuine native metadata listing.");
                if (name.StartsWith("encrypted-entries"))
                    Check(archive.GetProperty("Entries").EnumerateArray().Any(e => e.GetProperty("IsEncrypted").GetBoolean()), "ZIP encrypted entries are identified without decrypting payloads.");
                else if (!name.EndsWith(".rar"))
                    Check(archive.GetProperty("Entries").EnumerateArray().Any(e => e.GetProperty("Path").GetString() == "nested/привет.txt" && e.GetProperty("Size").GetInt64() == 11), name + ": metadata agrees with archive fixture.");
            }
        }
        await Failure("archive", WriteText("broken.zip", "not an archive"), false);

        var docx = Package("custom.docx", new()
        {
            ["_rels/.rels"] = "<Relationships><Relationship Id='main' Target='word/custom.xml' Type='urn/officeDocument'/></Relationships>",
            ["word/custom.xml"] = "<w:document xmlns:w='urn:w'><w:body><w:p><w:r><w:t>Привет </w:t></w:r><w:hyperlink><w:r><w:t>мир</w:t><w:tab/><w:t>&lt;script&gt;</w:t></w:r></w:hyperlink></w:p><w:tbl><w:tr><w:tc><w:p><w:r><w:t>Ячейка</w:t></w:r></w:p></w:tc></w:tr></w:tbl></w:body></w:document>"
        });
        var office = await Load("office", docx);
        Check(office.GetProperty("Text").GetString()!.Contains("Привет мир\t<script>") && office.GetProperty("Text").GetString()!.Contains("Ячейка"), "DOCX resolves package relationships, run boundaries and tables.");
        foreach (var length in new[] { 499_999, 500_000 })
        foreach (var extra in new[] { false, true })
        {
            var boundary = await Load("office", Package($"boundary-{length}-{extra}.docx", new()
            {
                ["word/document.xml"] = "<document><p><t>" + new string('я', length) + "</t></p>" +
                    (extra ? "<p><t>more</t></p>" : "") + "</document>"
            }));
            Check(boundary.GetProperty("IsTruncated").GetBoolean() == extra && boundary.GetProperty("Text").GetString()!.Length == length,
                $"Word exact boundary {length}, extra paragraph {extra}: separate truncation flag and bounded content.");
        }
        var pptx = Package("ordered.pptx", new()
        {
            ["ppt/presentation.xml"] = "<p:presentation xmlns:p='p' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><p:sldIdLst><p:sldId id='257' r:id='second'/><p:sldId id='256' r:id='first'/></p:sldIdLst></p:presentation>",
            ["ppt/_rels/presentation.xml.rels"] = "<Relationships><Relationship Id='first' Target='slides/one.xml' Type='urn/slide'/><Relationship Id='second' Target='slides/two.xml' Type='urn/slide'/></Relationships>",
            ["ppt/slides/one.xml"] = Slide("First"), ["ppt/slides/two.xml"] = Slide("Second")
        });
        var slideText = (await Load("office", pptx)).GetProperty("Text").GetString()!;
        Check(slideText.IndexOf("Second", StringComparison.Ordinal) < slideText.IndexOf("First", StringComparison.Ordinal), "PPTX follows presentation order and namespaced relationship ids.");
        var odt = Package("spaces.odt", new() { ["content.xml"] = "<office:document-content xmlns:office='urn:office' xmlns:text='urn:text'><office:body><office:text><text:h>Заголовок</text:h><text:p>Два<text:s text:c='2'/>пробела<text:line-break/>Строка</text:p></office:text></office:body></office:document-content>" });
        Check((await Load("office", odt)).GetProperty("Text").GetString()!.Contains("Два  пробела"), "ODT retains explicit spaces and paragraphs.");
        await Failure("office", Package("dtd.docx", new() { ["word/document.xml"] = "<!DOCTYPE document [<!ENTITY ext SYSTEM 'file:///C:/Windows/win.ini'>]><document><p><t>&ext;</t></p></document>" }), false);
        await Failure("office", Package("deep.docx", new() { ["word/document.xml"] = string.Concat(Enumerable.Repeat("<p>", 130)) + "secret" + string.Concat(Enumerable.Repeat("</p>", 130)) }), false);
        await Failure("office", Package("large-part.docx", new() { ["word/document.xml"] = "<document><p><t>" + new string('x', 8 * 1024 * 1024) + "</t></p></document>" }), false);
        foreach (var extension in new[] { "doc", "ppt" }) await Failure("office", Path.Combine(_root, "tests/OfficeSmoke/fixtures/legacy." + extension), true);

        var workbook = Package("styled.xlsx", WorkbookParts());
        var data = await Load("spreadsheet", workbook);
        var sheet = data.GetProperty("Sheets")[0];
        var a1 = Cell(sheet, 0, 0); var b2 = Cell(sheet, 1, 1); var style = data.GetProperty("Styles")[a1.GetProperty("StyleIndex").GetInt32()];
        Check(sheet.GetProperty("Name").GetString() == "Отчет" && Cell(sheet, 41, 0).GetProperty("Text").GetString() == "Sparse A42", "XLSX preserves named sheet, sparse source coordinates and shared strings.");
        Check(style.GetProperty("Bold").GetBoolean() && style.GetProperty("Background").GetString() == "#D9EAF7" && style.GetProperty("BorderBottom").GetString() == "thin", "XLSX retains original font, fill and borders.");
        Check(sheet.GetProperty("Merges")[0].GetProperty("ColumnSpan").GetInt32() == 3 && sheet.GetProperty("Columns")[2].GetProperty("Hidden").GetBoolean(), "XLSX retains merge and hidden column layout.");
        Check(b2.GetProperty("RawValue").GetDouble() == 12.5 && b2.GetProperty("FormatCode").GetString() == "0.00\" mm\"", "XLSX custom numeric units are transported losslessly for the existing formatter.");
        Check(Cell(sheet, 1, 0).GetProperty("RawValue").GetDouble() == 0 && Cell(sheet, 1, 2).GetProperty("Text").GetString() == "", "Cached formula zero and cached empty string remain distinct.");
        Check(Cell(sheet, 2, 0).GetProperty("Text").GetString() == "=1+2", "Formula without cached value is never evaluated.");
        var ods = Package("styled.ods", new() { ["content.xml"] = Ods() });
        data = await Load("spreadsheet", ods); sheet = data.GetProperty("Sheets")[0];
        Check(sheet.GetProperty("Rows").GetArrayLength() == 1 && Cell(sheet, 0, 1).GetProperty("Text").GetString() == "25.00 mm", "ODS keeps saved display values and skips a million-row empty tail.");
        style = data.GetProperty("Styles")[Cell(sheet, 0, 0).GetProperty("StyleIndex").GetInt32()];
        Check(style.GetProperty("Bold").GetBoolean() && style.GetProperty("Background").GetString() == "#FFEEDD" && style.GetProperty("WrapText").GetBoolean(), "ODS inherited style preserves font, fill and wrapping.");
        data = await Load("spreadsheet", Path.Combine(_root, "tests/OfficeSmoke/fixtures/legacy.xls"));
        Check(data.GetProperty("Sheets").GetArrayLength() > 0 && data.GetProperty("Styles").GetArrayLength() > 1 && data.GetProperty("Sheets").EnumerateArray().Any(s => s.GetProperty("Rows").GetArrayLength() > 0), "Real BIFF8 XLS is parsed natively with its styles and layout.");
        await Failure("spreadsheet", Package("dtd.xlsx", new() { ["xl/workbook.xml"] = "<!DOCTYPE workbook [<!ENTITY ext SYSTEM 'file:///C:/Windows/win.ini'>]><workbook><sheets>&ext;</sheets></workbook>" }), false);

        var eml = WriteText("message.eml", "From: tester@example.invalid\r\nTo: reader@example.invalid\r\nSubject: Test message\r\nMIME-Version: 1.0\r\nContent-Type: multipart/alternative; boundary=safe\r\n\r\n--safe\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nPlain body привет\r\n--safe\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<html><script>do not show</script><p>HTML body</p></html>\r\n--safe--\r\n");
        var document = await Load("document", eml);
        Check(document.GetProperty("Text").GetString()!.Contains("Plain body привет") && !document.GetProperty("Text").GetString()!.Contains("HTML body"), "EML decodes MIME and prefers its plain body.");
        var htmlEml = WriteText("html.eml", "Subject: HTML\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<html><head><title>hidden title</title></head><body><p>Visible &amp; safe</p><script>hidden script</script></body></html>");
        var htmlText = (await Load("document", htmlEml)).GetProperty("Text").GetString()!;
        Check(htmlText.Contains("Visible & safe") && !htmlText.Contains("hidden script") && !htmlText.Contains("hidden title"), "HTML mail strips active and hidden content.");
        var attachmentEml = WriteText("attachment.eml", "Subject: Attachment\r\nContent-Type: multipart/mixed; boundary=items\r\n\r\n--items\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nVisible body\r\n--items\r\nContent-Type: application/octet-stream; name=report.bin\r\nContent-Disposition: attachment; filename=report.bin\r\nContent-Transfer-Encoding: base64\r\n\r\nSGVsbG8=\r\n--items--\r\n");
        document = await Load("document", attachmentEml);
        Check(document.GetProperty("Text").GetString()!.Contains("report.bin") && document.GetProperty("Summary").GetString()!.Contains("1") && !File.Exists(Path.Combine(_fixtures, "report.bin")), "EML lists attachment names without extracting payloads.");
        var msgPath = Path.Combine(_fixtures, "message.msg");
        using (var storage = RootStorage.Create(msgPath))
        {
            using (var props = storage.CreateStream("__properties_version1.0")) props.Write(new byte[32]);
            MsgText(storage, "0037", "Служебное письмо"); MsgText(storage, "1000", "Локальный текст MSG");
            var attachment = storage.CreateStorage("__attach_version1.0_#00000000"); MsgText(attachment, "3707", "document.txt"); storage.Flush();
        }
        document = await Load("document", msgPath);
        Check(document.GetProperty("Text").GetString()!.Contains("Локальный текст MSG") && document.GetProperty("Text").GetString()!.Contains("document.txt"), "MSG reads Unicode subject/body and attachment names from actual compound streams.");
        var epub = Package("book.epub", new()
        {
            ["META-INF/container.xml"] = "<container><rootfiles><rootfile full-path='EPUB/package.opf'/></rootfiles></container>",
            ["EPUB/package.opf"] = "<package><metadata><title>Test book</title><creator>Test author</creator></metadata><manifest><item id='one' href='one.xhtml' media-type='application/xhtml+xml'/><item id='remote' href='https://example.invalid/never-load.xhtml' media-type='application/xhtml+xml'/><item id='two' href='two.xhtml' media-type='application/xhtml+xml'/></manifest><spine><itemref idref='two'/><itemref idref='remote'/><itemref idref='one'/></spine></package>",
            ["EPUB/one.xhtml"] = "<html><body><p>Chapter one</p></body></html>", ["EPUB/two.xhtml"] = "<html><body><p>Chapter two</p></body></html>"
        });
        var book = await Load("document", epub);
        var bookText = book.GetProperty("Text").GetString()!;
        Check(book.GetProperty("IsTruncated").GetBoolean(), "EPUB mandatory remote chapter makes the preview partial.");
        Check(bookText.IndexOf("Chapter two", StringComparison.Ordinal) < bookText.IndexOf("Chapter one", StringComparison.Ordinal) && bookText.Contains("Test author"), "EPUB follows local spine order, keeps metadata and skips remote chapters.");
        foreach (var required in new[] { false, true })
        {
            var chapters = await Load("document", Package($"encoded-{required}.epub", new()
            {
                ["META-INF/container.xml"] = "<container><rootfile full-path='EPUB/book.opf'/></container>",
                ["EPUB/book.opf"] = "<package><manifest><item id='ok' href='Chapter%201.xhtml#title' media-type='application/xhtml+xml'/>" +
                    "<item id='bad' href='%2e%2e/off.xhtml' media-type='text/html'/></manifest>" +
                    $"<spine><itemref idref='ok'/><itemref idref='bad' linear='{(required ? "yes" : "no")}'/></spine></package>",
                ["EPUB/Chapter 1.xhtml"] = "<p>Encoded name</p>", ["off.xhtml"] = "<p>Unexpected</p>"
            }));
            var body = chapters.GetProperty("Text").GetString()!;
            Check(chapters.GetProperty("IsTruncated").GetBoolean() == required && body.Contains("Encoded name") && !body.Contains("Unexpected"),
                "EPUB decodes spaces, rejects encoded traversal, and distinguishes optional chapters.");
        }
        await Failure("document", WriteText("polish.rtf", @"{\rtf1\ansi\ansicpg1250 Za\'bf\'f3\'b3\'e6}"), unsupported: true);
        await Failure("document", WriteText("shiftjis.rtf", @"{\rtf1\ansi\ansicpg932 \'82\'a0}"), unsupported: true);
        var cyrillic = await Load("document", WriteText("cyrillic.rtf", @"{\rtf1\ansi\ansicpg1251 \'cf\'f0\'e8\'e2\'e5\'f2}"));
        Check(cyrillic.GetProperty("Text").GetString() == "Привет", "RTF retains its supported 1251 path.");
        var rtf = await Load("document", WriteText("example.rtf", "{\\rtf1\\ansi Normal {\\b bold}\\par \\u1044?\\u1072? {\\*\\generator secret;} {\\pict should-not-show}}"));
        Check(rtf.GetProperty("Text").GetString()!.Contains("Normal bold") && rtf.GetProperty("Text").GetString()!.Contains("Да") && !rtf.GetProperty("Text").GetString()!.Contains("should-not-show"), "RTF parses Unicode and skips embedded objects and metadata groups.");
        document = await Load("document", WriteText("event.ics", "BEGIN:VCALENDAR\nBEGIN:VEVENT\nSUMMARY:Инженерный обзор\nDTSTART:20261209T120000\nDESCRIPTION:line one\\nline two\nEND:VEVENT\nEND:VCALENDAR"));
        Check(document.GetProperty("Text").GetString()!.Contains("Инженерный обзор") && document.GetProperty("Text").GetString()!.Contains("line two"), "ICS renders actual event fields.");
        document = await Load("document", WriteText("person.vcf", "BEGIN:VCARD\nVERSION:3.0\nFN:Test Engineer\nEMAIL:engineer@example.invalid\nEND:VCARD"));
        Check(document.GetProperty("Text").GetString()!.Contains("Test Engineer"), "VCF renders actual contact fields.");
        document = await Load("document", WriteText("dates.ics", "BEGIN:VCALENDAR\nBEGIN:VEVENT\nSUMMARY:Meeting\nDTSTART;TZID=Europe/Moscow:20261209T143000\nDTEND:20261209T123000Z\nBEGIN:VALARM\nDESCRIPTION:Hidden alarm\nEND:VALARM\nEND:VEVENT\nBEGIN:VEVENT\nDTSTART;VALUE=DATE:20261210\nEND:VEVENT\nEND:VCALENDAR"));
        var dates = document.GetProperty("Text").GetString()!;
        Check(dates.Contains("2026-12-09 14:30 Europe/Moscow") && dates.Contains("2026-12-09 12:30 UTC") && dates.Contains("2026-12-10 (весь день)") && !dates.Contains("Hidden alarm"), "ICS formats explicit timezones/all-day dates and omits nested alarm fields.");
        document = await Load("document", WriteText("legacy-contacts.vcf", "BEGIN:VCARD\nVERSION:2.1\nFN;CHARSET=WINDOWS-1251;ENCODING=QUOTED-PRINTABLE:=C0=ED=ED=E0\nADR:;;Улица\\; дом;Москва;;;\nPHOTO;ENCODING=B:AA==\nEND:VCARD"));
        var contact = document.GetProperty("Text").GetString()!;
        Check(contact.Contains("Анна") && contact.Contains("Улица; дом") && !contact.Contains("AA=="), "VCF decodes quoted-printable legacy charsets and omits photos.");
        await CheckBarrier(docx);
    }

    private static async Task<JsonElement> Load(string kind, string path)
    {
        var result = await Invoke(kind, path);
        Check(result.Response.GetProperty("Success").GetBoolean() && result.Exit == 0, $"{kind}/{Path.GetFileName(path)} returns a successful contained payload.");
        return result.Payload ?? throw new InvalidDataException("Successful reader did not produce payload.json.");
    }
    private static async Task Failure(string kind, string path, bool unsupported)
    {
        var result = await Invoke(kind, path);
        Check(!result.Response.GetProperty("Success").GetBoolean() && result.Exit != 0 && result.Response.GetProperty("Unsupported").GetBoolean() == unsupported && result.Payload is null,
            $"{kind}/{Path.GetFileName(path)} fails safely with unsupported={unsupported}.");
    }
    private static async Task<(int Exit, JsonElement Response, JsonElement? Payload)> Invoke(string kind, string path)
    {
        var hash = SHA256.HashData(File.ReadAllBytes(path));
        var session = Path.Combine(_output, "sessions", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(session);
        using var job = new ProductionJob();
        using var process = Process.Start(Start(kind, path, session)) ?? throw new IOException("Worker did not start.");
        try
        {
            job.Assign(process);
            await process.StandardInput.WriteLineAsync("QuickPreview-job-ready"); process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            var resultPath = Path.Combine(session, "result.json");
            if (!File.Exists(resultPath) || new FileInfo(resultPath).Length > 65536) throw new InvalidDataException("Missing or oversized worker result.");
            using var response = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            var payloadPath = Path.Combine(session, "payload.json"); JsonElement? payload = null;
            if (File.Exists(payloadPath))
            {
                if (new FileInfo(payloadPath).Length > 16 * 1024 * 1024) throw new InvalidDataException("Oversized payload.");
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(payloadPath)); payload = document.RootElement.Clone();
            }
            Check(hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))), Path.GetFileName(path) + ": input remains byte-for-byte unchanged.");
            return (process.ExitCode, response.RootElement.Clone(), payload);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Directory.Delete(session, true);
        }
    }
    private static async Task CheckBarrier(string input)
    {
        var session = Path.Combine(_output, "sessions", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(session);
        using var process = Process.Start(Start("office", input, session)) ?? throw new IOException("Worker did not start.");
        using var job = new ProductionJob();
        try
        {
            job.Assign(process); await Task.Delay(150);
            Check(!process.HasExited && !Directory.EnumerateFileSystemEntries(session).Any(), "Native reader remains blocked before the containment marker.");
            job.Dispose(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(!Directory.EnumerateFileSystemEntries(session).Any(), "Closing the production job terminates a blocked reader without output.");
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); Directory.Delete(session, true);
        }
    }
    private static ProcessStartInfo Start(string kind, string input, string output)
    {
        var start = new ProcessStartInfo(_worker) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, WorkingDirectory = Path.GetDirectoryName(_worker)! };
        foreach (var argument in new[] { "--preview-worker-contained", kind, input, output }) start.ArgumentList.Add(argument);
        return start;
    }
    private static void Check(bool success, string title) { if (!success) throw new InvalidDataException("FAIL: " + title); Checks.Add(title); Console.WriteLine("PASS: " + title); }
    private static JsonElement Cell(JsonElement sheet, int row, int column) => sheet.GetProperty("Rows").EnumerateArray().First(r => r.GetProperty("Index").GetInt32() == row).GetProperty("Cells").EnumerateArray().First(c => c.GetProperty("Column").GetInt32() == column);
    private static string WriteText(string name, string text, Encoding? encoding = null) { var path = Path.Combine(_fixtures, name); File.WriteAllText(path, text, encoding ?? new UTF8Encoding(false)); return path; }
    private static string Package(string name, Dictionary<string, string> parts)
    {
        var path = Path.Combine(_fixtures, name); if (File.Exists(path)) File.Delete(path);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var pair in parts) { using var writer = new StreamWriter(archive.CreateEntry(pair.Key).Open(), new UTF8Encoding(false)); writer.Write(pair.Value); }
        return path;
    }
    private static string Slide(string text) => $"<p:sld xmlns:p='urn:p' xmlns:a='http://schemas.openxmlformats.org/drawingml/2006/main'><a:p><a:r><a:t>{text}</a:t></a:r></a:p></p:sld>";
    private static void MsgText(Storage storage, string tag, string text) { using var stream = storage.CreateStream("__substg1.0_" + tag + "001F"); stream.Write(Encoding.Unicode.GetBytes(text + "\0")); }
    private static Dictionary<string, string> WorkbookParts() => new()
    {
        ["xl/workbook.xml"] = "<workbook xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><sheets><sheet name='Отчет' sheetId='1' r:id='sheet'/></sheets></workbook>",
        ["xl/_rels/workbook.xml.rels"] = "<Relationships><Relationship Id='sheet' Target='worksheets/sheet.xml' Type='urn/worksheet'/><Relationship Id='styles' Target='styles.xml' Type='urn/styles'/><Relationship Id='shared' Target='sharedStrings.xml' Type='urn/sharedStrings'/></Relationships>",
        ["xl/sharedStrings.xml"] = "<sst><si><t>Sparse A42</t></si></sst>",
        ["xl/styles.xml"] = "<styleSheet><numFmts><numFmt numFmtId='164' formatCode='0.00&quot; mm&quot;'/></numFmts><fonts><font><name val='Calibri'/><sz val='11'/></font><font><name val='Arial'/><sz val='14'/><b/></font></fonts><fills><fill><patternFill patternType='none'/></fill><fill><patternFill patternType='solid'><fgColor rgb='FFD9EAF7'/></patternFill></fill></fills><borders><border/><border><bottom style='thin'/></border></borders><cellXfs><xf fontId='0'/><xf fontId='1' fillId='1' borderId='1'/><xf numFmtId='164'/></cellXfs></styleSheet>",
        ["xl/worksheets/sheet.xml"] = "<worksheet><cols><col min='3' max='3' width='22' hidden='1'/></cols><sheetData><row r='1' ht='24'><c r='A1' t='inlineStr' s='1'><is><t>Engineering report</t></is></c></row><row r='2'><c r='A2'><f>0*2</f><v>0</v></c><c r='B2' s='2'><v>12.5</v></c><c r='C2' t='str'><f>IF(1, &quot;&quot;)</f><v/></c></row><row r='3'><c r='A3'><f>1+2</f></c></row><row r='42'><c r='A42' t='s'><v>0</v></c></row></sheetData><mergeCells><mergeCell ref='A1:C1'/></mergeCells></worksheet>"
    };
    private static string Ods() => "<office:document-content xmlns:office='urn:office' xmlns:table='urn:table' xmlns:text='urn:text' xmlns:style='urn:style' xmlns:fo='urn:fo'><office:automatic-styles><style:style style:name='parent' style:family='table-cell'><style:text-properties fo:font-weight='bold'/></style:style><style:style style:name='cell' style:parent-style-name='parent' style:family='table-cell'><style:table-cell-properties fo:background-color='#FFEEDD' fo:wrap-option='wrap'/></style:style></office:automatic-styles><office:body><office:spreadsheet><table:table table:name='Test ODS'><table:table-row><table:table-cell table:style-name='cell'><text:p>Title</text:p></table:table-cell><table:table-cell office:value-type='float' office:value='25'><text:p>25.00 mm</text:p></table:table-cell></table:table-row><table:table-row table:number-rows-repeated='1048575'><table:table-cell table:number-columns-repeated='16384'/></table:table-row></table:table></office:spreadsheet></office:body></office:document-content>";
}

internal sealed class ProductionJob : IDisposable
{
    private static readonly Type Type = typeof(App).Assembly.GetType("QuickPreview.IsolatedPreviewWorker+PreviewJob", true)!;
    private readonly IDisposable _job = (IDisposable)Activator.CreateInstance(Type, nonPublic: true)!;
    internal void Assign(Process process) => Type.GetMethod("Assign")!.Invoke(_job, new object[] { process });
    public void Dispose() => _job.Dispose();
}

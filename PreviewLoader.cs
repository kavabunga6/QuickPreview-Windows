using System.IO;
using System.Text.Json;

namespace QuickPreview;

// Only a missing/unsupported worker result selects a managed reader. A malformed
// payload, a budget violation or cancellation must not start a second decoder.
internal static class PreviewLoader
{
    private static Task<JsonDocument?> ReadPayloadAsync(PreviewRouter.Route route, string path, CancellationToken token) =>
        route.RustKind is { } kind ? RustPreviewBackend.TryPayloadAsync(kind, path, token) : Task.FromResult<JsonDocument?>(null);

    internal static async Task<TabularPreviewResult> LoadTableAsync(PreviewRouter.Route route, string path, CancellationToken token)
    {
        using var payload = await ReadPayloadAsync(route, path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (payload is null) return await TabularPreviewService.LoadAsync(path, token).ConfigureAwait(false);
        return payload.RootElement.Deserialize<TabularPreviewResult>(RustPreviewBackend.JsonOptions)
            ?? throw new InvalidDataException("Некорректные данные таблицы.");
    }

    internal static async Task<ArchivePreviewResult> LoadArchiveAsync(PreviewRouter.Route route, string path, CancellationToken token)
    {
        using var payload = await ReadPayloadAsync(route, path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (payload is null) return await ArchivePreviewService.LoadAsync(path, token).ConfigureAwait(false);
        return payload.RootElement.Deserialize<ArchivePreviewResult>(RustPreviewBackend.JsonOptions)
            ?? throw new InvalidDataException("Некорректные данные архива.");
    }

    internal static async Task<RustTextPreview?> TryLoadTextAsync(PreviewRouter.Route route, string path, CancellationToken token)
    {
        if (route.RustKind is { } kind)
        {
            var native = await RustPreviewBackend.TryTextAsync(kind, path, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (native is not null) return native;
        }

        switch (route.Fallback)
        {
            case PreviewKind.Document:
                var document = await DocumentPreviewService.LoadAsync(path, token).ConfigureAwait(false);
                return new(document.Text, document.Summary, document.IsTruncated, document.IsMonospaced);
            case PreviewKind.Office:
                var office = await OfficePreviewService.LoadAsync(path, token).ConfigureAwait(false);
                return new(office.Text, office.Summary, office.IsTruncated);
            case PreviewKind.Technical:
                var technical = await TechnicalPreviewService.LoadAsync(path, token).ConfigureAwait(false);
                return new(technical.Text, technical.Summary, technical.IsTruncated);
            case PreviewKind.SystemPreview:
            case PreviewKind.Text:
                // Plain text may still need the binary probe and the managed JSON/XML formatter.
                return null;
            default:
                throw new InvalidOperationException($"Unknown text reader: {route.Fallback}");
        }
    }

    // Browser sessions own their managed fallbacks. Dispose the worker response
    // before waiting for a browser to start, render, or be cancelled.
    internal static async Task<Dictionary<string, string>?> TryModelFilesAsync(PreviewRouter.Route route, string path, CancellationToken token)
    {
        using var payload = await ReadPayloadAsync(route, path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return payload is null ? null : ReadRustModelFiles(path, payload.RootElement);
    }

    internal static async Task<SpreadsheetWorkbook?> TryWorkbookAsync(PreviewRouter.Route route, string path, CancellationToken token)
    {
        using var payload = await ReadPayloadAsync(route, path, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (payload is null) return null;
        return await Task.Run(() => ReadRustWorkbook(payload.RootElement, token), token).ConfigureAwait(false);
    }

    private static Dictionary<string, string> ReadRustModelFiles(string path, JsonElement root)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        { [Path.GetFileName(path)] = Path.GetFullPath(path) };
        var parent = Path.GetFullPath(Path.GetDirectoryName(path)!)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var item in root.GetProperty("Files").EnumerateObject())
        {
            if (files.Count > 128 || item.Name.Contains('\\') || item.Name.Split('/').Any(part => part is ".." or "." or ""))
                throw new InvalidDataException("Некорректный список файлов 3D-модели.");
            var target = Path.GetFullPath(item.Value.GetString()!);
            if (!target.StartsWith(parent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Ссылка 3D-модели находится за пределами её папки.");
            files[item.Name] = target;
        }
        if (files.Count > 128) throw new InvalidDataException("Превышен бюджет связанных файлов модели.");
        return files;
    }

    private static SpreadsheetWorkbook ReadRustWorkbook(JsonElement root, CancellationToken token)
    {
        var workbook = root.Deserialize<SpreadsheetWorkbook>(RustPreviewBackend.JsonOptions)
            ?? throw new InvalidDataException("Некорректная электронная таблица.");
        if (workbook.Sheets.Count > 30 || workbook.Styles.Count > 2048) throw new InvalidDataException("Превышен бюджет книги.");
        var totalCells = 0;
        var totalText = 0;
        var sheets = new List<SpreadsheetSheet>();
        var rawSheets = root.GetProperty("Sheets").EnumerateArray().ToArray();
        for (var sheetIndex = 0; sheetIndex < workbook.Sheets.Count; sheetIndex++)
        {
            token.ThrowIfCancellationRequested();
            var sheet = workbook.Sheets[sheetIndex];
            if (sheet.Rows.Count > 200 || sheet.Columns.Count > 80) throw new InvalidDataException("Превышен бюджет листа.");
            var rawRows = rawSheets[sheetIndex].GetProperty("Rows").EnumerateArray().ToArray();
            var rows = new List<SpreadsheetRow>();
            for (var rowIndex = 0; rowIndex < sheet.Rows.Count; rowIndex++)
            {
                token.ThrowIfCancellationRequested();
                var row = sheet.Rows[rowIndex];
                var rawCells = rawRows[rowIndex].GetProperty("Cells").EnumerateArray().ToArray();
                var cells = new List<SpreadsheetCell>();
                for (var cellIndex = 0; cellIndex < row.Cells.Count; cellIndex++)
                {
                    if (++totalCells > 20_000) throw new InvalidDataException("Превышен бюджет ячеек.");
                    var cell = row.Cells[cellIndex];
                    if (cell.Column is < 0 or >= 80 || cell.StyleIndex < 0 || cell.StyleIndex >= workbook.Styles.Count)
                        throw new InvalidDataException("Некорректная ссылка на стиль ячейки.");
                    var value = rawCells[cellIndex];
                    if (value.TryGetProperty("RawValueKind", out var kind) && kind.GetString() == "number" &&
                        value.TryGetProperty("RawValue", out var raw) && raw.ValueKind == JsonValueKind.Number &&
                        value.TryGetProperty("FormatCode", out var format))
                    {
                        var number = raw.GetDouble();
                        var date1904 = value.TryGetProperty("Date1904", out var date) && date.ValueKind == JsonValueKind.True;
                        cell = cell with { Text = SpreadsheetPreviewService.FormatNumber(number, format.GetString() ?? "General", date1904) };
                    }
                    totalText += cell.Text.Length;
                    if (totalText > 500_000) throw new InvalidDataException("Превышен бюджет текста книги.");
                    cells.Add(cell);
                }
                rows.Add(row with { Cells = cells });
            }
            sheets.Add(sheet with { Rows = rows });
        }
        return workbook with { Sheets = sheets };
    }
}

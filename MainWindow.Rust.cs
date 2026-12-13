using System.IO;
using System.Text.Json;
using System.Windows.Controls;

namespace QuickPreview;

public partial class MainWindow
{
    private async Task<bool> TryLoadRustPreviewAsync(string path, CancellationToken token)
    {
        if (!RustPreviewBackend.IsAvailable) return false;
        var extension = Path.GetExtension(path);
        // The interactive PDF browser remains available; its native page
        // fallback is provided separately by RustPdfPreview.
        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return false;
        if (ModelPreviewService.Supports(path))
        {
            using var payload = await RustPreviewBackend.TryPayloadAsync("model", path, token);
            if (payload is null) return false;
            token.ThrowIfCancellationRequested();
            var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            { [Path.GetFileName(path)] = Path.GetFullPath(path) };
            var parent = Path.GetFullPath(Path.GetDirectoryName(path)!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            foreach (var item in payload.RootElement.GetProperty("Files").EnumerateObject())
            {
                if (files.Count > 128 || item.Name.Contains('\\') || item.Name.Split('/').Any(part => part is ".." or "." or ""))
                    throw new InvalidDataException("Некорректный список файлов 3D-модели.");
                var target = Path.GetFullPath(item.Value.GetString()!);
                if (!target.StartsWith(parent, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Ссылка 3D-модели находится за пределами её папки.");
                files[item.Name] = target;
            }
            if (files.Count > 128) throw new InvalidDataException("Превышен бюджет связанных файлов модели.");
            await LoadModelAsync(path, token, files);
            return true;
        }
        if (SvgPreviewService.Supports(path) || ExtendedImagePreviewService.Supports(path) || FormatCatalog.ImageExtensions.Contains(extension))
        {
            var kind = !ExtendedImagePreviewService.Supports(path) && !SvgPreviewService.Supports(path) ? "native-image" : "image";
            await AwaitMatchingPrefetchAsync(path, token);
            var preview = await RustPreviewBackend.TryImageAsync(kind, path, token);
            if (preview is null) return false;
            token.ThrowIfCancellationRequested();
            ShowBitmap(preview.Image, preview.Summary);
            ScheduleImagePrefetch(path, kind);
            return true;
        }
        if (SpreadsheetPreviewService.Supports(path))
        {
            using var payload = await RustPreviewBackend.TryPayloadAsync("spreadsheet", path, token);
            if (payload is null) return false;
            var workbook = await Task.Run(() => ReadRustWorkbook(payload.RootElement, token), token);
            token.ThrowIfCancellationRequested();
            await LoadSpreadsheetAsync(path, token, workbook);
            return true;
        }
        if (ArchivePreviewService.Supports(path))
        {
            using var payload = await RustPreviewBackend.TryPayloadAsync("archive", path, token);
            if (payload is null) return false;
            var archive = payload.RootElement.Deserialize<ArchivePreviewResult>(RustPreviewBackend.JsonOptions)
                ?? throw new InvalidDataException("Некорректные данные архива.");
            token.ThrowIfCancellationRequested();
            ShowArchiveContent(archive);
            return true;
        }
        if (TabularPreviewService.Supports(path))
        {
            using var payload = await RustPreviewBackend.TryPayloadAsync("table", path, token);
            if (payload is null) return false;
            var table = payload.RootElement.Deserialize<TabularPreviewResult>(RustPreviewBackend.JsonOptions)
                ?? throw new InvalidDataException("Некорректные данные таблицы.");
            token.ThrowIfCancellationRequested();
            ShowTableContent(table);
            return true;
        }
        var textKind = OfficePreviewService.Supports(path) ? "office" : DocumentPreviewService.Supports(path) ? "document" :
            TechnicalPreviewService.Supports(path) ? "technical" : FormatCatalog.IsKnownText(path) &&
            !FormatCatalog.AudioExtensions.Contains(extension) && !FormatCatalog.VideoExtensions.Contains(extension) ? "text" : null;
        if (textKind is null) return false;
        using (var payload = await RustPreviewBackend.TryPayloadAsync(textKind, path, token))
        {
            if (payload is null) return false;
            var result = payload.RootElement.Deserialize<RustTextPreview>(RustPreviewBackend.JsonOptions)
                ?? throw new InvalidDataException("Некорректные текстовые данные предпросмотра.");
            if (result.Text is null || result.Text.Length > 2 * 1024 * 1024) throw new InvalidDataException("Превышен бюджет текста.");
            token.ThrowIfCancellationRequested();
            ShowTextContent(result.Text, result.Summary, textKind is "text" or "technical" || result.IsMonospaced, result.IsTruncated);
            return true;
        }
    }

    private static string PreviewSummary(string summary, bool isTruncated) =>
        !isTruncated || summary.Contains("показаны первые", StringComparison.OrdinalIgnoreCase) ||
        summary.Contains("показано первых", StringComparison.OrdinalIgnoreCase) ||
        summary.Contains("показана часть", StringComparison.OrdinalIgnoreCase)
            ? summary : "Показана часть содержимого · " + summary;

    internal sealed record ArchiveRow(string Name, string Size, string Modified);

    private void ShowArchiveContent(ArchivePreviewResult archive)
    {
        if (archive.Entries.Count > 1000)
            throw new InvalidDataException("Превышен бюджет списка архива.");
        ArchiveSummaryText.Text = PreviewSummary(archive.Error ?? archive.Summary, archive.IsTruncated);
        ArchiveEntriesList.ItemsSource = archive.Entries.Select(entry => new ArchiveRow(
            (entry.IsDirectory ? "📁  " : "") + entry.Path + (entry.IsEncrypted ? "  🔒" : ""),
            !entry.IsDirectory && entry.Size is { } length ? FormatFileSize(length) : "—",
            entry.Modified?.ToString("g") ?? "—")).ToArray();
        FileMetaText.Text += "  •  содержимое архива";
        ShowOnly(ArchiveView);
    }

    private void ShowTableContent(TabularPreviewResult table)
    {
        if (table.Columns.Count > 80 || table.Rows.Count > 2000 ||
            table.Rows.Any(row => row.Length != table.Columns.Count))
            throw new InvalidDataException("Некорректный размер таблицы.");
        var columns = new GridView { AllowsColumnReorder = false };
        for (var index = 0; index < table.Columns.Count; index++)
        {
            columns.Columns.Add(new GridViewColumn
            {
                Header = table.Columns[index],
                Width = Math.Clamp(table.Columns[index].Length * 8 + 32, 150, 300),
                DisplayMemberBinding = new System.Windows.Data.Binding($"[{index}]")
            });
        }
        TableRowsList.View = columns;
        TableRowsList.ItemsSource = table.Rows;
        TableSummaryText.Text = PreviewSummary(table.Summary, table.IsTruncated);
        FileMetaText.Text += "  •  таблица";
        ShowOnly(TableView);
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

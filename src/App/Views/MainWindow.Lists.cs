using System.IO;
using System.Windows.Controls;

namespace QuickPreview;

public partial class MainWindow
{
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
            !entry.IsDirectory && entry.Size is { } length ? FileSize.Format(length) : "—",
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
}

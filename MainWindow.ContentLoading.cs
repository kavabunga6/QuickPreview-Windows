using System.Windows;

namespace QuickPreview;

public partial class MainWindow
{
    internal bool IsFolderListFocused => FolderView.IsVisible && FolderEntriesList.IsKeyboardFocusWithin;

    private sealed record FolderPreviewRow(string Name, string Kind, string Size);

    private async Task LoadNativeImageAsync(string path, CancellationToken token)
    {
        var preview = await NativeImagePreviewService.LoadAsync(path, token);
        token.ThrowIfCancellationRequested();
        ShowBitmap(preview.Image, preview.Summary);
    }

    private async Task BuildNavigationAsync(string path, CancellationToken token)
    {
        _navigationPaths.Clear(); _navigationIndex = -1;
        var paths = await FolderPreviewService.NavigationAsync(path, token);
        token.ThrowIfCancellationRequested();
        _navigationPaths.AddRange(paths);
        _navigationIndex = _navigationPaths.FindIndex(candidate => string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase));
    }

    private async Task LoadFolderPreviewAsync(string path, CancellationToken token)
    {
        var listing = await FolderPreviewService.LoadAsync(path, token);
        token.ThrowIfCancellationRequested();
        if (!string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase)) return;
        // Plain metadata only: no full paths, commands, Shell icons or thumbnails.
        FolderEntriesList.ItemsSource = listing.Entries.Select(entry => new FolderPreviewRow(
            entry.Name, entry.IsDirectory ? "Папка" : "Файл",
            entry.IsDirectory ? "—" : entry.Size is { } bytes ? FormatFileSize(bytes) : "—")).ToArray();
        FolderStatusText.Text = listing.Error ?? (listing.IsTruncated
            ? $"Показано элементов: {listing.Entries.Count:N0} · Список ограничен"
            : $"Элементов: {listing.Entries.Count:N0}");
        FolderStatusText.Visibility = listing.Entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        FolderEmptyText.Text = listing.Error ?? "Папка пуста";
        FolderEmptyText.Visibility = listing.Entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FolderEntriesList.Visibility = listing.Entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        FolderEntriesList.SelectedIndex = -1;
        if (FolderEntriesList.Items.Count > 0) FolderEntriesList.ScrollIntoView(FolderEntriesList.Items[0]);
        FileMetaText.Text = "Папка";
        ShowOnly(FolderView);
    }

    private void FolderEntriesList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // GridView keeps headers and rows on the same column boundaries.
        FolderNameColumn.Width = Math.Max(220, e.NewSize.Width -
            SystemParameters.VerticalScrollBarWidth - FolderKindColumn.Width - FolderSizeColumn.Width - 20);
    }
}

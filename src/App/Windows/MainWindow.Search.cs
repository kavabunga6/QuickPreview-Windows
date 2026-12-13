using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using ListViewItem = System.Windows.Controls.ListViewItem;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TextBox = System.Windows.Controls.TextBox;
using ListView = System.Windows.Controls.ListView;
using Clipboard = System.Windows.Clipboard;

namespace QuickPreview;

public partial class MainWindow
{
    private readonly DispatcherTimer _searchDelay = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private ListView? _filtered;
    private int _matchIndex = -1;
    private TextBox? SearchText => _sourceSelected ? SourcePreviewText : _visualPreviewView == TextView ? PreviewText : null;
    private ListView? SearchList => _sourceSelected ? null : _visualPreviewView == TableView ? TableRowsList :
        _visualPreviewView == FolderView ? FolderEntriesList : _visualPreviewView == ArchiveView ? ArchiveEntriesList : null;

    internal void CloseSearchOrHide()
    {
        if (SearchPanel.Visibility == Visibility.Visible) ClosePreviewSearch();
        else HidePreview();
    }

    private void OpenPreviewSearch()
    {
        if (SearchText is null && SearchList is null) return;
        SearchPanel.Visibility = Visibility.Visible;
#if DEBUG
        if (_debugTimingBadge is { } badge) badge.Margin = new Thickness(10, 60, 10, 10);
#endif
        PreviousMatch.Visibility = NextMatch.Visibility = SearchText is null ? Visibility.Collapsed : Visibility.Visible;
        SearchBox.ToolTip = SearchText is null ? "Фильтр по строкам" : "Поиск по тексту";
        if (IsActive) SearchBox.Focus();
        SearchBox.SelectAll();
        RefreshPreviewSearch();
    }

    private void ClosePreviewSearch()
    {
        if (_filtered is not null) _filtered.Items.Filter = null;
        _filtered = null;
        if (SearchPanel.Visibility == Visibility.Visible)
        {
            if (SearchPanel.IsKeyboardFocusWithin && IsActive) Focus();
            SearchPanel.Visibility = Visibility.Collapsed;
#if DEBUG
            if (_debugTimingBadge is { } badge) badge.Margin = new Thickness(10);
#endif
            SearchBox.Clear();
        }
        _matchIndex = -1;
        _searchDelay.Stop();
    }

    private void SearchBox_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        _searchDelay.Stop();
        if (SearchPanel.Visibility == Visibility.Visible) _searchDelay.Start();
    }

    private static bool MatchesRow(object item, string query) => item switch
    {
        ArchiveRow row => row.Name.Contains(query, StringComparison.OrdinalIgnoreCase),
        FolderPreviewRow row => row.Name.Contains(query, StringComparison.OrdinalIgnoreCase),
        string[] fields => fields.Any(field => field.Contains(query, StringComparison.OrdinalIgnoreCase)),
        _ => false
    };

    private void RefreshPreviewSearch()
    {
        _searchDelay.Stop();
        if (SearchPanel.Visibility != Visibility.Visible) return;
        _matchIndex = -1;
        if (SearchList is { } list)
        {
            _filtered = list;
            var query = SearchBox.Text;
            list.Items.Filter = query.Length == 0 ? null : item => MatchesRow(item, query);
            SearchCount.Text = $"Строк: {list.Items.Count:N0}";
        }
        else FindMatch(false);
    }

    private void FindMatch(bool previous)
    {
        if (SearchText is not { } box) return;
        if (_searchDelay.IsEnabled) { _searchDelay.Stop(); _matchIndex = -1; }
        var query = SearchBox.Text;
        if (query.Length == 0)
        {
            SearchCount.Text = "";
            box.Select(0, 0);
            NextMatch.IsEnabled = PreviousMatch.IsEnabled = false;
            return;
        }
        var text = box.Text;
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        if (previous)
        {
            var end = _matchIndex > 0 ? _matchIndex - 1 : text.Length - 1;
            _matchIndex = end < 0 ? -1 : text.LastIndexOf(query, end, comparison);
            if (_matchIndex < 0) _matchIndex = text.LastIndexOf(query, comparison);
        }
        else
        {
            var start = _matchIndex < 0 ? 0 : Math.Min(text.Length, _matchIndex + query.Length);
            _matchIndex = text.IndexOf(query, start, comparison);
            if (_matchIndex < 0 && start > 0) _matchIndex = text.IndexOf(query, comparison);
        }
        NextMatch.IsEnabled = PreviousMatch.IsEnabled = _matchIndex >= 0;
        SearchCount.Text = _matchIndex < 0 ? "Не найдено" : "";
        box.Select(Math.Max(0, _matchIndex), _matchIndex < 0 ? 0 : query.Length);
        if (_matchIndex >= 0)
        {
            var line = box.GetLineIndexFromCharacterIndex(_matchIndex);
            if (line >= 0) box.ScrollToLine(line);
            var position = box.GetRectFromCharacterIndex(_matchIndex);
            if (!position.IsEmpty && (position.X < 0 || position.Right > box.ViewportWidth))
                box.ScrollToHorizontalOffset(Math.Max(0, box.HorizontalOffset + position.X - 30));
        }
    }

    private void PreviousMatch_Click(object sender, RoutedEventArgs e) => FindMatch(true);
    private void NextMatch_Click(object sender, RoutedEventArgs e) => FindMatch(false);
    private void CloseSearch_Click(object sender, RoutedEventArgs e) => ClosePreviewSearch();
    private void SearchFile_Click(object sender, RoutedEventArgs e) => OpenPreviewSearch();

    private bool HandleToolShortcut(Key key, ModifierKeys modifiers, DependencyObject? source, bool repeat)
    {
        if (key == Key.F && modifiers == ModifierKeys.Control && (SearchText is not null || SearchList is not null))
            OpenPreviewSearch();
        else if (key == Key.Enter && SearchBox.IsKeyboardFocusWithin && modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            if (SearchList is null) FindMatch(modifiers == ModifierKeys.Shift);
            else { RefreshPreviewSearch(); SearchList.Focus(); }
        }
        else if (key == Key.F3 && SearchPanel.Visibility == Visibility.Visible) FindMatch(modifiers == ModifierKeys.Shift);
        else if (key == Key.E && modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) RevealCurrent();
        else if (key == Key.C && modifiers == (ModifierKeys.Control | ModifierKeys.Shift)) CopyPreview(true);
        else if (key == Key.C && modifiers == ModifierKeys.Control && !SearchBox.IsKeyboardFocusWithin &&
            (SearchText is not null || _visualPreviewView == ImageView)) CopyPreview(false);
        else if (key == Key.P && modifiers == ModifierKeys.Control && PinFileButton.IsEnabled)
        {
            if (!repeat) TogglePin();
        }
        else if (key == Key.F5 && modifiers == ModifierKeys.None && RefreshFileButton.IsEnabled) _ = RefreshFileAsync();
        else if (key == Key.Back && modifiers == ModifierKeys.None && _parentFolder is not null &&
                 !SearchBox.IsKeyboardFocusWithin) _ = ReturnToFolderAsync();
        else if (key == Key.Enter && modifiers == ModifierKeys.None && _visualPreviewView == FolderView &&
            source is not null && (source == FolderEntriesList || ItemsControl.ContainerFromElement(FolderEntriesList, source) is ListViewItem))
        {
            if (!repeat) _ = BrowseSelectedAsync();
        }
        else if (IsComparingImages && modifiers == ModifierKeys.None && key is Key.D1 or Key.D2 or Key.D3)
            SetComparisonMode(key == Key.D1 ? 1 : key == Key.D2 ? 2 : 0);
        else return false;
        return true;
    }

    private Action<string> _copyText = Clipboard.SetText;
    private Action<BitmapSource> _copyImage = Clipboard.SetImage;

    private void CopyPreview(bool pathOnly)
    {
        if (Preview.Displayed is not { } file) return;
        try
        {
            if (pathOnly) _copyText(file.Path);
            else if (SearchText is { SelectionLength: > 0 } text) _copyText(text.SelectedText);
            else if (!_sourceSelected && _visualPreviewView == ImageView)
            {
                var picture = IsComparingImages ? (_comparisonMode == 2 ? SecondPicture : FirstPicture) : PreviewImage;
                if (picture.Source is not BitmapSource source) return;
                // The visible resolution is the decoded bitmap. No original file
                // access, chrome, viewport screenshot, or extra lossy encoding.
                _copyImage(source);
            }
            else return;
        }
        catch (ExternalException) { ShortcutHint.Text = "Буфер обмена занят. Повторите копирование."; }
    }
}

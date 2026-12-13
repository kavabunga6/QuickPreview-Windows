using System.IO;

namespace QuickPreview;

public partial class MainWindow
{
    private bool _retainingImageDuringLoad;
    private PreviewPathInfo? _pendingImagePathInfo;
    private string? _pendingImageHeaderPath;

    private void PreparePendingImageHeader(string path, PreviewPathInfo info)
    {
        _pendingImageHeaderPath = path;
        _pendingImagePathInfo = info;
    }

    private void CommitPendingImageHeader(bool failed = false)
    {
        if (!_retainingImageDuringLoad) return;
        if (Preview.RequestedPath is { } path)
        {
            if (string.Equals(path, _pendingImageHeaderPath, StringComparison.OrdinalIgnoreCase) &&
                _pendingImagePathInfo is { } info)
                PopulateHeader(path, info);
            else
            {
                FileNameText.Text = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                FileMetaText.Text = failed ? "Не удалось прочитать файл" : string.Empty;
            }
        }
        ClearPendingImageHeader();
    }

    private void ClearPendingImageHeader()
    {
        _retainingImageDuringLoad = false;
        _pendingImagePathInfo = null;
        _pendingImageHeaderPath = null;
    }
}

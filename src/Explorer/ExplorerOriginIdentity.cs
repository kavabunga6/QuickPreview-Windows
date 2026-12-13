namespace QuickPreview;

internal enum OriginLifetimeState { Unknown, Alive, Closed }

internal sealed record ExplorerOriginIdentity(long BindingId, IntPtr FrameWindow, IntPtr TabWindow,
    uint ProcessId, uint FrameThreadId, uint TabThreadId, uint CapturedAt, string FrameClass, string TabClass);

internal sealed record ExplorerSpaceGesture(bool PreviewWasVisible, IntPtr FrameWindow, IntPtr TabWindow);

internal sealed record ExplorerSelection(string Path, string? OtherPath, System.Drawing.Point? DesktopPoint)
{
    internal bool SameFiles(ExplorerSelection? other) => other is not null &&
        string.Equals(Path, other.Path, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(OtherPath, other.OtherPath, StringComparison.OrdinalIgnoreCase);
}

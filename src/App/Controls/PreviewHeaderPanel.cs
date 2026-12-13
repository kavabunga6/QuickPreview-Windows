using System.Windows;
using Panel = System.Windows.Controls.Panel;
using Size = System.Windows.Size;

namespace QuickPreview;

// Keep the title centered when possible, but let it use the empty left caption
// space before trimming. The second child reserves room for the right actions.
public sealed class PreviewHeaderPanel : Panel
{
    private const double ActionGap = 12;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count != 2) return default;
        var title = InternalChildren[0];
        var actions = InternalChildren[1];
        actions.Measure(availableSize);
        var titleWidth = double.IsPositiveInfinity(availableSize.Width)
            ? double.PositiveInfinity
            : Math.Max(0, availableSize.Width - actions.DesiredSize.Width - ActionGap);
        title.Measure(new Size(titleWidth, availableSize.Height));
        return new Size(
            double.IsPositiveInfinity(availableSize.Width)
                ? title.DesiredSize.Width + actions.DesiredSize.Width + ActionGap
                : availableSize.Width,
            Math.Max(title.DesiredSize.Height, actions.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (InternalChildren.Count != 2) return finalSize;
        var title = InternalChildren[0];
        var actions = InternalChildren[1];
        var actionsWidth = Math.Min(actions.DesiredSize.Width, finalSize.Width);
        var actionsLeft = finalSize.Width - actionsWidth;
        var titleWidth = Math.Min(title.DesiredSize.Width, Math.Max(0, actionsLeft - ActionGap));
        var titleLeft = Math.Clamp((finalSize.Width - titleWidth) / 2,
            0, Math.Max(0, actionsLeft - ActionGap - titleWidth));
        title.Arrange(new Rect(titleLeft, 0, titleWidth, finalSize.Height));
        actions.Arrange(new Rect(actionsLeft, 0, actionsWidth, finalSize.Height));
        return finalSize;
    }
}

// Trim Panel: one line of chips that ends with "…" at the edge.

using System;
using Windows.Foundation;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace Mail.App.Views;

/// <summary>
/// Lays its children out on one line with a gap, as a horizontal StackPanel does, but never past its width: the first
/// child that does not fit gets the room that is left, so its text trims with "…", and the children after it hide.
/// </summary>
/// <remarks>
/// The sender line of a group row uses it: the chips of the senders, the last one cut with an ellipsis at the row
/// edge, as in Spark. A child gets the rest only when at least <see cref="MinRest"/> is left, else it hides too, and the
/// child before it gives up <see cref="Cut"/>, so the line still ends with "…".
/// </remarks>
internal sealed partial class TrimPanel : Panel
{
    // The least room for a cut chip: its dot, its photo and a few letters with the ellipsis.
    private const double MinRest = 48;

    // What a whole child gives up when the next one hides: about two letters, so its text ends with "…".
    private const double Cut = 16;

    /// <summary>
    /// Gets or sets the gap between two children, in effective pixels.
    /// </summary>
    public double Spacing { get; set; } = 12;

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        double used     = 0;
        double height   = 0;
        bool full       = false;
        UIElement? last = null;
        foreach (UIElement child in Children)
        {
            double gap  = used > 0 ? Spacing : 0;
            double room = availableSize.Width - used - gap;
            if (!full && room < MinRest && last is not null)
            {
                // The last whole child trims instead, so the line shows that more senders follow.
                double whole = last.DesiredSize.Width;
                last.Measure(new Size(Math.Max(0, whole - Cut), availableSize.Height));
                used -= whole - last.DesiredSize.Width;
            }

            if (full || room < MinRest)
            {
                full = true;
                child.Measure(new Size(0, 0));
                continue;
            }

            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            if (child.DesiredSize.Width > room)
            {
                // The cut chip: measured again in the room that is left, so its name trims.
                child.Measure(new Size(room, availableSize.Height));
                full = true;
            }

            used  += gap + Math.Min(child.DesiredSize.Width, room);
            height = Math.Max(height, child.DesiredSize.Height);
            last   = full ? null : child;
        }

        return new Size(double.IsInfinity(availableSize.Width) ? used : Math.Min(used, availableSize.Width), height);
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        double x = 0;
        foreach (UIElement child in Children)
        {
            double width = child.DesiredSize.Width;
            if (width <= 0)
            {
                child.Arrange(new Rect(0, 0, 0, 0));
                continue;
            }

            x += x > 0 ? Spacing : 0;
            child.Arrange(new Rect(x, 0, Math.Min(width, Math.Max(0, finalSize.Width - x)), finalSize.Height));
            x += width;
        }

        return finalSize;
    }
}

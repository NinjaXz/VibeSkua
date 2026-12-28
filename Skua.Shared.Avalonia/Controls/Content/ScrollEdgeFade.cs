using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;

namespace Skua.Shared.Avalonia.Controls.Content;

/// <summary>
/// Soft edges for vertical scrolling: a <see cref="ScrollViewer"/> with <see cref="IsEnabledProperty"/> set fades its
/// content out towards the top and/or bottom edge while there is more to scroll that way, instead of a hard cut-off.
/// The fade is an opacity mask on the template's content presenter, so the scrollbar stays crisp and theme colours
/// don't matter. Each fade grows in over the first <see cref="FadeLength"/> pixels of scroll, so a list at rest at
/// the top shows only the bottom fade. With nothing to scroll the mask is removed and costs nothing.
/// <para>
/// The theme turns it on for every ScrollViewer (ScrollViewers.axaml); set it False where a fade gets in the way.
/// </para>
/// </summary>
public static class ScrollEdgeFade
{
    // Fade height in pixels, capped to a quarter of the viewport so short lists keep most rows fully visible.
    private const double FadeLength = 24;

    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<ScrollViewer, bool>("IsEnabled", typeof(ScrollEdgeFade));

    // The mask this class made for a viewer, so a view's own OpacityMask is never touched.
    private static readonly AttachedProperty<LinearGradientBrush?> MaskProperty =
        AvaloniaProperty.RegisterAttached<ScrollViewer, LinearGradientBrush?>("Mask", typeof(ScrollEdgeFade));

    // Runs when the theme's styles are loaded (the style setter references the field above).
    static ScrollEdgeFade()
    {
        IsEnabledProperty.Changed.AddClassHandler<ScrollViewer>((viewer, _) => Update(viewer));
        // Raised for offset, extent and viewport changes, so resizing and items arriving are covered too.
        ScrollViewer.ScrollChangedEvent.AddClassHandler<ScrollViewer>((viewer, _) => Update(viewer));
    }

    public static bool GetIsEnabled(ScrollViewer viewer) => viewer.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(ScrollViewer viewer, bool value) => viewer.SetValue(IsEnabledProperty, value);

    private static void Update(ScrollViewer viewer)
    {
        if (viewer.Presenter is not ScrollContentPresenter presenter)
            return;

        double viewport = viewer.Viewport.Height;
        double hidden = viewer.Extent.Height - viewport;
        double above = viewer.Offset.Y;
        double below = hidden - above;
        if (!GetIsEnabled(viewer) || viewport <= 0 || (above < 0.5 && below < 0.5))
        {
            if (presenter.OpacityMask is { } mask && ReferenceEquals(mask, viewer.GetValue(MaskProperty)))
                presenter.OpacityMask = null;
            return;
        }

        double length = Math.Min(FadeLength, viewport / 4);
        double top = Math.Clamp(above / length, 0, 1);
        double bottom = Math.Clamp(below / length, 0, 1);
        double edge = length / viewport;

        LinearGradientBrush? brush = viewer.GetValue(MaskProperty);
        if (brush is null)
        {
            brush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new(), new(), new(), new() }
            };
            viewer.SetValue(MaskProperty, brush);
        }

        if (!ReferenceEquals(presenter.OpacityMask, brush))
        {
            if (presenter.OpacityMask is not null)
                return; // a view's own mask wins
            presenter.OpacityMask = brush;
        }

        // Stops are mutated in place: the brush invalidates the visual itself, and no new brush per scroll tick.
        SetStop(brush.GradientStops[0], 0, 1 - top);
        SetStop(brush.GradientStops[1], edge, 1);
        SetStop(brush.GradientStops[2], 1 - edge, 1);
        SetStop(brush.GradientStops[3], 1, 1 - bottom);
    }

    private static void SetStop(GradientStop stop, double offset, double alpha)
    {
        var color = Color.FromArgb((byte)Math.Round(alpha * 255), 0, 0, 0);
        if (stop.Offset != offset)
            stop.Offset = offset;
        if (stop.Color != color)
            stop.Color = color;
    }
}

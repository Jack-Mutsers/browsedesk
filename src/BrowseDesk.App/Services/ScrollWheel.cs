using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace BrowseDesk.App.Services;

/// <summary>
/// App-wide mouse wheel behaviour, registered once for every window:
/// <list type="bullet">
/// <item>Plain wheel scrolls vertically; Shift + wheel (and the horizontal wheel / touchpad swipe) scrolls horizontally.</item>
/// <item>The innermost scroll viewer under the mouse that can still move in that direction scrolls; one that is
/// already at its end passes the wheel on to the viewer around it (scroll chaining), so a list or diff never traps
/// scrolling of the page it sits in.</item>
/// </list>
/// </summary>
public static class ScrollWheel
{
    private const int WmMouseHWheel = 0x020E;
    private const double PixelsPerNotch = 48;
    private const double ItemsPerNotch = 3;

    /// <summary>Marks a scroll viewer (a tab strip) where the plain wheel scrolls sideways.</summary>
    public static readonly DependencyProperty WheelScrollsHorizontallyProperty =
        DependencyProperty.RegisterAttached("WheelScrollsHorizontally", typeof(bool), typeof(ScrollWheel), new PropertyMetadata(false));

    public static bool GetWheelScrollsHorizontally(DependencyObject element) => (bool)element.GetValue(WheelScrollsHorizontallyProperty);
    public static void SetWheelScrollsHorizontally(DependencyObject element, bool value) => element.SetValue(WheelScrollsHorizontallyProperty, value);

    public static void Register()
    {
        EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnPreviewMouseWheel));
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnWindowLoaded));
        EventManager.RegisterClassHandler(typeof(TabItem), System.Windows.Controls.Primitives.Selector.SelectedEvent,
            new RoutedEventHandler((s, _) => (s as TabItem)?.Dispatcher.BeginInvoke(() => ((TabItem)s).BringIntoView(), System.Windows.Threading.DispatcherPriority.Loaded)));
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || e.OriginalSource is not DependencyObject source) return;
        // Leave open drop-downs (their own popup) and zoom gestures alone.
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) return;

        var horizontal = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        // Wheel down = positive amount = scroll down / right.
        var amount = -e.Delta / 120.0;
        for (var element = source; element is not null; element = Parent(element))
        {
            if (element is not ScrollViewer viewer) continue;
            var sideways = horizontal || GetWheelScrollsHorizontally(viewer);
            if (TryScroll(viewer, sideways, amount))
            {
                e.Handled = true;
                return;
            }
            if (GetWheelScrollsHorizontally(viewer) && !horizontal)
            {
                // A tab strip that cannot move does not pass the wheel to the page under it.
                e.Handled = true;
                return;
            }
        }
        // Nothing could scroll: swallow it so a control does not scroll a hidden axis on its own.
        e.Handled = true;
    }

    /// <summary>Scrolls when the viewer still has room in that direction.</summary>
    internal static bool TryScroll(ScrollViewer viewer, bool horizontal, double notches)
    {
        if (horizontal)
        {
            if (viewer.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled || viewer.ScrollableWidth <= 0) return false;
            if (notches > 0 ? viewer.HorizontalOffset >= viewer.ScrollableWidth - 0.5 : viewer.HorizontalOffset <= 0.5) return false;
            var step = viewer.CanContentScroll && IsItemScrolling(viewer, horizontal: true) ? ItemsPerNotch : PixelsPerNotch;
            viewer.ScrollToHorizontalOffset(Math.Clamp(viewer.HorizontalOffset + notches * step, 0, viewer.ScrollableWidth));
            return true;
        }
        if (viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled || viewer.ScrollableHeight <= 0) return false;
        if (notches > 0 ? viewer.VerticalOffset >= viewer.ScrollableHeight - 0.5 : viewer.VerticalOffset <= 0.5) return false;
        var vstep = viewer.CanContentScroll && IsItemScrolling(viewer, horizontal: false) ? ItemsPerNotch : PixelsPerNotch;
        viewer.ScrollToVerticalOffset(Math.Clamp(viewer.VerticalOffset + notches * vstep, 0, viewer.ScrollableHeight));
        return true;
    }

    // Virtualizing lists that scroll by item measure their offsets in items, not pixels.
    private static bool IsItemScrolling(ScrollViewer viewer, bool horizontal) =>
        !horizontal && viewer.CanContentScroll && viewer.TemplatedParent is ItemsControl owner &&
        VirtualizingPanel.GetIsVirtualizing(owner) && VirtualizingPanel.GetScrollUnit(owner) == ScrollUnit.Item;

    private static DependencyObject? Parent(DependencyObject element) =>
        element is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(element) ?? LogicalTreeHelper.GetParent(element)
            : LogicalTreeHelper.GetParent(element);

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window && PresentationSource.FromVisual(window) is HwndSource source)
        {
            source.RemoveHook(Hook);
            source.AddHook(Hook);
        }
    }

    private static IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmMouseHWheel) return IntPtr.Zero;
        var delta = (short)((long)wParam >> 16 & 0xFFFF);
        for (var element = Mouse.DirectlyOver as DependencyObject; element is not null; element = Parent(element))
        {
            // Positive delta = tilt right.
            if (element is ScrollViewer viewer && TryScroll(viewer, horizontal: true, delta / 120.0))
            {
                handled = true;
                return (IntPtr)1;
            }
        }
        return IntPtr.Zero;
    }
}

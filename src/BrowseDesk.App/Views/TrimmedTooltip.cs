using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace BrowseDesk.App.Views;

/// <summary>
/// Shows a text block's full text as a tooltip, but only when it is cut off with an ellipsis: long titles stay on
/// one line, and hovering shows what doesn't fit.
/// </summary>
public static class TrimmedTooltip
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(TrimmedTooltip), new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is TextBlock text && (bool)e.NewValue)
        {
            text.ToolTipOpening += OnToolTipOpening;
            text.ToolTip = string.Empty;
        }
    }

    private static void OnToolTipOpening(object sender, ToolTipEventArgs e)
    {
        var text = (TextBlock)sender;
        if (IsTrimmed(text))
        {
            text.ToolTip = text.Text;
        }
        else
        {
            e.Handled = true;
        }
    }

    private static bool IsTrimmed(TextBlock text)
    {
        var formatted = new FormattedText(
            text.Text,
            CultureInfo.CurrentCulture,
            text.FlowDirection,
            new Typeface(text.FontFamily, text.FontStyle, text.FontWeight, text.FontStretch),
            text.FontSize,
            Brushes.Black,
            VisualTreeHelper.GetDpi(text).PixelsPerDip);

        return formatted.Width > text.ActualWidth + 0.5;
    }
}

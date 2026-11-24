using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;

namespace BrowseDesk.App.Services;

/// <summary>
/// Column widths in tables: every text column starts as wide as its header and its longest value (at most
/// <see cref="MaxAutoWidth"/>), and grows when wider values arrive, so text is not cut off; a table that does not
/// fit scrolls sideways (Shift + wheel). The content only sets the starting width: every column can be dragged
/// wider or narrower (down to <see cref="MinColumnWidth"/>). Once the user drags a column edge, the table keeps
/// all widths as they are (stretching one column overflows instead of squeezing the others, as in GitDesk).
/// Turned on for every table through the ListGrid style.
/// </summary>
public static class ContentWidthColumns
{
    /// <summary>The widest a column starts on its own; longer values are seen by dragging the edge.</summary>
    private const double MaxAutoWidth = 480;
    /// <summary>How narrow the user can drag any column (no column is locked wider).</summary>
    private const double MinColumnWidth = 40;
    /// <summary>Values measured per column (the first rows; enough to size a column without slowing big lists).</summary>
    private const int SampleRows = 400;

    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached("IsEnabled", typeof(bool), typeof(ContentWidthColumns), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static readonly DragStartedEventHandler DragStarted = OnDragStarted;

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DataGrid grid || e.NewValue is not true)
            return;
        // handledEventsToo: the column header handles its gripper's drag itself.
        grid.AddHandler(Thumb.DragStartedEvent, DragStarted, handledEventsToo: true);
        grid.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        grid.Loaded += (_, _) => Schedule(grid);
        ((INotifyCollectionChanged)grid.Items).CollectionChanged += (_, _) => Schedule(grid);
    }

    /// <summary>Set once the user dragged a column edge: from then on the widths are theirs.</summary>
    private static readonly DependencyProperty UserSizedProperty =
        DependencyProperty.RegisterAttached("UserSized", typeof(bool), typeof(ContentWidthColumns), new PropertyMetadata(false));

    private static readonly DependencyProperty PendingProperty =
        DependencyProperty.RegisterAttached("Pending", typeof(bool), typeof(ContentWidthColumns), new PropertyMetadata(false));

    /// <summary>Sizes the columns once after a burst of changes (a list filling row by row is measured once).</summary>
    public static void Schedule(DataGrid grid)
    {
        if ((bool)grid.GetValue(PendingProperty))
            return;
        grid.SetValue(PendingProperty, true);
        grid.Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            grid.SetValue(PendingProperty, false);
            FitColumns(grid);
        });
    }

    private static void FitColumns(DataGrid grid)
    {
        if (!grid.IsLoaded)
            return;
        // No column is locked wider than the user wants (layout minimums included).
        foreach (var column in grid.Columns)
            column.MinWidth = MinColumnWidth;
        if ((bool)grid.GetValue(UserSizedProperty))
            return;
        var typeface = new Typeface(grid.FontFamily, grid.FontStyle, grid.FontWeight, grid.FontStretch);
        var dpi = VisualTreeHelper.GetDpi(grid).PixelsPerDip;
        double Measure(string? text, FontFamily? font = null) => string.IsNullOrEmpty(text) ? 0
            : new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                font is null ? typeface : new Typeface(font, grid.FontStyle, grid.FontWeight, grid.FontStretch), grid.FontSize, Brushes.Black, dpi).WidthIncludingTrailingWhitespace;

        var rows = grid.Items.Cast<object>().Take(SampleRows).ToList();
        foreach (var column in grid.Columns)
        {
            // Only text columns are measured; template columns (badges, check boxes) keep their designed width.
            if (column is not DataGridBoundColumn { Binding: Binding { Path.Path: { Length: > 0 } path } } bound)
                continue;
            var font = bound.ReadLocalValue(DataGridTextColumn.FontFamilyProperty) as FontFamily
                       ?? bound.ElementStyle?.Setters.OfType<Setter>().FirstOrDefault(s => s.Property == TextBlock.FontFamilyProperty)?.Value as FontFamily;
            var width = Measure(column.Header as string) + 28; // header padding and sort arrow
            foreach (var row in rows)
                width = Math.Max(width, Measure(Value(row, path), font) + 18); // cell padding
            width = Math.Clamp(width, MinColumnWidth, MaxAutoWidth);
            // A fixed column only grows to fit (a wider designed width stays); a sharing column gets its content width.
            if (column.Width.IsStar || column.Width.IsAuto || column.ActualWidth < width)
                column.Width = new DataGridLength(width);
        }
    }

    /// <summary>The text of a (dotted) property path on a row, or null.</summary>
    private static string? Value(object row, string path)
    {
        object? current = row;
        foreach (var name in path.Split('.'))
        {
            if (current is null)
                return null;
            current = current.GetType().GetProperty(name)?.GetValue(current);
        }
        return current switch
        {
            null => null,
            IFormattable f => f.ToString(null, CultureInfo.CurrentCulture),
            _ => current.ToString(),
        };
    }

    private static void OnDragStarted(object sender, DragStartedEventArgs e)
    {
        // Only the grippers between column headers, not the scroll bar thumbs.
        if (sender is not DataGrid grid || e.OriginalSource is not Thumb { TemplatedParent: DataGridColumnHeader })
            return;
        grid.SetValue(UserSizedProperty, true);
        foreach (var column in grid.Columns)
        {
            if (column.Width.IsAbsolute || column.ActualWidth <= 0)
                continue;
            column.Width = new DataGridLength(column.ActualWidth);
        }
    }
}

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace BrowseDesk.App.Services;

/// <summary>
/// Column header clicks cycle through ascending, descending and back to the list's own order
/// (WPF's DataGrid only toggles between ascending and descending). Turned on for every list
/// through the ListGrid style.
/// </summary>
public static class TriStateSorting
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached("IsEnabled", typeof(bool), typeof(TriStateSorting), new PropertyMetadata(false, OnIsEnabledChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);
    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DataGrid grid) return;
        grid.Sorting -= OnSorting;
        if (e.NewValue is true) grid.Sorting += OnSorting;
    }

    private static void OnSorting(object sender, DataGridSortingEventArgs e)
    {
        // Ascending and descending are the DataGrid's default steps; only the third click is ours.
        if (e.Column.SortDirection != ListSortDirection.Descending) return;
        e.Handled = true;
        var grid = (DataGrid)sender;
        foreach (var column in grid.Columns) column.SortDirection = null;
        if (grid.ItemsSource is not null && CollectionViewSource.GetDefaultView(grid.ItemsSource) is { } view)
            view.SortDescriptions.Clear();
    }
}

using System.Collections;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace AvaCodeStats.Controls;

/// <summary>
/// Fills a list by updating the rows it already has. Setting ItemsSource again would throw every row away and build new
/// ones, which is slow on each refresh and drops the keyboard focus, hover and tooltip of the row in use.
/// </summary>
internal static class InPlace
{
    public static readonly DependencyProperty ItemsProperty =
        DependencyProperty.RegisterAttached("Items", typeof(IEnumerable), typeof(InPlace), new PropertyMetadata(null, OnItemsChanged));

    public static IEnumerable? GetItems(ItemsControl list) => (IEnumerable?)list.GetValue(ItemsProperty);
    public static void SetItems(ItemsControl list, IEnumerable? items) => list.SetValue(ItemsProperty, items);

    private static void OnItemsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var list = (ItemsControl)d;
        if (list.ItemsSource is not ObservableCollection<object> rows) list.ItemsSource = rows = [];
        var count = 0;
        foreach (var item in (IEnumerable?)e.NewValue ?? Array.Empty<object>())
        {
            // WPF keeps the row's elements when an item is replaced; only their bindings update.
            if (count == rows.Count) rows.Add(item);
            else if (!Equals(rows[count], item)) rows[count] = item;
            count++;
        }
        while (rows.Count > count) rows.RemoveAt(rows.Count - 1);
    }
}

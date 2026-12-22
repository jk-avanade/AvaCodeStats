using System.Collections;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace AvaCodeStats.Controls;

/// <summary>A row that is recognised when the list comes back in another order.</summary>
internal interface IKeyedRow
{
    object RowKey { get; }
}

/// <summary>
/// Fills a list by updating the rows it already has. Setting ItemsSource again would throw every row away and build new
/// ones, which is slow on each refresh and drops the keyboard focus, hover and tooltip of the row in use. A row with a key
/// takes its elements along when it changes places, so that Enter still opens the quota that has the focus.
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
        var items = ((IEnumerable?)e.NewValue ?? Array.Empty<object>()).Cast<object>().ToList();
        var keys = items.OfType<IKeyedRow>().Select(i => i.RowKey).ToHashSet();
        for (var n = 0; n < items.Count; n++)
        {
            if (items[n] is IKeyedRow { RowKey: var key })
            {
                var at = n;
                while (at < rows.Count && !key.Equals((rows[at] as IKeyedRow)?.RowKey)) at++;
                if (at > n && at < rows.Count) rows.Move(at, n);
                // New here: takes over the elements of a row that is going, or else goes before one that stays.
                else if (at == rows.Count && n < at && rows[n] is IKeyedRow next && keys.Contains(next.RowKey)) rows.Insert(n, items[n]);
            }
            // WPF keeps the row's elements when an item is replaced; only their bindings update.
            if (n == rows.Count) rows.Add(items[n]);
            else if (!Equals(rows[n], items[n])) rows[n] = items[n];
        }
        while (rows.Count > items.Count) rows.RemoveAt(rows.Count - 1);
    }
}

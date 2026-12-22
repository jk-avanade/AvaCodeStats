using System.Windows;
using System.Windows.Controls;
using AvaCodeStats.Controls;
using AvaCodeStats.Core;

namespace AvaCodeStats.Views;

public partial class LimitsPage : UserControl, IPage
{
    private readonly AppHost _host;
    private readonly MainWindow _window;

    internal LimitsPage(AppHost host, MainWindow window)
    {
        _host = host;
        _window = window;
        InitializeComponent();
    }

    public string Title => "Limits";

    public void Refresh()
    {
        var s = _host.Settings;
        var items = LimitItem.For(_host, s.ActiveProfile);
        InPlace.SetItems(Groups, LimitGroup.From(items, s, s.ActiveProfile == Profiles.Unified, s.CollapsedGroups));

        Legend.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = _host.NothingYet("limits", s.ActiveProfile);
    }

    private void OnGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LimitGroup group }) return;
        group.Toggle(_host.Settings.CollapsedGroups);
        _host.SaveSettings(); // raises Changed, which rebuilds the list
    }

    private void OnCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LimitItem item }) _window.ShowBurn(item.Key, fromLimits: true);
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using AvaCodeStats.Controls;
using AvaCodeStats.Core;
using AvaCodeStats.Theming;

namespace AvaCodeStats.Views;

/// <summary>
/// Popup above the tray: the tray profile's quotas at a glance. Hides when it loses focus, and is kept for the next
/// time: showing it again is several times faster than building it.
/// </summary>
public partial class SummaryPopup : Window
{
    private readonly AppHost _host;
    private bool _syncing;
    /// <summary>Something changed while the popup was hidden.</summary>
    private bool _stale;
    private bool _refreshing;
    /// <summary>Quotas left out of the list.</summary>
    private int _idle;

    internal SummaryPopup(AppHost host)
    {
        _host = host;
        InitializeComponent();
        SourceInitialized += (_, _) => { ThemeService.ApplyTitleBar(this); ThemeService.RoundCorners(this); };
        Deactivated += (_, _) => Dismiss();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Dismiss(); };
        SizeChanged += (_, _) => PlaceAboveTaskbar();
        IsVisibleChanged += (_, _) => { if (!IsVisible) StartOver(); };
        _host.Changed += OnChanged;
        ThemeService.Changed += OnChanged;
        Closed += (_, _) => { _host.Changed -= OnChanged; ThemeService.Changed -= OnChanged; };
        Refresh();
    }

    /// <summary>Builds and lays out the popup without showing it, once.</summary>
    internal void Prepare()
    {
        if (ActualHeight > 0) return;
        new WindowInteropHelper(this).EnsureHandle();
        Visibility = Visibility.Hidden; // the initial Collapsed takes no part in layout
        // UpdateLayout does nothing for a window that was never shown: nothing has asked for its layout yet.
        LimitHeight();
        Measure(new Size(Width, MaxHeight));
        Arrange(new Rect(DesiredSize));
    }

    /// <summary>A flyout, not a window: at most three quarters of the screen; the list scrolls beyond that.</summary>
    private void LimitHeight() => MaxHeight = Math.Max(320, SystemParameters.WorkArea.Height * 0.75);

    internal void ShowNearTray()
    {
        if (_stale) Refresh();
        Prepare();
        LimitHeight();
        // At its final size and in the corner before it shows, like the Windows flyouts.
        Left = SystemParameters.WorkArea.Right - Width - 12;
        UpdateLayout();
        PlaceAboveTaskbar();
        Show();
        Activate();
    }

    /// <summary>The next time opens like the first: at the top of the list, nothing focused.</summary>
    private void StartOver()
    {
        Scroller.ScrollToTop();
        FocusManager.SetFocusedElement(this, null);
        if (IsKeyboardFocusWithin) Keyboard.ClearFocus(); // the dashboard may have the keyboard by now
    }

    /// <summary>Keeps the bottom edge in place when the height changes.</summary>
    private void PlaceAboveTaskbar() => Top = SystemParameters.WorkArea.Bottom - ActualHeight - 12;

    private void OnChanged()
    {
        if (IsVisible) Refresh();
        else _stale = true;
    }

    private void Refresh()
    {
        _stale = false;
        var s = _host.Settings;
        _syncing = true;
        (s.TrayProfile switch { Profiles.Starred => Starred, Profiles.Personal => Personal, Profiles.Unified => All, _ => Work }).IsChecked = true;
        _syncing = false;

        var all = LimitItem.For(_host, s.TrayProfile);
        // Short windows nobody has touched (e.g. idle 5-hour limits) only add noise here, unless they have a star.
        bool Idle(LimitItem i) => s.TrayProfile != Profiles.Starred && i.Snapshot.Used <= 0 && i.Snapshot.PeriodEndUtc - i.Snapshot.PeriodStartUtc < TimeSpan.FromDays(1);
        _idle = all.Count(Idle);
        // Worst first; grouping keeps that order, so the subscription with the worst quota comes first.
        var items = all.Where(i => !Idle(i))
            .OrderByDescending(i => AlertRules.Severity(i.Status))
            .ThenByDescending(i => i.Snapshot.UsedFraction)
            .ToList();
        InPlace.SetItems(Groups, LimitGroup.From(items, s, Profiles.IsMixed(s.TrayProfile), s.TrayProfile == Profiles.Starred ? null : s.CollapsedTrayGroups));
        var pools = CopilotPoolItem.For(_host, s.TrayProfile);
        InPlace.SetItems(OrgPools, pools);
        Empty.Visibility = items.Count == 0 && pools.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = _idle > 0 ? $"Nothing used yet{Profiles.In(s.TrayProfile)}."
            : _host.NothingStarred(s.TrayProfile, "Open the dashboard, choose All on the Limits page") ?? _host.NothingYet("limits", s.TrayProfile);
        UpdateStatus();
    }

    private void UpdateStatus()
    {
        RefreshButton.Opacity = _refreshing ? 0.4 : 1; // dimmed, not disabled: that would take the keyboard from it
        Updated.Text = (!_refreshing && _host.Collector.LastCollectedUtc is { } t ? $"Updated {t.ToLocalTime():HH:mm}" : "Refreshing…")
                       + (_idle > 0 ? $"  ·  {_idle} idle hidden" : "");
        Updated.ToolTip = _idle > 0 ? "5-hour windows at 0% are hidden here; the Limits page shows everything." : null;
    }

    private void OnProfile(object sender, RoutedEventArgs e)
    {
        if (_syncing || sender is not RadioButton { Tag: string profile } || _host.Settings.TrayProfile == profile) return;
        _host.Settings.TrayProfile = profile;
        _host.SaveSettings();
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        _refreshing = true;
        UpdateStatus();
        try { await _host.RefreshAsync(); }
        finally
        {
            _refreshing = false;
            UpdateStatus();
        }
    }

    private void OnGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: LimitGroup group }) return;
        group.Toggle(_host.Settings.CollapsedTrayGroups);
        _host.SaveSettings(); // raises Changed, which rebuilds the list
    }

    private void OnItem(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LimitItem item }) _host.ShowDashboard(quota: item.Key);
    }

    private void OnOpen(object sender, RoutedEventArgs e) => _host.ShowDashboard();

    private void Dismiss() => Dispatcher.BeginInvoke(Hide);
}

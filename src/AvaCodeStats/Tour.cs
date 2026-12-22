using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AvaCodeStats.Controls;
using AvaCodeStats.Core;
using AvaCodeStats.Tray;
using AvaCodeStats.Views;

namespace AvaCodeStats;

/// <summary>
/// --tour &lt;folder&gt;: films the app for the showcase video. A visit to every page is played in the real windows, off screen,
/// and each step is saved as a picture: a page before and after a click, the pointer on its way over a chart, a window that
/// gets narrower. The manifest (tour.json) says where the controls are in each picture, so the video can point at them and
/// zoom in. scripts/make-video.py turns it all into docs/tour.mp4 and docs/tour.gif. Those are public, so it only films
/// made-up usage (scripts/demo-data.py).
/// </summary>
internal sealed class Tour(AppHost host, string folder)
{
    /// <summary>Pixels per DIP: enough for the video to zoom in.</summary>
    private const double Scale = 2;
    private const double Width = 1280, Height = 800;

    /// <summary>A picture of a window: its size and where its controls are, in DIPs, and where the pointer is if it is over a chart.</summary>
    private sealed record Frame(string File, double[] Size, Dictionary<string, double[]> Parts, double[]? Pointer);

    /// <summary>The tray ring at one point on its way to what is used now.</summary>
    private sealed record RingFrame(string File, double Used, double Pace, string Status);

    private sealed record Manifest(string Clock, string? Quota, List<RingFrame> Ring, IReadOnlyList<Alert> Alerts, Dictionary<string, List<Frame>> Clips);

    private readonly Dictionary<string, List<Frame>> _clips = [];
    private readonly List<Task> _saves = [];
    private readonly SemaphoreSlim _saving = new(4); // a picture is 16 MB until it is saved

    public async Task RunAsync()
    {
        var failed = false;
        try
        {
            if (!File.Exists(Path.Combine(AppSettings.DataDirectory, "made-up.txt")))
                throw new InvalidOperationException("--tour only films made-up usage. Run scripts/showcase.ps1, or set AVACODESTATS_DATA to a folder made by scripts/demo-data.py.");
            Directory.CreateDirectory(folder);
            foreach (var old in Directory.GetFiles(folder, "*.png")) File.Delete(old);
            Screenshots.Prepare(host);

            var worst = Screenshots.WorstQuota(host);
            var ring = Ring(worst);
            var alerts = AlertRules.Evaluate(host.Collector.Latest.Values, host.Settings, DateTimeOffset.UtcNow, _ => null, (_, _) => { });
            await PopupAsync();
            await DashboardAsync(worst?.Key);

            await Task.WhenAll(_saves);
            File.WriteAllText(Path.Combine(folder, "tour.json"), JsonSerializer.Serialize(
                new Manifest($"{DateTime.Now:HH:mm}\n{DateTime.Now:d}", worst?.Key.ToString(), ring, alerts, _clips)));
        }
        catch (Exception e)
        {
            CrashLog.Write(e);
            failed = true;
        }
        finally
        {
            Application.Current.Shutdown(failed ? 1 : 0);
        }
    }

    // ---------- the visit ----------

    /// <summary>The tray ring of a quota, from nothing used to what is used now.</summary>
    private List<RingFrame> Ring(UsageSnapshot? quota)
    {
        if (quota is null) return [];
        const int last = 96;
        var now = DateTimeOffset.UtcNow;
        var frames = new List<RingFrame>();
        for (var i = 0; i <= last; i++)
        {
            var then = quota with { Used = quota.Used * i / last };
            var pace = PaceCalculator.Calculate(then, now, host.Settings.Thresholds);
            using var picture = RingRenderer.Draw(600, then.UsedFraction, pace.PaceFraction, pace.Status, darkTaskbar: true);
            var file = $"ring-{i:000}.png";
            picture.Save(Path.Combine(folder, file));
            frames.Add(new(file, then.UsedFraction, pace.PaceFraction, pace.Status.ToString()));
        }
        return frames;
    }

    private async Task PopupAsync()
    {
        // Never activated: it hides when another window is.
        var popup = new SummaryPopup(host) { ShowActivated = false, Left = Screenshots.OffScreen, Top = Screenshots.OffScreen, MaxHeight = 566 };
        Screenshots.KeepSizeAcrossScaling(popup);
        popup.Show();
        await ShootAsync("popup", popup);
        foreach (var profile in new[] { popup.Work, popup.Personal, popup.Starred, popup.All })
        {
            popup.MaxHeight = profile == popup.Starred ? 620 : 566; // the whole list in Starred, and else as much as the video has room for
            profile.IsChecked = true;
            await ShootAsync("popup", popup);
        }
        popup.Close();
    }

    private async Task DashboardAsync(SubscriptionKey? worst)
    {
        host.Settings.WindowMaximized = false;
        var main = new MainWindow(host)
        {
            ShowActivated = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = Screenshots.OffScreen, Top = Screenshots.OffScreen,
        };
        main.Show();
        await Screenshots.MoveOffScreenAsync(main, Width, Height);

        // Limits: fold the subscription with the most quotas. Then give the first three of the starred quotas their star,
        // which they don't have yet, and show the Starred profile.
        var stars = host.Settings.Starred.Take(3).ToList();
        host.Settings.Starred.RemoveRange(0, stars.Count);
        main.Navigate("limits");
        await ShootAsync("limits", main);
        host.Settings.CollapsedGroups.AddRange(host.Settings.CollapsedTrayGroups);
        host.SaveSettings();
        await ShootAsync("limits", main);
        foreach (var star in stars)
        {
            main.Host.Descendants<ToggleButton>().First(b => AutomationProperties.GetAutomationId(b) == $"star:{star}").IsChecked = true;
            await ShootAsync("starred", main);
        }
        foreach (var profile in new[] { main.ProfileStarred, main.ProfileUnified })
        {
            profile.IsChecked = true;
            await ShootAsync("starred", main);
        }

        // Burn: the pointer goes over the chart, another range, the short windows too and off again, and down to the table.
        main.Navigate("burn");
        var burn = (BurnPage)main.CurrentPage!;
        await ShootAsync("burn", main);
        await HoverAsync("burn-hover", main, burn.OvChart, 0.06, 0.9, 72);
        burn.SetRange("7d");
        await ShootAsync("burn", main);
        burn.WindowAll.IsChecked = true;
        await ShootAsync("burn", main);
        burn.WindowWeekly.IsChecked = true;
        await ScrollAsync("burn-scroll", main, burn.Scroller, burn.OvRows, 48);

        // One quota: the current period with its projection, burn by day, earlier periods.
        if (worst is { } quota)
        {
            main.ShowBurn(quota);
            await ShootAsync("quota", main);
            await ScrollAsync("quota-scroll", main, burn.Scroller, burn.TabPeriod, 36);
            await HoverAsync("quota-hover", main, burn.Chart, 0.04, 0.6, 60);
            foreach (var tab in new[] { burn.TabDaily, burn.TabHistory })
            {
                tab.IsChecked = true;
                await ShootAsync("quota", main);
            }
            burn.TabPeriod.IsChecked = true;
            burn.GoBack();
            await SettleAsync(main);
        }
        burn.SetRange("30d");

        // Pace: over or under it, for each profile.
        main.Navigate("pace");
        var pace = (BurnPage)main.CurrentPage!;
        await ShootAsync("pace", main);
        await HoverAsync("pace-hover", main, pace.OvChart, 0.2, 0.985, 72);
        foreach (var profile in new[] { main.ProfileWork, main.ProfilePersonal, main.ProfileUnified })
        {
            profile.IsChecked = true;
            await ShootAsync("pace", main);
        }

        // The window gets narrower.
        for (var width = main.Width; width >= main.MinWidth; width -= 5)
        {
            main.Width = width;
            Shoot("narrow", main);
        }
        main.Width = Width;

        // Cost, by model and by day; then tokens.
        main.Navigate("cost");
        var cost = (AnalyticsPage)main.CurrentPage!;
        await ShootAsync("cost", main);
        await HoverAsync("cost-hover", main, cost.Chart, 0.06, 0.93, 64);
        await ScrollAsync("cost-scroll", main, cost.Descendants<ScrollViewer>().First(), cost.ByModel, 48);
        cost.ByDay.IsChecked = true;
        await ShootAsync("cost", main);
        main.Navigate("tokens");
        await ShootAsync("tokens", main);

        await KeyboardAsync(main, worst);

        // Settings down to the subscriptions; then every look, first where it is chosen and then on the pages.
        Keyboard.ClearFocus();
        main.Navigate("settings");
        var settings = (SettingsPage)main.CurrentPage!;
        await ShootAsync("settings", main);
        await ScrollAsync("settings-scroll", main, settings.Descendants<ScrollViewer>().First(), settings.WarnSlider, 48);
        settings.Descendants<ScrollViewer>().First().ScrollToTop();
        foreach (var choice in new[] { settings.ThemeLight, settings.BrandDefault, settings.ThemeDark, settings.BrandAvanade })
        {
            choice.IsChecked = true;
            await ShootAsync("settings", main);
        }
        foreach (var (theme, brand, page) in new[] { ("dark", "avanade", "burn"), ("light", "avanade", "cost"), ("dark", "default", "limits"), ("light", "default", "pace") })
        {
            (host.Settings.ThemeMode, host.Settings.Brand) = (theme, brand);
            host.SaveSettings(themeChanged: true);
            main.Navigate(page);
            await ShootAsync("looks", main);
        }
        main.Close();
    }

    /// <summary>Tab to a quota on the Limits page, Enter to open it, back to its row, and another page.</summary>
    private async Task KeyboardAsync(MainWindow main, SubscriptionKey? quota)
    {
        main.Navigate("limits");
        await SettleAsync(main);
        var stops = main.Host.Descendants<Button>().Where(b => b.IsEnabled).ToList();
        var goal = stops.FindIndex(b => AutomationProperties.GetAutomationId(b) == quota?.ToString());
        if (goal < 0) return;
        await PressAsync(main, Key.LeftShift); // the frame round what has the keyboard shows once a key was the last thing used
        stops[Math.Max(0, goal - 3)].Focus();
        await ShootAsync("keyboard", main);
        for (var i = Math.Max(0, goal - 3); i < goal; i++)
        {
            await PressAsync(main, Key.Tab);
            await ShootAsync("keyboard", main);
        }
        await PressAsync(main, Key.Enter);
        await ShootAsync("keyboard", main);
        await PressAsync(main, Key.Back);
        await ShootAsync("keyboard", main);
        main.Navigate("tokens"); // as Ctrl+5 does
        main.NavTokens.Focus();
        await ShootAsync("keyboard", main);
    }

    // ---------- taking pictures ----------

    private async Task ShootAsync(string clip, Window window)
    {
        await SettleAsync(window);
        Shoot(clip, window);
    }

    /// <summary>The pointer goes over a chart from one part of its width to another.</summary>
    private async Task HoverAsync(string clip, Window window, ChartView chart, double from, double to, int count)
    {
        await SettleAsync(window);
        var root = (UIElement)VisualTreeHelper.GetChild(window, 0);
        for (var i = 0; i < count; i++)
        {
            var way = (double)i / (count - 1);
            var at = new Point(chart.Plot.Left + chart.Plot.Width * (from + (to - from) * way),
                chart.Plot.Top + chart.Plot.Height * (0.5 - 0.12 * Math.Sin(way * 2 * Math.PI)));
            chart.Hover(at);
            Shoot(clip, window, chart.TranslatePoint(at, root));
        }
        chart.Hover(null);
        Shoot($"{clip}-left", window); // the pointer has left the chart
    }

    /// <summary>Scrolls down until <paramref name="to"/> is near the top, or to the end of the page.</summary>
    private async Task ScrollAsync(string clip, Window window, ScrollViewer scroller, FrameworkElement to, int count)
    {
        await SettleAsync(window);
        var from = scroller.VerticalOffset;
        var distance = Math.Min(to.TranslatePoint(new Point(), scroller).Y - 56, scroller.ScrollableHeight - from);
        for (var i = 0; i < count; i++)
        {
            var way = (double)i / (count - 1);
            scroller.ScrollToVerticalOffset(from + distance * way * way * (3 - 2 * way));
            window.UpdateLayout();
            Shoot(clip, window);
        }
    }

    private void Shoot(string clip, Window window, Point? pointer = null)
    {
        window.UpdateLayout();
        var root = (FrameworkElement)VisualTreeHelper.GetChild(window, 0); // not the content, which leaves out the frame round what has the keyboard
        var frames = _clips.TryGetValue(clip, out var some) ? some : _clips[clip] = [];
        var file = $"{clip}-{frames.Count:000}.png";
        frames.Add(new(file, [root.ActualWidth, root.ActualHeight], Parts(root), pointer is { } p ? [p.X, p.Y] : null));

        var picture = Screenshots.Picture(window, root, Scale);
        _saving.Wait();
        _saves.Add(Task.Run(() =>
        {
            try
            {
                var png = new PngBitmapEncoder { Frames = { BitmapFrame.Create(picture) } };
                using var stream = File.Create(Path.Combine(folder, file));
                png.Save(stream);
            }
            finally
            {
                _saving.Release();
            }
        }));
    }

    /// <summary>Where the controls are, by their name, automation id or text.</summary>
    private static Dictionary<string, double[]> Parts(Visual root)
    {
        var parts = new Dictionary<string, double[]>();
        foreach (var e in root.Descendants<FrameworkElement>())
        {
            if (!e.IsVisible || e.ActualWidth < 1 || e.ActualHeight < 1) continue;
            var id = AutomationProperties.GetAutomationId(e) is { Length: > 0 } automationId ? automationId
                : e.TemplatedParent is not null ? null
                : e.Name.Length > 0 ? e.Name : (e as ButtonBase)?.Content as string;
            if (id is null) continue;
            var r = e.TransformToAncestor(root).TransformBounds(new Rect(e.RenderSize));
            parts.TryAdd(id, [Math.Round(r.X, 1), Math.Round(r.Y, 1), Math.Round(r.Width, 1), Math.Round(r.Height, 1)]);
        }
        return parts;
    }

    /// <summary>Waits until the window has filled in: its charts have something to show, and it has looked the same for half a second.</summary>
    private static async Task SettleAsync(Window window)
    {
        byte[] last = [];
        for (int still = 0, tries = 0; still < 5; tries++)
        {
            if (tries == 200) throw new TimeoutException($"{window.Title} keeps changing.");
            await Task.Delay(100);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var picture = Screenshots.Picture(window, (FrameworkElement)VisualTreeHelper.GetChild(window, 0), 0.25);
            var pixels = new byte[picture.PixelWidth * picture.PixelHeight * 4];
            picture.CopyPixels(pixels, picture.PixelWidth * 4, 0);
            var waiting = window.Descendants<ChartView>().Any(c => c is { IsVisible: true, Model: null });
            still = !waiting && pixels.AsSpan().SequenceEqual(last) ? still + 1 : 0;
            last = pixels;
        }
    }

    // ---------- keys ----------

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr key, IntPtr details);

    /// <summary>Presses a key in the window, wherever the real keyboard is.</summary>
    private static async Task PressAsync(Window window, Key key)
    {
        const uint keyDown = 0x0100, keyUp = 0x0101;
        var handle = new WindowInteropHelper(window).Handle;
        PostMessage(handle, keyDown, KeyInterop.VirtualKeyFromKey(key), 1);
        PostMessage(handle, keyUp, KeyInterop.VirtualKeyFromKey(key), unchecked((int)0xC0000001));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
}

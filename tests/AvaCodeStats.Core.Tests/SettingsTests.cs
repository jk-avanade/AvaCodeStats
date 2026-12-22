using System.Text.Json;
using AvaCodeStats.Core;

namespace AvaCodeStats.Core.Tests;

/// <summary>The settings file, which people also edit by hand.</summary>
public sealed class SettingsTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"avacodestats-{Guid.NewGuid():N}.json");

    public void Dispose()
    {
        File.Delete(_file);
        File.Delete(_file + ".broken");
    }

    [Fact]
    public void Comments_and_trailing_commas_are_fine()
    {
        File.WriteAllText(_file, """
            {
              "pollMinutes": 17,   // more often costs nothing
              "trayKeys": { "work": "codex:default:primary_300", },
            }
            """);

        var s = AppSettings.Read(_file);

        Assert.Equal(17, s.PollMinutes);
        Assert.Equal("codex:default:primary_300", s.TrayKeys["work"]);
    }

    [Fact]
    public void A_mistake_is_reported_with_its_line()
    {
        File.WriteAllText(_file, "{\n  \"pollMinutes\": 17\n  \"brand\": \"avanade\"\n}");

        var e = Assert.ThrowsAny<JsonException>(() => AppSettings.Read(_file));

        Assert.Equal(2, e.LineNumber); // the third line: it counts from 0
    }

    [Fact]
    public void Starting_with_a_broken_file_uses_the_defaults_and_saving_keeps_a_copy()
    {
        const string broken = "{ \"pollMinutes\": 17, \"brand\": }";
        File.WriteAllText(_file, broken);

        var s = AppSettings.Load(_file);
        Assert.Equal(new AppSettings().PollMinutes, s.PollMinutes);
        Assert.Equal(broken, File.ReadAllText(_file)); // still there to correct

        s.Save(_file);
        Assert.Equal(s.PollMinutes, AppSettings.Read(_file).PollMinutes);
        Assert.Equal(broken, File.ReadAllText(_file + ".broken"));
    }

    [Fact]
    public void Saving_works_when_the_copy_cannot_be_made()
    {
        File.WriteAllText(_file, "{ \"pollMinutes\": }");
        File.WriteAllText(_file + ".broken", "in use");
        using (new FileStream(_file + ".broken", FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            new AppSettings { PollMinutes = 30 }.Save(_file);
        }

        Assert.Equal(30, AppSettings.Read(_file).PollMinutes);
    }

    [Fact]
    public void Saving_keeps_edits_of_the_file_that_were_not_reloaded_yet()
    {
        new AppSettings { WindowWidth = 1200, CopilotLogsAccount = "octocat" }.Save(_file);
        var s = AppSettings.Load(_file);
        Edit(("\"pollMinutes\": 5", "\"pollMinutes\": 17"), ("\"themeMode\": \"system\"", "\"themeMode\": \"light\""), ("\"windowWidth\": 1200,", ""));

        s.ThemeMode = "dark"; // changed in both places: the app's change came last
        s.CopilotLogsAccount = null;
        s.Save(_file);
        s.WindowHeight = 700;
        s.Save(_file); // the app still has the old values, but it didn't change them

        var now = AppSettings.Read(_file);
        Assert.Equal((17, "dark", null, null, 700), (now.PollMinutes, now.ThemeMode, now.CopilotLogsAccount, now.WindowWidth, now.WindowHeight));
    }

    [Fact]
    public void A_file_corrected_after_the_start_is_not_replaced_by_the_defaults()
    {
        File.WriteAllText(_file, "{ \"pollMinutes\": 17, \"brand\": }");
        var s = AppSettings.Load(_file);
        Edit(("\"brand\": ", "\"brand\": \"avanade\" "));

        s.WindowWidth = 1000;
        s.Save(_file);

        var now = AppSettings.Read(_file);
        Assert.Equal((17, "avanade", 1000), (now.PollMinutes, now.Brand, now.WindowWidth));
    }

    private static readonly SubscriptionKey CodexWeekly = new("codex", "default", "primary_10080");
    private static readonly SubscriptionKey CopilotWork = new("github-copilot", "octo-work", "premium_interactions");

    private static AppSettings WithSubscriptions() => new()
    {
        Subscriptions =
        [
            new() { Provider = "github-copilot", Account = "octo-work", Profile = Profiles.Work },
            new() { Provider = "github-copilot", Account = "octo", Profile = Profiles.Personal },
            new() { Provider = "codex", Account = "default", Profile = Profiles.Personal },
        ],
    };

    private static UsageSnapshot Quota(SubscriptionKey key, double entitlement = 100, bool unlimited = false) =>
        new(key.ProviderId, key.AccountId, key.MetricId, key.MetricId, 10, entitlement, unlimited,
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(6), DateTimeOffset.UtcNow);

    [Fact]
    public void Starred_shows_single_quotas_from_any_profile()
    {
        var s = WithSubscriptions();
        s.Star(CodexWeekly, true);
        s.Star(CopilotWork, true);

        Assert.True(s.Shows(Profiles.Starred, Quota(CodexWeekly)));
        Assert.True(s.Shows(Profiles.Starred, Quota(CopilotWork)));
        Assert.False(s.Shows(Profiles.Starred, Quota(CodexWeekly with { MetricId = "primary_300" }))); // the same subscription
        Assert.False(s.Shows(Profiles.Starred, Quota(CopilotWork with { AccountId = "octo" })));

        // A star changes nothing for the other profiles.
        Assert.True(s.Shows(Profiles.Work, Quota(CopilotWork)));
        Assert.False(s.Shows(Profiles.Work, Quota(CodexWeekly)));
        Assert.True(s.Shows(Profiles.Personal, Quota(CodexWeekly with { MetricId = "primary_300" })));
        Assert.True(s.Shows(Profiles.Unified, Quota(CopilotWork with { AccountId = "octo" })));
    }

    [Fact]
    public void No_profile_shows_a_quota_that_is_switched_off_or_unlimited()
    {
        var s = WithSubscriptions();
        s.Star(CodexWeekly, true);
        s.Star(CopilotWork, true);
        s.Subscriptions.Single(c => c.Provider == "codex").Enabled = false;

        foreach (var profile in Profiles.All)
        {
            Assert.False(s.Shows(profile, Quota(CodexWeekly)));
            Assert.False(s.Shows(profile, Quota(CopilotWork, unlimited: true)));
            Assert.False(s.Shows(profile, Quota(CopilotWork, entitlement: 0)));
            Assert.False(s.Shows(profile, Quota(new("claude-code", "default", "weekly_all")))); // no such subscription
        }
    }

    [Fact]
    public void Starred_has_the_cost_and_tokens_of_the_subscriptions_with_a_starred_quota()
    {
        var s = WithSubscriptions();
        Assert.Empty(s.ActiveSources(Profiles.Starred));

        s.Star(CopilotWork, true);
        Assert.Equal(s.ActiveSources(Profiles.Work).Order(), s.ActiveSources(Profiles.Starred).Order());
        Assert.False(s.InProfile(Profiles.Starred, "github-copilot", "octo")); // its login starts the same

        s.Subscriptions[0].Enabled = false;
        Assert.Empty(s.ActiveSources(Profiles.Starred));
    }

    [Fact]
    public void Stars_are_saved_once_each_and_can_be_taken_away()
    {
        var s = AppSettings.Load(_file);
        s.Star(CodexWeekly, true);
        s.Star(CodexWeekly, true);
        s.Star(CopilotWork, true);
        s.Save(_file);
        Assert.Equal([CodexWeekly.ToString(), CopilotWork.ToString()], AppSettings.Read(_file).Starred);

        s.Star(CodexWeekly, false);
        s.Save(_file);
        var now = AppSettings.Read(_file);
        Assert.False(now.IsStarred(CodexWeekly));
        Assert.True(now.IsStarred(CopilotWork));
    }

    [Fact]
    public void Stars_added_to_the_file_by_hand_survive_a_star_set_in_the_app()
    {
        var s = AppSettings.Load(_file);
        s.Star(CodexWeekly, true);
        s.Save(_file);
        Edit(($"\"{CodexWeekly}\"", $"\"{CodexWeekly}\", \"grok-bot:default:weekly\"")); // not reloaded

        s.Star(CopilotWork, true);
        s.Star(CodexWeekly, false);
        s.Save(_file);
        Assert.Equal(["grok-bot:default:weekly", CopilotWork.ToString()], AppSettings.Read(_file).Starred);

        s.PollMinutes = 9; // the app still doesn't know the star that was added, and leaves it alone
        s.Save(_file);
        Assert.Equal(["grok-bot:default:weekly", CopilotWork.ToString()], AppSettings.Read(_file).Starred);
    }

    [Fact]
    public void A_list_that_is_null_in_the_file_is_an_empty_one()
    {
        File.WriteAllText(_file, """{ "subscriptions": null, "starred": null, "trayKeys": null, "collapsedGroups": null, "collapsedTrayGroups": null, "pricing": null, "brand": "avanade" }""");
        var s = AppSettings.Read(_file);
        Assert.Equal((0, 0, 0, 0, 0, 0, "avanade"),
            (s.Subscriptions.Count, s.Starred.Count, s.TrayKeys.Count, s.CollapsedGroups.Count, s.CollapsedTrayGroups.Count, s.Pricing.Count, s.Brand));
    }

    [Fact]
    public void Without_a_file_the_defaults_apply()
    {
        var s = AppSettings.Load(_file);
        Assert.Equal("system", s.ThemeMode);

        s.Save(_file);
        s.Save(_file);
        Assert.False(File.Exists(_file + ".broken"));
    }

    private void Edit(params (string Old, string New)[] edits)
    {
        var text = File.ReadAllText(_file);
        foreach (var (old, with) in edits)
        {
            Assert.Contains(old, text);
            text = text.Replace(old, with);
        }
        File.WriteAllText(_file, text);
    }
}

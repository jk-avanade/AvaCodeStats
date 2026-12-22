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

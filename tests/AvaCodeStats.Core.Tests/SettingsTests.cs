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
    public void Starting_with_a_broken_file_uses_the_defaults_and_keeps_a_copy()
    {
        File.WriteAllText(_file, "{ \"pollMinutes\": 17, \"brand\": }");

        var s = AppSettings.Load(_file);

        Assert.Equal(new AppSettings().PollMinutes, s.PollMinutes);
        Assert.Contains("17", File.ReadAllText(_file + ".broken"));
    }

    [Fact]
    public void Without_a_file_the_defaults_apply()
    {
        Assert.Equal("system", AppSettings.Load(_file).ThemeMode);
        Assert.False(File.Exists(_file + ".broken"));
    }
}

using AvaCodeStats.Core.Providers.GitHubCopilot;
using AvaCodeStats.Core.Tokens;

namespace AvaCodeStats.Core.Tests;

public class CopilotLogTests
{
    [Fact]
    public void Copilot_usage_records_and_compactions_become_token_events()
    {
        string[] lines =
        [
            """{"type":"session.start","data":{"sessionId":"sess-1"},"id":"evt-0","timestamp":"2026-12-08T01:00:00Z"}""",
            """{"type":"session.usage_record","data":{"usage":{"accounting":{"sourceSessionId":"sess-1","sequence":1,"usageId":"use-1"},"model":"claude-opus-5.5","cost":15.0,"inputTokens":37035,"outputTokens":192,"cacheReadTokens":19811,"cacheWriteTokens":17220,"reasoningTokens":141}},"id":"evt-1","timestamp":"2026-12-08T01:02:03.456Z"}""",
            """{"type":"session.compaction_complete","data":{"success":true,"compactionTokensUsed":{"model":"gemini-4-neon","inputTokens":50000,"outputTokens":2000,"cacheReadTokens":40000,"cacheWriteTokens":0,"requestCount":1}},"id":"evt-2","timestamp":"2026-12-08T02:00:00Z"}""",
            """{"type":"session.compaction_complete","data":{"success":false,"error":"…"},"id":"evt-3","timestamp":"2026-12-08T02:01:00Z"}""",
            """{"type":"assistant.message","data":{"tags":["session.usage_record"]},"id":"evt-4","timestamp":"2026-12-08T02:02:00Z"}""",
            """{"type":"session.usage_record", "data": broken""",
        ];

        var events = CopilotLogs.ParseLines(lines, "sess-folder");

        Assert.Equal(2, events.Count);
        var call = events[0];
        Assert.Equal(CopilotLogs.Source, call.Source);
        Assert.Equal("use-1", call.EventId);
        Assert.Equal("sess-folder", call.SessionId);
        Assert.Equal("claude-opus-5.5", call.Model);
        Assert.Equal(4, call.Input); // the logged input includes cache reads and writes
        Assert.Equal(19811, call.CacheRead);
        Assert.Equal(17220, call.CacheWrite5m);
        Assert.Equal(192, call.Output);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 1, 2, 3, 456, TimeSpan.Zero), call.TimestampUtc);
        // Copilot logs this call's list price as 9,391,820,000 nano AI units (USD × 1e11).
        Assert.Equal(0.0939182, new PriceTable().Cost(call).Total, 9);

        var compaction = events[1];
        Assert.Equal("evt-2", compaction.EventId);
        Assert.Equal("gemini-4-neon", compaction.Model);
        Assert.Equal(10_000, compaction.Input);
        Assert.Equal(40_000, compaction.CacheRead);
    }

    [Fact]
    public void A_line_that_is_not_an_object_is_skipped_and_the_next_one_still_read()
    {
        string[] lines =
        [
            """["session.usage_record"]""",
            """{"type":"session.usage_record","data":{"usage":{"accounting":{"usageId":"use-2"},"model":"gpt-6.2-astra","inputTokens":10,"outputTokens":5}},"id":"evt-5","timestamp":"2026-12-08T03:00:00Z"}""",
        ];

        Assert.Equal("use-2", Assert.Single(CopilotLogs.ParseLines(lines, "s")).EventId);
    }

    [Fact]
    public void A_compaction_of_several_calls_is_split_evenly_so_each_call_is_priced_on_its_own()
    {
        string[] lines =
        [
            """{"type":"session.compaction_complete","data":{"compactionTokensUsed":{"model":"gpt-6.2-sol","inputTokens":300001,"outputTokens":3,"cacheReadTokens":200000,"cacheWriteTokens":0,"requestCount":2}},"id":"evt-6","timestamp":"2026-12-08T04:00:00Z"}""",
        ];

        var calls = CopilotLogs.ParseLines(lines, "s");

        Assert.Equal(["evt-6:1", "evt-6:2"], calls.Select(c => c.EventId));
        Assert.Equal(300_001, calls.Sum(c => c.Input + c.CacheRead));
        Assert.Equal(3, calls.Sum(c => c.Output));
        Assert.All(calls, c => Assert.Equal(10, new PriceTable().Cost(c with { Output = 1_000_000 }).Output, 9)); // 150K each: no long-context rate
    }

    private static AppSettings Settings(string? logsAccount = null, bool personalEnabled = true) => new()
    {
        CopilotLogsAccount = logsAccount,
        Subscriptions =
        [
            new() { Provider = CopilotQuotaParser.ProviderId, Account = "jk-avanade", Profile = Profiles.Work },
            new() { Provider = CopilotQuotaParser.ProviderId, Account = "jernejk", Profile = Profiles.Personal, Enabled = personalEnabled },
            new() { Provider = "claude-code", Account = "default", Profile = Profiles.Personal },
        ],
    };

    [Fact]
    public void Copilot_logs_count_under_the_setting_then_the_signed_in_account_then_the_only_subscription()
    {
        Assert.Equal("jk-avanade", CopilotLogs.Account(Settings(), signedIn: "jk-avanade"));
        Assert.Equal("jk-avanade", CopilotLogs.Account(Settings(), signedIn: "JK-Avanade"));
        Assert.Equal("jernejk", CopilotLogs.Account(Settings("jernejk"), signedIn: "jk-avanade"));
        Assert.Equal("jk-avanade", CopilotLogs.Account(Settings("someone-else"), signedIn: "jk-avanade"));
        Assert.Null(CopilotLogs.Account(Settings(), signedIn: null)); // two subscriptions, no way to tell
        Assert.Equal("jk-avanade", CopilotLogs.Account(Settings(personalEnabled: false), signedIn: null));
        Assert.Equal("jk-avanade", CopilotLogs.Account(Settings(personalEnabled: false), signedIn: "jernejk")); // switched off
    }

    [Fact]
    public void The_logs_are_read_even_before_their_account_is_known()
    {
        Assert.Equal("jernejk", CopilotLogs.Reader(Settings(), signedIn: "jernejk"));
        Assert.Equal("jk-avanade", CopilotLogs.Reader(Settings(), signedIn: null)); // the first Copilot subscription
    }

    [Fact]
    public void Copilot_logs_show_in_the_profile_of_their_subscription()
    {
        var s = Settings();
        s.CopilotSignedIn = "jk-avanade";

        Assert.Contains(CopilotLogs.Source, s.ActiveSources(Profiles.Work));
        Assert.Contains(CopilotLogs.Source, s.ActiveSources(Profiles.Unified));
        Assert.DoesNotContain(CopilotLogs.Source, s.ActiveSources(Profiles.Personal));

        s.CopilotLogsAccount = "jernejk";
        Assert.Contains(CopilotLogs.Source, s.ActiveSources(Profiles.Personal));
        Assert.DoesNotContain(CopilotLogs.Source, s.ActiveSources(Profiles.Work));
    }
}

using System.Net;
using AvaCodeStats.Core.Providers.GitHubCopilot;
using AvaCodeStats.Core.Storage;
using AvaCodeStats.Core.Tokens;

namespace AvaCodeStats.Core.Tests;

public class CopilotQuotaParserTests
{
    // Shape of GET https://api.github.com/copilot_internal/user (trimmed).
    private const string Json = """
        {
          "login": "octocat",
          "access_type_sku": "free_ms_mvp_quota",
          "copilot_plan": "individual_max",
          "quota_reset_date": "2026-12-01",
          "quota_reset_date_utc": "2026-12-01T00:00:00Z",
          "quota_snapshots": {
            "chat": { "entitlement": 0, "quota_remaining": 0.0, "remaining": 0, "unlimited": true, "overage_count": 0,
                      "timestamp_utc": "2026-11-22T23:26:57.825Z" },
            "completions": { "entitlement": 0, "quota_remaining": 0.0, "remaining": 0, "unlimited": true, "overage_count": 0,
                      "timestamp_utc": "2026-11-22T23:26:57.825Z" },
            "premium_interactions": { "entitlement": 20000, "quota_remaining": 2264.6, "remaining": 2264,
                      "unlimited": false, "overage_count": 0, "percent_remaining": 11.3,
                      "timestamp_utc": "2026-11-22T23:26:57.825Z" }
          }
        }
        """;

    private const string Pooled = """
        {
          "copilot_plan": "business",
          "token_based_billing": true,
          "quota_snapshots": {
            "premium_interactions": {
              "has_quota": true, "unlimited": true, "entitlement": 0,
              "remaining": 0, "percent_remaining": 100
            }
          }
        }
        """;

    [Fact]
    public void Confirmed_org_pool_has_account_status_but_no_quota_even_with_unlimited_included()
    {
        var reading = CopilotQuotaParser.Read(Pooled, "work-seat", DateTimeOffset.UtcNow, includeUnlimited: true);

        Assert.Equal("work-seat", reading.OrgPool?.AccountId);
        Assert.Empty(reading.Quotas);
    }

    [Theory]
    [InlineData("\"business\"", "\"individual_pro_plus\"")]
    [InlineData("\"token_based_billing\": true", "\"token_based_billing\": false")]
    [InlineData("\"has_quota\": true", "\"has_quota\": false")]
    [InlineData("\"unlimited\": true", "\"unlimited\": false")]
    [InlineData("\"entitlement\": 0", "\"irrelevant\": 0")]
    [InlineData("\"premium_interactions\"", "\"chat\"")]
    public void Unknown_individual_or_unlimited_non_metered_fields_do_not_imply_org_pool(string before, string after)
    {
        var reading = CopilotQuotaParser.Read(Pooled.Replace(before, after), "work-seat", DateTimeOffset.UtcNow);

        Assert.Null(reading.OrgPool);
        Assert.Empty(reading.Quotas);
    }

    [Fact]
    public void Real_cap_beats_pooled_marker()
    {
        var separateCap = Pooled.Replace("\"premium_interactions\": {",
            """ "chat": { "unlimited": false, "entitlement": 2400, "quota_remaining": 1292.9 }, "premium_interactions": { """);
        var reading = CopilotQuotaParser.Read(separateCap, "work-seat", DateTimeOffset.UtcNow);

        Assert.Null(reading.OrgPool);
        Assert.Equal(1107.1, Assert.Single(reading.Quotas).Used, 6);
    }

    [Fact]
    public void Real_metered_premium_user_budget_is_not_org_pool()
    {
        var budget = Pooled.Replace("\"unlimited\": true", "\"unlimited\": false")
            .Replace("\"entitlement\": 0", "\"entitlement\": 2400")
            .Replace("\"remaining\": 0", "\"remaining\": 1292.9");
        var reading = CopilotQuotaParser.Read(budget, "work-seat", DateTimeOffset.UtcNow);

        Assert.Null(reading.OrgPool);
        Assert.Equal(1107.1, Assert.Single(reading.Quotas).Used, 6);
    }

    [Fact]
    public void Parses_limited_quotas_only_by_default()
    {
        var result = CopilotQuotaParser.Parse(Json, "fallback", DateTimeOffset.UtcNow);

        var s = Assert.Single(result);
        Assert.Equal("github-copilot", s.ProviderId);
        Assert.Equal("octocat", s.AccountId);
        Assert.Equal("premium_interactions", s.MetricId);
        Assert.Equal("Premium requests", s.MetricName);
        Assert.Equal(20000, s.Entitlement);
        Assert.Equal(17735.4, s.Used, 6);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), s.PeriodEndUtc);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), s.PeriodStartUtc);
        Assert.Equal("individual_max / free_ms_mvp_quota", s.PlanName);
    }

    [Fact]
    public void Can_include_unlimited_quotas()
    {
        var result = CopilotQuotaParser.Parse(Json, "fallback", DateTimeOffset.UtcNow, includeUnlimited: true);
        Assert.Equal(3, result.Count);
    }

    [Fact]
    public async Task Collector_keeps_pool_out_of_history_alerting_and_rankings()
    {
        var path = Path.Combine(Path.GetTempPath(), $"copilot-pool-{Guid.NewGuid():N}.db");
        try
        {
            var handler = new SyntheticCopilot { Json = Json };
            using var http = new HttpClient(handler);
            var provider = new GitHubCopilotProvider("work-alias", _ => Task.FromResult("unused-fixture"), http);
            var store = new UsageStore(path);
            var history = Assert.Single(CopilotQuotaParser.Parse(Json, "work-alias", DateTimeOffset.UtcNow.AddMinutes(-1)));
            Assert.Equal("octocat", history.AccountId);
            store.Add(history); // prior build stored the GitHub login rather than the alias
            var collector = new UsageCollector(store, new TokenStore(path)) { Providers = [provider] };
            collector.LoadFromHistory();

            var cap = Assert.Single(collector.Latest.Values);
            Assert.NotNull(collector.PickTray(cap.Key.ToString()));

            handler.Json = Pooled.Replace("\"copilot_plan\"", "\"login\": \"octocat\", \"copilot_plan\"");
            await collector.CollectAsync();

            Assert.Equal("work-alias", Assert.Single(collector.CopilotOrgPools).AccountId);
            Assert.Empty(collector.Latest);
            Assert.Null(collector.PickTray(cap.Key.ToString()));
            Assert.Equal(cap.Key, Assert.Single(store.GetLatestPerKey()).Key);

            handler.Json = """{ "copilot_plan": "business" }""";
            await collector.CollectAsync();
            Assert.Empty(collector.CopilotOrgPools); // an incomplete fresh response is not another pool reading

            handler.Json = Json;
            await collector.CollectAsync();
            Assert.Empty(collector.CopilotOrgPools);
            Assert.Equal("work-alias", collector.PickTray(null)?.AccountId);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    }

    [Fact]
    public async Task Pool_alias_does_not_remove_a_separately_configured_canonical_seat()
    {
        var path = Path.Combine(Path.GetTempPath(), $"copilot-pool-overlap-{Guid.NewGuid():N}.db");
        try
        {
            var poolJson = Pooled.Replace("\"copilot_plan\"", "\"login\": \"octocat\", \"copilot_plan\"");
            using var pooledHttp = new HttpClient(new SyntheticCopilot { Json = poolJson });
            using var cappedHttp = new HttpClient(new SyntheticCopilot { Json = Json });
            var cap = new GitHubCopilotProvider("octocat", _ => Task.FromResult("unused-fixture"), cappedHttp);
            var pool = new GitHubCopilotProvider("work-alias", _ => Task.FromResult("unused-fixture"), pooledHttp);
            var collector = new UsageCollector(new UsageStore(path), new TokenStore(path)) { Providers = [cap, pool] };
            await collector.CollectAsync(); // the alias is processed after the canonical account

            Assert.Equal("work-alias", Assert.Single(collector.CopilotOrgPools).AccountId);
            Assert.Equal("octocat", Assert.Single(collector.Latest.Values).AccountId);
            Assert.Equal("octocat", collector.PickTray(null)?.AccountId);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    }

    private sealed class SyntheticCopilot : HttpMessageHandler
    {
        public required string Json { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Json) });
    }

    [Fact]
    public void Falls_back_to_first_of_next_month_without_reset_date()
    {
        const string json = """{ "quota_snapshots": { "chat": { "entitlement": 50, "quota_remaining": 40 } } }""";
        var s = Assert.Single(CopilotQuotaParser.Parse(json, "me", new DateTimeOffset(2026, 2, 14, 5, 0, 0, TimeSpan.Zero)));

        Assert.Equal("me", s.AccountId);
        Assert.Equal(10, s.Used);
        Assert.Equal(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), s.PeriodEndUtc);
    }
}

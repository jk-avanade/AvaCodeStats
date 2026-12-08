using AvaCodeStats.Core.Tokens;

namespace AvaCodeStats.Core.Tests;

public class PricingTests
{
    [Fact]
    public void Prices_match_dotted_and_dashed_versions_and_the_longest_version()
    {
        var prices = new PriceTable();

        Assert.Equal("claude-opus-5-5", prices.Find("claude-opus-5.5")!.Model);
        Assert.Equal("claude-sonnet-5-5", prices.Find("claude-sonnet-5.5")!.Model);
        Assert.Equal(8, prices.Find("gpt-6.2-astra")!.Input);
        Assert.Equal(10, prices.Find("gpt-6-astra")!.Input);
        Assert.Equal(2, prices.Find("gpt-6.2-sol")!.Input);
        Assert.Equal(1, prices.Find("gpt-6.1-terra")!.Input);
        Assert.Equal(3, prices.Find("gemini-4-neon-xhigh")!.Input);
    }

    [Fact]
    public void A_price_id_only_covers_ids_that_go_on_after_a_separator()
    {
        var prices = new PriceTable();

        Assert.Equal("claude-opus-5", prices.Find("claude-opus-5.50")!.Model); // not claude-opus-5-5
        Assert.Null(prices.Find("gpt-6-solar"));                            // not gpt-6-sol
        Assert.Equal("claude-haiku-4-5", prices.Find("claude-haiku-4-5@20251001")!.Model);
        Assert.Equal("claude-opus-5-5", prices.Find("claude-opus-5-5[1m]")!.Model);
        Assert.Equal("gpt-7", new PriceTable([new ModelPrice { Model = "gpt-7" }]).Find("gpt-7-preview")!.Model);
    }

    [Fact]
    public void Gpt_calls_over_272K_input_tokens_cost_long_context_rates()
    {
        var prices = new PriceTable();
        TokenEvent Call(long input, long cached) =>
            new("codex:default", "1", DateTimeOffset.UtcNow, "s", "gpt-6.2-sol", input, cached, 0, 0, Output: 1_000_000);

        var normal = prices.Cost(Call(100_000, 100_000)); // 200K in
        Assert.Equal(0.20, normal.Input, 9);
        Assert.Equal(0.01, normal.CacheRead, 9);
        Assert.Equal(10, normal.Output, 9);

        var longContext = prices.Cost(Call(100_000, 200_000)); // 300K in: the whole call at long-context rates
        Assert.Equal(0.40, longContext.Input, 9);
        Assert.Equal(0.04, longContext.CacheRead, 9);
        Assert.Equal(15, longContext.Output, 9);
        Assert.Equal(200_000 * (2 - 0.1) * 2 / 1e6, longContext.CacheSavings, 9);

        var claude = prices.Cost(Call(100_000, 200_000) with { Model = "claude-opus-5-5" });
        Assert.Equal(20, claude.Output, 9); // no long-context rate
    }

    [Fact]
    public void Gemini_has_no_cache_write_fee()
    {
        var e = new TokenEvent("x:y", "1", DateTimeOffset.UtcNow, "s", "gemini-4-neon", 0, 0, CacheWrite5m: 1_000_000, CacheWrite1h: 0, Output: 0);
        Assert.Equal(0, new PriceTable().Cost(e).CacheWrite);
    }
}

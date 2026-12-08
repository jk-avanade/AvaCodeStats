using System.Windows.Media;
using AvaCodeStats.Core;
using AvaCodeStats.Core.Providers.Antigravity;
using AvaCodeStats.Core.Providers.Claude;
using AvaCodeStats.Core.Providers.Codex;
using AvaCodeStats.Core.Providers.GitHubCopilot;
using AvaCodeStats.Core.Providers.GrokBot;

namespace AvaCodeStats.Theming;

/// <summary>
/// The colours the app draws itself (status, bars, rings, charts). Everything else comes from the
/// WPF Fluent theme. One palette per brand × light/dark; adding a brand means adding a factory here.
/// </summary>
internal sealed record Palette(
    bool IsDark,
    string Brand,
    Color Good,
    Color Warn,
    Color Bad,
    Color Neutral,
    Color Track,
    Color Hatch,
    Color Marker,
    Color Text,
    Color TextSecondary,
    Color Grid,
    Color Hero,
    Color Claude,
    Color Codex,
    Color Copilot,
    Color Antigravity,
    Color Grok,
    Color[] Series,
    Color[] TypeShades,
    Color? AccentFill = null,
    Color? AccentText = null,
    Color? TextOnAccent = null,
    Color[]? Aurora = null,
    Color? OverPaceTint = null,
    Color? FarOverPaceTint = null,
    Color? OtherLine = null)
{
    public bool IsAvanade => Brand == "avanade";

    /// <summary>
    /// Whether a provider has its own colour on the Cost and Tokens pages, whose line charts can put any two providers
    /// side by side. Only Claude, Codex and Copilot have colours that stay apart for every pair (Avanade's chart slots
    /// 1-3; checked with the dataviz palette validator in both modes), so other tools are grey and dashed there, as the
    /// Avanade design system asks for a fourth line.
    /// </summary>
    public static bool HasChartColour(string providerId) =>
        providerId is ClaudeCodeProvider.Id or CodexProvider.Id or CopilotQuotaParser.ProviderId;

    /// <summary>
    /// A provider's colour on the Cost and Tokens pages (see <see cref="HasChartColour"/>). The greys are the design
    /// system's (#B2B2B2 / #666666, set for white and #1C1C1C) stepped to reach 3:1 on this app's cards (#FDFDFD /
    /// #323232) while staying apart from the three colours, like the dark chart slots are stepped.
    /// </summary>
    public Color ForProviderChart(string providerId) => HasChartColour(providerId) ? ForProvider(providerId) : OtherLine ?? Neutral;

    /// <summary>
    /// Faint tints behind the Pace chart: amber at even pace deepening to red at +100%, and green under pace, fading
    /// towards −100%. They follow the status colours; the dark palettes set deeper over-pace tints, because their
    /// pastel text colours turn muddy (olive, mauve) when laid thinly over a dark card.
    /// </summary>
    public (Color Over, Color FarOver, Color Under, Color FarUnder) PaceTints =>
        (OverPaceTint ?? Faint(Warn, 30), FarOverPaceTint ?? Faint(Bad, 44), Faint(Good, 26), Faint(Good, 16));

    private static Color Faint(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

    public Color ForStatus(PaceStatus s) => s switch
    {
        PaceStatus.UnderPace or PaceStatus.OnPace => Good,
        PaceStatus.SlightlyOver => Warn,
        PaceStatus.FarOver or PaceStatus.Exhausted => Bad,
        _ => Neutral,
    };

    public Color ForProvider(string providerId) => providerId switch
    {
        ClaudeCodeProvider.Id => Claude,
        CodexProvider.Id => Codex,
        CopilotQuotaParser.ProviderId => Copilot,
        AntigravityProvider.Id => Antigravity,
        GrokBotProvider.Id => Grok,
        _ => Series[1],
    };

    public static Palette For(bool dark, string brand) => (brand, dark) switch
    {
        ("avanade", false) => AvanadeLight,
        ("avanade", true) => AvanadeDark,
        (_, false) => DefaultLight,
        _ => DefaultDark,
    };

    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
    private static Color[] Cs(params string[] hex) => hex.Select(C).ToArray();

    // Status colours follow Fluent's SystemFillColorSuccess / Caution / Critical.
    private static readonly Palette DefaultLight = new(
        false, "default",
        Good: C("#0F7B0F"), Warn: C("#9D5D00"), Bad: C("#C42B1C"), Neutral: C("#8A8A8A"),
        Track: C("#14000000"), Hatch: C("#2E000000"), Marker: C("#E4000000"),
        Text: C("#E4000000"), TextSecondary: C("#9E000000"), Grid: C("#14000000"),
        Hero: C("#E4000000"),
        Claude: C("#C15F3C"), Codex: C("#3C4048"), Copilot: C("#6E5BD9"), Antigravity: C("#1A73E8"), Grok: C("#127A6A"),
        Series: Cs("#2A6DC8", "#C15F3C", "#6E5BD9", "#14A085", "#C98A00", "#0B8BB8", "#CE0569", "#5C5C5C"),
        TypeShades: Cs("#8A8F98", "#C9CDD3", "#5B6069", "#1F2329"),
        OtherLine: C("#8D949B"));

    private static readonly Palette DefaultDark = new(
        true, "default",
        Good: C("#6CCB5F"), Warn: C("#FCE100"), Bad: C("#FF99A4"), Neutral: C("#9A9A9A"),
        Track: C("#17FFFFFF"), Hatch: C("#30FFFFFF"), Marker: C("#FFFFFFFF"),
        Text: C("#FFFFFFFF"), TextSecondary: C("#C5FFFFFF"), Grid: C("#14FFFFFF"),
        Hero: C("#FFFFFFFF"),
        Claude: C("#E08A6A"), Codex: C("#D5D8DE"), Copilot: C("#A99CF5"), Antigravity: C("#8AB4F8"), Grok: C("#5FD3BD"),
        Series: Cs("#60A5FA", "#E08A6A", "#A99CF5", "#4CC777", "#F2B33D", "#38BDF8", "#F472B6", "#9A9A9A"),
        TypeShades: Cs("#6B7079", "#3A3E45", "#A4AAB2", "#F2F3F5"),
        OverPaceTint: C("#24F2B33D"), FarOverPaceTint: C("#38E34948"), OtherLine: C("#808080"));

    // Avanade: tokens from the Avanade design system (clients/avanade/avanade-design).
    // Claude, Codex and Copilot share the Cost and Tokens line charts, so they take chart slots 1-3 (orange, blue,
    // magenta), the only ones validated for every pair; violet sat too close to Codex blue.
    // Accent fills/text meet contrast in each mode; raw #FF5800 is decoration only.
    private static readonly Palette AvanadeLight = new(
        false, "avanade",
        Good: C("#12A244"), Warn: C("#C98A00"), Bad: C("#C42B1C"), Neutral: C("#8A8A8A"),
        Track: C("#14000000"), Hatch: C("#2E000000"), Marker: C("#E41C1C1C"),
        Text: C("#FF1C1C1C"), TextSecondary: C("#FF666666"), Grid: C("#FFE5E5E5"),
        Hero: C("#C24400"),
        Claude: C("#FF5800"), Codex: C("#2A6DC8"), Copilot: C("#CE0569"), Antigravity: C("#0B8BB8"), Grok: C("#14A085"),
        Series: Cs("#FF5800", "#2A6DC8", "#CE0569", "#C98A00", "#14A085", "#6250D6", "#C80000", "#0B8BB8"),
        TypeShades: Cs("#FF9A63", "#FFE4D6", "#C24400", "#7A2B00"),
        AccentFill: C("#C24400"), AccentText: C("#A83B00"), TextOnAccent: C("#FFFFFF"),
        Aurora: Cs("#CE0569", "#FF5800"), OtherLine: C("#929292"));

    private static readonly Palette AvanadeDark = new(
        true, "avanade",
        Good: C("#4CC777"), Warn: C("#E0A526"), Bad: C("#FF99A4"), Neutral: C("#9A9A9A"),
        Track: C("#17FFFFFF"), Hatch: C("#30FFFFFF"), Marker: C("#FFFFFFFF"),
        Text: C("#FFFFFFFF"), TextSecondary: C("#C5FFFFFF"), Grid: C("#14FFFFFF"),
        Hero: C("#FF7A33"),
        Claude: C("#F05000"), Codex: C("#3D84E0"), Copilot: C("#D9348A"), Antigravity: C("#1E92BF"), Grok: C("#14A085"),
        Series: Cs("#F05000", "#3D84E0", "#D9348A", "#B88000", "#14A085", "#8F84EA", "#E34948", "#1E92BF"),
        TypeShades: Cs("#FF9A63", "#4C2A1A", "#FFC2A1", "#FF5800"),
        AccentFill: C("#FF9A63"), AccentText: C("#FFC2A1"), TextOnAccent: C("#000000"),
        Aurora: Cs("#CE0569", "#FF5800"),
        OverPaceTint: C("#26E0A526"), FarOverPaceTint: C("#38E34948"), OtherLine: C("#A6A6A6"));
}

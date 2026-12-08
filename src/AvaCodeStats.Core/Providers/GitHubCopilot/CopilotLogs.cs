using System.Text.Json;
using AvaCodeStats.Core.Tokens;
using Microsoft.Data.Sqlite;

namespace AvaCodeStats.Core.Providers.GitHubCopilot;

/// <summary>
/// Token usage of GitHub Copilot's agent runtime on this PC (the Copilot CLI, the Copilot app and tools built on them),
/// from its session logs: ~/.copilot/session-state/&lt;session&gt;/events.jsonl. Every model call is a
/// session.usage_record, and every context compaction a session.compaction_complete. The logs don't name the GitHub
/// account, so the events are kept under one local <see cref="Source"/> and shown with the Copilot subscription they
/// count under (<see cref="Account"/>).
/// </summary>
public static class CopilotLogs
{
    /// <summary>Token source of the local logs. Not an account: GitHub logins can't contain '~'.</summary>
    public const string Source = CopilotQuotaParser.ProviderId + ":~local";

    public static string DefaultHome => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot");

    /// <summary>
    /// The GitHub login of the Copilot subscription the local logs count under: the copilotLogsAccount setting when it
    /// names an enabled Copilot subscription, else the account the Copilot app on this PC is signed in with
    /// (<paramref name="signedIn"/>), else the only Copilot subscription. Null when none of these applies.
    /// </summary>
    public static string? Account(AppSettings settings, string? signedIn)
    {
        var logins = settings.Subscriptions
            .Where(s => s.Enabled && s.Provider == CopilotQuotaParser.ProviderId)
            .Select(s => s.Account).ToList();
        string? Match(string? login) => logins.FirstOrDefault(l => string.Equals(l, login, StringComparison.OrdinalIgnoreCase));
        return Match(settings.CopilotLogsAccount) ?? Match(signedIn) ?? (logins.Count == 1 ? logins[0] : null);
    }

    /// <summary>The GitHub login the Copilot app on this PC is signed in with (its default account), or null.</summary>
    public static string? SignedInLogin(string home)
    {
        var path = Path.Combine(home, "data.db");
        if (!File.Exists(path)) return null;
        try
        {
            // Read-only and unpooled, so the Copilot app's database is never held open. Only the login is read.
            using var c = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            }.ToString());
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                SELECT login FROM accounts
                WHERE is_default = 1 AND login IS NOT NULL AND (host IS NULL OR host = 'github.com')
                ORDER BY updated_at DESC LIMIT 1;
                """;
            return cmd.ExecuteScalar() as string;
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException)
        {
            return null; // no such table, locked, or a newer schema: fall back to the settings
        }
    }

    /// <summary>Copies new usage records from every session log into the store (each file is read from where the last scan stopped).</summary>
    public static void Scan(string home, TokenStore tokens)
    {
        var root = Path.Combine(home, "session-state");
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root, "events.jsonl", SearchOption.AllDirectories))
        {
            try
            {
                var session = Path.GetFileName(Path.GetDirectoryName(file)) ?? "";
                tokens.ScanAppended(file, (lines, context) =>
                {
                    tokens.Upsert(ParseLines(lines, session));
                    return context;
                });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Token events in log lines: one per model call (keyed by its usage id) and one per compaction. The logs count
    /// cached input and cache writes inside the input, so they are taken out of it.
    /// </summary>
    public static List<TokenEvent> ParseLines(IEnumerable<string> lines, string session)
    {
        var events = new List<TokenEvent>();
        foreach (var line in lines)
        {
            // Most lines are messages, tool output and attachments: skip them without parsing.
            if (!line.Contains("\"session.usage_record\"", StringComparison.Ordinal)
                && !line.Contains("\"session.compaction_complete\"", StringComparison.Ordinal)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                if (!r.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                    || !JsonHelpers.TryDate(r, "timestamp", out var ts)) continue;

                JsonElement usage;
                string? id = null;
                switch (JsonHelpers.Str(r, "type"))
                {
                    case "session.usage_record" when data.TryGetProperty("usage", out usage) && usage.ValueKind == JsonValueKind.Object:
                        if (usage.TryGetProperty("accounting", out var accounting) && accounting.ValueKind == JsonValueKind.Object)
                            id = JsonHelpers.Str(accounting, "usageId");
                        break;
                    case "session.compaction_complete" when data.TryGetProperty("compactionTokensUsed", out usage) && usage.ValueKind == JsonValueKind.Object:
                        break;
                    default:
                        continue;
                }
                id ??= JsonHelpers.Str(r, "id");
                var input = JsonHelpers.Long(usage, "inputTokens");
                var output = JsonHelpers.Long(usage, "outputTokens");
                if (id is null || input + output == 0) continue; // a failed compaction has no counts
                var read = JsonHelpers.Long(usage, "cacheReadTokens");
                var write = JsonHelpers.Long(usage, "cacheWriteTokens");
                events.Add(new TokenEvent(Source, id, ts, session, JsonHelpers.Str(usage, "model") ?? "unknown",
                    Math.Max(0, input - read - write), read, write, 0, output));
            }
            catch (JsonException) { }
        }
        return events;
    }
}

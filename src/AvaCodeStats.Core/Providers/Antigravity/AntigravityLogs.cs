using AvaCodeStats.Core.Tokens;
using Microsoft.Data.Sqlite;

namespace AvaCodeStats.Core.Providers.Antigravity;

/// <summary>
/// Token usage of Antigravity's agent on this PC, from its conversation databases: one SQLite file per conversation,
/// conversations/&lt;id&gt;.db, kept by the agy CLI (~/.gemini/antigravity-cli) and by T3 Code's Antigravity sessions
/// (~/.t3/userdata/providers/antigravity/&lt;profile&gt;/antigravity-acp). Each model call's token counts are in the
/// protobuf metadata of the step it produced and of its generation, which also names the model. The databases don't
/// name the Google account, so the events are kept under one local <see cref="Source"/> and shown with the
/// Antigravity subscription they count under (<see cref="Account"/>).
/// </summary>
public static class AntigravityLogs
{
    /// <summary>Token source of the local conversations. Not an account: those are labels such as "default".</summary>
    public const string Source = AntigravityProvider.Id + ":~local";

    /// <summary>Folders that keep Antigravity conversations in a conversations/ subfolder.</summary>
    public static IReadOnlyList<string> DefaultRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string> { Path.Combine(home, ".gemini", "antigravity-cli"), Path.Combine(home, ".gemini", "antigravity") };
        var t3 = Path.Combine(home, ".t3", "userdata", "providers", "antigravity");
        try
        {
            if (Directory.Exists(t3)) roots.AddRange(Directory.GetDirectories(t3).Select(profile => Path.Combine(profile, "antigravity-acp")));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return roots;
    }

    /// <summary>The Antigravity subscription the conversations on this PC count under: the first enabled one.</summary>
    public static string? Account(AppSettings settings) =>
        settings.Subscriptions.FirstOrDefault(s => s.Enabled && s.Provider == AntigravityProvider.Id)?.Account;

    /// <summary>Copies the model calls of every conversation database that changed since the last scan into the store.</summary>
    public static void Scan(IEnumerable<string> roots, TokenStore tokens)
    {
        foreach (var root in roots)
        {
            string[] files;
            try
            {
                var folder = Path.Combine(root, "conversations");
                if (!Directory.Exists(folder)) continue;
                files = Directory.GetFiles(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }

            foreach (var file in files.Where(f => f.EndsWith(".db", StringComparison.OrdinalIgnoreCase)))
            {
                try
                {
                    // New rows land in the write-ahead log first, so it is part of the change stamp.
                    var db = new FileInfo(file);
                    var wal = new FileInfo(file + "-wal");
                    var stamp = wal.Exists
                        ? $"{db.Length}:{db.LastWriteTimeUtc.Ticks}:{wal.Length}:{wal.LastWriteTimeUtc.Ticks}"
                        : $"{db.Length}:{db.LastWriteTimeUtc.Ticks}";
                    var changed = wal.Exists && wal.LastWriteTimeUtc > db.LastWriteTimeUtc ? wal.LastWriteTimeUtc : db.LastWriteTimeUtc;
                    tokens.ScanChanged(file, stamp, () => tokens.Upsert(Read(file, changed)));
                }
                catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>The model calls in one conversation database.</summary>
    /// <param name="changed">When the database last changed, the time given to a call that doesn't record its own.</param>
    public static List<TokenEvent> Read(string path, DateTimeOffset changed)
    {
        // Read-only and unpooled, so Antigravity's database is never held open.
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2,
        }.ToString());
        c.Open();
        using var tx = c.BeginTransaction(deferred: true); // one snapshot of both tables

        List<(long, byte[])> Rows(string sql)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            var rows = new List<(long, byte[])>();
            while (r.Read())
                if (!r.IsDBNull(1)) rows.Add((r.GetInt64(0), r.GetFieldValue<byte[]>(1)));
            return rows;
        }

        var tables = new HashSet<string>();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            using var r = cmd.ExecuteReader();
            while (r.Read()) tables.Add(r.GetString(0));
        }
        var steps = tables.Contains("steps") ? Rows("SELECT idx, metadata FROM steps ORDER BY idx;") : [];
        var generations = tables.Contains("gen_metadata") ? Rows("SELECT idx, data FROM gen_metadata ORDER BY idx;") : [];
        return Parse(Path.GetFileNameWithoutExtension(path), steps, generations, changed);
    }

    /// <summary>
    /// One event per model call in a conversation, from its steps' metadata (steps.metadata) and its generations'
    /// (gen_metadata.data). A call's counts appear in the step it produced, in its generation and again in the
    /// generation's list of attempts, so they are matched up by the call's response id. Steps record when the call
    /// finished, generations the model's name.
    /// </summary>
    /// <param name="session">The conversation id.</param>
    /// <param name="changed">The time given to a call that doesn't record its own: when the database last changed.</param>
    public static List<TokenEvent> Parse(string session, IEnumerable<(long Idx, byte[] Data)> steps,
        IEnumerable<(long Idx, byte[] Data)> generations, DateTimeOffset changed)
    {
        var entries = new List<Entry>();
        foreach (var (idx, data) in steps) TryAdd(entries, () => FromStep(idx, data));
        foreach (var (idx, data) in generations) TryAdd(entries, () => FromGeneration(idx, data));

        // A step names its model only by number; the generations say which model that is.
        var names = new Dictionary<long, string>();
        foreach (var e in entries)
            if (e.ModelId != 0 && IsModelName(e.Model)) names.TryAdd(e.ModelId, e.Model!);

        var calls = new List<Call>();
        var byId = new Dictionary<string, int>();
        foreach (var e in entries)
        {
            for (var n = 0; n < e.Usages.Count; n++)
            {
                var u = e.Usages[n];
                var input = u.Number(2);
                var cacheRead = u.Number(5);
                var cacheWrite = u.Number(4);
                var output = Math.Max(u.Number(3), u.Number(9) + u.Number(10)); // thinking and response tokens
                if (input + cacheRead + cacheWrite + output == 0) continue;

                var modelId = u.Number(1) is > 0 and var id ? id : e.ModelId;
                var model = IsModelName(e.Model) && (e.ModelId == 0 || e.ModelId == modelId) ? e.Model : names.GetValueOrDefault(modelId);
                var call = new Call(UsageId(u) ?? $"{session}:{e.Kind}{e.Idx}:{n}", model, e.Time, input, cacheRead, cacheWrite, output);
                if (byId.TryGetValue(call.Id, out var at)) calls[at] = calls[at].With(call);
                else
                {
                    byId[call.Id] = calls.Count;
                    calls.Add(call);
                }
            }
        }
        return calls.Select(x => new TokenEvent(Source, x.Id, x.Time ?? changed, session, x.Model ?? "unknown",
            x.Input, x.CacheRead, x.CacheWrite, 0, x.Output)).ToList();
    }

    /// <summary>A step's or a generation's model and time, and the token counts of its call and of each attempt.</summary>
    private sealed record Entry(char Kind, long Idx, string? Model, long ModelId, DateTimeOffset? Time, List<Proto> Usages);

    private sealed record Call(string Id, string? Model, DateTimeOffset? Time, long Input, long CacheRead, long CacheWrite, long Output)
    {
        /// <summary>The same call read from another place: fills in what this one lacks.</summary>
        public Call With(Call other) => new(Id, Model ?? other.Model, Time ?? other.Time, Math.Max(Input, other.Input),
            Math.Max(CacheRead, other.CacheRead), Math.Max(CacheWrite, other.CacheWrite), Math.Max(Output, other.Output));
    }

    private static void TryAdd(List<Entry> entries, Func<Entry> read)
    {
        try { entries.Add(read()); }
        catch (FormatException) { } // not the metadata this reader knows: skip it, keep the rest
    }

    /// <summary>
    /// Step metadata: the call's usage in field 9 and earlier attempts in 28 (usage in their field 2); the model in 24
    /// (enum value 1, name 12); finished in 8, created in 1.
    /// </summary>
    private static Entry FromStep(long idx, byte[] data)
    {
        var step = Proto.Parse(data);
        var model = step.Message(24);
        return new Entry('s', idx, model.Text(12), model.Number(1), step.Message(8).Timestamp() ?? step.Message(1).Timestamp(),
            Usages(step.Message(9), step.Messages(28)));
    }

    /// <summary>Generation metadata, in field 1: usage in 4, attempts in 17, the model's enum value in 3 and its id in 19.</summary>
    private static Entry FromGeneration(long idx, byte[] data)
    {
        var generation = Proto.Parse(data).Message(1);
        return new Entry('g', idx, generation.Text(19), generation.Number(3), generation.Message(9).Message(4).Timestamp(),
            Usages(generation.Message(4), generation.Messages(17)));
    }

    private static List<Proto> Usages(Proto usage, IEnumerable<Proto> attempts)
    {
        var list = usage.IsEmpty ? new List<Proto>() : [usage];
        list.AddRange(attempts.Select(a => a.Message(2)).Where(u => !u.IsEmpty));
        return list;
    }

    /// <summary>The call's response id (field 11), else its other ids (12, then the message id 7).</summary>
    private static string? UsageId(Proto usage) =>
        new[] { 11, 12, 7 }.Select(usage.Text).FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));

    /// <summary>A model id such as "gemini-4-neon", not an internal placeholder such as "MODEL_PLACEHOLDER_M532".</summary>
    private static bool IsModelName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsWhiteSpace)
        && !name.StartsWith("model_", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("model-", StringComparison.OrdinalIgnoreCase);
}

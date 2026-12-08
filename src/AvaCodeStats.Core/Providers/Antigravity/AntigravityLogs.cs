using System.Diagnostics;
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

    /// <summary>Most time one scan spends; the next poll goes on from the database it stopped at.</summary>
    private static readonly TimeSpan ScanBudget = TimeSpan.FromSeconds(10);

    /// <summary>More tokens than any one call can use: a count above it means the metadata isn't what this reader expects.</summary>
    private const ulong MaxTokens = 1_000_000_000_000;

    private static int _nextScan;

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
        var files = new List<string>();
        foreach (var root in roots)
        {
            try
            {
                var folder = Path.Combine(root, "conversations");
                if (Directory.Exists(folder))
                    files.AddRange(Directory.GetFiles(folder).Where(f => f.EndsWith(".db", StringComparison.OrdinalIgnoreCase)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        if (files.Count == 0) return;

        var watch = Stopwatch.StartNew();
        var start = Volatile.Read(ref _nextScan) % files.Count;
        for (var i = 0; i < files.Count; i++)
        {
            var file = files[(start + i) % files.Count];
            if (watch.Elapsed > ScanBudget)
            {
                Volatile.Write(ref _nextScan, (start + i) % files.Count); // so a slow database can't keep the later ones waiting
                return;
            }
            try
            {
                // New rows land in the write-ahead log first, so it is part of the change stamp.
                var db = new FileInfo(file);
                var wal = new FileInfo(file + "-wal");
                var stamp = wal.Exists
                    ? $"{db.Length}:{db.LastWriteTimeUtc.Ticks}:{wal.Length}:{wal.LastWriteTimeUtc.Ticks}"
                    : $"{db.Length}:{db.LastWriteTimeUtc.Ticks}";
                var changed = wal.Exists && wal.LastWriteTimeUtc > db.LastWriteTimeUtc ? wal.LastWriteTimeUtc : db.LastWriteTimeUtc;
                tokens.ScanChanged(file, stamp, () =>
                {
                    var reading = Read(file, changed);
                    tokens.Refresh(Source, reading.Events, reading.EstimatedTimes, reading.Retired);
                });
            }
            catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException) { }
        }
    }

    /// <param name="Events">One event per model call.</param>
    /// <param name="EstimatedTimes">Events whose call recorded no time of its own: they have the time of the call next to them.</param>
    /// <param name="Retired">Ids a call had before its final one was known (an earlier read may have stored it under them).</param>
    public readonly record struct Reading(List<TokenEvent> Events, IReadOnlySet<string> EstimatedTimes, IReadOnlyList<string> Retired);

    /// <summary>The model calls in one conversation database (see <see cref="Parse"/>).</summary>
    public static Reading Read(string path, DateTimeOffset changed)
    {
        var (steps, generations) = Rows(path);
        return Parse(Path.GetFileNameWithoutExtension(path), steps, generations, changed);
    }

    /// <summary>Both metadata columns, read in one snapshot; the connection closes before they are parsed.</summary>
    private static (List<(long, byte[])> Steps, List<(long, byte[])> Generations) Rows(string path)
    {
        // Read-only and unpooled, so Antigravity's database is never held open.
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2,
        }.ToString());
        c.Open();
        using var tx = c.BeginTransaction(deferred: true);

        List<(long, byte[])> Query(string sql)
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
        return (tables.Contains("steps") ? Query("SELECT idx, metadata FROM steps ORDER BY idx;") : [],
            tables.Contains("gen_metadata") ? Query("SELECT idx, data FROM gen_metadata ORDER BY idx;") : []);
    }

    /// <summary>
    /// The model calls in a conversation, from its steps' metadata (steps.metadata) and its generations' (gen_metadata.data).
    /// A call's counts appear in the step it produced, in its generation and in the generation's list of attempts:
    /// records that share a response id are one call, and a record with only a message id joins the call with that
    /// message id (among several attempts of one message, the one with the same counts). A call's time is when its step
    /// finished (else started); one with no step takes the time of the call in the same or the nearest generation, else
    /// <paramref name="changed"/>. Its model is named by a generation, directly or through the model's enum value.
    /// </summary>
    /// <param name="session">The conversation id.</param>
    /// <param name="changed">When the database last changed.</param>
    public static Reading Parse(string session, IEnumerable<(long Idx, byte[] Data)> steps,
        IEnumerable<(long Idx, byte[] Data)> generations, DateTimeOffset changed)
    {
        var entries = new List<Entry>();
        foreach (var (idx, data) in steps) TryAdd(entries, () => FromStep(idx, data));
        foreach (var (idx, data) in generations) TryAdd(entries, () => FromGeneration(idx, data));

        // A step names its model only by number; the generations say which model that is.
        var names = new Dictionary<long, string>();
        foreach (var e in entries)
            if (e.ModelId != 0 && IsModelName(e.Model)) names.TryAdd(e.ModelId, e.Model!);

        var records = new List<Record>();
        foreach (var e in entries)
            for (var n = 0; n < e.Usages.Count; n++)
                if (ToRecord(session, e, n, names) is { } record) records.Add(record);

        // Group the records into calls: first by shared response ids, then message-only records by message id.
        var parent = Enumerable.Range(0, records.Count).ToArray();
        int Find(int i)
        {
            while (parent[i] != i) i = parent[i] = parent[parent[i]];
            return i;
        }
        void Join(int a, int b)
        {
            (a, b) = (Find(a), Find(b));
            if (a != b) parent[Math.Max(a, b)] = Math.Min(a, b);
        }

        var byResponse = new Dictionary<string, int>();
        var byMessage = new Dictionary<string, List<int>>();
        for (var i = 0; i < records.Count; i++)
        {
            foreach (var id in records[i].ResponseIds)
                if (byResponse.TryGetValue(id, out var other)) Join(i, other);
                else byResponse[id] = i;
            if (records[i].ResponseIds.Length > 0 && records[i].MessageId is { } m) byMessage.GetValueOrAdd(m).Add(i);
        }
        var loose = new Dictionary<string, int>();
        for (var i = 0; i < records.Count; i++)
        {
            if (records[i].ResponseIds.Length > 0 || records[i].MessageId is not { } m) continue;
            if (byMessage.TryGetValue(m, out var attempts))
                Join(i, attempts.FirstOrDefault(k => records[k].SameCounts(records[i]), attempts.MaxBy(Find)));
            else if (loose.TryGetValue(m, out var first)) Join(i, first);
            else loose[m] = i;
        }

        var calls = records.Select((r, i) => (Group: Find(i), Record: r)).GroupBy(x => x.Group, x => x.Record)
            .OrderBy(g => g.Key).Select(g => Call.From(g.ToList())).ToList();

        // A call with no step takes the time of the nearest call in the same or an earlier generation (else a later one).
        var timed = calls.Where(c => c.Time is not null && c.Generation is not null).OrderBy(c => c.Generation).ToList();
        var estimated = new HashSet<string>();
        var events = new List<TokenEvent>();
        foreach (var c in calls)
        {
            var time = c.Time;
            if (time is null)
            {
                estimated.Add(c.Id);
                time = (c.Generation is { } g
                    ? timed.LastOrDefault(t => t.Generation <= g) ?? timed.FirstOrDefault(t => t.Generation > g)
                    : null)?.Time ?? changed;
            }
            events.Add(new TokenEvent(Source, c.Id, time.Value, session, c.Model ?? "unknown", c.Input, c.CacheRead, c.CacheWrite, 0, c.Output));
        }
        var ids = calls.Select(c => c.Id).ToHashSet();
        return new Reading(events, estimated, calls.SelectMany(c => c.OtherIds).Where(id => !ids.Contains(id)).Distinct().ToList());
    }

    /// <summary>A step's or a generation's model and time, and the token counts of its call and of each attempt.</summary>
    /// <param name="TimeRank">How exact <paramref name="Time"/> is: 3 a step's finish, 2 its start, 1 a generation's, 0 none.</param>
    private sealed record Entry(char Kind, long Idx, string? Model, long ModelId, DateTimeOffset? Time, int TimeRank, List<Proto> Usages);

    /// <summary>One record of a call: a usage message with its ids, and what its step or generation says.</summary>
    private sealed record Record(string[] ResponseIds, string? MessageId, string Fallback, Entry Entry, string? Model,
        long Input, long CacheRead, long CacheWrite, long Output)
    {
        public bool SameCounts(Record o) => Input == o.Input && CacheRead == o.CacheRead && CacheWrite == o.CacheWrite && Output == o.Output;
    }

    private sealed record Call(string Id, string[] OtherIds, string? Model, DateTimeOffset? Time, long? Generation,
        long Input, long CacheRead, long CacheWrite, long Output)
    {
        /// <summary>
        /// Merges the records of one call (in reading order): the first response id is its id (else its message id, else
        /// the first record's place), the most exact time, the first model name and the largest counts.
        /// </summary>
        public static Call From(List<Record> records)
        {
            var all = records.SelectMany(r => r.ResponseIds.Append(r.MessageId)).OfType<string>().Distinct().ToList();
            var id = records.SelectMany(r => r.ResponseIds).FirstOrDefault() ?? records.Select(r => r.MessageId).OfType<string>().FirstOrDefault()
                     ?? records[0].Fallback;
            var timed = records.Where(r => r.Entry.Time is not null).MaxBy(r => r.Entry.TimeRank);
            return new Call(id, all.Where(x => x != id).ToArray(), records.Select(r => r.Model).FirstOrDefault(m => m is not null),
                timed?.Entry.Time, records.Where(r => r.Entry.Kind == 'g').Select(r => (long?)r.Entry.Idx).Min(),
                records.Max(r => r.Input), records.Max(r => r.CacheRead), records.Max(r => r.CacheWrite), records.Max(r => r.Output));
        }
    }

    /// <summary>The record for usage <paramref name="n"/> of an entry, or null when it has no tokens or isn't usage this reader knows.</summary>
    private static Record? ToRecord(string session, Entry e, int n, Dictionary<long, string> names)
    {
        var u = e.Usages[n];
        ulong[] raw = [u.Unsigned(2), u.Unsigned(5), u.Unsigned(4), u.Unsigned(3), u.Unsigned(9), u.Unsigned(10)];
        if (raw.Any(x => x > MaxTokens) || raw.All(x => x == 0)) return null;
        var c = raw.Select(x => (long)x).ToArray();
        var modelId = u.Number(1) is > 0 and var id ? id : e.ModelId;
        var model = IsModelName(e.Model) && (e.ModelId == 0 || e.ModelId == modelId) ? e.Model : names.GetValueOrDefault(modelId);
        string[] responseIds = [.. new[] { Id(u, 11), Id(u, 12) }.OfType<string>().Distinct()];
        return new Record(responseIds, Id(u, 7), $"{session}:{e.Kind}{e.Idx}:{n}", e, model,
            c[0], c[1], c[2], Math.Max(c[3], c[4] + c[5])); // output: thinking + response tokens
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
        var finished = step.Message(8).Timestamp();
        var created = step.Message(1).Timestamp();
        return new Entry('s', idx, model.Text(12), model.Number(1), finished ?? created, finished is not null ? 3 : created is not null ? 2 : 0,
            Usages(step.Message(9), step.Messages(28)));
    }

    /// <summary>Generation metadata, in field 1: usage in 4, attempts in 17, the model's enum value in 3 and its id in 19.</summary>
    private static Entry FromGeneration(long idx, byte[] data)
    {
        var generation = Proto.Parse(data).Message(1);
        var time = generation.Message(9).Message(4).Timestamp();
        return new Entry('g', idx, generation.Text(19), generation.Number(3), time, time is not null ? 1 : 0,
            Usages(generation.Message(4), generation.Messages(17)));
    }

    private static List<Proto> Usages(Proto usage, IEnumerable<Proto> attempts)
    {
        var list = usage.IsEmpty ? new List<Proto>() : [usage];
        list.AddRange(attempts.Select(a => a.Message(2)).Where(u => !u.IsEmpty));
        return list;
    }

    /// <summary>A usage id: a response id (field 11 or 12) or the message id (7).</summary>
    private static string? Id(Proto usage, int field) => usage.Text(field) is { } id && !string.IsNullOrWhiteSpace(id) ? id : null;

    /// <summary>A model id such as "gemini-4-neon", not an internal placeholder such as "MODEL_PLACEHOLDER_M532".</summary>
    private static bool IsModelName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && !name.Any(char.IsWhiteSpace)
        && !name.StartsWith("model_", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("model-", StringComparison.OrdinalIgnoreCase);

    private static List<int> GetValueOrAdd(this Dictionary<string, List<int>> map, string key) =>
        map.TryGetValue(key, out var list) ? list : map[key] = [];
}

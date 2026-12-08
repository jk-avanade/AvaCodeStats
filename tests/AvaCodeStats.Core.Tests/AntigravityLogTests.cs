using System.Text;
using AvaCodeStats.Core.Providers.Antigravity;
using AvaCodeStats.Core.Tokens;
using Microsoft.Data.Sqlite;

namespace AvaCodeStats.Core.Tests;

public sealed class AntigravityLogTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 16, 11, 31, 547, TimeSpan.Zero);
    private static readonly DateTimeOffset Changed = new(2026, 12, 8, 20, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"avacodestats-agy-{Guid.NewGuid():N}");

    public AntigravityLogTests() => Directory.CreateDirectory(Path.Combine(_dir, "conversations"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>Protobuf wire format: a long is a varint, a string UTF-8 and a byte[] a nested message or bytes.</summary>
    private static byte[] Pb(params (int Field, object Value)[] fields)
    {
        var b = new List<byte>();
        void Varint(ulong v)
        {
            for (; v >= 0x80; v >>= 7) b.Add((byte)(v | 0x80));
            b.Add((byte)v);
        }
        foreach (var (field, value) in fields)
        {
            if (value is long n)
            {
                Varint((ulong)field << 3);
                Varint((ulong)n);
                continue;
            }
            var bytes = value as byte[] ?? Encoding.UTF8.GetBytes((string)value);
            Varint(((ulong)field << 3) | 2);
            Varint((ulong)bytes.Length);
            b.AddRange(bytes);
        }
        return b.ToArray();
    }

    private static byte[] Time(DateTimeOffset t) => Pb((1, t.ToUnixTimeSeconds()), (2, t.Ticks % TimeSpan.TicksPerSecond * 100));

    /// <summary>A call's usage as Antigravity records it, with the model's enum value and the response id three times.</summary>
    private static byte[] Usage(string? id, long input, long cached, long output, long thinking, long response, long model = 1532)
    {
        var fields = new List<(int, object)> { (1, model), (2, input), (3, output), (5, cached), (6, 24L), (9, thinking), (10, response) };
        if (id is not null) fields.AddRange([(7, id), (11, id), (12, id)]);
        return Pb([.. fields]);
    }

    private static byte[] Step(DateTimeOffset created, DateTimeOffset finished, byte[]? usage) =>
        usage is null
            ? Pb((1, Time(created)), (3, 4L))
            : Pb((1, Time(created)), (3, 2L), (8, Time(finished)), (9, usage), (11, 1532L));

    private static byte[] Generation(byte[] usage, string model, long modelId = 1532) =>
        Pb((1, Pb((3, modelId), (4, usage), (17, Pb((1, 1L), (2, usage))), (19, model),
            (20, Pb((1, "model_enum"), (2, "MODEL_PLACEHOLDER_M532"))))), (4, "531534de-1d6f-46a3-ae75-20ce4e909857"));

    private static readonly byte[] First = Usage("MywYa47wNuK_3LUPw-O9yQE", 13654, 0, 283, 234, 49);
    private static readonly byte[] Second = Usage("OywYa5aEE__s694PsKrMkQE", 15893, 13655, 79, 27, 52);

    private static (long, byte[])[] Steps =>
    [
        (0, Step(T0, T0, null)),                                      // the prompt: no model call
        (1, Step(T0.AddSeconds(0.1), T0.AddSeconds(7.25), First)),
        (2, Step(T0.AddSeconds(7.3), T0.AddSeconds(7.3), null)),     // a tool call
        (3, Step(T0.AddSeconds(7.4), T0.AddSeconds(20.7), Second)),
    ];

    private static (long, byte[])[] Generations => [(0, Generation(First, "gemini-4-neon")), (1, Generation(Second, "gemini-4-neon"))];

    [Fact]
    public void A_call_in_its_step_its_generation_and_its_attempts_is_one_event_with_the_step_time_and_the_model_name()
    {
        var events = AntigravityLogs.Parse("conv-1", Steps, Generations, Changed);

        Assert.Equal(2, events.Count);
        var call = events[0];
        Assert.Equal(AntigravityLogs.Source, call.Source);
        Assert.Equal("MywYa47wNuK_3LUPw-O9yQE", call.EventId);
        Assert.Equal("conv-1", call.SessionId);
        Assert.Equal("gemini-4-neon", call.Model); // the step only has the model's enum value
        Assert.Equal(T0.AddSeconds(7.25), call.TimestampUtc);
        Assert.Equal(13654, call.Input); // uncached: the cached part is counted apart
        Assert.Equal(0, call.CacheRead);
        Assert.Equal(283, call.Output);  // 234 thinking + 49 response
        Assert.Equal((13654 * 3 + 283 * 15) / 1e6, new PriceTable().Cost(call).Total, 9);

        Assert.Equal(15893, events[1].Input);
        Assert.Equal(13655, events[1].CacheRead);
        Assert.Equal(79, events[1].Output);
    }

    [Fact]
    public void Calls_missing_a_time_an_id_or_a_model_name_still_count()
    {
        (long, byte[])[] steps =
        [
            (5, Step(T0, T0.AddSeconds(3), Usage(null, 100, 0, 10, 0, 10))),          // no response id
            (6, Step(T0, T0.AddSeconds(4), Usage("other-model", 50, 0, 5, 0, 5, model: 999))),
            (7, Step(T0, T0.AddSeconds(5), Usage("nothing", 0, 0, 0, 0, 0))),        // no tokens: skipped
            (8, new byte[] { 0xFF }),                                                // not metadata: skipped
        ];
        (long, byte[])[] generations =
        [
            (0, Generation(Usage("generation-only", 70, 30, 7, 0, 7), "gemini-4-neon")),
            (1, Generation(Usage("other-model", 50, 0, 5, 0, 5, model: 999), "MODEL_PLACEHOLDER_M999", modelId: 999)),
        ];

        var events = AntigravityLogs.Parse("conv-2", steps, generations, Changed).ToDictionary(e => e.EventId);

        Assert.Equal(["conv-2:s5:0", "other-model", "generation-only"], events.Keys);
        Assert.Equal("gemini-4-neon", events["conv-2:s5:0"].Model); // named by the generation of the same model
        Assert.Equal("unknown", events["other-model"].Model);      // only a placeholder name
        Assert.Equal(Changed, events["generation-only"].TimestampUtc);
        Assert.Equal(30, events["generation-only"].CacheRead);
    }

    private string Database(string name, bool withTables = true)
    {
        var path = Path.Combine(_dir, "conversations", name);
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = withTables
            ? """
              CREATE TABLE steps (idx integer, step_type integer NOT NULL DEFAULT 0, metadata blob, step_payload blob, PRIMARY KEY (idx));
              CREATE TABLE gen_metadata (idx integer, data blob, size integer NOT NULL DEFAULT 0, PRIMARY KEY (idx));
              """
            : "CREATE TABLE summaries (id text);";
        cmd.ExecuteNonQuery();
        return path;
    }

    private static void Insert(string path, string table, long idx, byte[] blob)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = table == "steps"
            ? "INSERT INTO steps (idx, metadata, step_payload) VALUES ($i, $b, zeroblob(20000));"
            : "INSERT INTO gen_metadata (idx, data) VALUES ($i, $b);";
        cmd.Parameters.AddWithValue("$i", idx);
        cmd.Parameters.AddWithValue("$b", blob);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void Conversation_databases_are_read_again_only_after_they_change()
    {
        var conversation = Database("0253f01c-33cd-4b43-8f65-c34d8c3923cc.db");
        foreach (var (idx, blob) in Steps.Take(2)) Insert(conversation, "steps", idx, blob);
        Insert(conversation, "gen_metadata", 0, Generations[0].Item2);
        Database("summaries.db", withTables: false);
        File.WriteAllText(Path.Combine(_dir, "conversations", "notes.txt"), "not a database");
        var store = new TokenStore(Path.Combine(_dir, "usage.db"));
        IReadOnlyList<TokenEvent> All() => store.GetEvents(T0.AddDays(-1), T0.AddDays(1));

        AntigravityLogs.Scan([_dir, Path.Combine(_dir, "missing")], store);
        var first = Assert.Single(All());
        Assert.Equal("0253f01c-33cd-4b43-8f65-c34d8c3923cc", first.SessionId);
        Assert.Equal("gemini-4-neon", first.Model);

        var reads = 0;
        store.ScanChanged(conversation, "unchanged", () => reads++);
        store.ScanChanged(conversation, "unchanged", () => reads++);
        Assert.Equal(1, reads);
        Assert.Throws<IOException>(() => store.ScanChanged(conversation, "failed", () => throw new IOException()));
        store.ScanChanged(conversation, "failed", () => reads++); // a scan that failed is tried again
        Assert.Equal(2, reads);

        Insert(conversation, "steps", 3, Steps[3].Item2);
        AntigravityLogs.Scan([_dir], store);
        Assert.Equal(["MywYa47wNuK_3LUPw-O9yQE", "OywYa5aEE__s694PsKrMkQE"], All().Select(e => e.EventId));
    }

    private static AppSettings Settings(bool enabled = true) => new()
    {
        Subscriptions =
        [
            new() { Provider = "github-copilot", Account = "jk-avanade", Profile = Profiles.Work },
            new() { Provider = AntigravityProvider.Id, Account = "default", Profile = Profiles.Personal, Enabled = enabled },
            new() { Provider = AntigravityProvider.Id, Account = "second", Profile = Profiles.Work },
        ],
    };

    [Fact]
    public void Antigravity_conversations_show_in_the_profile_of_the_first_antigravity_subscription()
    {
        var s = Settings();
        Assert.Equal("default", AntigravityLogs.Account(s));
        Assert.Contains(AntigravityLogs.Source, s.ActiveSources(Profiles.Personal));
        Assert.Contains(AntigravityLogs.Source, s.ActiveSources(Profiles.Unified));
        Assert.DoesNotContain(AntigravityLogs.Source, s.ActiveSources(Profiles.Work));

        var off = Settings(enabled: false);
        Assert.Equal("second", AntigravityLogs.Account(off));
        Assert.Contains(AntigravityLogs.Source, off.ActiveSources(Profiles.Work));
        Assert.DoesNotContain(AntigravityLogs.Source, off.ActiveSources(Profiles.Personal));
    }
}

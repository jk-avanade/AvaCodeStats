using System.Text;

namespace AvaCodeStats.Core.Providers.Antigravity;

/// <summary>
/// Protobuf wire format read without a schema: each field by its number, as a number (varint) or as bytes (a string
/// or a nested message). Just enough for the metadata in Antigravity's conversation databases. Malformed data throws
/// <see cref="FormatException"/>.
/// </summary>
internal sealed class Proto
{
    public static Proto Empty { get; } = new([]);

    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    private readonly List<(int Field, ulong Number, ReadOnlyMemory<byte>? Bytes)> _fields;

    private Proto(List<(int Field, ulong Number, ReadOnlyMemory<byte>? Bytes)> fields) => _fields = fields;

    public bool IsEmpty => _fields.Count == 0;

    public static Proto Parse(ReadOnlyMemory<byte> data)
    {
        var fields = new List<(int, ulong, ReadOnlyMemory<byte>?)>();
        var span = data.Span;
        var at = 0;
        while (at < span.Length)
        {
            var key = Varint(span, ref at);
            if (key >> 3 is 0 or > MaxField) throw new FormatException("Invalid protobuf field number.");
            var field = (int)(key >> 3);
            switch (key & 7)
            {
                case 0:
                    fields.Add((field, Varint(span, ref at), null));
                    break;
                case 2:
                    var length = Varint(span, ref at);
                    if (length > (ulong)(span.Length - at)) throw new FormatException("Protobuf field runs past the end.");
                    fields.Add((field, 0, data.Slice(at, (int)length)));
                    at += (int)length;
                    break;
                case 1 or 5: // fixed 64 / 32 bits: not used here
                    at += (key & 7) == 1 ? 8 : 4;
                    if (at > span.Length) throw new FormatException("Protobuf field runs past the end.");
                    break;
                default:
                    throw new FormatException("Unsupported protobuf wire type.");
            }
        }
        return new Proto(fields);
    }

    /// <summary>The largest field number protobuf allows (29 bits).</summary>
    private const ulong MaxField = (1 << 29) - 1;

    private static ulong Varint(ReadOnlySpan<byte> span, ref int at)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (at >= span.Length) throw new FormatException("Truncated protobuf varint.");
            var b = span[at++];
            if (shift == 63 && b > 1) throw new FormatException("Protobuf varint is over 64 bits."); // the 10th byte holds 1 bit
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return value;
        }
        throw new FormatException("Protobuf varint is too long.");
    }

    /// <summary>The field's number as sent, or 0 when it is missing.</summary>
    public ulong Unsigned(int field)
    {
        foreach (var f in _fields)
            if (f.Field == field && f.Bytes is null) return f.Number;
        return 0;
    }

    /// <summary>The field's number, or 0 when it is missing or doesn't fit (enum values and times are never negative).</summary>
    public long Number(int field) => Unsigned(field) is var n && n <= long.MaxValue ? (long)n : 0;

    /// <summary>The field as a nested message, or <see cref="Empty"/> when it is missing.</summary>
    public Proto Message(int field) => Messages(field).FirstOrDefault() ?? Empty;

    /// <summary>Every occurrence of a repeated message field.</summary>
    public IEnumerable<Proto> Messages(int field)
    {
        foreach (var f in _fields)
            if (f.Field == field && f.Bytes is { } bytes) yield return Parse(bytes);
    }

    /// <summary>The field as UTF-8 text, or null when it is missing, empty or not text.</summary>
    public string? Text(int field)
    {
        foreach (var f in _fields)
        {
            if (f.Field != field || f.Bytes is not { Length: > 0 } bytes) continue;
            try { return Utf8.GetString(bytes.Span); }
            catch (DecoderFallbackException) { return null; }
        }
        return null;
    }

    /// <summary>A google.protobuf.Timestamp (seconds, nanos), or null when it is missing or not a plausible time.</summary>
    public DateTimeOffset? Timestamp()
    {
        var seconds = Number(1);
        var nanos = Number(2);
        if (seconds < 946_684_800 || seconds > 253_402_300_799 || nanos > 999_999_999) return null; // before 2000: not a time
        return DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(nanos / 100);
    }
}

using System.Globalization;
using System.Net;
using System.Text;

namespace DiamondApiManager.Infrastructure.Security;

/// <summary>
/// A text and its decoded readings, each remembering where its characters come from. Searching the readings finds a value in any
/// notation (\u002B, \", \/, %2b, &amp;quot;, + for a space), also when several are mixed or nested, and the original text can be masked there.
/// </summary>
internal sealed class EncodedText
{
    /// <summary>JSON inside JSON inside a URL is as deep as answers go in practice.</summary>
    private const int MaxDepth = 3;

    private readonly int[]? _starts; // null: the original text itself

    public string Text { get; }

    private EncodedText(string text, int[]? starts) => (Text, _starts) = (text, starts);

    /// <summary>Where the character at this position (or the end of the text) is in the original text.</summary>
    public int Original(int index) => _starts is null ? index : _starts[index];

    /// <summary>The text itself and every different decoded reading of it.</summary>
    public static List<EncodedText> Readings(string text)
    {
        var all = new List<EncodedText> { new(text, null) };
        var seen = new HashSet<string>(StringComparer.Ordinal) { text };
        var from = 0;
        for (var depth = 0; depth < MaxDepth; depth++)
        {
            var to = all.Count;
            for (; from < to; from++)
                foreach (var decoded in new[] { all[from].Decode('\\', JsonEscape), all[from].Decode('%', PercentEscape), all[from].Decode('&', HtmlEscape), all[from].Decode('+', (_, _) => (1, " ")) })
                    if (decoded is not null && seen.Add(decoded.Text)) all.Add(decoded);
        }
        return all;
    }

    private delegate (int Length, string Value) Escape(string text, int at);

    private EncodedText? Decode(char marker, Escape escape)
    {
        if (!Text.Contains(marker)) return null;
        var result = new StringBuilder(Text.Length);
        var starts = new List<int>(Text.Length + 1);
        for (var i = 0; i < Text.Length;)
        {
            var (length, value) = Text[i] == marker ? escape(Text, i) : default;
            if (length == 0) (length, value) = (1, Text[i].ToString());
            foreach (var c in value)
            {
                result.Append(c);
                starts.Add(Original(i));
            }
            i += length;
        }
        starts.Add(Original(Text.Length));
        return new EncodedText(result.ToString(), [.. starts]);
    }

    private static (int, string) JsonEscape(string text, int at)
    {
        if (at + 1 >= text.Length) return default;
        if (text[at + 1] == 'u')
            return at + 6 <= text.Length && ushort.TryParse(text.AsSpan(at + 2, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code)
                ? (6, ((char)code).ToString()) : default;
        return text[at + 1] switch
        {
            '"' or '\\' or '/' or '\'' => (2, text[at + 1].ToString()),
            'n' => (2, "\n"), 'r' => (2, "\r"), 't' => (2, "\t"), 'b' => (2, "\b"), 'f' => (2, "\f"),
            _ => default
        };
    }

    /// <summary>One character: up to four %XX bytes in UTF-8.</summary>
    private static (int, string) PercentEscape(string text, int at)
    {
        Span<byte> bytes = stackalloc byte[4];
        var count = 0;
        while (count < 4 && at + 3 * count + 3 <= text.Length && text[at + 3 * count] == '%'
               && byte.TryParse(text.AsSpan(at + 3 * count + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b)) bytes[count++] = b;
        return Rune.DecodeFromUtf8(bytes[..count], out var rune, out var used) == System.Buffers.OperationStatus.Done ? (3 * used, rune.ToString()) : default;
    }

    private static (int, string) HtmlEscape(string text, int at)
    {
        var end = text.IndexOf(';', at, Math.Min(10, text.Length - at));
        if (end < 0) return default;
        var entity = text[at..(end + 1)];
        var value = WebUtility.HtmlDecode(entity);
        return value == entity ? default : (entity.Length, value);
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DiamondApiManager.Infrastructure.Security;

/// <summary>
/// Removes credentials from anything that is logged or shown in history:
/// sensitive headers, query parameters and JSON properties are masked, and every
/// currently stored secret value is replaced wherever it appears.
/// </summary>
public static partial class Sanitizer
{
    public const string Mask = "***";
    public const int MaxBodyLength = 16_000;

    private static readonly string[] SensitiveFragments =
    [
        "password", "passwd", "pwd", "secret", "token", "apikey", "api_key", "api-key", "authorization",
        "auth", "credential", "signature", "cookie", "session", "private", "x-api-key", "client_secret", "bearer"
    ];

    public static bool IsSensitiveName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.Trim().ToLowerInvariant();
        return SensitiveFragments.Any(f => n.Contains(f, StringComparison.Ordinal));
    }

    public static string SanitizeUrl(string? url, IEnumerable<string> knownSecrets, IEnumerable<string>? extraSensitiveNames = null)
    {
        if (string.IsNullOrEmpty(url)) return url ?? string.Empty;
        var extra = new HashSet<string>(extraSensitiveNames ?? [], StringComparer.OrdinalIgnoreCase);
        var result = QueryPair().Replace(url, m =>
        {
            var name = Uri.UnescapeDataString(m.Groups["name"].Value);
            return IsSensitiveName(name) || extra.Contains(name) ? $"{m.Groups["sep"].Value}{m.Groups["name"].Value}={Mask}" : m.Value;
        });
        result = UserInfo().Replace(result, "${scheme}://" + Mask + "@");
        return ReplaceKnown(result, knownSecrets);
    }

    public static string SanitizeHeaders(IEnumerable<KeyValuePair<string, string>> headers, IEnumerable<string> knownSecrets, IEnumerable<string>? extraSensitiveNames = null)
    {
        var extra = new HashSet<string>(extraSensitiveNames ?? [], StringComparer.OrdinalIgnoreCase);
        var lines = headers.Select(h =>
            $"{h.Key}: {(IsSensitiveName(h.Key) || extra.Contains(h.Key) ? Mask : h.Value)}");
        return ReplaceKnown(string.Join(Environment.NewLine, lines), knownSecrets);
    }

    public static string SanitizeBody(string? body, IEnumerable<string> knownSecrets)
    {
        if (string.IsNullOrEmpty(body)) return body ?? string.Empty;
        string text;
        try
        {
            var node = JsonNode.Parse(body);
            MaskJson(node);
            text = node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "null";
        }
        catch (JsonException)
        {
            // Not JSON (e.g. form-encoded token request or an HTML error page).
            text = FormPair().Replace(body, m => IsSensitiveName(Uri.UnescapeDataString(m.Groups["name"].Value))
                ? $"{m.Groups["sep"].Value}{m.Groups["name"].Value}={Mask}" : m.Value);
        }
        text = ReplaceKnown(text, knownSecrets);
        return text.Length > MaxBodyLength ? text[..MaxBodyLength] + $"{Environment.NewLine}… (truncated, {text.Length:N0} characters in total)" : text;
    }

    /// <summary>Masks free text (error messages, exception text).</summary>
    public static string SanitizeText(string? text, IEnumerable<string> knownSecrets)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        var t = BearerLike().Replace(text, "$1 " + Mask);
        return ReplaceKnown(t, knownSecrets);
    }

    private static void MaskJson(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                {
                    if (IsSensitiveName(key) && obj[key] is JsonValue) obj[key] = Mask;
                    else MaskJson(obj[key]);
                }
                break;
            case JsonArray arr:
                foreach (var item in arr) MaskJson(item);
                break;
        }
    }

    /// <summary>Masks only the given values and leaves all other text as it is.</summary>
    public static string MaskValues(string text, IEnumerable<string> values) => ReplaceKnown(text, values);

    private static string ReplaceKnown(string text, IEnumerable<string> knownSecrets)
    {
        foreach (var s in knownSecrets.Where(s => !string.IsNullOrEmpty(s) && s.Length >= 4).OrderByDescending(s => s.Length))
        {
            text = ReplaceWhole(text, s);
            var escaped = Uri.EscapeDataString(s);
            if (escaped != s) text = ReplaceWhole(text, escaped);
            var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(s));
            text = ReplaceWhole(text, b64);
        }
        return text;
    }

    private const int LongEnoughToBeUnique = 12;

    /// <summary>
    /// Replaces a long value everywhere. A short one only where it stands on its own, so the key "test" does not change "latest"
    /// and "S100" does not change "S1001".
    /// </summary>
    private static string ReplaceWhole(string text, string value)
    {
        var at = text.IndexOf(value, StringComparison.Ordinal);
        if (at < 0) return text;
        var result = new System.Text.StringBuilder(text.Length);
        var copied = 0;
        while (at >= 0)
        {
            var end = at + value.Length;
            var whole = value.Length >= LongEnoughToBeUnique || (at == 0 || !char.IsLetterOrDigit(text[at - 1]) || EndsWithEscape(text.AsSpan(0, at)))
                        && (end == text.Length || !char.IsLetterOrDigit(text[end]));
            if (whole)
            {
                result.Append(text, copied, at - copied).Append(Mask);
                copied = end;
            }
            at = text.IndexOf(value, whole ? end : at + 1, StringComparison.Ordinal);
        }
        return result.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>The letter or digit before the value belongs to an escaped character (%3D, \n, \u0022), not to a word.</summary>
    private static bool EndsWithEscape(ReadOnlySpan<char> before) =>
        before is [.., '%', var a, var b] && char.IsAsciiHexDigit(a) && char.IsAsciiHexDigit(b)
        || before is [.., '\\', 'n' or 'r' or 't' or 'b' or 'f']
        || before is [.., '\\', 'u', var c, var d, var e, var f] && char.IsAsciiHexDigit(c) && char.IsAsciiHexDigit(d) && char.IsAsciiHexDigit(e) && char.IsAsciiHexDigit(f);

    [GeneratedRegex(@"(?<sep>[?&])(?<name>[^=&#]+)=(?<value>[^&#]*)")]
    private static partial Regex QueryPair();

    [GeneratedRegex(@"(?<sep>^|&)(?<name>[^=&\s]+)=(?<value>[^&\s]*)")]
    private static partial Regex FormPair();

    [GeneratedRegex(@"(?<scheme>https?)://[^/@\s]+@")]
    private static partial Regex UserInfo();

    [GeneratedRegex(@"\b(Bearer|Basic)\s+[A-Za-z0-9\-\._~\+/]+=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerLike();
}

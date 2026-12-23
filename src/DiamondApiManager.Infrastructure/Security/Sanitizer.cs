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
            var node = JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
            MaskJson(node);
            text = node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "null";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // Not JSON (e.g. a form-encoded token request or an HTML error page), or JSON with a name that is there twice, a broken
            // escape or a missing end. It is kept as text, masked by the names that can be recognised.
            text = JsonPair().Replace(body, m => IsSensitiveName(Unescape(m.Groups["name"].Value)) ? $"\"{m.Groups["name"].Value}\"{m.Groups["sep"].Value}\"{Mask}\"" : m.Value);
            text = FormPair().Replace(text, m => IsSensitiveName(Uri.UnescapeDataString(m.Groups["name"].Value))
                ? $"{m.Groups["sep"].Value}{m.Groups["name"].Value}={Mask}" : m.Value);
        }
        if (text.Length <= MaxBodyLength) return ReplaceKnown(text, knownSecrets);
        // Masked before it is cut, so no part of a key is left; but not the whole of a large inventory, of which only the start is kept.
        var start = ReplaceKnown(text[..Math.Min(text.Length, 4 * MaxBodyLength)], knownSecrets);
        return start[..Math.Min(start.Length, MaxBodyLength)] + $"{Environment.NewLine}… (truncated, {text.Length:N0} characters in total)";
    }

    /// <summary>Masks free text (error messages, exception text).</summary>
    public static string SanitizeText(string? text, IEnumerable<string> knownSecrets)
    {
        if (string.IsNullOrEmpty(text)) return text ?? string.Empty;
        var t = BearerLike().Replace(text, "$1 " + Mask);
        return ReplaceKnown(t, knownSecrets);
    }

    /// <param name="node">Changed in place.</param>
    /// <param name="sensitive">The node is a list under a sensitive name, e.g. "tokens": ["a", "b"].</param>
    private static void MaskJson(JsonNode? node, bool sensitive = false)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(kv => kv.Key).ToList())
                {
                    if (IsSensitiveName(key) && obj[key] is JsonValue) obj[key] = Mask;
                    else MaskJson(obj[key], IsSensitiveName(key));
                }
                break;
            case JsonArray arr:
                for (var i = 0; i < arr.Count; i++)
                {
                    if (sensitive && arr[i] is JsonValue) arr[i] = Mask;
                    else MaskJson(arr[i], sensitive);
                }
                break;
        }
    }

    private static string Unescape(string name) => EncodedText.Readings(name)[^1].Text;

    /// <summary>Masks only the given values and leaves all other text as it is.</summary>
    public static string MaskValues(string text, IEnumerable<string> values) => ReplaceKnown(text, values);

    /// <summary>Masks every known value, in whatever notation it is written.</summary>
    private static string ReplaceKnown(string text, IEnumerable<string> knownSecrets)
    {
        var values = knownSecrets.Where(s => !string.IsNullOrEmpty(s) && s.Length >= 4)
            .SelectMany(s => new[] { s, Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(s)) })
            .Distinct(StringComparer.Ordinal).ToList();
        if (values.Count == 0 || text.Length == 0) return text;

        var found = new List<(int Start, int End)>();
        foreach (var reading in EncodedText.Readings(text))
            foreach (var value in values) Find(reading, value, found);
        if (found.Count == 0) return text;

        var result = new System.Text.StringBuilder(text.Length);
        var copied = 0;
        foreach (var (start, end) in found.OrderBy(f => f.Start).ThenByDescending(f => f.End))
        {
            if (start >= copied) result.Append(text, copied, start - copied).Append(Mask); // otherwise part of the one before
            copied = Math.Max(copied, end);
        }
        return result.Append(text, copied, text.Length - copied).ToString();
    }

    private const int LongEnoughToBeUnique = 12;

    /// <summary>
    /// Finds a long value everywhere. A short one only where it stands on its own, so the key "test" does not change "latest"
    /// and "S100" does not change "S1001".
    /// </summary>
    private static void Find(EncodedText reading, string value, List<(int Start, int End)> found)
    {
        var text = reading.Text;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0;)
        {
            var end = at + value.Length;
            var whole = value.Length >= LongEnoughToBeUnique
                        || (at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (end == text.Length || !char.IsLetterOrDigit(text[end]));
            if (whole) found.Add((reading.Original(at), reading.Original(end)));
            at = text.IndexOf(value, whole ? end : at + 1, StringComparison.Ordinal);
        }
    }

    [GeneratedRegex(@"(?<sep>[?&])(?<name>[^=&#]+)=(?<value>[^&#]*)")]
    private static partial Regex QueryPair();

    [GeneratedRegex(@"(?<sep>^|&)(?<name>[^=&\s]+)=(?<value>[^&\s]*)")]
    private static partial Regex FormPair();

    /// <summary>"name": value in JSON that cannot be read; the value may be cut off, or a list.</summary>
    [GeneratedRegex(@"""(?<name>(?:[^""\\]|\\.)*)""(?<sep>\s*:\s*)(?:""(?:[^""\\]|\\.)*(?:""|\\?$)|\[[^\]]*\]?|[^\s,{}\[\]""]+)")]
    private static partial Regex JsonPair();

    [GeneratedRegex(@"(?<scheme>https?)://[^/@\s]+@")]
    private static partial Regex UserInfo();

    [GeneratedRegex(@"\b(Bearer|Basic)\s+[A-Za-z0-9\-\._~\+/]+=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerLike();
}

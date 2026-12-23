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
        var secrets = knownSecrets.ToList();
        // Of a large answer (an inventory of some MB) only the start is stored, so only that is read. The piece reaches so far past
        // the part that is kept that a key at its edge is found as a whole, in any notation.
        var kept = 4 * MaxBodyLength;
        var margin = MaxNotationLength * secrets.Select(s => s.Length).DefaultIfEmpty().Max();
        var isPiece = body.Length > 4L * (kept + margin);
        var text = MaskNames(isPiece ? body[..(4 * (kept + margin))] : body, isPiece);
        var end = isPiece ? Math.Clamp(text.Length - margin, 0, kept) : text.Length > kept + margin ? kept : text.Length;
        var masked = ReplaceKnown(text[..Math.Min(text.Length, kept + margin)], secrets, end);
        return !isPiece && end == text.Length && masked.Length <= MaxBodyLength ? masked
            : masked[..Math.Min(masked.Length, MaxBodyLength)] + $"{Environment.NewLine}… (truncated, {(isPiece ? body : text).Length:N0} characters in total)";
    }

    /// <summary>One character in the longest notation, e.g. \u002B quoted twice.</summary>
    private const int MaxNotationLength = 16;

    private static string MaskNames(string body, bool isPiece)
    {
        if (!isPiece)
        {
            try
            {
                var node = JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
                MaskJson(node);
                return node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "null";
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { /* not JSON, or damaged: see below */ }
        }
        // A form-encoded token request, an HTML error page, or JSON with a name that is there twice, a broken escape or a missing end.
        // It is kept as text, masked by the names that can be recognised.
        var text = JsonPair().Replace(body, m => IsSensitiveName(Unescape(m.Groups["name"].Value)) ? $"\"{m.Groups["name"].Value}\"{m.Groups["sep"].Value}\"{Mask}\"" : m.Value);
        return FormPair().Replace(text, m => IsSensitiveName(Uri.UnescapeDataString(m.Groups["name"].Value))
            ? $"{m.Groups["sep"].Value}{m.Groups["name"].Value}={Mask}" : m.Value);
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

    /// <summary>Masks every known value, in whatever notation it is written. With an end, only the text up to there is returned.</summary>
    private static string ReplaceKnown(string text, IEnumerable<string> knownSecrets, int? end = null)
    {
        var limit = end ?? text.Length;
        var values = knownSecrets.Where(s => !string.IsNullOrEmpty(s)).SelectMany(Forms).Where(s => s.Length >= 4).Distinct(StringComparer.Ordinal).ToList();
        var found = new List<(int Start, int End)>();
        if (values.Count > 0 && text.Length > 0)
            foreach (var reading in EncodedText.Readings(text))
                foreach (var value in values) Find(reading, value, found);

        var result = new System.Text.StringBuilder(limit);
        var copied = 0;
        foreach (var (start, stop) in found.Where(f => f.Start < limit).OrderBy(f => f.Start).ThenByDescending(f => f.End))
        {
            if (start >= copied) result.Append(text, copied, start - copied).Append(Mask); // otherwise part of the one before
            copied = Math.Max(copied, stop);
        }
        return copied == 0 && limit == text.Length ? text : result.Append(text, copied, Math.Max(0, limit - copied)).ToString();
    }

    /// <summary>The value itself and as base64, with and without the = at the end and in the form used in addresses (- and _).</summary>
    private static IEnumerable<string> Forms(string secret)
    {
        yield return secret;
        if (secret.Length < 4) yield break;
        var encoded = new List<string> { Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(secret)) };
        if (secret.Length >= LongEnoughToBeUnique && Convert.TryFromBase64String(secret, new byte[secret.Length], out _)) encoded.Add(secret); // e.g. "user:password" as sent
        foreach (var e in encoded)
        {
            var bare = e.TrimEnd('=');
            foreach (var form in new[] { e, bare, e.Replace('+', '-').Replace('/', '_'), bare.Replace('+', '-').Replace('/', '_') }) yield return form;
        }
    }

    private const int LongEnoughToBeUnique = 12;

    /// <summary>
    /// Finds a long value everywhere. A short one only where it stands on its own, so the key "test" does not change "latest"
    /// and "S100" does not change "S1001". A key of a few digits is not looked for in prices and JSON numbers.
    /// </summary>
    private static void Find(EncodedText reading, string value, List<(int Start, int End)> found)
    {
        var text = reading.Text;
        var isShortNumber = value.Length <= 5 && value.All(char.IsAsciiDigit);
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0;)
        {
            var end = at + value.Length;
            var whole = value.Length >= LongEnoughToBeUnique
                        || (at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (end == text.Length || !char.IsLetterOrDigit(text[end]))
                        && !(isShortNumber && IsOrdinaryNumber(text, at, end));
            if (whole) found.Add((reading.Original(at), reading.Original(end)));
            at = text.IndexOf(value, whole ? end : at + 1, StringComparison.Ordinal);
        }
    }

    /// <summary>A JSON number, a price or a part of a longer number, unless the name before it is that of a key.</summary>
    private static bool IsOrdinaryNumber(string text, int at, int end)
    {
        var before = text[Math.Max(0, at - 60)..at];
        var after = text[end..Math.Min(text.Length, end + 10)];
        if (NumberBefore().Match(before) is { Success: true } m)
            return !(IsSensitiveName(m.Groups["name"].Value) || m.Groups["name"].Value.EndsWith("key", StringComparison.OrdinalIgnoreCase));
        return NumberAfter().IsMatch(after);
    }

    /// <summary>"name": 1234 — [1234 — [5, 1234 — price 1234 — $1234 — 1,1234 or 0.1234</summary>
    [GeneratedRegex(@"(?:""(?<name>[^""\\]*)\\*""\s*:\s*|\[\s*|\d\s*,\s*|\d\.|(?:price|amount|total|value|usd|eur|gbp|inr|rs\.?|[$€£₹])\\*[""']?\s*[:=]?\s*\\*[""']?)$", RegexOptions.IgnoreCase)]
    private static partial Regex NumberBefore();

    [GeneratedRegex(@"^(?:[.,]\d|\s*(?:usd|eur|gbp|inr|[$€£₹]))", RegexOptions.IgnoreCase)]
    private static partial Regex NumberAfter();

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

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
            text = text.Replace(s, Mask, StringComparison.Ordinal);
            var escaped = Uri.EscapeDataString(s);
            if (escaped != s) text = text.Replace(escaped, Mask, StringComparison.Ordinal);
            var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(s));
            text = text.Replace(b64, Mask, StringComparison.Ordinal);
        }
        return text;
    }

    [GeneratedRegex(@"(?<sep>[?&])(?<name>[^=&#]+)=(?<value>[^&#]*)")]
    private static partial Regex QueryPair();

    [GeneratedRegex(@"(?<sep>^|&)(?<name>[^=&\s]+)=(?<value>[^&\s]*)")]
    private static partial Regex FormPair();

    [GeneratedRegex(@"(?<scheme>https?)://[^/@\s]+@")]
    private static partial Regex UserInfo();

    [GeneratedRegex(@"\b(Bearer|Basic)\s+[A-Za-z0-9\-\._~\+/]+=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerLike();
}

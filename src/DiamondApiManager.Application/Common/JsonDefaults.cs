using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DiamondApiManager.Application.Common;

public static class JsonDefaults
{
    /// <summary>Options for local configuration files: readable, enums as text, tolerant on read.</summary>
    public static readonly JsonSerializerOptions Options = Create(indented: true);

    /// <summary>Compact options for JSON-lines history.</summary>
    public static readonly JsonSerializerOptions Compact = Create(indented: false);

    private static JsonSerializerOptions Create(bool indented)
    {
        var o = new JsonSerializerOptions
        {
            WriteIndented = indented,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            NumberHandling = JsonNumberHandling.AllowReadingFromString
        };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    public static string Pretty(JsonNode? node) =>
        node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "null";

    /// <summary>Pretty-prints JSON text when it parses; otherwise returns it unchanged.</summary>
    public static string TryPretty(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text ?? string.Empty;
        try { return Pretty(JsonNode.Parse(text)); }
        catch (JsonException) { return text; }
    }

    public static T DeepClone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Options), Options)!;
}

public static class UrlBuilder
{
    /// <summary>Appends query parameters to a URL, preserving any query already present.</summary>
    public static string Build(string baseUrl, IEnumerable<KeyValuePair<string, string>> parameters)
    {
        var list = parameters.Where(p => !string.IsNullOrWhiteSpace(p.Key)).ToList();
        if (list.Count == 0) return baseUrl;
        var fragmentIndex = baseUrl.IndexOf('#');
        var fragment = fragmentIndex >= 0 ? baseUrl[fragmentIndex..] : string.Empty;
        var url = fragmentIndex >= 0 ? baseUrl[..fragmentIndex] : baseUrl;
        var sep = url.Contains('?') ? (url.EndsWith('?') || url.EndsWith('&') ? "" : "&") : "?";
        var query = string.Join("&", list.Select(p => Uri.EscapeDataString(p.Key.Trim()) + "=" + Uri.EscapeDataString(p.Value ?? "")));
        return url + sep + query + fragment;
    }

    /// <summary>Replaces (or adds) one query parameter.</summary>
    public static string SetParameter(string url, string name, string value)
    {
        var q = url.IndexOf('?');
        if (q < 0) return Build(url, [new(name, value)]);
        var path = url[..q];
        var parts = url[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !string.Equals(Uri.UnescapeDataString(p.Split('=')[0]), name, StringComparison.OrdinalIgnoreCase))
            .ToList();
        parts.Add(Uri.EscapeDataString(name) + "=" + Uri.EscapeDataString(value));
        return path + "?" + string.Join("&", parts);
    }

    public static string Resolve(string baseUrl, string maybeRelative)
    {
        if (Uri.TryCreate(maybeRelative, UriKind.Absolute, out var abs) && (abs.Scheme == "http" || abs.Scheme == "https"))
            return abs.AbsoluteUri;
        return new Uri(new Uri(baseUrl), maybeRelative).AbsoluteUri;
    }

    /// <summary>
    /// Resolves a "next page" link. Returns false when it leads to another server, because the request carries credentials.
    /// An http link to the same host as an https endpoint (common behind proxies) is upgraded to https.
    /// </summary>
    public static bool TryResolveSameServer(string baseUrl, string link, out string url)
    {
        url = Resolve(baseUrl, link);
        var from = new Uri(baseUrl);
        var to = new Uri(url);
        if (from.Scheme == "https" && to.Scheme == "http" && to.IsDefaultPort && from.IsDefaultPort)
        {
            url = "https" + url[4..];
            to = new Uri(url);
        }
        return IsSameServer(from, to);
    }

    /// <summary>Same host and port; moving from http to https on the default ports also counts.</summary>
    public static bool IsSameServer(Uri from, Uri to) =>
        string.Equals(from.Host, to.Host, StringComparison.OrdinalIgnoreCase) &&
        ((from.Scheme == to.Scheme && from.Port == to.Port)
         || (from.Scheme == "http" && to.Scheme == "https" && from.IsDefaultPort && to.IsDefaultPort));
}

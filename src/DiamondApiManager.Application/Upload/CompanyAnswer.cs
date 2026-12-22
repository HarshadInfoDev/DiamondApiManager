using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using DiamondApiManager.Application.Mapping;

namespace DiamondApiManager.Application.Upload;

/// <summary>
/// Reads yes, no or "not clear" out of a company's answer. The rule behind all of it: "Uploaded" needs no sign of a failure,
/// "Rejected" (which allows sending again) needs a clear refusal, and everything between is "Not confirmed".
/// </summary>
internal static class CompanyAnswer
{
    private static readonly HashSet<string> NoErrorTexts = new(StringComparer.OrdinalIgnoreCase)
        { "", "false", "null", "none", "nil", "n/a", "-", "ok", "success", "successful", "succeeded", "no error", "no errors", "without error", "without errors" };
    private static readonly HashSet<string> RefusalWords =
        ["reject", "rejected", "error", "errors", "fail", "failed", "failure", "invalid", "duplicate", "duplicated", "declined", "denied", "refused", "blocked", "forbidden", "unauthorized", "bad"];
    /// <summary>Beside a refusal word these turn it around ("0 failed") or leave the result open ("partially failed").</summary>
    private static readonly HashSet<string> OpenWords =
        ["no", "not", "non", "none", "without", "0", "zero", "partial", "partially", "pending", "queued", "queue", "waiting", "processing", "progress", "retry", "retrying", "timeout", "unknown", "warning", "warnings"];
    private static readonly HashSet<string> SuccessWords =
        ["ok", "success", "successful", "successfully", "succeeded", "accepted", "created", "stored", "saved", "added", "updated", "uploaded", "imported", "inserted", "received", "done", "complete", "completed"];
    /// <summary>Fields that many companies also fill after a success, e.g. "message": "Created".</summary>
    private static readonly HashSet<string> GeneralNames = new(StringComparer.OrdinalIgnoreCase) { "message", "msg", "description", "detail", "details" };
    private static readonly HashSet<string> CodeNames = new(StringComparer.OrdinalIgnoreCase) { "code", "errorCode", "error_code", "status", "statusCode", "status_code" };

    /// <summary>A page for people (sign-in, maintenance) instead of an API answer.</summary>
    public static bool IsWebPage(string? body)
    {
        var text = (body ?? string.Empty).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        return text.StartsWith('<') && text.Contains("<html", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// For an answer with a success code but no configured success flag: the part that says it was no success, or null.
    /// A list is checked item by item.
    /// </summary>
    public static JsonNode? FindFailure(JsonNode? root, string? errorPath)
    {
        if (ErrorAt(root, errorPath) is { } configured) return configured;
        foreach (var item in root is JsonArray list ? list.AsEnumerable() : [root])
        {
            if (item is not JsonObject o) continue;
            if (ErrorAt(o, "error") is { } error) return error;
            if (ErrorAt(o, "errors") is { } errors) return errors;
            var failed = new[] { "success", "isSuccess", "succeeded", "ok" }.Any(name => Text(o, name)?.ToLowerInvariant() is "false" or "0")
                         || new[] { "status", "state", "result" }.Any(name => Text(o, name) is { } t && (t.Equals("false", StringComparison.OrdinalIgnoreCase) || IsRefusal(t)));
            if (failed) return GeneralNames.Select(name => JsonPath.Get(o, name)).FirstOrDefault(n => !string.IsNullOrWhiteSpace(ValueConverter.ToText(n))) ?? o;
        }
        return null;

        static string? Text(JsonObject o, string name) => JsonPath.Get(o, name) is JsonValue v ? ValueConverter.ToText(v)?.Trim() : null;
    }

    /// <summary>The value at a configured error path when it reports an error. May throw FormatException for an invalid path.</summary>
    private static JsonNode? ErrorAt(JsonNode? node, string? path)
    {
        if (node is null || string.IsNullOrWhiteSpace(path)) return null;
        var segments = JsonPath.Parse(path);
        if (segments.Count == 0) return null;
        var value = JsonPath.Get(node, segments);
        if (!IsError(value)) return null;
        if (segments[^1] is not JsonPath.PropertySegment last || !GeneralNames.Contains(last.Name)) return value;

        // "error.message": the error object around the text decides, e.g. through its code 0.
        var parents = segments.Take(segments.Count - 1).ToList();
        if (parents.OfType<JsonPath.PropertySegment>().Any(s => s.Name.Contains("err", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("fail", StringComparison.OrdinalIgnoreCase)))
            return IsError(JsonPath.Get(node, parents)) ? value : null;
        // A plain "message" is an error only when it says so itself.
        return IsRefusal(ValueConverter.ToText(value)) ? value : null;
    }

    /// <summary>False for "no error" values: null, false, "", [], {}, code 0 or 200, "success", "no error"…</summary>
    private static bool IsError(JsonNode? value)
    {
        switch (value)
        {
            case null: return false;
            case JsonArray a: return a.Any(IsError);
            case JsonObject o:
                var codes = o.Where(x => CodeNames.Contains(x.Key) && x.Value is JsonValue && !string.IsNullOrWhiteSpace(ValueConverter.ToText(x.Value))).ToList();
                if (codes.Count > 0) return codes.Any(x => IsError(x.Value));
                var texts = o.Where(x => GeneralNames.Contains(x.Key) && !string.IsNullOrWhiteSpace(ValueConverter.ToText(x.Value))).ToList();
                return texts.Count > 0 ? texts.Any(x => IsError(x.Value)) : o.Any(x => IsError(x.Value));
            default: return !IsNoError(ValueConverter.ToText(value));
        }
    }

    private static bool IsNoError(string? text)
    {
        var t = (text ?? string.Empty).Trim().TrimEnd('.', '!');
        return NoErrorTexts.Contains(t) || decimal.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) && code is 0 or 200;
    }

    /// <summary>The text of a result for one diamond is an error: anything but a "no error" value or a plain success message.</summary>
    public static bool IsRecordError(JsonNode? value)
    {
        if (!IsError(value)) return false;
        var words = Words(ValueConverter.ToText(value));
        return !words.Overlaps(SuccessWords) || words.Overlaps(RefusalWords) || words.Contains("not");
    }

    /// <summary>A status for one diamond that clearly refuses it, also as the opposite of the accepted value (true/false) or a 4xx code.</summary>
    public static bool IsRefusedStatus(string? status, string accepted)
    {
        var (s, a) = ((status ?? "").Trim().ToLowerInvariant(), accepted.Trim().ToLowerInvariant());
        return (a, s) is ("true", "false") or ("1", "0") or ("yes", "no") or ("y", "n")
               || int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is >= 400 and < 500 and not 408
               || IsRefusal(status);
    }

    /// <summary>A clear refusal, e.g. "rejected", "not accepted" or "VALIDATION_ERROR"; not "queued", "no error" or "partially failed".</summary>
    public static bool IsRefusal(string? text)
    {
        var words = Words(text);
        if (words.Count == 2 && words.Contains("not") && words.Overlaps(SuccessWords)) return true;
        return words.Overlaps(RefusalWords) && !words.Overlaps(OpenWords) && !words.Overlaps(SuccessWords);
    }

    /// <summary>A status that is known to be no refusal: still waiting, or a success under another name than configured.</summary>
    public static bool IsWaitingOrSuccess(string? text)
    {
        var words = Words(text);
        return words.Overlaps(OpenWords) || words.Overlaps(SuccessWords);
    }

    /// <summary>"ValidationError", "VALIDATION_ERROR" and "validation error" all give validation, error.</summary>
    private static HashSet<string> Words(string? text)
    {
        var words = new HashSet<string>();
        var word = new StringBuilder();
        void Flush() { if (word.Length > 0) words.Add(word.ToString().ToLowerInvariant()); word.Clear(); }
        foreach (var c in text ?? string.Empty)
        {
            if (!char.IsLetterOrDigit(c)) { Flush(); continue; }
            if (char.IsUpper(c) && word.Length > 0 && char.IsLower(word[^1])) Flush();
            word.Append(c);
        }
        Flush();
        return words;
    }
}

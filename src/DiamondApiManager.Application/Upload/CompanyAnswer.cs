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
    /// <summary>
    /// What a text says. A clear refusal is <see cref="No"/> alone; any mixture is unclear. <see cref="Vague"/> is a "no" that
    /// belongs to something else ("0 of 2 failed", "no remarks").
    /// </summary>
    [Flags]
    private enum Signs { None = 0, Yes = 1, No = 2, Open = 4, Vague = 8 }

    private static readonly HashSet<string> NoErrorTexts = new(StringComparer.OrdinalIgnoreCase)
        { "", "false", "null", "none", "nil", "n/a", "-", "ok", "success", "successful", "succeeded", "no error", "no errors", "without error", "without errors" };
    private static readonly HashSet<string> RefusalWords =
        ["reject", "rejected", "error", "errors", "fail", "failed", "failure", "invalid", "duplicate", "duplicated", "declined", "denied", "refused", "blocked", "forbidden", "unauthorized", "bad", "unsuccessful", "false"];
    private static readonly HashSet<string> RunningWords = ["pending", "queued", "queue", "waiting", "processing", "progress", "running", "still"];
    private static readonly HashSet<string> OpenWords = [.. RunningWords, "retry", "retrying", "timeout", "unknown", "incomplete", "warning", "warnings"];
    /// <summary>As the name of a field these say whether it worked: "success": false, "isAccepted": 1.</summary>
    private static readonly HashSet<string> FlagWords = ["ok", "success", "successful", "succeeded", "accepted"];
    /// <summary>As the name of a field these often count: "created": 1, "updated": 0.</summary>
    private static readonly HashSet<string> StoredWords = ["created", "stored", "saved", "added", "updated", "uploaded", "imported", "inserted"];
    private static readonly HashSet<string> SuccessWords = [.. FlagWords, .. StoredWords, "successfully", "received", "processed", "done", "complete", "completed"];
    private static readonly HashSet<string> NoneWords = ["no", "0", "zero", "without"];
    private static readonly HashSet<string> NotWords = ["not", "cannot", "never", "unable"];
    private static readonly HashSet<string> TrueTexts = ["true", "1", "yes", "y"];
    private static readonly HashSet<string> FalseTexts = ["false", "0", "no", "n"];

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

    /// <summary>For an answer that is not JSON: what is wrong with it, or null when it is empty or plainly says that it worked.</summary>
    public static string? FindTextFailure(string? body)
    {
        var text = (body ?? string.Empty).Trim('\uFEFF', ' ', '\t', '\r', '\n');
        if (text.Length == 0) return null;
        if (IsWebPage(text)) return "a web page";
        if (text[0] is '{' or '[' or '"') return "an incomplete or damaged answer";
        return SaysYes(text) ? null : text;
    }

    /// <summary>
    /// The part of a JSON answer that says it was no success, or null. Names and values that only describe a diamond are not judged.
    /// </summary>
    /// <param name="confirmed">The configured confirmation was found, so "queued" beside it is no doubt; a failure still is.</param>
    /// <param name="skip">A part that is judged separately (the results per diamond).</param>
    public static JsonNode? FindFailure(JsonNode? root, string? errorPath, bool confirmed = false, JsonNode? skip = null)
    {
        if (ErrorAt(root, errorPath, confirmed) is { } configured) return configured;
        if (root is JsonValue single) return confirmed || SaysYes(single) ? null : single;
        JsonNode? reason = null;
        var signs = Scan(root, skip, true, ref reason) | (confirmed ? Signs.Yes : Signs.None);
        if (IsProblem(signs)) return reason ?? root;
        // Nothing but a message or a code, e.g. {"detail":"Please sign in"}: it has to say that it worked.
        return !confirmed && root is JsonObject { Count: > 0 } o && o.All(x => GeneralNames.Contains(x.Key) || CodeNames.Contains(x.Key))
               && !o.Any(x => ValueConverter.ToText(x.Value) is { } text && (SaysYes(text) || CodeNames.Contains(x.Key) && IsGoodCode(text))) ? o : null;
    }

    private static bool IsGoodCode(string text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is 0 or 1 or >= 200 and < 300;

    /// <summary>The answer reports something as stored, so a refusal beside it is not clear.</summary>
    public static bool ReportsStored(JsonNode? root)
    {
        JsonNode? reason = null;
        return Scan(root, null, false, ref reason).HasFlag(Signs.Yes);
    }

    /// <summary>The answer as a whole says no, e.g. "success": false.</summary>
    public static bool SaysNo(JsonNode? root) =>
        root is JsonObject o && o.Any(x => x.Value is JsonValue && Words(x.Key).Any(FlagWords.Contains) && FalseTexts.Contains(Normal(ValueConverter.ToText(x.Value))));

    /// <summary>"The request is still being processed" or "was already processed": the diamond may be stored.</summary>
    public static bool IsStillRunning(JsonNode? root, string? body) => root switch
    {
        null => IsStillRunning(body),
        JsonObject o => o.Any(x => x.Value is not null && IsStillRunning(x.Value, null)),
        JsonArray a => a.Any(x => x is not null && IsStillRunning(x, null)),
        _ => IsStillRunning(ValueConverter.ToText(root))
    };

    private static bool IsStillRunning(string? text)
    {
        var words = Words(text);
        return words.Any(RunningWords.Contains) || words.Contains("processed") && !words.Any(NotWords.Contains);
    }

    /// <summary>Collects the signs of all fields that speak about the result: "success", "status", "failed", "message"…</summary>
    private static Signs Scan(JsonNode? node, JsonNode? skip, bool messages, ref JsonNode? reason)
    {
        var all = Signs.None;
        if (node is JsonArray list)
            foreach (var item in list) all |= Scan(item, skip, messages, ref reason);
        if (node is not JsonObject o) return all;
        foreach (var (name, value) in o)
        {
            if (value is null || ReferenceEquals(value, skip)) continue;
            var words = Words(name);
            var signs = Signs.None;
            JsonNode? shown = null;
            if (words.Any(RefusalWords.Contains))
            {
                if (IsError(value, words.Contains("code"))) (signs, shown) = (Signs.No, value);
            }
            else if (value is not JsonValue) signs = Scan(value, skip, messages, ref reason);
            else
            {
                var text = Normal(ValueConverter.ToText(value));
                if (words.Any(FlagWords.Contains)) signs = FalseTexts.Contains(text) ? Signs.No : ReadFlag(text);
                else if (words.Any(StoredWords.Contains)) signs = FalseTexts.Contains(text) ? Signs.Open : ReadFlag(text);
                else if (CodeNames.Contains(name) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is >= 400 and < 600) signs = Signs.No;
                else if (name.ToLowerInvariant() is "status" or "state" or "result")
                    signs = text == "0" ? Signs.Open : FalseTexts.Contains(text) ? Signs.No : Read(ValueConverter.ToText(value));
                else if (messages && name.ToLowerInvariant() is ("message" or "msg")) signs = Read(ValueConverter.ToText(value));
            }
            if (signs.HasFlag(Signs.No) || signs.HasFlag(Signs.Open))
                reason ??= shown ?? GeneralNames.Select(n => JsonPath.Get(o, n)).FirstOrDefault(n => !string.IsNullOrWhiteSpace(ValueConverter.ToText(n))) ?? o;
            all |= signs;
        }
        return all;
    }

    /// <summary>true, yes and a count mean yes. A very large number is a time stamp ("created": 1766480000).</summary>
    private static Signs ReadFlag(string text) =>
        TrueTexts.Contains(text) || decimal.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) && count is > 0 and < 1_000_000 ? Signs.Yes : Read(text);

    /// <summary>The value at a configured error path when it reports an error. May throw FormatException for an invalid path.</summary>
    private static JsonNode? ErrorAt(JsonNode? node, string? path, bool confirmed)
    {
        if (node is null || string.IsNullOrWhiteSpace(path)) return null;
        var segments = JsonPath.Parse(path);
        if (segments.Count == 0) return null;
        var value = JsonPath.Get(node, segments);
        var name = (segments[^1] as JsonPath.PropertySegment)?.Name;
        if (name is null || !GeneralNames.Contains(name)) return IsError(value, name is not null && CodeNames.Contains(name)) ? value : null;
        if (!IsError(value)) return null;

        // "error.message": the error object around the text decides, e.g. through its code 0.
        var parents = segments.Take(segments.Count - 1).ToList();
        if (parents.OfType<JsonPath.PropertySegment>().Any(s => s.Name.Contains("err", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("fail", StringComparison.OrdinalIgnoreCase)))
            return IsError(JsonPath.Get(node, parents)) ? value : null;
        // A plain "message" is an error only when it says so itself.
        return IsProblem(Read(ValueConverter.ToText(value)) | (confirmed ? Signs.Yes : Signs.None)) ? value : null;
    }

    /// <summary>False for "no error" values: null, false, "", [], {}, 0, a code 200, "success", "no error"…</summary>
    private static bool IsError(JsonNode? value, bool isCode = false)
    {
        switch (value)
        {
            case null: return false;
            case JsonArray a: return a.Any(x => IsError(x));
            case JsonObject o:
                var codes = o.Where(x => CodeNames.Contains(x.Key) && x.Value is JsonValue && !string.IsNullOrWhiteSpace(ValueConverter.ToText(x.Value))).ToList();
                var texts = o.Where(x => GeneralNames.Contains(x.Key) && !string.IsNullOrWhiteSpace(ValueConverter.ToText(x.Value))).ToList();
                if (codes.Count > 0) return codes.Any(x => IsError(x.Value, true)) || texts.Any(x => Read(ValueConverter.ToText(x.Value)).HasFlag(Signs.No));
                return texts.Count > 0 ? texts.Any(x => IsError(x.Value)) : o.Any(x => IsError(x.Value));
            default:
                var text = (ValueConverter.ToText(value) ?? string.Empty).Trim().TrimEnd('.', '!');
                return !NoErrorTexts.Contains(text)
                       && !(decimal.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && (number == 0 || isCode && number == 200));
        }
    }

    /// <summary>The text of a result for one diamond is an error: anything but a "no error" value or a plain success message.</summary>
    public static bool IsRecordError(JsonNode? value) => IsError(value) && !SaysYes(ValueConverter.ToText(value));

    /// <summary>The value found is the configured one. true, 1 and yes are the same, whichever of them was entered.</summary>
    public static bool IsSame(string? value, string expected)
    {
        var (v, e) = (Normal(value), Normal(expected));
        return v == e || TrueTexts.Contains(v) && TrueTexts.Contains(e) || FalseTexts.Contains(v) && FalseTexts.Contains(e);
    }

    /// <summary>
    /// A clear refusal, e.g. "rejected", "not accepted" or "VALIDATION_ERROR", the opposite of the accepted value (true/false) or a
    /// 4xx code. Not "queued", "no error", "partially failed", or "listed with errors" when "listed" means accepted.
    /// </summary>
    public static bool IsRefusedStatus(string? status, string accepted)
    {
        var (s, a) = (Normal(status), Normal(accepted));
        return TrueTexts.Contains(a) && FalseTexts.Contains(s)
               || int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is >= 400 and < 500 and not 408
               || Read(status, accepted) == Signs.No;
    }

    private static string Normal(string? text) => (text ?? string.Empty).Trim().ToLowerInvariant();

    private static bool IsProblem(Signs signs) => signs.HasFlag(Signs.No) || signs.HasFlag(Signs.Open) && !signs.HasFlag(Signs.Yes);

    private static bool SaysYes(string? text) => Read(text) is var signs && signs.HasFlag(Signs.Yes) && !signs.HasFlag(Signs.No);

    /// <summary>A single JSON value as the whole answer: true, "stored" or the number of the new entry.</summary>
    private static bool SaysYes(JsonValue value)
    {
        var text = ValueConverter.ToText(value);
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? number > 0 && number is (< 400 or >= 600)
            : TrueTexts.Contains(Normal(text)) || SaysYes(text);
    }

    /// <summary>Reads a text word by word. "No", "0" and "not" turn the next word around: "0 failed", "not accepted".</summary>
    private static Signs Read(string? text, string? accepted = null)
    {
        var words = Words(text);
        var acceptedWords = Words(accepted);
        bool IsYes(string word) => SuccessWords.Contains(word) || acceptedWords.Contains(word);
        var signs = Signs.None;
        var negated = false;
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var next = i + 1 < words.Count ? words[i + 1] : string.Empty;
            if (NoneWords.Contains(word))
            {
                if (RefusalWords.Contains(next)) signs |= Signs.Yes;            // "0 failed"
                else if (IsYes(next)) signs |= Signs.No | Signs.Open;           // "0 uploaded"
                else { signs |= Signs.Vague; continue; }
                i++;
            }
            else if (NotWords.Contains(word))
            {
                negated = true;
                if (IsYes(next)) signs |= Signs.No;                             // "not accepted"
                else if (RefusalWords.Contains(next)) signs |= Signs.Open;      // "not rejected"
                else { signs |= Signs.No | Signs.Open; continue; }              // "not yet…", "could not be…"
                i++;
            }
            else if (word is "partial" or "partially") signs |= Signs.No | Signs.Open;
            else if (IsYes(word)) signs |= negated ? Signs.No : Signs.Yes;
            else if (RefusalWords.Contains(word)) signs |= Signs.No;
            else if (OpenWords.Contains(word)) signs |= Signs.Open;
        }
        return signs;
    }

    /// <summary>"ValidationError", "VALIDATION_ERROR" and "validation error" all give validation, error; "couldn't" gives could, not.</summary>
    private static List<string> Words(string? text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        void Flush() { if (word.Length > 0) words.Add(word.ToString().ToLowerInvariant()); word.Clear(); }
        foreach (var c in (text ?? string.Empty).Replace('\u2019', '\'').Replace("can't", "cannot", StringComparison.OrdinalIgnoreCase).Replace("n't", " not", StringComparison.OrdinalIgnoreCase))
        {
            if (!char.IsLetterOrDigit(c)) { Flush(); continue; }
            if (char.IsUpper(c) && word.Length > 0 && char.IsLower(word[^1])) Flush();
            word.Append(c);
        }
        Flush();
        return words;
    }
}

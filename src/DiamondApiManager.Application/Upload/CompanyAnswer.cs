using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DiamondApiManager.Application.Mapping;

namespace DiamondApiManager.Application.Upload;

/// <summary>
/// Reads yes, no or "not clear" out of a company's answer. The rule behind all of it: "Uploaded" needs no sign of a failure,
/// "Rejected" (which allows sending again) needs a clear refusal and no sign that anything was stored, and everything between is
/// "Not confirmed". Two questions are therefore asked separately: <see cref="FindFailure"/> and <see cref="MayBeStored"/>.
/// </summary>
internal static class CompanyAnswer
{
    /// <summary>
    /// What a text says. A clear refusal is <see cref="No"/> alone; any mixture is unclear. <see cref="Vague"/> is a "no" that
    /// belongs to something else ("0 of 2 failed", "no remarks"), <see cref="Stored"/> a word or number that says something was stored.
    /// </summary>
    [Flags]
    private enum Signs { None = 0, Yes = 1, No = 2, Open = 4, Vague = 8, Stored = 16 }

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
    /// <summary>Not in here because refusals use them too: "accepted values are…", "please complete…", "request received".</summary>
    private static readonly HashSet<string> StoredTextWords = [.. StoredWords, "success", "successful", "successfully", "succeeded", "completed", "done"];
    /// <summary>New entries; together with "updated" they make up the total of an upload that adds or changes.</summary>
    private static readonly HashSet<string> NewWords = ["created", "inserted", "added"];
    /// <summary>As the name of a list or a count: these diamonds were not stored, although the answer is a success.</summary>
    private static readonly HashSet<string> SkippedWords = ["skipped", "ignored", "omitted", "duplicates"];
    private static readonly HashSet<string> NoneWords = ["no", "0", "zero", "without", "none", "nothing", "neither"];
    private static readonly HashSet<string> NotWords = ["not", "cannot", "never", "unable"];
    private static readonly HashSet<string> TrueTexts = ["true", "1", "yes", "y"];
    private static readonly HashSet<string> FalseTexts = ["false", "0", "no", "n"];

    /// <summary>Fields that many companies also fill after a success, e.g. "message": "Created".</summary>
    private static readonly HashSet<string> GeneralNames = new(StringComparer.OrdinalIgnoreCase) { "message", "msg", "title", "description", "detail", "details" };
    private static readonly HashSet<string> CodeNames = new(StringComparer.OrdinalIgnoreCase) { "code", "errorCode", "error_code", "status", "statusCode", "status_code" };

    /// <summary>A page for people (sign-in, maintenance) instead of an API answer.</summary>
    public static bool IsWebPage(string? body)
    {
        var text = (body ?? string.Empty).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
        return text.StartsWith('<') && text.Contains("<html", StringComparison.OrdinalIgnoreCase)
               || text.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>For an answer that is not JSON: what is wrong with it, or null when it is empty or plainly says that it worked.</summary>
    /// <param name="sent">Number of diamonds in the request.</param>
    public static string? FindTextFailure(string? body, int sent)
    {
        var text = (body ?? string.Empty).Trim('\uFEFF', ' ', '\t', '\r', '\n');
        if (text.Length == 0) return null;
        if (IsWebPage(text)) return "a web page";
        if (text[0] is '{' or '[' or '"') return "an incomplete or damaged answer";
        return text.Length <= MaxPlainText && SaysYes(text, sent) && !(sent > 1 && MentionsSkipped(text)) ? null : text;
    }

    private const int MaxPlainText = 10_000;

    /// <summary>"One diamond was skipped", but not "0 skipped".</summary>
    private static bool MentionsSkipped(string? text) =>
        Parts(text).Any(part => part.Any(w => w is "skipped" or "ignored" or "omitted") && !part.Any(w => NoneWords.Contains(w) || NotWords.Contains(w)));

    /// <summary>
    /// The part of a JSON answer that says it was no success, or null. Names and values that only describe a diamond are not judged.
    /// </summary>
    /// <param name="confirmed">The configured confirmation was found, so "queued" beside it is no doubt; a failure still is.</param>
    /// <param name="sent">Number of diamonds in the request: a smaller number of stored ones is a doubt.</param>
    /// <param name="skip">Parts that are judged separately (the success flag, the results per diamond).</param>
    public static JsonNode? FindFailure(JsonNode? root, string? errorPath, int sent, bool confirmed = false, params JsonNode?[] skip)
    {
        if (ErrorAt(root, errorPath, sent, confirmed) is { } configured) return configured;
        if (root is JsonValue single) return confirmed || SaysYes(single, sent) ? null : single;
        JsonNode? reason = null;
        var signs = Scan(root, sent, confirmed, skip, ref reason) | (confirmed ? Signs.Yes : Signs.None);
        if (IsProblem(signs)) return reason ?? root;
        if (confirmed) return null;
        if (root is JsonArray { Count: 0 }) return root;
        if (root is not JsonObject o) return null;
        // {"data":[]}: nothing was stored. An empty list of errors is fine.
        if (o.Any(x => x.Value is JsonArray && !Words(x.Key).Any(RefusalWords.Contains)) && o.All(x => x.Value is null or JsonArray { Count: 0 })) return o;
        // Nothing but a message or a code, e.g. {"data":null,"message":"Please sign in"}: it has to say that it worked.
        var filled = o.Where(x => !IsEmpty(x.Value)).ToList();
        return filled.Count > 0 && filled.All(x => GeneralNames.Contains(x.Key) || IsStatusOrCode(x.Key) || x.Key.Equals("type", StringComparison.OrdinalIgnoreCase))
               && !filled.Any(x => ValueConverter.ToText(x.Value) is { } text && (SaysYes(text, sent) || IsStatusOrCode(x.Key) && IsGoodCode(text))) ? o : null;
    }

    private static bool IsEmpty(JsonNode? value) => value switch
    {
        null => true,
        JsonArray a => a.Count == 0,
        JsonObject o => o.Count == 0,
        _ => string.IsNullOrWhiteSpace(ValueConverter.ToText(value))
    };

    private static bool IsGoodCode(string text) =>
        Normal(text) == "true" || int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is 0 or 1 or >= 200 and < 300;

    /// <summary>"status", "uploadStatus", "responseCode"…</summary>
    private static bool IsStatusOrCode(string name) =>
        name.EndsWith("status", StringComparison.OrdinalIgnoreCase) || name.EndsWith("code", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Anything in the answer hints that at least one diamond was stored, so a refusal beside it must not allow sending again:
    /// "inserted_ids": [55], "Successful": 1, or a text like "1 uploaded, 1 failed" or "partially imported".
    /// </summary>
    public static bool MayBeStored(JsonNode? root, string? body) => root is null ? Read(body).HasFlag(Signs.Stored) : MayBeStored(root);

    private static bool MayBeStored(JsonNode? node) => node switch
    {
        JsonObject o => o.Any(x => IsStoredName(x.Key) ? HasContent(x.Value) : MayBeStored(x.Value)),
        JsonArray a => a.Any(MayBeStored),
        JsonValue v when v.GetValueKind() == JsonValueKind.String => Read(ValueConverter.ToText(v)).HasFlag(Signs.Stored),
        _ => false
    };

    /// <summary>A field that names or counts what was stored. Not "failed_created" or "not_uploaded".</summary>
    private static bool IsStoredName(string name)
    {
        var words = Words(name);
        return !words.Any(w => RefusalWords.Contains(w) || NotWords.Contains(w))
               && (words.Any(w => FlagWords.Contains(w) || w is "processed" or "completed" or "done")
                   || StoredWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase))); // also "insertedids"
    }

    /// <summary>More than nothing, no, zero, a refusal or a date.</summary>
    private static bool HasContent(JsonNode? value)
    {
        if (value is JsonArray a) return a.Count > 0;
        if (value is JsonObject o) return o.Any(x => HasContent(x.Value));
        var text = Normal(ValueConverter.ToText(value));
        if (text.Length == 0 || FalseTexts.Contains(text)) return false;
        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)) return number > 0;
        return !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
               && Read(text) is var signs && (signs.HasFlag(Signs.Stored) || !signs.HasFlag(Signs.No));
    }

    /// <summary>The answer as a whole says no, e.g. "success": false.</summary>
    public static bool SaysNo(JsonNode? root) =>
        root is JsonObject o && o.Any(x => x.Value is JsonValue && Words(x.Key).Any(FlagWords.Contains) && FalseTexts.Contains(Normal(ValueConverter.ToText(x.Value))));

    /// <summary>
    /// It is not known how far the company got, so the diamond may be stored: "still being processed", "already processed",
    /// "Gateway timeout", "Internal server error", or a code 5xx inside the answer.
    /// </summary>
    public static bool IsUndecided(JsonNode? root, string? body) => root switch
    {
        null => IsUndecided(body),
        JsonObject o => o.Any(x => x.Value is not null && (IsUndecided(x.Value, null)
            || IsStatusOrCode(x.Key) && int.TryParse(ValueConverter.ToText(x.Value), NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is 408 or >= 500 and < 600)),
        JsonArray a => a.Any(x => x is not null && IsUndecided(x, null)),
        _ => IsUndecided(ValueConverter.ToText(root))
    };

    private static bool IsUndecided(string? text)
    {
        var words = Words(text);
        return words.Any(RunningWords.Contains) || IsServerProblem(words) || words.Contains("processed") && !words.Any(NotWords.Contains);
    }

    private static bool IsServerProblem(List<string> words) =>
        words.Any(w => w is "timeout" or "gateway")
        || words.Zip(words.Skip(1)).Any(p => p is ("timed" or "time", "out") or ("internal", "server" or "error") or ("server", "error") or ("temporarily", "unavailable"));

    /// <summary>Collects the signs of all fields that speak about the result: "success", "uploadStatus", "failed", "message"…</summary>
    private static Signs Scan(JsonNode? node, int sent, bool confirmed, JsonNode?[] skip, ref JsonNode? reason)
    {
        var all = Signs.None;
        if (node is JsonArray list)
            foreach (var item in list) all |= Scan(item, sent, confirmed, skip, ref reason);
        if (node is not JsonObject o) return all;
        // "created": 1, "updated": 1 are two stored diamonds; both have to be there.
        var newAndUpdated = CountOf(o, NewWords.Contains) + CountOf(o, w => w == "updated");
        foreach (var (name, value) in o)
        {
            if (value is null || skip.Contains(value)) continue;
            var words = Words(name);
            var text = value is JsonValue ? ValueConverter.ToText(value) : null;
            var signs = Signs.None;
            JsonNode? shown = null;
            if (words.Any(SkippedWords.Contains))
            {
                // With results per diamond, each one says itself whether it was skipped.
                if (!skip.Any(s => s is JsonArray) && (value is JsonObject { Count: > 0 } ? CountOf(value) != 0 : CountOf(value) > 0)) (signs, shown) = (Signs.No, o);
            }
            else if (words.Any(w => RefusalWords.Contains(w) || w == "fault") || words.Any(NotWords.Contains) && words.Any(SuccessWords.Contains))
            {
                if (IsError(value, words.Contains("code"))) (signs, shown) = (Signs.No, value);
            }
            else if (IsStoredName(name) && CountOf(value) is { } count && !(confirmed && count == 1 && words is ["success" or "ok"])) // there 1 means true
            {
                if (words.Any(w => NewWords.Contains(w) || w == "updated")) count = newAndUpdated ?? count;
                // A very large number is a time stamp ("created": 1766480000).
                signs = count < Math.Max(1, sent) ? Signs.No : count < 1_000_000 ? Signs.Yes : Signs.None;
                if (text is null) signs |= Scan(value, sent, confirmed, skip, ref reason);
            }
            else if (text is null) signs = Scan(value, sent, confirmed, skip, ref reason);
            else if (words.Any(FlagWords.Contains) && words.All(w => !RefusalWords.Contains(w)) && Words(text).Any(w => Number(w) < sent)) signs = Signs.No; // "success": "1 of 2"
            else if (IsStoredName(name))
                signs = TrueTexts.Contains(Normal(text)) ? Signs.Yes : !FalseTexts.Contains(Normal(text)) ? Read(text, sent) : words.Any(FlagWords.Contains) ? Signs.No : Signs.Open;
            else if (IsStatusOrCode(name) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is >= 400 and < 600) signs = Signs.No;
            else if (name.EndsWith("status", StringComparison.OrdinalIgnoreCase) || name.ToLowerInvariant() is "state" or "result")
                signs = Normal(text) == "0" ? Signs.Open : FalseTexts.Contains(Normal(text)) ? Signs.No : Read(text, sent);
            else if (name.ToLowerInvariant() is "message" or "msg")
                signs = Read(text, sent) | (sent > 1 && !skip.Any(s => s is JsonArray) && MentionsSkipped(text) ? Signs.No : Signs.None);

            if (signs.HasFlag(Signs.No) || signs.HasFlag(Signs.Open))
                reason ??= shown ?? GeneralNames.Select(n => JsonPath.Get(o, n)).FirstOrDefault(n => !string.IsNullOrWhiteSpace(ValueConverter.ToText(n))) ?? o;
            all |= signs;
        }
        return all;
    }

    private static decimal? CountOf(JsonObject o, Func<string, bool> word) =>
        o.Where(x => IsStoredName(x.Key) && Words(x.Key).Any(word)).Select(x => CountOf(x.Value)).FirstOrDefault(c => c is not null);

    /// <summary>A number, the length of a list, or the count inside an object: "created": {"count": 2}.</summary>
    private static decimal? CountOf(JsonNode? value) => value switch
    {
        JsonArray a => a.Count,
        JsonObject o => o.Where(x => x.Value is JsonValue && Words(x.Key).Any(w => w is "count" or "total")).Select(x => CountOf(x.Value)).FirstOrDefault(c => c is not null),
        JsonValue => decimal.TryParse(ValueConverter.ToText(value), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null,
        _ => null
    };

    /// <summary>The value at a configured error path when it reports an error. May throw FormatException for an invalid path.</summary>
    private static JsonNode? ErrorAt(JsonNode? node, string? path, int sent, bool confirmed)
    {
        if (node is null || string.IsNullOrWhiteSpace(path)) return null;
        var segments = JsonPath.Parse(path);
        if (segments.Count == 0) return null;
        var value = JsonPath.Get(node, segments);
        var name = (segments[^1] as JsonPath.PropertySegment)?.Name;
        if (name is null || !GeneralNames.Contains(name)) return IsError(value, name is not null && IsStatusOrCode(name)) ? value : null;
        if (!IsError(value)) return null;

        // "error.message": the error object around the text decides, e.g. through its code 0.
        var parents = segments.Take(segments.Count - 1).ToList();
        if (parents.OfType<JsonPath.PropertySegment>().Any(s => s.Name.Contains("err", StringComparison.OrdinalIgnoreCase) || s.Name.Contains("fail", StringComparison.OrdinalIgnoreCase)))
            return IsError(JsonPath.Get(node, parents)) ? value : null;
        // A plain "message" is an error only when it says so itself.
        return IsProblem(Read(ValueConverter.ToText(value), sent) | (confirmed ? Signs.Yes : Signs.None)) ? value : null;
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
                if (decimal.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) return number != 0 && !(isCode && number == 200);
                var words = Words(text);
                // "NO_ERROR", and as short as "Operation successful"; "stock already uploaded" is an error.
                return !NoErrorTexts.Contains(text) && !NoErrorTexts.Contains(string.Join(' ', words))
                       && !(words.Count <= 3 && words.Any(w => w is "success" or "successful" or "successfully") && SaysYes(text) && !Read(text).HasFlag(Signs.Open));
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
               || Read(status, accepted: accepted) == Signs.No;
    }

    private static string Normal(string? text) => (text ?? string.Empty).Trim().ToLowerInvariant();

    private static bool IsProblem(Signs signs) => signs.HasFlag(Signs.No) || signs.HasFlag(Signs.Open) && !signs.HasFlag(Signs.Yes);

    private static bool SaysYes(string? text, int sent = 0) => Read(text, sent) is var signs && signs.HasFlag(Signs.Yes) && !signs.HasFlag(Signs.No);

    /// <summary>A single JSON value as the whole answer: true, "stored" or the number of the new entry.</summary>
    private static bool SaysYes(JsonValue value, int sent)
    {
        var text = ValueConverter.ToText(value);
        return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
            ? number >= Math.Max(1, sent) && number is (< 400 or >= 600)
            : TrueTexts.Contains(Normal(text)) || SaysYes(text, sent);
    }

    /// <summary>
    /// Reads a text part by part (up to a comma, "but"…) and word by word. "No", "0" and "not" turn the next result around:
    /// "0 failed", "not accepted", "no diamonds were added". A number belongs to the result in the same part: "1 of 2 uploaded".
    /// </summary>
    /// <param name="sent">Number of diamonds in the request; a smaller number of stored ones is no success.</param>
    /// <param name="accepted">The configured accepted value, whose words count as a success.</param>
    private static Signs Read(string? text, int sent = 0, string? accepted = null)
    {
        var acceptedWords = Words(accepted);
        var signs = Signs.None;
        foreach (var part in Parts(text)) signs |= ReadPart(part, sent, w => SuccessWords.Contains(w) || acceptedWords.Contains(w));
        return IsServerProblem(Words(text)) ? signs | Signs.No | Signs.Open : signs;
    }

    private static Signs ReadPart(List<string> words, int sent, Func<string, bool> isYes)
    {
        var signs = Signs.None;
        var negation = Signs.None; // what a success word means after "no" or "not"
        decimal? count = null;     // the smallest number so far
        for (var i = 0; i < words.Count; i++)
        {
            var word = words[i];
            var next = i + 1 < words.Count ? words[i + 1] : string.Empty;
            if (Number(word) is { } number) count = Math.Min(number, count ?? number);

            if (next == "of" && i + 2 < words.Count && Number(word) < Number(words[i + 2]))
            {
                // "1 of 2 diamonds listed", whatever the word for it is
                signs |= sent > 1 ? Signs.No | Signs.Open : Signs.Vague;
                if (word != "0" && !words.Any(RefusalWords.Contains)) signs |= Signs.Stored;
            }

            if (NoneWords.Contains(word))
            {
                if (RefusalWords.Contains(next)) { signs |= Signs.Yes; i++; }              // "0 failed"
                else (signs, negation) = (signs | Signs.Vague, Signs.No | Signs.Open);     // "0 diamonds uploaded"
            }
            else if (NotWords.Contains(word))
            {
                if (RefusalWords.Contains(next)) { signs |= Signs.Open; i++; }             // "not rejected"
                else if (next is "all" or "every") { signs |= Signs.No | Signs.Open | Signs.Stored; i++; }
                else (signs, negation) = (signs | (isYes(next) ? Signs.No : Signs.No | Signs.Open), Signs.No); // "not accepted", "not yet…"
            }
            else if (word is "partial" or "partially") signs |= Signs.No | Signs.Open | Signs.Stored;
            else if (isYes(word))
            {
                var stored = Number(next) ?? count;
                if (negation != Signs.None)
                {
                    signs |= negation;
                    if (!isYes(next) && next is not ("or" or "nor")) negation = Signs.None; // "not created or updated"
                }
                else if (stored == 0) signs |= Signs.No | Signs.Open;                      // "Success: 0"
                else
                {
                    signs |= stored < sent ? Signs.No | Signs.Open : Signs.Yes;
                    if (stored > 0 || StoredTextWords.Contains(word)) signs |= Signs.Stored;
                }
            }
            else if (RefusalWords.Contains(word))
            {
                if (NoneWords.Contains(next) && i + 2 == words.Count) { signs |= Signs.Yes; i++; } // "Failed: 0", "Errors: none"
                else signs |= Signs.No;
                if (next == "to") negation = Signs.No;                                     // "failed to be stored"
            }
            else if (OpenWords.Contains(word)) signs |= Signs.Open;
        }
        return signs;
    }

    private static decimal? Number(string word) => decimal.TryParse(word, NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var number) ? number : null;

    /// <summary>The words of each part of a text. A colon ends a part too, unless a number or "none" follows ("Failed: 0").</summary>
    private static List<List<string>> Parts(string? text)
    {
        var parts = new List<List<string>> { new() };
        var tokens = Tokens(text);
        for (var i = 0; i < tokens.Count; i++)
        {
            var next = i + 1 < tokens.Count ? tokens[i + 1] : string.Empty;
            if (tokens[i] is "," or "but" or "and" or "while" or "however" or "though" or "although" || tokens[i] == ":" && Number(next) is null && !NoneWords.Contains(next)) parts.Add([]);
            else if (tokens[i] != ":") parts[^1].Add(tokens[i]);
        }
        return parts;
    }

    private static List<string> Words(string? text) => Tokens(text).Where(t => t is not ("," or ":")).ToList();

    /// <summary>
    /// "ValidationError", "VALIDATION_ERROR" and "validation error" all give validation, error; "couldn't" gives could, not.
    /// The end of a part becomes ",". The 1 of "T-1" is no number and becomes "#1".
    /// </summary>
    private static List<string> Tokens(string? text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        void Flush() { if (word.Length > 0) words.Add(word.ToString().ToLowerInvariant()); word.Clear(); }
        var before = ' ';
        var all = (text ?? string.Empty).Replace('\u2019', '\'').Replace("can't", "cannot", StringComparison.OrdinalIgnoreCase).Replace("n't", " not", StringComparison.OrdinalIgnoreCase);
        for (var i = 0; i < all.Length; i++)
        {
            var c = all[i];
            if (c is '.' or ',' && word.Length > 0 && char.IsDigit(word[^1]) && i + 1 < all.Length && char.IsDigit(all[i + 1])) word.Append(c); // 1.25, 1,200
            else if (!char.IsLetterOrDigit(c))
            {
                Flush();
                if (c is ',' or ';' or '.' or '!' or '\n' or '|') words.Add(",");
                else if (c == ':') words.Add(":");
            }
            else
            {
                if (char.IsUpper(c) && word.Length > 0 && char.IsLower(word[^1])) Flush();
                if (word.Length == 0 && char.IsDigit(c) && before is '-' or '#') word.Append('#');
                word.Append(c);
            }
            before = c;
        }
        Flush();
        return words;
    }
}

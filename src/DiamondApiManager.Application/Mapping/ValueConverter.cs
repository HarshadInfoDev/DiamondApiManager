using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DiamondApiManager.Application.Mapping;

/// <summary>Culture-safe conversion of company values to canonical types.</summary>
public static partial class ValueConverter
{
    /// <summary>Text form of a JSON node: scalars as plain text, objects/arrays as compact JSON, null → null.</summary>
    public static string? ToText(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue v)
        {
            var kind = v.GetValueKind();
            return kind switch
            {
                JsonValueKind.Null or JsonValueKind.Undefined => null,
                JsonValueKind.String => v.GetValue<string>(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => NumberText(v),
                _ => v.ToJsonString()
            };
        }
        return node.ToJsonString();
    }

    private static string NumberText(JsonValue v)
    {
        if (v.TryGetValue<decimal>(out var d)) return d.ToString(CultureInfo.InvariantCulture);
        if (v.TryGetValue<double>(out var dbl)) return dbl.ToString("R", CultureInfo.InvariantCulture);
        return v.ToJsonString();
    }

    /// <summary>
    /// Parses numbers such as "1050", "1,050.25", "1.050,25", "1,05,000" (Indian grouping), "$ 4,150.00", ".90 ct", "61.8%".
    /// Returns false for anything that is not clearly a number.
    /// </summary>
    public static bool TryParseDecimal(string? text, out decimal value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();

        if (decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value)) return true;

        // Strip currency symbols/codes and units around the number, but refuse letters inside it.
        var m = NumberCore().Match(s);
        if (!m.Success) return false;
        var before = s[..m.Index];
        var after = s[(m.Index + m.Length)..];
        if (before.Any(char.IsDigit) || after.Any(char.IsDigit)) return false;
        if (before.TrimStart().StartsWith('-')) return false; // "-$500" must not become +500
        var core = m.Value.Replace(" ", "").Replace(" ", "").Replace("'", "");

        var lastDot = core.LastIndexOf('.');
        var lastComma = core.LastIndexOf(',');
        string normalized;
        if (lastDot >= 0 && lastComma >= 0)
        {
            normalized = lastDot > lastComma
                ? core.Replace(",", "")                       // 1,050.25
                : core.Replace(".", "").Replace(',', '.');    // 1.050,25
        }
        else if (lastComma >= 0)
        {
            normalized = ThousandsComma().IsMatch(core) ? core.Replace(",", "") : core.Replace(',', '.');
        }
        else
        {
            normalized = ThousandsDot().IsMatch(core) ? core.Replace(".", "") : core;
        }
        return decimal.TryParse(normalized, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out value);
    }

    public static bool TryParseBoolean(string? text, out bool value)
    {
        value = false;
        switch (text?.Trim().ToLowerInvariant())
        {
            case "true" or "yes" or "y" or "1" or "available" or "t": value = true; return true;
            case "false" or "no" or "n" or "0" or "f": value = false; return true;
            default: return false;
        }
    }

    public static string FormatDecimal(decimal value) =>
        value.ToString("0.############################", CultureInfo.InvariantCulture);

    /// <summary>Text cleanup applied to every canonical text value: trims and collapses whitespace.</summary>
    public static string? CleanText(string? text)
    {
        if (text is null) return null;
        var sb = new StringBuilder(text.Length);
        var space = false;
        foreach (var ch in text.Trim())
        {
            if (char.IsWhiteSpace(ch)) { if (!space) sb.Append(' '); space = true; }
            else { sb.Append(ch); space = false; }
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    // A leading decimal point counts (".90 ct"), but not the dot of an abbreviation ("Rs.4150").
    [GeneratedRegex(@"[-+]?(?:\d|(?<![A-Za-z])[.,]\d)[\d\s ',.]*")]
    private static partial Regex NumberCore();

    // Western (1,250,000) and Indian (12,50,000) grouping: the last group always has three digits. "0,900" is a decimal comma.
    [GeneratedRegex(@"^[-+]?[1-9]\d{0,2}(,\d{2,3})*,\d{3}$")]
    private static partial Regex ThousandsComma();

    // Two or more groups, so "1.050" stays a decimal number.
    [GeneratedRegex(@"^[-+]?[1-9]\d{0,2}(\.\d{3}){2,}$")]
    private static partial Regex ThousandsDot();
}

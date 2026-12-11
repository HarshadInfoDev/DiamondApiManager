using System.Globalization;
using System.Text.Json.Nodes;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;

namespace DiamondApiManager.Application.Mapping;

/// <summary>
/// Configuration-driven conversion between company JSON and the canonical <see cref="Diamond"/>.
/// One engine serves every company: differences live in <see cref="MappingProfile"/> data, not code.
/// </summary>
public sealed class MappingEngine(IEnumerable<IDiamondAdapter> adapters)
{
    private readonly Dictionary<string, IDiamondAdapter> _adapters =
        adapters.ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);

    public MappingEngine() : this([]) { }

    public IReadOnlyCollection<string> AdapterNames => _adapters.Keys;

    /// <summary>Returns the records found at <paramref name="recordsPath"/>: an array's items, or a single object.</summary>
    public static IReadOnlyList<JsonNode> ExtractRecords(JsonNode? root, string? recordsPath)
    {
        var node = JsonPath.Get(root, recordsPath);
        return node switch
        {
            JsonArray arr => arr.Where(n => n is not null).Select(n => n!).ToList(),
            JsonObject obj => [obj],
            _ => []
        };
    }

    // ------------------------------------------------------------------ inbound

    public Diamond ToCanonical(JsonNode record, MappingProfile profile, string? source = null)
    {
        var d = new Diamond { Source = source };
        var usedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var fm in profile.Fields)
        {
            if (string.IsNullOrWhiteSpace(fm.CanonicalField) || string.IsNullOrWhiteSpace(fm.CompanyPath)) continue;
            if (JsonPath.RootProperty(fm.CompanyPath) is { } root) usedRoots.Add(root);

            string? text;
            try { text = ValueConverter.ToText(JsonPath.Get(record, fm.CompanyPath)); }
            catch (FormatException ex) { d.MappingErrors.Add($"{Label(fm.CanonicalField)}: {ex.Message}"); continue; }

            AssignInbound(d, fm, text);
        }

        if (profile.KeepUnmappedAsAttributes && record is JsonObject obj)
        {
            foreach (var (key, value) in obj)
            {
                if (usedRoots.Contains(key) || value is JsonObject or JsonArray) continue;
                var text = ValueConverter.ToText(value);
                if (text is not null && !d.AdditionalAttributes.ContainsKey(key)) d.AdditionalAttributes[key] = text;
            }
        }

        if (!string.IsNullOrWhiteSpace(profile.AdapterName))
        {
            if (_adapters.TryGetValue(profile.AdapterName, out var adapter)) adapter.AfterInbound(record, d);
            else d.MappingErrors.Add($"Adapter '{profile.AdapterName}' is not available in this version.");
        }
        return d;
    }

    /// <summary>Applies one mapped value (from JSON or a spreadsheet cell) to a diamond, with defaults, transforms and type conversion.</summary>
    public static void AssignInbound(Diamond d, FieldMapping fm, string? rawText)
    {
        var text = ValueConverter.CleanText(rawText);
        if (text is null && fm.DefaultValue is not null) text = ValueConverter.CleanText(fm.DefaultValue);
        if (text is not null) text = ApplyTransform(text, fm);

        if (text is null)
        {
            if (fm.IsRequired) d.MappingErrors.Add($"{Label(fm.CanonicalField)} is missing (expected at '{fm.CompanyPath}').");
            return;
        }

        if (!CanonicalFields.IsKnownOrExtra(fm.CanonicalField))
        {
            d.MappingErrors.Add($"Unknown field '{fm.CanonicalField}' in mapping.");
            return;
        }

        switch (CanonicalFields.TypeOf(fm.CanonicalField))
        {
            case FieldDataType.Decimal:
                if (ValueConverter.TryParseDecimal(text, out var dec)) d.SetValue(fm.CanonicalField, dec);
                else d.MappingErrors.Add($"{Label(fm.CanonicalField)}: '{Shorten(text)}' is not a valid number.");
                break;
            case FieldDataType.Boolean:
                if (ValueConverter.TryParseBoolean(text, out var b)) d.SetValue(fm.CanonicalField, b ? "Yes" : "No");
                else d.MappingErrors.Add($"{Label(fm.CanonicalField)}: '{Shorten(text)}' is not yes/no.");
                break;
            default:
                d.SetValue(fm.CanonicalField, text);
                break;
        }
    }

    // ------------------------------------------------------------------ outbound

    public OutboundResult ToCompanyJson(Diamond d, MappingProfile profile)
    {
        var obj = new JsonObject();
        var errors = new List<string>();

        foreach (var fm in profile.Fields)
        {
            if (string.IsNullOrWhiteSpace(fm.CanonicalField) || string.IsNullOrWhiteSpace(fm.CompanyPath)) continue;
            if (!CanonicalFields.IsKnownOrExtra(fm.CanonicalField))
            {
                errors.Add($"Unknown field '{fm.CanonicalField}' in mapping.");
                continue;
            }

            var value = d.GetValue(fm.CanonicalField);
            if (value is string s0 && string.IsNullOrWhiteSpace(s0)) value = null;
            if (value is null && fm.DefaultValue is not null) value = fm.DefaultValue;

            if (value is null)
            {
                if (fm.IsRequired) errors.Add($"{Label(fm.CanonicalField)} is required by the company but is empty.");
                continue;
            }

            JsonNode? node;
            var type = CanonicalFields.TypeOf(fm.CanonicalField);
            if (type == FieldDataType.Decimal)
            {
                decimal number;
                if (value is decimal dv) number = dv;
                else if (!ValueConverter.TryParseDecimal(Convert.ToString(value, CultureInfo.InvariantCulture), out number))
                {
                    errors.Add($"{Label(fm.CanonicalField)}: '{value}' is not a valid number.");
                    continue;
                }
                node = fm.WriteAsString ? JsonValue.Create(ValueConverter.FormatDecimal(number)) : JsonValue.Create(number);
            }
            else
            {
                var text = ApplyTransform(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "", fm);
                node = JsonValue.Create(text);
            }

            try { JsonPath.Set(obj, fm.CompanyPath, node); }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException)
            {
                errors.Add($"{Label(fm.CanonicalField)}: cannot write to '{fm.CompanyPath}': {ex.Message}");
            }
        }

        if (!string.IsNullOrWhiteSpace(profile.AdapterName))
        {
            if (_adapters.TryGetValue(profile.AdapterName, out var adapter)) adapter.AfterOutbound(d, obj);
            else errors.Add($"Adapter '{profile.AdapterName}' is not available in this version.");
        }
        return new OutboundResult(obj, errors);
    }

    // ------------------------------------------------------------------ helpers

    private static string ApplyTransform(string text, FieldMapping fm) => fm.Transform switch
    {
        ValueTransform.Trim => text.Trim(),
        ValueTransform.Uppercase => text.ToUpperInvariant(),
        ValueTransform.Lowercase => text.ToLowerInvariant(),
        ValueTransform.ValueMap => LookupValue(fm.ValueMap, text.Trim()) ?? text,
        _ => text
    };

    private static string? LookupValue(Dictionary<string, string> map, string key)
    {
        if (map.TryGetValue(key, out var exact)) return exact;
        foreach (var (k, v) in map)
            if (string.Equals(k.Trim(), key, StringComparison.OrdinalIgnoreCase)) return v;
        return null;
    }

    /// <summary>Translates a canonical value to the company's code using the mapping's value map (reverse lookup).</summary>
    public static string ToCompanyCode(FieldMapping? fm, string canonicalValue)
    {
        if (fm is null || fm.Transform != ValueTransform.ValueMap) return canonicalValue;
        foreach (var (k, v) in fm.ValueMap)
            if (string.Equals(v.Trim(), canonicalValue.Trim(), StringComparison.OrdinalIgnoreCase)) return k;
        return canonicalValue;
    }

    private static string Label(string field) =>
        CanonicalFields.Find(field)?.DisplayName
        ?? (CanonicalFields.IsExtra(field) ? field[CanonicalFields.ExtraPrefix.Length..] : field);

    private static string Shorten(string s) => s.Length <= 40 ? s : s[..40] + "…";

    /// <summary>Required canonical fields of a profile.</summary>
    public static IReadOnlyList<string> RequiredFields(MappingProfile profile) =>
        profile.Fields.Where(f => f.IsRequired && !string.IsNullOrWhiteSpace(f.CanonicalField))
            .Select(f => f.CanonicalField).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

public sealed record OutboundResult(JsonObject Json, IReadOnlyList<string> Errors)
{
    public bool IsValid => Errors.Count == 0;
}

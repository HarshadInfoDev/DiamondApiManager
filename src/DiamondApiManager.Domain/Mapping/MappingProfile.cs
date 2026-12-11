namespace DiamondApiManager.Domain.Mapping;

/// <summary>Safe, fixed set of value transforms. No scripts or expressions are ever evaluated.</summary>
public enum ValueTransform
{
    None,
    Trim,
    Uppercase,
    Lowercase,
    /// <summary>Use <see cref="FieldMapping.ValueMap"/> to translate values (e.g. "RD" → "Round").</summary>
    ValueMap
}

/// <summary>One line in a mapping: our canonical field ↔ the company's JSON path.</summary>
public sealed class FieldMapping
{
    /// <summary>Canonical field name (see <see cref="CanonicalFields"/>), or "Extra:Name" for an additional attribute.</summary>
    public string CanonicalField { get; set; } = string.Empty;

    /// <summary>Company-side dotted JSON path, e.g. "stock_no", "specs.carat", "certificate.lab", "prices[0].amount".</summary>
    public string CompanyPath { get; set; } = string.Empty;

    public bool IsRequired { get; set; }

    /// <summary>Value used when the source is missing/null/empty. Parsed with the canonical field's type.</summary>
    public string? DefaultValue { get; set; }

    public ValueTransform Transform { get; set; } = ValueTransform.None;

    /// <summary>Lookup used with <see cref="ValueTransform.ValueMap"/>; keys are matched case-insensitively.</summary>
    public Dictionary<string, string> ValueMap { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Outbound only: emit the value as a JSON string even if it is numeric.</summary>
    public bool WriteAsString { get; set; }

    public FieldMapping() { }

    public FieldMapping(string canonicalField, string companyPath, bool isRequired = false)
    {
        CanonicalField = canonicalField;
        CompanyPath = companyPath;
        IsRequired = isRequired;
    }
}

public sealed class MappingProfile
{
    public List<FieldMapping> Fields { get; set; } = [];

    /// <summary>
    /// Inbound only: copy unmapped scalar properties of the source record into AdditionalAttributes,
    /// so nothing the company sends is silently lost.
    /// </summary>
    public bool KeepUnmappedAsAttributes { get; set; } = true;

    /// <summary>Optional company-specific adapter name (registered in code) for complex transformations.</summary>
    public string? AdapterName { get; set; }
}

using DiamondApiManager.Domain.Mapping;

namespace DiamondApiManager.Domain.Diamonds;

/// <summary>Business validation rules for canonical diamonds.</summary>
public static class DiamondValidator
{
    /// <summary>Validates and replaces <see cref="Diamond.ValidationErrors"/>. Returns true when valid.</summary>
    public static bool Validate(Diamond d, IEnumerable<string>? requiredFields = null, bool requirePrice = false)
    {
        var errors = new List<string>(d.MappingErrors);

        foreach (var field in requiredFields ?? [])
        {
            var v = d.GetValue(field);
            if (v is null || (v is string s && string.IsNullOrWhiteSpace(s)))
                errors.Add($"{DisplayName(field)} is required.");
        }

        if (string.IsNullOrWhiteSpace(d.StockNumber) && string.IsNullOrWhiteSpace(d.DiamondCode))
            errors.Add("Stock Number or Diamond Code is required.");
        if (d.Carat is <= 0 or > 1000) errors.Add("Carat must be greater than 0 and at most 1000.");
        if (d.Price is < 0) errors.Add("Price cannot be negative.");
        if (requirePrice && d.Price is null) errors.Add("Price is required.");
        if (d.Table is < 0 or > 100) errors.Add("Table % must be between 0 and 100.");
        if (d.DepthPercentage is < 0 or > 100) errors.Add("Depth % must be between 0 and 100.");
        foreach (var (name, val) in new[] { ("Length", d.Length), ("Width", d.Width), ("Depth", d.Depth) })
            if (val is < 0 or > 1000) errors.Add($"{name} must be between 0 and 1000 mm.");
        if (!string.IsNullOrWhiteSpace(d.Currency) && (d.Currency.Trim().Length != 3 || !d.Currency.Trim().All(char.IsLetter)))
            errors.Add("Currency must be a 3-letter code such as USD.");

        d.ValidationErrors = errors.Distinct().ToList();
        d.OnPropertyChanged(nameof(Diamond.ValidationErrors));
        d.OnPropertyChanged(nameof(Diamond.IsValid));
        d.OnPropertyChanged(nameof(Diamond.ValidationSummary));
        return errors.Count == 0;
    }

    private static string DisplayName(string field) =>
        CanonicalFields.Find(field)?.DisplayName ?? (CanonicalFields.IsExtra(field) ? field[CanonicalFields.ExtraPrefix.Length..] : field);
}

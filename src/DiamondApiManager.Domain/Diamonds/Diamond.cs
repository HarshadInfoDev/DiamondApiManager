using System.ComponentModel;
using System.Runtime.CompilerServices;
using DiamondApiManager.Domain.Mapping;
using DiamondApiManager.Domain.Pricing;

namespace DiamondApiManager.Domain.Diamonds;

public enum MarkupSource
{
    None,
    Common,
    CompanyDefault,
    Individual
}

/// <summary>
/// Canonical diamond. Every company's JSON is converted into this shape and back.
/// <see cref="Price"/> is the seller's original price and is never modified by pricing operations;
/// markup is stored separately and <see cref="FinalPrice"/> is always recomputed from the original,
/// so a markup can never be applied twice.
/// </summary>
public sealed class Diamond : INotifyPropertyChanged
{
    public string? DiamondCode { get; set; }
    public string? StockNumber { get; set; }
    public decimal? Carat { get; set; }
    public string? Shape { get; set; }
    public string? Color { get; set; }
    public string? Clarity { get; set; }
    public string? Cut { get; set; }
    public string? Polish { get; set; }
    public string? Symmetry { get; set; }
    public string? Fluorescence { get; set; }
    public string? Lab { get; set; }
    public string? CertificateNumber { get; set; }
    public decimal? Length { get; set; }
    public decimal? Width { get; set; }
    public decimal? Depth { get; set; }
    public decimal? Table { get; set; }
    public decimal? DepthPercentage { get; set; }

    /// <summary>Original price from the seller. Never overwritten by markup.</summary>
    public decimal? Price { get; set; }
    public string? Currency { get; set; }
    public string? Availability { get; set; }

    public Dictionary<string, string> AdditionalAttributes { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Company code the record came from (download) or source file (upload).</summary>
    public string? Source { get; set; }

    /// <summary>1-based row number in an imported file, for error messages.</summary>
    public int? SourceRow { get; set; }

    /// <summary>Conversion problems found while mapping (e.g. "Carat: 'abc' is not a number").</summary>
    public List<string> MappingErrors { get; set; } = [];

    public List<string> ValidationErrors { get; set; } = [];
    public bool IsValid => ValidationErrors.Count == 0;
    public string ValidationSummary => string.Join("; ", ValidationErrors);

    // ------------- pricing (separate from original price) -------------
    private decimal? _markupPercent;
    private MarkupSource _markupSource;
    private decimal? _fixedAdjustment;
    private decimal? _manualFinalPrice;
    private decimal? _finalPrice;

    public decimal? MarkupPercent { get => _markupPercent; private set => Set(ref _markupPercent, value); }
    public MarkupSource MarkupSource { get => _markupSource; private set => Set(ref _markupSource, value); }
    public decimal? FixedAdjustment { get => _fixedAdjustment; private set => Set(ref _fixedAdjustment, value); }
    public decimal? ManualFinalPrice { get => _manualFinalPrice; private set => Set(ref _manualFinalPrice, value); }

    /// <summary>Price after markup / adjustment / override. Equals <see cref="Price"/> when no pricing applied.</summary>
    public decimal? FinalPrice { get => _finalPrice ?? Price; private set => Set(ref _finalPrice, value); }

    public bool HasPricingApplied => MarkupPercent.HasValue || FixedAdjustment.HasValue || ManualFinalPrice.HasValue;

    /// <summary>Actual profit margin = (final − original) / final.</summary>
    public decimal? ProfitMarginPercent => MarginCalculator.ProfitMarginPercent(Price, FinalPrice);

    public decimal? PriceDifference => FinalPrice - Price;

    /// <summary>Sets markup %. Individual markups are not replaced by a common/company markup unless <paramref name="overwriteIndividual"/>.</summary>
    public bool ApplyMarkup(decimal? percent, MarkupSource source, bool overwriteIndividual = false)
    {
        if (MarkupSource == MarkupSource.Individual && source != MarkupSource.Individual && !overwriteIndividual)
            return false;
        MarkupPercent = percent;
        MarkupSource = percent.HasValue ? source : MarkupSource.None;
        Recalculate();
        return true;
    }

    public void SetFixedAdjustment(decimal? amount)
    {
        FixedAdjustment = amount == 0 ? null : amount;
        Recalculate();
    }

    public void SetManualFinalPrice(decimal? price)
    {
        if (price is < 0) throw new ArgumentOutOfRangeException(nameof(price), "Final price cannot be negative.");
        ManualFinalPrice = price;
        Recalculate();
    }

    /// <summary>Clears all pricing; final price returns to the original price.</summary>
    public void ResetPricing()
    {
        MarkupPercent = null;
        MarkupSource = MarkupSource.None;
        FixedAdjustment = null;
        ManualFinalPrice = null;
        Recalculate();
    }

    /// <summary>Restores pricing state (e.g. from a saved export).</summary>
    public void RestorePricing(decimal? markup, MarkupSource source, decimal? fixedAdj, decimal? manual)
    {
        MarkupPercent = markup;
        MarkupSource = markup.HasValue ? source : MarkupSource.None;
        FixedAdjustment = fixedAdj;
        ManualFinalPrice = manual;
        Recalculate();
    }

    private void Recalculate()
    {
        FinalPrice = HasPricingApplied
            ? MarginCalculator.ComputeFinalPrice(Price, MarkupPercent, FixedAdjustment, ManualFinalPrice, Currency)
            : null;
        OnPropertyChanged(nameof(ProfitMarginPercent));
        OnPropertyChanged(nameof(PriceDifference));
        OnPropertyChanged(nameof(HasPricingApplied));
    }

    // ------------- generic access by canonical field name -------------

    public object? GetValue(string field)
    {
        if (CanonicalFields.IsExtra(field))
            return AdditionalAttributes.TryGetValue(field[CanonicalFields.ExtraPrefix.Length..], out var v) ? v : null;
        return field switch
        {
            CanonicalFields.DiamondCode => DiamondCode,
            CanonicalFields.StockNumber => StockNumber,
            CanonicalFields.Carat => Carat,
            CanonicalFields.Shape => Shape,
            CanonicalFields.Color => Color,
            CanonicalFields.Clarity => Clarity,
            CanonicalFields.Cut => Cut,
            CanonicalFields.Polish => Polish,
            CanonicalFields.Symmetry => Symmetry,
            CanonicalFields.Fluorescence => Fluorescence,
            CanonicalFields.Lab => Lab,
            CanonicalFields.CertificateNumber => CertificateNumber,
            CanonicalFields.Length => Length,
            CanonicalFields.Width => Width,
            CanonicalFields.Depth => Depth,
            CanonicalFields.Table => Table,
            CanonicalFields.DepthPercentage => DepthPercentage,
            CanonicalFields.Price => Price,
            CanonicalFields.Currency => Currency,
            CanonicalFields.Availability => Availability,
            CanonicalFields.FinalPrice => FinalPrice,
            _ => GetValueIgnoreCase(field)
        };
    }

    private object? GetValueIgnoreCase(string field)
    {
        var info = CanonicalFields.Find(field);
        return info is not null && info.Name != field ? GetValue(info.Name) : null;
    }

    /// <summary>Sets a canonical field from an already-typed value (string or decimal).</summary>
    public void SetValue(string field, object? value)
    {
        if (CanonicalFields.IsExtra(field))
        {
            var key = field[CanonicalFields.ExtraPrefix.Length..];
            if (value is null) AdditionalAttributes.Remove(key);
            else AdditionalAttributes[key] = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "";
            return;
        }
        var info = CanonicalFields.Find(field) ?? throw new ArgumentException($"Unknown field '{field}'.", nameof(field));
        var s = value as string;
        var d = value as decimal?;
        switch (info.Name)
        {
            case CanonicalFields.DiamondCode: DiamondCode = s; break;
            case CanonicalFields.StockNumber: StockNumber = s; break;
            case CanonicalFields.Carat: Carat = d; break;
            case CanonicalFields.Shape: Shape = s; break;
            case CanonicalFields.Color: Color = s; break;
            case CanonicalFields.Clarity: Clarity = s; break;
            case CanonicalFields.Cut: Cut = s; break;
            case CanonicalFields.Polish: Polish = s; break;
            case CanonicalFields.Symmetry: Symmetry = s; break;
            case CanonicalFields.Fluorescence: Fluorescence = s; break;
            case CanonicalFields.Lab: Lab = s; break;
            case CanonicalFields.CertificateNumber: CertificateNumber = s; break;
            case CanonicalFields.Length: Length = d; break;
            case CanonicalFields.Width: Width = d; break;
            case CanonicalFields.Depth: Depth = d; break;
            case CanonicalFields.Table: Table = d; break;
            case CanonicalFields.DepthPercentage: DepthPercentage = d; break;
            case CanonicalFields.Price: Price = d; break;
            case CanonicalFields.Currency: Currency = s; break;
            case CanonicalFields.Availability: Availability = s; break;
            case CanonicalFields.FinalPrice:
                // An explicit final price in a source file is treated as a manual override, never as the original.
                if (d.HasValue && d != Price) SetManualFinalPrice(d);
                break;
        }
    }

    /// <summary>Identifier used for duplicates, results and logs.</summary>
    public string Key => StockNumber ?? DiamondCode ?? CertificateNumber ?? (SourceRow.HasValue ? $"Row {SourceRow}" : "(no id)");

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
    }

    public void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

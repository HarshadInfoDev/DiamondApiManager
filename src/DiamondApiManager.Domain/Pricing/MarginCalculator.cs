namespace DiamondApiManager.Domain.Pricing;

/// <summary>
/// Pricing math. All money is <see cref="decimal"/>.
/// <para><b>Markup %</b> is added on top of cost: Final = Original × (1 + Markup/100) + FixedAdjustment.</para>
/// <para><b>Profit margin %</b> is profit as a share of the selling price: (Final − Original) / Final × 100.</para>
/// A 5% markup on 1000 gives 1050, which is a 4.76% profit margin.
/// </summary>
public static class MarginCalculator
{
    private static readonly Dictionary<string, int> CurrencyDecimals = new(StringComparer.OrdinalIgnoreCase)
    {
        ["JPY"] = 0, ["KRW"] = 0, ["VND"] = 0, ["CLP"] = 0, ["ISK"] = 0,
        ["BHD"] = 3, ["KWD"] = 3, ["OMR"] = 3, ["JOD"] = 3, ["TND"] = 3
    };

    public static int DecimalsFor(string? currency) =>
        currency is not null && CurrencyDecimals.TryGetValue(currency.Trim(), out var d) ? d : 2;

    public static decimal Round(decimal value, string? currency) =>
        Math.Round(value, DecimalsFor(currency), MidpointRounding.AwayFromZero);

    /// <summary>Computes the final price from the ORIGINAL price. Manual override wins when present.</summary>
    public static decimal? ComputeFinalPrice(decimal? original, decimal? markupPercent, decimal? fixedAdjustment,
        decimal? manualFinalPrice, string? currency)
    {
        if (manualFinalPrice.HasValue) return Round(manualFinalPrice.Value, currency);
        if (!original.HasValue) return null;
        var value = original.Value;
        if (markupPercent.HasValue) value *= 1m + markupPercent.Value / 100m;
        if (fixedAdjustment.HasValue) value += fixedAdjustment.Value;
        if (value < 0) value = 0;
        return Round(value, currency);
    }

    public static decimal? ProfitMarginPercent(decimal? original, decimal? final)
    {
        if (!original.HasValue || !final.HasValue || final.Value == 0) return null;
        return Math.Round((final.Value - original.Value) / final.Value * 100m, 2, MidpointRounding.AwayFromZero);
    }

    /// <summary>Markup % needed to achieve a target profit margin % (e.g. 20% margin → 25% markup).</summary>
    public static decimal MarkupForTargetMargin(decimal marginPercent)
    {
        if (marginPercent >= 100m) throw new ArgumentOutOfRangeException(nameof(marginPercent), "Margin must be below 100%.");
        return Math.Round(marginPercent / (100m - marginPercent) * 100m, 4, MidpointRounding.AwayFromZero);
    }
}

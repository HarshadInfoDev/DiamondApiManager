using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;

namespace DiamondApiManager.Application.Abstractions;

/// <summary>Search filters for downloads. Only filters the company supports are sent; the rest are applied locally.</summary>
public sealed class SearchCriteria
{
    public decimal? CaratMin { get; set; }
    public decimal? CaratMax { get; set; }
    public string? Shape { get; set; }
    public string? Color { get; set; }
    public string? Clarity { get; set; }
    public string? Cut { get; set; }
    public string? Polish { get; set; }
    public decimal? PriceMin { get; set; }
    public decimal? PriceMax { get; set; }
    public string? CertificateNumber { get; set; }
    public string? Availability { get; set; }

    public IEnumerable<(SearchFilterKind Kind, string Value)> ActiveFilters()
    {
        static string N(decimal v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (CaratMin.HasValue) yield return (SearchFilterKind.CaratMin, N(CaratMin.Value));
        if (CaratMax.HasValue) yield return (SearchFilterKind.CaratMax, N(CaratMax.Value));
        if (!string.IsNullOrWhiteSpace(Shape)) yield return (SearchFilterKind.Shape, Shape.Trim());
        if (!string.IsNullOrWhiteSpace(Color)) yield return (SearchFilterKind.Color, Color.Trim());
        if (!string.IsNullOrWhiteSpace(Clarity)) yield return (SearchFilterKind.Clarity, Clarity.Trim());
        if (!string.IsNullOrWhiteSpace(Cut)) yield return (SearchFilterKind.Cut, Cut.Trim());
        if (!string.IsNullOrWhiteSpace(Polish)) yield return (SearchFilterKind.Polish, Polish.Trim());
        if (PriceMin.HasValue) yield return (SearchFilterKind.PriceMin, N(PriceMin.Value));
        if (PriceMax.HasValue) yield return (SearchFilterKind.PriceMax, N(PriceMax.Value));
        if (!string.IsNullOrWhiteSpace(CertificateNumber)) yield return (SearchFilterKind.CertificateNumber, CertificateNumber.Trim());
        if (!string.IsNullOrWhiteSpace(Availability)) yield return (SearchFilterKind.Availability, Availability.Trim());
    }

    /// <summary>Local check of one filter against a canonical diamond (used for filters the company cannot apply).</summary>
    public static bool Matches(Diamond d, SearchFilterKind kind, string value)
    {
        static bool Eq(string? a, string b) => a is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        static decimal P(string v) => decimal.Parse(v, System.Globalization.CultureInfo.InvariantCulture);
        return kind switch
        {
            SearchFilterKind.CaratMin => d.Carat >= P(value),
            SearchFilterKind.CaratMax => d.Carat <= P(value),
            SearchFilterKind.PriceMin => d.Price >= P(value),
            SearchFilterKind.PriceMax => d.Price <= P(value),
            SearchFilterKind.Shape => Eq(d.Shape, value),
            SearchFilterKind.Color => Eq(d.Color, value),
            SearchFilterKind.Clarity => Eq(d.Clarity, value),
            SearchFilterKind.Cut => Eq(d.Cut, value),
            SearchFilterKind.Polish => Eq(d.Polish, value),
            SearchFilterKind.CertificateNumber => Eq(d.CertificateNumber, value),
            SearchFilterKind.Availability => Eq(d.Availability, value),
            _ => true
        };
    }

    public SearchCriteria Clone() => (SearchCriteria)MemberwiseClone();
}

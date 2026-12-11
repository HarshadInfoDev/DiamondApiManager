namespace DiamondApiManager.Domain.Mapping;

public enum FieldDataType
{
    Text,
    Decimal,
    Boolean
}

public sealed record CanonicalFieldInfo(
    string Name,
    string DisplayName,
    FieldDataType Type,
    string Description,
    string[] Synonyms);

/// <summary>Registry of our standard (canonical) diamond fields.</summary>
public static class CanonicalFields
{
    public const string DiamondCode = nameof(DiamondCode);
    public const string StockNumber = nameof(StockNumber);
    public const string Carat = nameof(Carat);
    public const string Shape = nameof(Shape);
    public const string Color = nameof(Color);
    public const string Clarity = nameof(Clarity);
    public const string Cut = nameof(Cut);
    public const string Polish = nameof(Polish);
    public const string Symmetry = nameof(Symmetry);
    public const string Fluorescence = nameof(Fluorescence);
    public const string Lab = nameof(Lab);
    public const string CertificateNumber = nameof(CertificateNumber);
    public const string Length = nameof(Length);
    public const string Width = nameof(Width);
    public const string Depth = nameof(Depth);
    public const string Table = nameof(Table);
    public const string DepthPercentage = nameof(DepthPercentage);
    public const string Price = nameof(Price);
    public const string Currency = nameof(Currency);
    public const string Availability = nameof(Availability);
    /// <summary>Outbound only: price after markup (what we send to buyers).</summary>
    public const string FinalPrice = nameof(FinalPrice);

    public const string ExtraPrefix = "Extra:";

    public static readonly IReadOnlyList<CanonicalFieldInfo> All =
    [
        new(DiamondCode, "Diamond Code", FieldDataType.Text, "Unique diamond code/ID", ["diamond_code", "diamondid", "diamond_id", "code", "id", "sku"]),
        new(StockNumber, "Stock Number", FieldDataType.Text, "Seller stock / lot number", ["stock_no", "stockno", "stock", "stock_number", "lot", "lot_no", "ref", "reference"]),
        new(Carat, "Carat", FieldDataType.Decimal, "Weight in carats", ["weight", "carat_weight", "cts", "ct", "size", "carats"]),
        new(Shape, "Shape", FieldDataType.Text, "Round, Princess, Oval…", ["shape_name", "cut_shape"]),
        new(Color, "Color", FieldDataType.Text, "D–Z or fancy color", ["colour", "col"]),
        new(Clarity, "Clarity", FieldDataType.Text, "FL, IF, VVS1…", ["purity", "clar"]),
        new(Cut, "Cut", FieldDataType.Text, "Cut grade", ["cut_grade", "make"]),
        new(Polish, "Polish", FieldDataType.Text, "Polish grade", ["pol"]),
        new(Symmetry, "Symmetry", FieldDataType.Text, "Symmetry grade", ["sym", "symm"]),
        new(Fluorescence, "Fluorescence", FieldDataType.Text, "Fluorescence intensity", ["fluor", "fluo", "flour", "fluorescence_intensity"]),
        new(Lab, "Lab", FieldDataType.Text, "Grading lab (GIA, IGI…)", ["laboratory", "cert_lab", "certificate_lab", "grading_lab"]),
        new(CertificateNumber, "Certificate Number", FieldDataType.Text, "Lab report number", ["cert_no", "certno", "certificate", "certificate_no", "report_no", "cert_number", "report_number"]),
        new(Length, "Length (mm)", FieldDataType.Decimal, "Length in mm", ["len", "measurement_length", "length_mm"]),
        new(Width, "Width (mm)", FieldDataType.Decimal, "Width in mm", ["wid", "measurement_width", "width_mm"]),
        new(Depth, "Depth (mm)", FieldDataType.Decimal, "Depth in mm", ["measurement_depth", "depth_mm", "height"]),
        new(Table, "Table %", FieldDataType.Decimal, "Table percentage", ["table_pct", "table_percent", "table_percentage", "tbl"]),
        new(DepthPercentage, "Depth %", FieldDataType.Decimal, "Total depth percentage", ["depth_pct", "depth_percent", "total_depth"]),
        new(Price, "Price", FieldDataType.Decimal, "Seller's price (original)", ["asking_price", "total_price", "amount", "cost", "rate", "price_total"]),
        new(Currency, "Currency", FieldDataType.Text, "ISO currency code", ["currency_code", "ccy", "cur"]),
        new(Availability, "Availability", FieldDataType.Text, "Available, On Hold, Sold…", ["status", "available", "stock_status", "avail"]),
        new(FinalPrice, "Final Price", FieldDataType.Decimal, "Our price after markup", ["final_price", "selling_price", "sale_price", "our_price"]),
    ];

    private static readonly Dictionary<string, CanonicalFieldInfo> ByName =
        All.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);

    public static CanonicalFieldInfo? Find(string name) =>
        ByName.TryGetValue(name, out var info) ? info : null;

    public static bool IsExtra(string name) =>
        name.StartsWith(ExtraPrefix, StringComparison.OrdinalIgnoreCase) && name.Length > ExtraPrefix.Length;

    public static bool IsKnownOrExtra(string name) => Find(name) is not null || IsExtra(name);

    public static FieldDataType TypeOf(string name) => Find(name)?.Type ?? FieldDataType.Text;

    /// <summary>Best canonical match for a column header or JSON property name, or null.</summary>
    public static string? Guess(string header)
    {
        var norm = Normalize(header);
        if (norm.Length == 0) return null;
        foreach (var f in All)
            if (Normalize(f.Name) == norm || Normalize(f.DisplayName) == norm)
                return f.Name;
        foreach (var f in All)
            if (f.Synonyms.Any(s => Normalize(s) == norm))
                return f.Name;
        return null;
    }

    /// <summary>Lower-case letters and digits only; '%' becomes "pct" so "Depth %" ≠ "Depth".</summary>
    public static string Normalize(string s) =>
        new string(s.Replace("%", "pct").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
}

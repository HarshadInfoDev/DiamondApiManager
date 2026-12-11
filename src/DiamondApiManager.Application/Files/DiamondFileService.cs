using System.Globalization;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Mapping;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;

namespace DiamondApiManager.Application.Files;

/// <summary>Spreadsheet column → canonical field.</summary>
public sealed class ColumnMapping
{
    public string Header { get; set; } = string.Empty;
    public int Index { get; set; }
    /// <summary>Canonical field, or null to ignore the column.</summary>
    public string? CanonicalField { get; set; }
    public string? SampleValue { get; set; }
}

public sealed class ImportResult
{
    public List<Diamond> Diamonds { get; } = [];
    public List<string> FileErrors { get; } = [];
    public List<string> Warnings { get; } = [];
    public int ValidCount => Diamonds.Count(d => d.IsValid);
    public int InvalidCount => Diamonds.Count(d => !d.IsValid);
    public int DuplicateCount { get; set; }
}

/// <summary>Excel/CSV import, export, templates and reports for diamonds.</summary>
public sealed class DiamondFileService(ITableFileService files)
{
    public const string OriginalPriceHeader = "Original Price";
    public const string FinalPriceHeader = "Final Price";

    // ------------------------------------------------------------------ import

    public Task<TabularData> ReadAsync(string path, CancellationToken ct = default) => files.ReadAsync(path, ct);

    /// <summary>Suggests a canonical field per column using names, display names and common synonyms.</summary>
    public static List<ColumnMapping> SuggestColumns(TabularData table, MappingProfile? companyProfile = null)
    {
        var result = new List<ColumnMapping>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < table.Headers.Count; i++)
        {
            var header = table.Headers[i];
            var guess = Guess(header, companyProfile);
            if (guess is not null && !used.Add(guess)) guess = null; // first column wins
            result.Add(new ColumnMapping
            {
                Header = header,
                Index = i,
                CanonicalField = guess,
                SampleValue = table.Rows.Select(r => i < r.Length ? r[i] : null).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))
            });
        }
        return result;
    }

    private static string? Guess(string header, MappingProfile? profile)
    {
        var norm = CanonicalFields.Normalize(header);
        if (norm is "originalprice" or "costprice" or "sellerprice" or "baseprice") return CanonicalFields.Price;
        var direct = CanonicalFields.Guess(header);
        if (direct is not null) return direct;
        // Company's own field names (e.g. "stock_no") are accepted as headers too.
        var byCompany = profile?.Fields.FirstOrDefault(f => CanonicalFields.Normalize(f.CompanyPath) == norm);
        return byCompany?.CanonicalField;
    }

    /// <summary>Converts rows to diamonds with type conversion, validation and in-file duplicate detection.</summary>
    public static ImportResult Convert(TabularData table, IReadOnlyList<ColumnMapping> columns, IReadOnlyList<string> requiredFields, string sourceName)
    {
        var result = new ImportResult();
        var mapped = columns.Where(c => !string.IsNullOrWhiteSpace(c.CanonicalField)).ToList();

        foreach (var dup in mapped.GroupBy(c => c.CanonicalField!, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            result.FileErrors.Add($"More than one column is mapped to '{dup.Key}': {string.Join(", ", dup.Select(c => c.Header))}.");
        foreach (var req in requiredFields)
            if (!mapped.Any(c => string.Equals(c.CanonicalField, req, StringComparison.OrdinalIgnoreCase)))
                result.FileErrors.Add($"Required column '{CanonicalFields.Find(req)?.DisplayName ?? req}' is missing. Map a column to it or add it to the file.");
        if (!mapped.Any(c => c.CanonicalField is CanonicalFields.StockNumber or CanonicalFields.DiamondCode))
            result.FileErrors.Add("No column is mapped to Stock Number or Diamond Code, so records cannot be identified.");
        if (result.FileErrors.Count > 0) return result;

        var fieldMappings = mapped.Select(c => (c.Index, Mapping: new FieldMapping(c.CanonicalField!, c.Header))).ToList();
        var firstRowByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        for (var r = 0; r < table.Rows.Count; r++)
        {
            var row = table.Rows[r];
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            var d = new Diamond { Source = sourceName, SourceRow = r + 2 }; // +2: header row is row 1
            foreach (var (index, fm) in fieldMappings)
                MappingEngine.AssignInbound(d, fm, index < row.Length ? row[index] : null);

            DiamondValidator.Validate(d, requiredFields);
            var key = d.StockNumber ?? d.DiamondCode;
            if (!string.IsNullOrWhiteSpace(key))
            {
                if (firstRowByKey.TryGetValue(key, out var firstRow))
                {
                    d.ValidationErrors.Add($"Duplicate: same stock number/code as row {firstRow}.");
                    d.OnPropertyChanged(nameof(Diamond.IsValid));
                    d.OnPropertyChanged(nameof(Diamond.ValidationSummary));
                    result.DuplicateCount++;
                }
                else firstRowByKey[key] = d.SourceRow!.Value;
            }
            result.Diamonds.Add(d);
        }

        if (result.Diamonds.Count == 0) result.FileErrors.Add("The file has no data rows.");
        return result;
    }

    // ------------------------------------------------------------------ export

    private static readonly string[] ExportFields =
    [
        CanonicalFields.StockNumber, CanonicalFields.DiamondCode, CanonicalFields.Shape, CanonicalFields.Carat,
        CanonicalFields.Color, CanonicalFields.Clarity, CanonicalFields.Cut, CanonicalFields.Polish, CanonicalFields.Symmetry,
        CanonicalFields.Fluorescence, CanonicalFields.Lab, CanonicalFields.CertificateNumber, CanonicalFields.Length,
        CanonicalFields.Width, CanonicalFields.Depth, CanonicalFields.Table, CanonicalFields.DepthPercentage,
        CanonicalFields.Currency, CanonicalFields.Availability
    ];

    /// <summary>Diamond grid as a sheet, including original price, markup and final price side by side.</summary>
    public static TabularData ToTable(IEnumerable<Diamond> diamonds, string sheetName = "Diamonds", bool includeExtras = true)
    {
        var list = diamonds.ToList();
        var extras = includeExtras
            ? list.SelectMany(d => d.AdditionalAttributes.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(k => k).Take(50).ToList()
            : [];
        var t = new TabularData { Name = sheetName };
        foreach (var f in ExportFields) t.Headers.Add(CanonicalFields.Find(f)!.DisplayName);
        t.Headers.AddRange([OriginalPriceHeader, "Markup %", "Markup Source", "Fixed Adjustment", FinalPriceHeader, "Profit Margin %", "Source", "Validation"]);
        t.Headers.AddRange(extras);
        for (var i = 0; i < t.Headers.Count; i++)
        {
            var h = t.Headers[i];
            if (h is OriginalPriceHeader or FinalPriceHeader or "Markup %" or "Fixed Adjustment" or "Profit Margin %"
                || ExportFields.Any(f => CanonicalFields.Find(f)!.DisplayName == h && CanonicalFields.TypeOf(f) == FieldDataType.Decimal))
                t.NumericColumns.Add(i);
        }

        foreach (var d in list)
        {
            var row = new List<string?>();
            row.AddRange(ExportFields.Select(f => Format(d.GetValue(f))));
            row.Add(Format(d.Price));
            row.Add(Format(d.MarkupPercent));
            row.Add(d.MarkupSource == MarkupSource.None ? null : d.MarkupSource.ToString());
            row.Add(Format(d.FixedAdjustment));
            row.Add(Format(d.FinalPrice));
            row.Add(Format(d.ProfitMarginPercent));
            row.Add(d.Source);
            row.Add(d.IsValid ? null : d.ValidationSummary);
            row.AddRange(extras.Select(e => d.AdditionalAttributes.TryGetValue(e, out var v) ? v : null));
            if (!d.IsValid) t.Highlights[t.Rows.Count] = RowHighlight.Error;
            t.Rows.Add(row.ToArray());
        }
        return t;
    }

    public Task ExportDiamondsAsync(string path, IEnumerable<Diamond> diamonds, CancellationToken ct = default) =>
        files.WriteAsync(path, [ToTable(diamonds)], ct);

    /// <summary>Import result with the validation outcome per row (error rows highlighted).</summary>
    public Task ExportImportErrorsAsync(string path, ImportResult import, CancellationToken ct = default) =>
        files.WriteAsync(path, [ToTable(import.Diamonds, "Validation")], ct);

    // ------------------------------------------------------------------ upload report

    public static TabularData UploadReport(UploadSession s)
    {
        var t = new TabularData
        {
            Name = "Upload Result",
            Headers = ["Row", "Stock Number / Key", "Result", "HTTP Status", "Attempts", "Message", "Uploaded At", "Safe To Retry"]
        };
        t.NumericColumns.UnionWith([0, 3, 4]);
        foreach (var r in s.Records)
        {
            t.Highlights[t.Rows.Count] = r.Status switch
            {
                UploadRecordStatus.Success => RowHighlight.Success,
                UploadRecordStatus.Unknown or UploadRecordStatus.Skipped => RowHighlight.Warning,
                UploadRecordStatus.Failed or UploadRecordStatus.Invalid => RowHighlight.Error,
                _ => RowHighlight.None
            };
            t.Rows.Add([
                r.SourceRow?.ToString(CultureInfo.InvariantCulture), r.Key, r.StatusText,
                r.HttpStatus?.ToString(CultureInfo.InvariantCulture), r.Attempts.ToString(CultureInfo.InvariantCulture),
                r.Message, r.UploadedAt?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                r.CanRetrySafely ? "Yes" : "No"
            ]);
        }
        return t;
    }

    public static TabularData UploadSummary(UploadSession s) => new()
    {
        Name = "Summary",
        Headers = ["Item", "Value"],
        Rows =
        [
            ["Company", s.CompanyName],
            ["Source file", s.SourceFile],
            ["Mode", s.TestMode ? "TEST (no live data)" : "Live"],
            ["Started", s.StartedAt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)],
            ["Finished", s.FinishedAt?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)],
            ["Total records", s.Total.ToString(CultureInfo.InvariantCulture)],
            ["Uploaded", s.SuccessCount.ToString(CultureInfo.InvariantCulture)],
            ["Rejected / invalid", s.FailedCount.ToString(CultureInfo.InvariantCulture)],
            ["Not confirmed", s.UnknownCount.ToString(CultureInfo.InvariantCulture)],
            ["Skipped (already uploaded)", s.SkippedCount.ToString(CultureInfo.InvariantCulture)],
            ["Pending (not sent)", s.PendingCount.ToString(CultureInfo.InvariantCulture)]
        ]
    };

    public Task ExportUploadReportAsync(string path, UploadSession session, CancellationToken ct = default) =>
        files.WriteAsync(path, [UploadSummary(session), UploadReport(session)], ct);

    // ------------------------------------------------------------------ templates

    /// <summary>Generic template with every canonical field.</summary>
    public static IReadOnlyList<TabularData> GenericTemplate() =>
        BuildTemplate(CanonicalFields.All.Where(f => f.Name != CanonicalFields.FinalPrice).Select(f => (f.Name, f.Name is CanonicalFields.StockNumber)).ToList(), "All companies");

    /// <summary>Template with exactly the columns a company's upload mapping uses; required ones marked.</summary>
    public static IReadOnlyList<TabularData> CompanyTemplate(Company company)
    {
        var fields = company.PostApi?.Mapping.Fields
            .Where(f => !string.IsNullOrWhiteSpace(f.CanonicalField))
            .Select(f => (f.CanonicalField, f.IsRequired))
            .ToList() ?? [];
        if (fields.Count == 0) return GenericTemplate();
        // Uploads send FinalPrice when mapped; the sheet still collects the original price.
        if (fields.Any(f => f.CanonicalField == CanonicalFields.FinalPrice) && fields.All(f => f.CanonicalField != CanonicalFields.Price))
            fields.Insert(0, (CanonicalFields.Price, false));
        return BuildTemplate(fields, company.Name);
    }

    private static IReadOnlyList<TabularData> BuildTemplate(List<(string Field, bool Required)> fields, string forWhom)
    {
        var sheet = new TabularData { Name = "Diamonds" };
        var help = new TabularData { Name = "Instructions", Headers = ["Column", "Required", "Type", "Description"] };
        foreach (var (field, required) in fields)
        {
            var info = CanonicalFields.Find(field);
            var header = field == CanonicalFields.Price ? OriginalPriceHeader : info?.DisplayName ?? field.Replace(CanonicalFields.ExtraPrefix, "");
            sheet.Headers.Add(header);
            if (info?.Type == FieldDataType.Decimal) sheet.NumericColumns.Add(sheet.Headers.Count - 1);
            help.Rows.Add([header, required ? "Yes" : "No", info?.Type == FieldDataType.Decimal ? "Number" : "Text", info?.Description ?? "Additional attribute"]);
        }
        help.Rows.Add([]);
        help.Rows.Add([$"Template for: {forWhom}", null, null, "Fill one diamond per row on the 'Diamonds' sheet. Do not rename the header row."]);
        return [sheet, help];
    }

    public Task WriteSheetsAsync(string path, IReadOnlyList<TabularData> sheets, CancellationToken ct = default) =>
        files.WriteAsync(path, sheets, ct);

    private static string? Format(object? v) => v switch
    {
        null => null,
        decimal d => ValueConverter.FormatDecimal(d),
        _ => System.Convert.ToString(v, CultureInfo.InvariantCulture)
    };
}

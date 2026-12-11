using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Files;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;
using DiamondApiManager.Infrastructure.Files;

namespace DiamondApiManager.UnitTests;

public class CsvTests
{
    [Fact]
    public void Parses_quotes_commas_and_newlines()
    {
        var rows = TableFileService.ParseCsv("a,b,c\r\n\"x, y\",\"he said \"\"hi\"\"\",\"line1\nline2\"\r\n1,,3", ',');
        Assert.Equal(3, rows.Count);
        Assert.Equal(["x, y", "he said \"hi\"", "line1\nline2"], rows[1]);
        Assert.Equal(["1", "", "3"], rows[2]);
    }

    [Theory]
    [InlineData("a;b;c\n1;2;3", ';')]
    [InlineData("a\tb\tc", '\t')]
    [InlineData("a,b,\"c;d\"", ',')]
    public void Detects_delimiter(string text, char expected) => Assert.Equal(expected, TableFileService.DetectDelimiter(text));

    [Theory]
    [InlineData("=HYPERLINK(\"x\")", "'=HYPERLINK(\"\"x\"\")")]
    [InlineData("@SUM(A1)", "'@SUM(A1)")]
    [InlineData("-12.5", "-12.5")]
    [InlineData("a,b", "\"a,b\"")]
    public void Escapes_and_neutralises_formula_injection(string value, string expected)
    {
        var escaped = TableFileService.Escape(value);
        if (expected.StartsWith("'=")) Assert.Equal("\"" + expected + "\"", escaped);
        else Assert.Equal(expected, escaped);
    }
}

public class TableFileRoundTripTests
{
    private static TabularData Sample() => new()
    {
        Name = "Diamonds",
        Headers = ["Stock Number", "Carat", "Certificate Number", "Note"],
        NumericColumns = [1],
        Rows =
        [
            ["S-001", "1.01", "0012345", "contains, comma"],
            ["S-002", "2.5", "0099999", null],
        ],
        Highlights = { [1] = RowHighlight.Error }
    };

    [Theory]
    [InlineData("data.xlsx")]
    [InlineData("data.csv")]
    public async Task Write_then_read_preserves_values_including_leading_zeros(string file)
    {
        using var tmp = new TempDir();
        var svc = new TableFileService();
        var path = tmp.File(file);
        await svc.WriteAsync(path, [Sample()]);
        var read = await svc.ReadAsync(path);
        Assert.Equal(Sample().Headers, read.Headers);
        Assert.Equal(2, read.Rows.Count);
        Assert.Equal("S-001", read.Rows[0][0]);
        Assert.Equal(1.01m, decimal.Parse(read.Rows[0][1]!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("0012345", read.Rows[0][2]);
        Assert.Equal("contains, comma", read.Rows[0][3]);
        Assert.Null(read.Rows[1][3]);
    }

    [Fact]
    public async Task Large_file_is_handled()
    {
        using var tmp = new TempDir();
        var svc = new TableFileService();
        var t = new TabularData { Headers = ["Stock Number", "Carat", "Price"], NumericColumns = [1, 2] };
        for (var i = 0; i < 20_000; i++) t.Rows.Add([$"S{i:D6}", "1.5", (1000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        var path = tmp.File("big.xlsx");
        await svc.WriteAsync(path, [t]);
        var read = await svc.ReadAsync(path);
        Assert.Equal(20_000, read.Rows.Count);
        Assert.Equal("S019999", read.Rows[^1][0]);
    }

    [Fact]
    public async Task Unsupported_extension_is_rejected()
    {
        using var tmp = new TempDir();
        await Assert.ThrowsAsync<NotSupportedException>(() => new TableFileService().WriteAsync(tmp.File("x.txt"), [Sample()]));
    }
}

public class DiamondFileServiceTests
{
    private static List<Diamond> Diamonds()
    {
        var a = new Diamond { StockNumber = "S1", Carat = 1.01m, Shape = "Round", Color = "G", Price = 1000m, Currency = "USD", DepthPercentage = 61.8m, Depth = 3.9m, Table = 57m, CertificateNumber = "0001" };
        a.ApplyMarkup(5m, MarkupSource.Common);
        var b = new Diamond { StockNumber = "S2", Carat = 0.5m, Shape = "Oval", Price = 500m, Currency = "USD" };
        b.AdditionalAttributes["Girdle"] = "Thin";
        return [a, b];
    }

    [Fact]
    public async Task Exported_file_imports_back_with_final_price_kept()
    {
        using var tmp = new TempDir();
        var svc = new DiamondFileService(new TableFileService());
        var path = tmp.File("export.xlsx");
        await svc.ExportDiamondsAsync(path, Diamonds());

        var table = await svc.ReadAsync(path);
        var cols = DiamondFileService.SuggestColumns(table);
        Assert.Equal(CanonicalFields.Price, cols.Single(c => c.Header == DiamondFileService.OriginalPriceHeader).CanonicalField);
        Assert.Equal(CanonicalFields.FinalPrice, cols.Single(c => c.Header == DiamondFileService.FinalPriceHeader).CanonicalField);
        Assert.Equal(CanonicalFields.DepthPercentage, cols.Single(c => c.Header == "Depth %").CanonicalField);
        Assert.Equal(CanonicalFields.Depth, cols.Single(c => c.Header == "Depth (mm)").CanonicalField);
        Assert.Null(cols.Single(c => c.Header == "Markup %").CanonicalField);

        var result = DiamondFileService.Convert(table, cols, [CanonicalFields.StockNumber], "export.xlsx");
        Assert.Empty(result.FileErrors);
        Assert.Equal(2, result.ValidCount);
        var s1 = result.Diamonds.Single(d => d.StockNumber == "S1");
        Assert.Equal(1000m, s1.Price);
        Assert.Equal(1050m, s1.FinalPrice);
        Assert.Equal(61.8m, s1.DepthPercentage);
        Assert.Equal(3.9m, s1.Depth);
        Assert.Equal("0001", s1.CertificateNumber);
        Assert.Equal(2, s1.SourceRow);
    }

    [Fact]
    public void Import_detects_duplicates_bad_types_and_missing_required_columns()
    {
        var table = new TabularData
        {
            Headers = ["stock_no", "weight", "Price"],
            Rows = [["S1", "1.0", "100"], ["S1", "abc", "100"], ["", "", ""], ["S3", "1", "-5"]]
        };
        var cols = DiamondFileService.SuggestColumns(table);
        var r = DiamondFileService.Convert(table, cols, [CanonicalFields.StockNumber, CanonicalFields.Carat], "f.csv");
        Assert.Empty(r.FileErrors);
        Assert.Equal(3, r.Diamonds.Count); // blank row skipped
        Assert.Equal(1, r.DuplicateCount);
        var dup = r.Diamonds[1];
        Assert.Contains(dup.ValidationErrors, e => e.Contains("Duplicate") && e.Contains("row 2"));
        Assert.Contains(dup.ValidationErrors, e => e.Contains("'abc' is not a valid number"));
        Assert.Contains("Price cannot be negative.", r.Diamonds[2].ValidationErrors);
        Assert.Equal(1, r.ValidCount);

        var missing = DiamondFileService.Convert(table, cols, [CanonicalFields.Shape], "f.csv");
        Assert.Contains(missing.FileErrors, e => e.Contains("Required column 'Shape'"));
    }

    [Fact]
    public void Company_template_follows_post_mapping()
    {
        var company = new Company
        {
            Name = "B", Code = "B",
            PostApi = new ApiEndpointConfig { Mapping = new() { Fields = [new(CanonicalFields.StockNumber, "code", true), new(CanonicalFields.Carat, "w", true), new(CanonicalFields.FinalPrice, "price", true)] } }
        };
        var sheets = DiamondFileService.CompanyTemplate(company);
        Assert.Equal(["Original Price", "Stock Number", "Carat", "Final Price"], sheets[0].Headers);
        Assert.Contains(sheets[1].Rows, r => r[0] == "Carat" && r[1] == "Yes");
        Assert.True(DiamondFileService.GenericTemplate()[0].Headers.Count >= 20);
    }

    [Fact]
    public void Upload_report_marks_safe_retry()
    {
        var s = new DiamondApiManager.Application.Upload.UploadSession { CompanyName = "X" };
        s.Records.Add(new() { Key = "1", Status = DiamondApiManager.Application.Upload.UploadRecordStatus.Failed, Message = "bad carat" });
        s.Records.Add(new() { Key = "2", Status = DiamondApiManager.Application.Upload.UploadRecordStatus.Unknown });
        s.Records.Add(new() { Key = "3", Status = DiamondApiManager.Application.Upload.UploadRecordStatus.Success });
        var t = DiamondFileService.UploadReport(s);
        Assert.Equal("Yes", t.Rows[0][7]);
        Assert.Equal("No", t.Rows[1][7]);
        Assert.Equal(RowHighlight.Error, t.Highlights[0]);
        Assert.Equal(RowHighlight.Success, t.Highlights[2]);
    }
}

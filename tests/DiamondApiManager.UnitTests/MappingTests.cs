using System.Text.Json.Nodes;
using DiamondApiManager.Application.Mapping;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;

namespace DiamondApiManager.UnitTests;

public class JsonPathTests
{
    private static readonly JsonNode Doc = JsonNode.Parse("""
        { "data": { "diamonds": [ { "stock_no": "A1", "specs": { "carat": 1.5 } }, { "stock_no": "A2" } ] },
          "odd.name": { "x": 7 }, "Upper": "u" }
        """)!;

    [Theory]
    [InlineData("data.diamonds[0].stock_no", "A1")]
    [InlineData("data.diamonds[1].stock_no", "A2")]
    [InlineData("data.diamonds[0].specs.carat", "1.5")]
    [InlineData("$.data.diamonds[0].stock_no", "A1")]
    [InlineData("['odd.name'].x", "7")]
    [InlineData("upper", "u")]
    public void Get_reads_nested_and_indexed_values(string path, string expected) =>
        Assert.Equal(expected, ValueConverter.ToText(JsonPath.Get(Doc, path)));

    [Theory]
    [InlineData("data.diamonds[5].stock_no")]
    [InlineData("data.missing.x")]
    [InlineData("data.diamonds.stock_no")]
    public void Get_returns_null_for_missing(string path) => Assert.Null(JsonPath.Get(Doc, path));

    [Fact]
    public void Empty_path_returns_root() => Assert.Same(Doc, JsonPath.Get(Doc, ""));

    [Fact]
    public void Set_creates_nested_objects_and_arrays()
    {
        var obj = new JsonObject();
        JsonPath.Set(obj, "price.amount", 10m);
        JsonPath.Set(obj, "price.currency", "USD");
        JsonPath.Set(obj, "prices[1].value", 3);
        Assert.Equal("""{"price":{"amount":10,"currency":"USD"},"prices":[null,{"value":3}]}""", obj.ToJsonString());
    }

    [Theory]
    [InlineData("a[")]
    [InlineData("a[x]")]
    [InlineData("a[-1]")]
    public void Invalid_paths_are_reported(string path)
    {
        Assert.False(JsonPath.IsValid(path, out var error));
        Assert.NotNull(error);
    }
}

public class ValueConverterTests
{
    [Theory]
    [InlineData("1050", "1050")]
    [InlineData("1,050.25", "1050.25")]
    [InlineData("1.050,25", "1050.25")]
    [InlineData("4,150.00", "4150.00")]
    [InlineData("$ 4,150.00", "4150.00")]
    [InlineData("1.01 ct", "1.01")]
    [InlineData("61.8%", "61.8")]
    [InlineData("1,5", "1.5")]
    [InlineData("-12.5", "-12.5")]
    [InlineData("1e3", "1000")]
    public void Parses_numbers_in_common_formats(string input, string expected)
    {
        Assert.True(ValueConverter.TryParseDecimal(input, out var v));
        Assert.Equal(decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), v);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("6.45x6.48x3.99")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("12 to 14")]
    public void Rejects_non_numbers(string? input) => Assert.False(ValueConverter.TryParseDecimal(input, out _));
}

public class MappingEngineTests
{
    private static readonly MappingEngine Engine = new([new MeasurementTextAdapter()]);

    private static MappingProfile ProfileA() => new()
    {
        Fields =
        [
            new(CanonicalFields.StockNumber, "stock_no", true),
            new(CanonicalFields.Carat, "carat", true),
            new(CanonicalFields.Shape, "shape") { Transform = ValueTransform.ValueMap, ValueMap = new() { ["RD"] = "Round" } },
            new(CanonicalFields.Length, "measurements.length"),
            new(CanonicalFields.Price, "price.amount", true),
            new(CanonicalFields.Currency, "price.currency") { DefaultValue = "USD" },
            new(CanonicalFields.Color, "color") { Transform = ValueTransform.Uppercase },
        ]
    };

    [Fact]
    public void Maps_company_json_to_canonical_with_nested_paths_value_maps_and_defaults()
    {
        var rec = JsonNode.Parse("""{ "stock_no": " A1001 ", "carat": "1.01", "shape": "rd", "measurements": { "length": 6.45 }, "price": { "amount": "5,230.50" }, "color": "g", "girdle": "Medium" }""")!;
        var d = Engine.ToCanonical(rec, ProfileA(), "A");
        Assert.Empty(d.MappingErrors);
        Assert.Equal("A1001", d.StockNumber);
        Assert.Equal(1.01m, d.Carat);
        Assert.Equal("Round", d.Shape);
        Assert.Equal(6.45m, d.Length);
        Assert.Equal(5230.50m, d.Price);
        Assert.Equal("USD", d.Currency);
        Assert.Equal("G", d.Color);
        Assert.Equal("Medium", d.AdditionalAttributes["girdle"]); // unmapped data is kept, not lost
        Assert.Equal("A", d.Source);
    }

    [Fact]
    public void Reports_missing_required_and_bad_numbers_without_throwing()
    {
        var rec = JsonNode.Parse("""{ "carat": "heavy", "price": { "amount": null } }""")!;
        var d = Engine.ToCanonical(rec, ProfileA());
        Assert.Contains(d.MappingErrors, e => e.Contains("Stock Number is missing"));
        Assert.Contains(d.MappingErrors, e => e.Contains("'heavy' is not a valid number"));
        Assert.Contains(d.MappingErrors, e => e.Contains("Price is missing"));
        Assert.False(DiamondValidator.Validate(d));
    }

    [Fact]
    public void Outbound_builds_nested_destination_json()
    {
        var profile = new MappingProfile
        {
            Fields =
            [
                new(CanonicalFields.StockNumber, "diamond_code", true),
                new(CanonicalFields.Carat, "weight") { WriteAsString = true },
                new(CanonicalFields.Shape, "shape") { Transform = ValueTransform.ValueMap, ValueMap = new() { ["Round"] = "RD" } },
                new(CanonicalFields.FinalPrice, "price.amount", true),
                new(CanonicalFields.Currency, "price.currency") { DefaultValue = "USD" },
                new(CanonicalFields.Lab, "certs[0].lab"),
            ]
        };
        var d = new Diamond { StockNumber = "X1", Carat = 1.2m, Shape = "Round", Price = 1000m, Lab = "GIA" };
        d.ApplyMarkup(5m, MarkupSource.Common);
        var result = Engine.ToCompanyJson(d, profile);
        Assert.True(result.IsValid, string.Join(";", result.Errors));
        var json = result.Json;
        Assert.Equal("X1", json["diamond_code"]!.GetValue<string>());
        Assert.Equal("1.2", json["weight"]!.GetValue<string>());
        Assert.Equal("RD", json["shape"]!.GetValue<string>());
        Assert.Equal(1050m, json["price"]!["amount"]!.GetValue<decimal>());
        Assert.Equal("USD", json["price"]!["currency"]!.GetValue<string>());
        Assert.Equal("GIA", json["certs"]![0]!["lab"]!.GetValue<string>());
        Assert.Equal(["diamond_code", "weight", "shape", "price", "certs"], json.Select(kv => kv.Key).ToArray());
    }

    [Fact]
    public void Outbound_reports_required_field_missing()
    {
        var profile = new MappingProfile { Fields = [new(CanonicalFields.StockNumber, "id", true), new(CanonicalFields.FinalPrice, "price", true)] };
        var result = Engine.ToCompanyJson(new Diamond { StockNumber = "Y" }, profile);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Final Price is required"));
    }

    [Fact]
    public void Round_trip_company_a_to_company_b_shape_preserves_values()
    {
        var a = JsonNode.Parse("""{ "stock_no": "A9", "carat": 2.5, "price": { "amount": 9000 }, "shape": "RD" }""")!;
        var d = Engine.ToCanonical(a, ProfileA());
        var b = Engine.ToCompanyJson(d, new MappingProfile { Fields = [new(CanonicalFields.StockNumber, "code"), new(CanonicalFields.Carat, "weight"), new(CanonicalFields.Shape, "specs.shape"), new(CanonicalFields.Price, "cost")] });
        Assert.Equal("""{"code":"A9","weight":2.5,"specs":{"shape":"Round"},"cost":9000}""", b.Json.ToJsonString());
    }

    [Fact]
    public void Single_object_and_array_records_are_both_extracted()
    {
        Assert.Single(MappingEngine.ExtractRecords(JsonNode.Parse("""{"data":{"diamonds":{"stock_no":"1"}}}"""), "data.diamonds"));
        Assert.Equal(2, MappingEngine.ExtractRecords(JsonNode.Parse("""[{"a":1},{"a":2}]"""), "").Count);
        Assert.Empty(MappingEngine.ExtractRecords(JsonNode.Parse("""{"x":1}"""), "data.diamonds"));
    }

    [Fact]
    public void Measurement_adapter_splits_text_and_joins_it_back()
    {
        var profile = new MappingProfile { AdapterName = "MeasurementText", Fields = [new(CanonicalFields.StockNumber, "code")] };
        var d = Engine.ToCanonical(JsonNode.Parse("""{ "code": "B1", "dims": "7.10x5.20x3.30" }""")!, profile);
        Assert.Equal((7.10m, 5.20m, 3.30m), (d.Length!.Value, d.Width!.Value, d.Depth!.Value));
        Assert.False(d.AdditionalAttributes.ContainsKey("dims"));
        var outbound = Engine.ToCompanyJson(d, profile);
        Assert.Equal("7.10x5.20x3.30", outbound.Json["measurements"]!.GetValue<string>());
    }

    [Fact]
    public void Unknown_adapter_is_reported_not_executed()
    {
        var d = Engine.ToCanonical(JsonNode.Parse("{}")!, new MappingProfile { AdapterName = "Evil.Script" });
        Assert.Contains(d.MappingErrors, e => e.Contains("not available"));
    }

    [Fact]
    public void Extra_attributes_can_be_mapped()
    {
        var profile = new MappingProfile { Fields = [new("Extra:Girdle", "girdle"), new(CanonicalFields.StockNumber, "id")] };
        var d = Engine.ToCanonical(JsonNode.Parse("""{"id":"1","girdle":"Thin"}""")!, profile);
        Assert.Equal("Thin", d.AdditionalAttributes["Girdle"]);
        Assert.Equal("""{"girdle":"Thin","id":"1"}""", Engine.ToCompanyJson(d, profile).Json.ToJsonString());
    }

    [Theory]
    [InlineData("stock_no", "StockNumber")]
    [InlineData("Cert No", "CertificateNumber")]
    [InlineData("Depth %", "DepthPercentage")]
    [InlineData("Depth (mm)", "Depth")]
    [InlineData("Table %", "Table")]
    [InlineData("weight", "Carat")]
    [InlineData("Colour", "Color")]
    [InlineData("Final Price", "FinalPrice")]
    [InlineData("Unrelated Column", null)]
    public void Header_guessing_uses_names_and_synonyms(string header, string? expected) =>
        Assert.Equal(expected, CanonicalFields.Guess(header));
}

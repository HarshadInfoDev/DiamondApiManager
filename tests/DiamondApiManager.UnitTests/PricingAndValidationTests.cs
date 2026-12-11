using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Pricing;

namespace DiamondApiManager.UnitTests;

public class MarginTests
{
    [Fact]
    public void Five_percent_markup_on_1000_is_1050_and_original_is_untouched()
    {
        var d = new Diamond { StockNumber = "1", Price = 1000m, Currency = "USD" };
        d.ApplyMarkup(5m, MarkupSource.Common);
        Assert.Equal(1050.00m, d.FinalPrice);
        Assert.Equal(1000m, d.Price);
        Assert.Equal(5m, d.MarkupPercent);
        Assert.Equal(4.76m, d.ProfitMarginPercent); // profit margin ≠ markup
        Assert.Equal(50m, d.PriceDifference);
    }

    [Fact]
    public void Applying_markup_twice_does_not_compound()
    {
        var d = new Diamond { Price = 1000m };
        d.ApplyMarkup(5m, MarkupSource.Common);
        d.ApplyMarkup(5m, MarkupSource.Common);
        Assert.Equal(1050m, d.FinalPrice);
    }

    [Fact]
    public void Individual_markup_wins_over_common_unless_overwrite_requested()
    {
        var d = new Diamond { Price = 2000m };
        d.ApplyMarkup(10m, MarkupSource.Individual);
        Assert.False(d.ApplyMarkup(5m, MarkupSource.Common));
        Assert.Equal(2200m, d.FinalPrice);
        Assert.True(d.ApplyMarkup(5m, MarkupSource.Common, overwriteIndividual: true));
        Assert.Equal(2100m, d.FinalPrice);
        Assert.Equal(MarkupSource.Common, d.MarkupSource);
    }

    [Fact]
    public void Fixed_adjustment_manual_override_and_reset()
    {
        var d = new Diamond { Price = 1000m };
        d.ApplyMarkup(5m, MarkupSource.CompanyDefault);
        d.SetFixedAdjustment(25m);
        Assert.Equal(1075m, d.FinalPrice);
        d.SetManualFinalPrice(1234.567m);
        Assert.Equal(1234.57m, d.FinalPrice);
        d.SetManualFinalPrice(null);
        Assert.Equal(1075m, d.FinalPrice);
        d.ResetPricing();
        Assert.Equal(1000m, d.FinalPrice);
        Assert.False(d.HasPricingApplied);
        Assert.Null(d.MarkupPercent);
    }

    [Fact]
    public void Negative_adjustment_never_produces_negative_price()
    {
        var d = new Diamond { Price = 100m };
        d.SetFixedAdjustment(-500m);
        Assert.Equal(0m, d.FinalPrice);
        Assert.Throws<ArgumentOutOfRangeException>(() => d.SetManualFinalPrice(-1m));
    }

    [Theory]
    [InlineData("USD", 1234.565, 1234.57)]
    [InlineData("JPY", 1234.5, 1235)]
    [InlineData("KWD", 1.2345, 1.235)]
    public void Rounding_is_currency_aware(string currency, double value, double expected) =>
        Assert.Equal((decimal)expected, MarginCalculator.Round((decimal)value, currency));

    [Fact]
    public void Decimal_math_has_no_floating_point_drift()
    {
        // 0.1 + 0.2 style problem: with double, 1999.99 * 1.07 = 2139.9893000000003
        var final = MarginCalculator.ComputeFinalPrice(1999.99m, 7m, null, null, "USD");
        Assert.Equal(2139.99m, final);
        var sum = Enumerable.Repeat(0.1m, 10).Sum();
        Assert.Equal(1.0m, sum);
    }

    [Theory]
    [InlineData(20, 25)]
    [InlineData(50, 100)]
    [InlineData(0, 0)]
    public void Markup_needed_for_target_margin(decimal margin, decimal markup) =>
        Assert.Equal(markup, MarginCalculator.MarkupForTargetMargin(margin));

    [Fact]
    public void No_price_means_no_final_price()
    {
        var d = new Diamond();
        d.ApplyMarkup(5m, MarkupSource.Common);
        Assert.Null(d.FinalPrice);
        Assert.Null(d.ProfitMarginPercent);
    }
}

public class ValidationTests
{
    [Fact]
    public void Valid_diamond_passes()
    {
        var d = new Diamond { StockNumber = "S1", Carat = 1m, Price = 10m, Table = 57m, DepthPercentage = 61m, Currency = "USD" };
        Assert.True(DiamondValidator.Validate(d, ["StockNumber", "Carat"]));
    }

    [Fact]
    public void Invalid_values_are_reported_in_plain_language()
    {
        var d = new Diamond { Carat = 0m, Price = -1m, Table = 120m, Currency = "US Dollar" };
        Assert.False(DiamondValidator.Validate(d, ["Shape"]));
        Assert.Contains("Shape is required.", d.ValidationErrors);
        Assert.Contains("Stock Number or Diamond Code is required.", d.ValidationErrors);
        Assert.Contains(d.ValidationErrors, e => e.StartsWith("Carat must be"));
        Assert.Contains("Price cannot be negative.", d.ValidationErrors);
        Assert.Contains(d.ValidationErrors, e => e.StartsWith("Table %"));
        Assert.Contains(d.ValidationErrors, e => e.StartsWith("Currency must be"));
    }

    [Fact]
    public void Mapping_errors_are_kept_by_validation()
    {
        var d = new Diamond { StockNumber = "1" };
        d.MappingErrors.Add("Carat: 'x' is not a valid number.");
        Assert.False(DiamondValidator.Validate(d));
        Assert.Contains("Carat: 'x' is not a valid number.", d.ValidationErrors);
    }
}

public class CompanyConfigurationTests
{
    [Fact]
    public void Company_requires_name_and_safe_code()
    {
        Assert.Contains("Company name is required.", new Company { Code = "X" }.Validate());
        Assert.Contains(new Company { Name = "N", Code = "a b" }.Validate(), e => e.Contains("code may only contain"));
        Assert.Empty(new Company { Name = "N", Code = "ABC-1" }.Validate());
    }

    [Fact]
    public void Company_may_have_only_get_or_only_post()
    {
        var getOnly = new Company { Name = "G", Code = "G", GetApi = new ApiEndpointConfig { EndpointUrl = "https://example.test/x" } };
        Assert.True(getOnly.HasGet);
        Assert.False(getOnly.HasPost);
        Assert.Empty(getOnly.Validate());
    }

    [Fact]
    public void Endpoint_validation_catches_bad_url_oauth_and_duplicate_mapping()
    {
        var cfg = new ApiEndpointConfig
        {
            EndpointUrl = "ftp://nope",
            Auth = new AuthSettings { Type = AuthType.OAuth2ClientCredentials },
            Mapping = new() { Fields = [new("Carat", "a"), new("carat", "b")] }
        };
        var errors = cfg.Validate();
        Assert.Contains(errors, e => e.Contains("Endpoint URL"));
        Assert.Contains(errors, e => e.Contains("token URL"));
        Assert.Contains(errors, e => e.Contains("client ID"));
        Assert.Contains(errors, e => e.Contains("mapped more than once"));
    }

    [Fact]
    public void Secret_keys_never_contain_values()
    {
        var id = Guid.NewGuid();
        Assert.Equal($"{id:N}:Get:apiKey", SecretKeys.For(id, ApiDirection.Get, SecretKeys.ApiKey));
    }
}

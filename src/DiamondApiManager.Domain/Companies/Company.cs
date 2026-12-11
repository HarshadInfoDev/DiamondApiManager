namespace DiamondApiManager.Domain.Companies;

/// <summary>An external diamond company we exchange inventory with.</summary>
public sealed class Company
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? ContactInfo { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsFavorite { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>Optional default markup % applied to diamonds downloaded from this company.</summary>
    public decimal? DefaultMarkupPercent { get; set; }

    /// <summary>Currency the company's prices are expressed in when the API does not say.</summary>
    public string DefaultCurrency { get; set; } = "USD";

    /// <summary>GET (download) API. Null when the company does not provide one.</summary>
    public ApiEndpointConfig? GetApi { get; set; }

    /// <summary>POST (upload) API. Null when the company does not provide one.</summary>
    public ApiEndpointConfig? PostApi { get; set; }

    public bool HasGet => GetApi is not null && !string.IsNullOrWhiteSpace(GetApi.EndpointUrl);
    public bool HasPost => PostApi is not null && !string.IsNullOrWhiteSpace(PostApi.EndpointUrl);

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Name)) errors.Add("Company name is required.");
        if (string.IsNullOrWhiteSpace(Code)) errors.Add("Company code is required.");
        else if (Code.Any(c => !(char.IsLetterOrDigit(c) || c is '-' or '_')))
            errors.Add("Company code may only contain letters, digits, '-' and '_'.");
        if (DefaultMarkupPercent is < -100 or > 1000)
            errors.Add("Default markup must be between -100% and 1000%.");
        if (GetApi is not null && !string.IsNullOrWhiteSpace(GetApi.EndpointUrl))
            errors.AddRange(GetApi.Validate().Select(e => "GET API: " + e));
        if (PostApi is not null && !string.IsNullOrWhiteSpace(PostApi.EndpointUrl))
            errors.AddRange(PostApi.Validate().Select(e => "POST API: " + e));
        return errors;
    }
}

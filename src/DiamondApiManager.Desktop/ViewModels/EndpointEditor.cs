using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Common;
using DiamondApiManager.Application.Download;
using DiamondApiManager.Domain.Companies;

namespace DiamondApiManager.Desktop.ViewModels;

public sealed partial class FilterRow : ObservableObject
{
    public SearchFilterKind Kind { get; init; }
    public string Label => DownloadService.FilterLabel(Kind);
    [ObservableProperty] private string? _queryParam;
}

/// <summary>Edits one endpoint (GET or POST). Works on a copy; nothing is saved until the page's Save.</summary>
public sealed partial class EndpointEditor : ObservableObject
{
    private readonly ISecretStore _secrets;
    private readonly Guid _companyId;

    public ApiDirection Direction { get; }
    public bool IsGet => Direction == ApiDirection.Get;
    public bool IsPost => Direction == ApiDirection.Post;
    public ApiEndpointConfig Config { get; }

    [ObservableProperty] private bool _enabled;

    public ObservableCollection<KeyValueItem> Headers { get; }
    public ObservableCollection<KeyValueItem> QueryParameters { get; }
    public ObservableCollection<KeyValueItem> EnvelopeFields { get; }
    public ObservableCollection<FilterRow> Filters { get; }

    public static AuthType[] AuthTypes { get; } = Enum.GetValues<AuthType>();
    public static ApiKeyLocation[] ApiKeyLocations { get; } = Enum.GetValues<ApiKeyLocation>();
    public static PaginationMode[] PaginationModes { get; } = Enum.GetValues<PaginationMode>();
    public static PayloadMode[] PayloadModes { get; } = Enum.GetValues<PayloadMode>();
    public static string[] Methods { get; } = ["GET", "POST", "PUT", "PATCH"];

    // Secrets: never loaded into the UI. New values are typed here and stored encrypted on save.
    [ObservableProperty] private string _newApiKey = string.Empty;
    [ObservableProperty] private string _newBearerToken = string.Empty;
    [ObservableProperty] private string _newPassword = string.Empty;
    [ObservableProperty] private string _newClientSecret = string.Empty;
    private readonly HashSet<string> _clearRequested = [];

    public EndpointEditor(ApiDirection direction, Guid companyId, ApiEndpointConfig? existing, ISecretStore secrets)
    {
        Direction = direction;
        _companyId = companyId;
        _secrets = secrets;
        Enabled = existing is not null && !string.IsNullOrWhiteSpace(existing.EndpointUrl);
        Config = existing is not null ? JsonDefaults.DeepClone(existing) : new ApiEndpointConfig { HttpMethod = direction == ApiDirection.Get ? "GET" : "POST" };
        Headers = new(Config.Headers.Select(h => new KeyValueItem(h.Key, h.Value)));
        QueryParameters = new(Config.QueryParameters.Select(h => new KeyValueItem(h.Key, h.Value)));
        EnvelopeFields = new(Config.Payload.EnvelopeFields.Select(h => new KeyValueItem(h.Key, h.Value)));
        Filters = new(Enum.GetValues<SearchFilterKind>().Select(k => new FilterRow
        {
            Kind = k,
            QueryParam = Config.Filters.FirstOrDefault(f => f.Filter == k)?.QueryParam
        }));
        _successCodesText = string.Join(", ", Config.Payload.SuccessStatusCodes);
    }

    public string EndpointUrl { get => Config.EndpointUrl; set { Config.EndpointUrl = value?.Trim() ?? ""; OnPropertyChanged(); } }

    public AuthType AuthType
    {
        get => Config.Auth.Type;
        set
        {
            Config.Auth.Type = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowApiKey));
            OnPropertyChanged(nameof(ShowBearer));
            OnPropertyChanged(nameof(ShowBasic));
            OnPropertyChanged(nameof(ShowOAuth));
        }
    }
    public bool ShowApiKey => AuthType == AuthType.ApiKey;
    public bool ShowBearer => AuthType == AuthType.BearerToken;
    public bool ShowBasic => AuthType == AuthType.Basic;
    public bool ShowOAuth => AuthType == AuthType.OAuth2ClientCredentials;

    public PaginationMode PaginationMode
    {
        get => Config.Pagination.Mode;
        set
        {
            Config.Pagination.Mode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowPageNumber));
            OnPropertyChanged(nameof(ShowOffset));
            OnPropertyChanged(nameof(ShowNextLink));
            OnPropertyChanged(nameof(ShowPageSize));
        }
    }
    public bool ShowPageNumber => PaginationMode == PaginationMode.PageNumber;
    public bool ShowOffset => PaginationMode == PaginationMode.OffsetLimit;
    public bool ShowNextLink => PaginationMode == PaginationMode.NextLink;
    public bool ShowPageSize => PaginationMode != PaginationMode.None;

    public PayloadMode PayloadMode
    {
        get => Config.Payload.Mode;
        set
        {
            Config.Payload.Mode = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ShowEnvelope));
            OnPropertyChanged(nameof(ShowBatch));
        }
    }
    public bool ShowEnvelope => PayloadMode == PayloadMode.Envelope;
    public bool ShowBatch => PayloadMode != PayloadMode.SingleObject;

    [ObservableProperty] private string _successCodesText;

    // ---- stored secret indicators ----
    private string Key(string name) => SecretKeys.For(_companyId, Direction, name);
    public bool HasApiKey => !_clearRequested.Contains(SecretKeys.ApiKey) && _secrets.Has(Key(SecretKeys.ApiKey));
    public bool HasBearerToken => !_clearRequested.Contains(SecretKeys.BearerToken) && _secrets.Has(Key(SecretKeys.BearerToken));
    public bool HasPassword => !_clearRequested.Contains(SecretKeys.Password) && _secrets.Has(Key(SecretKeys.Password));
    public bool HasClientSecret => !_clearRequested.Contains(SecretKeys.ClientSecret) && _secrets.Has(Key(SecretKeys.ClientSecret));

    [RelayCommand]
    private void ClearSecret(string name)
    {
        _clearRequested.Add(name);
        RefreshSecretFlags();
    }

    private void RefreshSecretFlags()
    {
        OnPropertyChanged(nameof(HasApiKey));
        OnPropertyChanged(nameof(HasBearerToken));
        OnPropertyChanged(nameof(HasPassword));
        OnPropertyChanged(nameof(HasClientSecret));
    }

    [RelayCommand] private void AddHeader() => Headers.Add(new KeyValueItem());
    [RelayCommand] private void RemoveHeader(KeyValueItem? item) { if (item is not null) Headers.Remove(item); }
    [RelayCommand] private void AddQuery() => QueryParameters.Add(new KeyValueItem());
    [RelayCommand] private void RemoveQuery(KeyValueItem? item) { if (item is not null) QueryParameters.Remove(item); }
    [RelayCommand] private void AddEnvelopeField() => EnvelopeFields.Add(new KeyValueItem());
    [RelayCommand] private void RemoveEnvelopeField(KeyValueItem? item) { if (item is not null) EnvelopeFields.Remove(item); }

    /// <summary>Copies the UI state into <see cref="Config"/>. Returns validation errors (empty when OK).</summary>
    public List<string> Apply()
    {
        var errors = new List<string>();
        Config.Headers = Headers.Where(h => !string.IsNullOrWhiteSpace(h.Key)).Select(h => new KeyValueItem(h.Key.Trim(), h.Value ?? "")).ToList();
        Config.QueryParameters = QueryParameters.Where(h => !string.IsNullOrWhiteSpace(h.Key)).Select(h => new KeyValueItem(h.Key.Trim(), h.Value ?? "")).ToList();
        Config.Payload.EnvelopeFields = EnvelopeFields.Where(h => !string.IsNullOrWhiteSpace(h.Key)).Select(h => new KeyValueItem(h.Key.Trim(), h.Value ?? "")).ToList();
        Config.Filters = Filters.Where(f => !string.IsNullOrWhiteSpace(f.QueryParam)).Select(f => new FilterParameter { Filter = f.Kind, QueryParam = f.QueryParam!.Trim() }).ToList();

        var codes = new List<int>();
        foreach (var part in (SuccessCodesText ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var c) && c is >= 100 and < 600) codes.Add(c);
            else errors.Add($"'{part}' is not a valid HTTP status code.");
        }
        Config.Payload.SuccessStatusCodes = codes;

        foreach (var h in Config.Headers.Where(h => Infrastructure.Security.Sanitizer.IsSensitiveName(h.Key) && h.Value.Length > 0))
            errors.Add($"Header '{h.Key}' looks like a credential. Put credentials in the Authentication section so they are encrypted, not in custom headers.");

        if (Enabled) errors.AddRange(Config.Validate());
        return errors;
    }

    /// <summary>Writes typed secrets (encrypted) and processes "clear" requests. Call after a successful company save.</summary>
    public void PersistSecrets()
    {
        foreach (var name in _clearRequested) _secrets.Set(Key(name), null);
        _clearRequested.Clear();
        Store(SecretKeys.ApiKey, NewApiKey);
        Store(SecretKeys.BearerToken, NewBearerToken);
        Store(SecretKeys.Password, NewPassword);
        Store(SecretKeys.ClientSecret, NewClientSecret);
        NewApiKey = NewBearerToken = NewPassword = NewClientSecret = string.Empty;
        RefreshSecretFlags();
    }

    private void Store(string name, string value)
    {
        if (!string.IsNullOrEmpty(value)) _secrets.Set(Key(name), value.Trim());
    }

    /// <summary>Copies authentication settings and stored secrets from another endpoint.</summary>
    public void CopyAuthFrom(EndpointEditor other)
    {
        AuthType = other.AuthType;
        Config.Auth.ApiKeyName = other.Config.Auth.ApiKeyName;
        Config.Auth.ApiKeyLocation = other.Config.Auth.ApiKeyLocation;
        Config.Auth.Username = other.Config.Auth.Username;
        Config.Auth.ClientId = other.Config.Auth.ClientId;
        Config.Auth.TokenUrl = other.Config.Auth.TokenUrl;
        Config.Auth.Scope = other.Config.Auth.Scope;
        foreach (var name in new[] { SecretKeys.ApiKey, SecretKeys.BearerToken, SecretKeys.Password, SecretKeys.ClientSecret })
        {
            var typed = name switch
            {
                SecretKeys.ApiKey => other.NewApiKey,
                SecretKeys.BearerToken => other.NewBearerToken,
                SecretKeys.Password => other.NewPassword,
                _ => other.NewClientSecret
            };
            var value = !string.IsNullOrEmpty(typed) ? typed : _secrets.Get(SecretKeys.For(_companyId, other.Direction, name));
            if (string.IsNullOrEmpty(value)) continue;
            switch (name)
            {
                case SecretKeys.ApiKey: NewApiKey = value; break;
                case SecretKeys.BearerToken: NewBearerToken = value; break;
                case SecretKeys.Password: NewPassword = value; break;
                default: NewClientSecret = value; break;
            }
        }
        OnPropertyChanged(nameof(Config));
    }
}

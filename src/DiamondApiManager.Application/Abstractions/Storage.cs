using DiamondApiManager.Domain.Companies;

namespace DiamondApiManager.Application.Abstractions;

/// <summary>Local folders used by the application.</summary>
public interface IAppPaths
{
    string DataRoot { get; }
    string CompaniesDir { get; }
    string SettingsDir { get; }
    string HistoryDir { get; }
    string UploadsDir { get; }
    string LogsDir { get; }
    string TemplatesDir { get; }
    string ExportsDir { get; }
    string BackupsDir { get; }
    void EnsureCreated();
}

public interface ICompanyRepository
{
    Task<IReadOnlyList<Company>> GetAllAsync(CancellationToken ct = default);
    Task<Company?> GetAsync(Guid id, CancellationToken ct = default);
    /// <summary>Saves atomically; keeps a .bak of the previous version.</summary>
    Task SaveAsync(Company company, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
    /// <summary>Drops the in-memory cache (e.g. after a restore).</summary>
    void Reload();
    /// <summary>Files that could not be read and were set aside (shown to the user once).</summary>
    IReadOnlyList<string> RecoveryMessages { get; }
}

/// <summary>Encrypted storage for passwords, API keys, tokens and client secrets.</summary>
public interface ISecretStore
{
    string? Get(string key);
    /// <summary>Stores (or removes when null/empty) a secret. Persisted immediately, encrypted.</summary>
    void Set(string key, string? value);
    bool Has(string key);
    void RemoveAllForCompany(Guid companyId);
    /// <summary>All decrypted values currently held, used only to mask them out of logs.</summary>
    IReadOnlyCollection<string> KnownValues { get; }
    IReadOnlyDictionary<string, string> ExportAll();
    void ImportAll(IReadOnlyDictionary<string, string> secrets, bool replace);
    void Reload();
}

/// <summary>Replaces credentials in text that is shown or stored; the rest of the text stays readable.</summary>
public interface ISecretMasker
{
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    string? Mask(string? text);

    /// <summary>A masker with the credentials of this moment, read once. For masking many texts in a row.</summary>
    ISecretMasker Snapshot();
}

public sealed class SavedSearch
{
    public string Name { get; set; } = string.Empty;
    public Guid? CompanyId { get; set; }
    public SearchCriteria Criteria { get; set; } = new();
}

public sealed class AppSettings
{
    public string Theme { get; set; } = "Light";
    public decimal? LastCommonMarkupPercent { get; set; }
    public int HistoryRetentionDays { get; set; } = 180;
    public string? LastExportFolder { get; set; }
    public string? LastImportFolder { get; set; }
    public DateTimeOffset? LastBackupAt { get; set; }
    public bool ConfirmBeforeUpload { get; set; } = true;
    public List<SavedSearch> SavedSearches { get; set; } = [];
    public bool FirstRunCompleted { get; set; }
}

public interface ISettingsStore
{
    AppSettings Current { get; }
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
    void Reload();
}

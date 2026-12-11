namespace DiamondApiManager.Application.Abstractions;

public sealed record BackupResult(string Path, int Companies, bool SecretsIncluded);

public sealed record RestoreResult(bool Success, string Message, int Companies, bool SecretsRestored, string? SafetyBackupPath);

public sealed record ConfigImportResult(int Added, int Updated, int Skipped, bool SecretsImported, IReadOnlyList<string> Messages);

public interface IBackupService
{
    /// <summary>
    /// Zips companies, settings, history and templates. Secrets are included only when a password is given,
    /// encrypted with AES-256-GCM using a key derived from that password.
    /// </summary>
    Task<BackupResult> CreateBackupAsync(string zipPath, string? password, CancellationToken ct = default);

    /// <summary>Restores a backup. Current data is first saved to an automatic safety backup.</summary>
    Task<RestoreResult> RestoreAsync(string zipPath, string? password, CancellationToken ct = default);

    /// <summary>Peeks into a backup: whether it contains encrypted secrets (so the UI can ask for the password).</summary>
    Task<bool> BackupHasSecretsAsync(string zipPath, CancellationToken ct = default);

    /// <summary>Exports company configurations (with mappings) to a JSON file. Secrets only with a password.</summary>
    Task ExportConfigurationAsync(string path, IReadOnlyList<Guid> companyIds, string? password, CancellationToken ct = default);

    Task<ConfigImportResult> ImportConfigurationAsync(string path, string? password, bool overwriteExisting, CancellationToken ct = default);
}

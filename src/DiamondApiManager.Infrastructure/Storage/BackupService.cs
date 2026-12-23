using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Common;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace DiamondApiManager.Infrastructure.Storage;

public sealed class BackupService(
    IAppPaths paths,
    ICompanyRepository companies,
    ISecretStore secrets,
    ISettingsStore settings,
    IApiHistoryStore history,
    ILogger<BackupService> logger) : IBackupService
{
    private const string ManifestName = "manifest.json";
    private const string EncryptedSecretsName = "secrets.enc";
    private const string DpapiSecretsName = "Settings/secrets.dat";
    private const string BackupFormat = "DiamondApiManager.Backup";
    private const string ConfigFormat = "DiamondApiManager.Configuration";

    private sealed class Manifest
    {
        public string Format { get; set; } = BackupFormat;
        public int Version { get; set; } = 1;
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
        public string AppVersion { get; set; } = typeof(BackupService).Assembly.GetName().Version?.ToString() ?? "1.0";
        public int Companies { get; set; }
        public bool PasswordProtectedSecrets { get; set; }
        public bool DpapiSecrets { get; set; }
    }

    private sealed class ConfigFile
    {
        public string Format { get; set; } = ConfigFormat;
        public int Version { get; set; } = 1;
        public DateTimeOffset ExportedAt { get; set; } = DateTimeOffset.Now;
        public List<Company> Companies { get; set; } = [];
        public string? EncryptedSecrets { get; set; }
    }

    public Task<BackupResult> CreateBackupAsync(string zipPath, string? password, CancellationToken ct = default) =>
        CreateAsync(zipPath, password, includeDpapiSecrets: false, ct);

    private async Task<BackupResult> CreateAsync(string zipPath, string? password, bool includeDpapiSecrets, CancellationToken ct)
    {
        var list = await companies.GetAllAsync(ct).ConfigureAwait(false);
        var withSecrets = !string.IsNullOrEmpty(password);
        await Task.Run(() =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(zipPath))!);
            var tmp = zipPath + ".tmp";
            File.Delete(tmp); // left over from an interrupted backup
            using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
            {
                AddFolder(zip, paths.CompaniesDir, "Companies", f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase), recursive: false);
                AddFile(zip, Path.Combine(paths.SettingsDir, "settings.json"), "Settings/settings.json");
                AddFolder(zip, paths.HistoryDir, "History", f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase), recursive: true);
                AddFolder(zip, paths.TemplatesDir, "Templates", _ => true, recursive: true);
                if (withSecrets)
                {
                    var json = JsonSerializer.Serialize(secrets.ExportAll(), JsonDefaults.Compact);
                    WriteEntry(zip, EncryptedSecretsName, PasswordCrypto.Encrypt(json, password!));
                }
                if (includeDpapiSecrets) AddFile(zip, Path.Combine(paths.SettingsDir, "secrets.dat"), DpapiSecretsName);
                WriteEntry(zip, ManifestName, JsonSerializer.Serialize(new Manifest
                {
                    Companies = list.Count,
                    PasswordProtectedSecrets = withSecrets,
                    DpapiSecrets = includeDpapiSecrets
                }, JsonDefaults.Options));
            }
            File.Move(tmp, zipPath, overwrite: true);
        }, ct).ConfigureAwait(false);

        if (!includeDpapiSecrets)
        {
            var s = settings.Current;
            s.LastBackupAt = DateTimeOffset.Now;
            await settings.SaveAsync(s, ct).ConfigureAwait(false);
            await history.AddAsync(new ApiHistoryEntry
            {
                Category = HistoryCategory.Backup,
                Status = HistoryStatus.Success,
                RecordCount = list.Count,
                Message = $"Backup created: {Path.GetFileName(zipPath)} ({list.Count} companies, credentials {(withSecrets ? "included, password-protected" : "not included")})."
            }, ct).ConfigureAwait(false);
        }
        logger.LogInformation("Backup written to {Path}", zipPath);
        return new BackupResult(zipPath, list.Count, withSecrets);
    }

    public Task<bool> BackupHasSecretsAsync(string zipPath, CancellationToken ct = default) => Task.Run(() =>
    {
        using var zip = ZipFile.OpenRead(zipPath);
        return zip.GetEntry(EncryptedSecretsName) is not null;
    }, ct);

    public async Task<RestoreResult> RestoreAsync(string zipPath, string? password, CancellationToken ct = default)
    {
        // 1. Validate before touching anything.
        Manifest? manifest;
        string? secretsJson = null;
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var m = zip.GetEntry(ManifestName) ?? throw new InvalidDataException("This file is not a Diamond API Manager backup (no manifest).");
            manifest = JsonSerializer.Deserialize<Manifest>(ReadEntry(m), JsonDefaults.Options);
            if (manifest is null || manifest.Format != BackupFormat) throw new InvalidDataException("This file is not a Diamond API Manager backup.");
            if (manifest.Version > 1) throw new InvalidDataException("This backup was made by a newer version of the application.");
            foreach (var e in zip.Entries.Where(e => e.FullName.StartsWith("Companies/", StringComparison.Ordinal) && e.FullName.EndsWith(".json", StringComparison.Ordinal)))
                _ = JsonSerializer.Deserialize<Company>(ReadEntry(e), JsonDefaults.Options) ?? throw new InvalidDataException($"Damaged company file in backup: {e.Name}");
            if (zip.GetEntry(EncryptedSecretsName) is { } se && !string.IsNullOrEmpty(password))
                secretsJson = PasswordCrypto.Decrypt(ReadEntry(se), password);
        }
        catch (CryptographicException ex)
        {
            return new RestoreResult(false, ex.Message, 0, false, null);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException)
        {
            return new RestoreResult(false, ex.Message, 0, false, null);
        }

        // 2. Safety backup of the current state (credentials stay DPAPI-encrypted, usable only by this Windows user).
        var safety = Path.Combine(paths.BackupsDir, $"auto-before-restore-{DateTime.Now:yyyyMMdd-HHmmss-fff}.zip");
        try
        {
            paths.EnsureCreated();
            await CreateAsync(safety, null, includeDpapiSecrets: true, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Safety backup before the restore failed");
            try { File.Delete(safety + ".tmp"); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* only an unfinished copy */ }
            return new RestoreResult(false, "The restore did not start. " + (ex is FileInUseException
                ? ex.Message.Replace($" ({ex.InnerException?.Message})", "") // the message without Windows' own wording
                : $"Nothing was changed, because the safety copy of your current data could not be made: {ex.Message}"), 0, false, null);
        }

        // 3. Replace data: all or nothing.
        var restoredCompanies = 0;
        var secretsRestored = false;
        var secretsKept = false;
        var secretsRemovedFor = new List<string>();
        try
        {
            companies.Reload(); // another window may have changed them
            var before = await companies.GetAllAsync(ct).ConfigureAwait(false);
            await Task.Run(() =>
            {
                using var restore = RestoreTransaction.Begin(paths.DataRoot);
                var files = new List<string>();
                var restored = new List<Company>();
                using (var zip = ZipFile.OpenRead(zipPath))
                    foreach (var e in zip.Entries)
                    {
                        if (e.FullName.EndsWith('/') || e.FullName is ManifestName or EncryptedSecretsName) continue;
                        if (SafeTarget(e.FullName) is not { } file) continue;
                        var isCompany = e.FullName.StartsWith("Companies/", StringComparison.Ordinal);
                        if (isCompany && !e.FullName.EndsWith(".json", StringComparison.Ordinal)) continue; // never in a real backup, and not checked above
                        e.ExtractToFile(restore.Stage(file), overwrite: true);
                        files.Add(file);
                        if (!isCompany) continue;
                        restoredCompanies++;
                        if (JsonSerializer.Deserialize<Company>(File.ReadAllText(restore.Stage(file)), JsonDefaults.Options) is not { } c) continue;
                        restored.Add(c);
                        if (ForgetHttpConsent(c)) File.WriteAllText(restore.Stage(file), JsonSerializer.Serialize(c, JsonDefaults.Options));
                    }

                using var ledgerLock = JsonUploadLedger.AcquireFileLock(paths);
                var ledger = Path.Combine("History", JsonUploadLedger.FileName);
                if (files.Contains(ledger)) JsonUploadLedger.MergeInto(restore.Stage(ledger), Path.Combine(paths.DataRoot, ledger));

                // Companies that are not in the backup disappear; other folders keep their additional files.
                files.AddRange(Directory.GetFiles(paths.CompaniesDir, "*.json*").Select(f => Path.GetRelativePath(paths.DataRoot, f)));

                Dictionary<string, string>? newSecrets = null; // null: secrets.dat stays, or comes from the backup as it is
                secretsRestored = secretsJson is not null || files.Contains(Path.Combine("Settings", "secrets.dat"));
                if (secretsJson is not null) newSecrets = JsonSerializer.Deserialize<Dictionary<string, string>>(secretsJson, JsonDefaults.Compact) ?? [];
                else if (!secretsRestored)
                {
                    // The credentials saved here stay, but only for the servers they were entered for.
                    secrets.Reload();
                    var saved = secrets.ExportAll().ToDictionary(kv => kv.Key, kv => kv.Value);
                    foreach (var c in restored)
                        foreach (var d in new[] { ApiDirection.Get, ApiDirection.Post })
                        {
                            if (!GoesToAnotherServer(ApiOf(before.FirstOrDefault(b => b.Id == c.Id), d), ApiOf(c, d))) continue;
                            var foreign = saved.Keys.Where(k => BelongsTo(k, c.Id, d)).ToList();
                            foreach (var k in foreign) saved.Remove(k);
                            if (foreign.Count > 0) secretsRemovedFor.Add($"'{c.Name}' ({(d == ApiDirection.Get ? "download" : "upload")})");
                        }
                    secretsKept = restored.Any(c => saved.Keys.Any(k => BelongsTo(k, c.Id, ApiDirection.Get) || BelongsTo(k, c.Id, ApiDirection.Post)));
                    if (secretsRemovedFor.Count > 0) newSecrets = saved;
                }
                // Also the older copy, which would be used if the new file could not be read.
                if (secretsRestored || newSecrets is not null) files.AddRange([DpapiSecretsName, DpapiSecretsName + ".bak"]);
                try
                {
                    restore.Apply(files.Select(f => f.Replace('/', Path.DirectorySeparatorChar)));
                    ReloadAll();
                    if (newSecrets is not null) secrets.ImportAll(newSecrets, replace: true);
                    restore.Commit();
                }
                catch
                {
                    restore.RollBack();
                    throw;
                }
                finally { ReloadAll(); }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Restore failed");
            var state = File.Exists(Path.Combine(paths.DataRoot, ".restore", "journal.json"))
                ? "The restore failed and could not be undone completely. Restart the application to finish undoing it."
                : "The restore failed. Your data was put back as it was before.";
            return new RestoreResult(false, $"{state} ({ex.Message})", 0, false, safety);
        }

        var msg = $"Restored {restoredCompanies} companies from {Path.GetFileName(zipPath)}. " +
                  (secretsRestored ? "Credentials were restored." :
                      (manifest.PasswordProtectedSecrets ? "The credentials in the backup were NOT restored (no password given)." : "The backup contains no credentials.") +
                      (secretsKept ? " Credentials saved on this computer were kept for servers that did not change." : "") +
                      (secretsRemovedFor.Count > 0 ? $" Saved credentials were removed for {string.Join(", ", secretsRemovedFor)}, because the backup uses a server they were not entered for." : "") +
                      (secretsKept && secretsRemovedFor.Count == 0 ? "" : " Enter missing credentials in API Configuration."));
        await history.AddAsync(new ApiHistoryEntry { Category = HistoryCategory.Backup, Status = HistoryStatus.Success, RecordCount = restoredCompanies, Message = msg }, ct).ConfigureAwait(false);
        logger.LogInformation("Restore complete from {Path}", zipPath);
        return new RestoreResult(true, msg, restoredCompanies, secretsRestored, safety);
    }

    public async Task ExportConfigurationAsync(string path, IReadOnlyList<Guid> companyIds, string? password, CancellationToken ct = default)
    {
        var all = await companies.GetAllAsync(ct).ConfigureAwait(false);
        var selected = all.Where(c => companyIds.Count == 0 || companyIds.Contains(c.Id)).ToList();
        var file = new ConfigFile { Companies = selected };
        if (!string.IsNullOrEmpty(password))
        {
            var ids = selected.Select(c => c.Id.ToString("N")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var subset = secrets.ExportAll().Where(kv => ids.Contains(kv.Key.Split(':')[0])).ToDictionary(kv => kv.Key, kv => kv.Value);
            file.EncryptedSecrets = PasswordCrypto.Encrypt(JsonSerializer.Serialize(subset, JsonDefaults.Compact), password);
        }
        await Task.Run(() => AtomicFile.WriteJson(path, file), ct).ConfigureAwait(false);
    }

    public async Task<ConfigImportResult> ImportConfigurationAsync(string path, string? password, bool overwriteExisting, CancellationToken ct = default)
    {
        ConfigFile? file;
        try { file = JsonSerializer.Deserialize<ConfigFile>(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false), JsonDefaults.Options); }
        catch (JsonException ex) { return new ConfigImportResult(0, 0, 0, false, [$"The file is not valid JSON: {ex.Message}"]); }
        if (file is null || file.Format != ConfigFormat)
            return new ConfigImportResult(0, 0, 0, false, ["This file is not a Diamond API Manager configuration export."]);

        Dictionary<string, string>? importedSecrets = null;
        var messages = new List<string>();
        if (!string.IsNullOrEmpty(file.EncryptedSecrets))
        {
            if (string.IsNullOrEmpty(password)) messages.Add("The file contains password-protected credentials; they were not imported because no password was given.");
            else
            {
                try { importedSecrets = JsonSerializer.Deserialize<Dictionary<string, string>>(PasswordCrypto.Decrypt(file.EncryptedSecrets, password), JsonDefaults.Compact); }
                catch (CryptographicException ex) { return new ConfigImportResult(0, 0, 0, false, [ex.Message]); }
            }
        }

        var existing = await companies.GetAllAsync(ct).ConfigureAwait(false);
        int added = 0, updated = 0, skipped = 0;
        foreach (var c in file.Companies)
        {
            ForgetHttpConsent(c);
            var match = existing.FirstOrDefault(e => e.Id == c.Id) ?? existing.FirstOrDefault(e => string.Equals(e.Code, c.Code, StringComparison.OrdinalIgnoreCase));
            var originalId = c.Id;
            if (match is not null)
            {
                if (!overwriteExisting) { skipped++; messages.Add($"Skipped '{c.Name}' – a company with the same code already exists."); continue; }
                c.Id = match.Id;
                c.CreatedAt = match.CreatedAt;
            }
            var errors = c.Validate();
            if (errors.Count > 0) { skipped++; messages.Add($"Skipped '{c.Name}': {string.Join(" ", errors)}"); continue; }

            var own = new Dictionary<string, string>();
            foreach (var (k, v) in (importedSecrets ?? []).Where(kv => kv.Key.StartsWith(originalId.ToString("N") + ":", StringComparison.OrdinalIgnoreCase)))
                own[c.Id.ToString("N") + k[32..]] = v;
            // Credentials saved here belong to the servers they were entered for: a file must not send them somewhere else.
            var moved = new[] { ApiDirection.Get, ApiDirection.Post }.Where(d => GoesToAnotherServer(ApiOf(match, d), ApiOf(c, d))).ToList();
            var foreign = secrets.ExportAll().Where(kv => moved.Any(d => BelongsTo(kv.Key, c.Id, d))).ToList();
            try
            {
                foreach (var (k, _) in foreign) secrets.Set(k, null); // before the new address is saved
                await companies.SaveAsync(c, ct).ConfigureAwait(false);
            }
            catch
            {
                foreach (var (k, v) in foreign) secrets.Set(k, v);
                throw;
            }
            if (match is null) added++; else updated++;
            foreach (var (k, v) in own) secrets.Set(k, v);

            var missing = moved.Where(d => foreign.Any(kv => BelongsTo(kv.Key, c.Id, d)) && !own.Keys.Any(k => BelongsTo(k, c.Id, d)))
                .Select(d => d == ApiDirection.Get ? "download" : "upload").ToList();
            if (missing.Count > 0)
                messages.Add($"'{c.Name}' now uses a different server for its {string.Join(" and ", missing)} API, so the saved credentials were removed. Enter them again in API Configuration.");
        }
        messages.Insert(0, $"{added} added, {updated} updated, {skipped} skipped.");
        await history.AddAsync(new ApiHistoryEntry { Category = HistoryCategory.Backup, Status = HistoryStatus.Success, RecordCount = added + updated, Message = "Configuration imported: " + messages[0] }, ct).ConfigureAwait(false);
        return new ConfigImportResult(added, updated, skipped, importedSecrets is not null, messages);
    }

    /// <summary>Consent to unencrypted connections is given on this computer, never by a file. Returns true when there was any.</summary>
    private static bool ForgetHttpConsent(Company company)
    {
        var any = false;
        foreach (var api in new[] { company.GetApi, company.PostApi })
        {
            if (api is null) continue;
            any |= api.InsecureHttpAllowedFor is { Count: > 0 };
            api.InsecureHttpAllowedFor = [];
        }
        return any;
    }

    private static ApiEndpointConfig? ApiOf(Company? company, ApiDirection direction) => direction == ApiDirection.Get ? company?.GetApi : company?.PostApi;

    private static bool BelongsTo(string secretKey, Guid companyId, ApiDirection direction) =>
        secretKey.StartsWith(SecretKeys.For(companyId, direction, ""), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when the API, test or token address of <paramref name="after"/> is on another server (scheme, host or port) than before.
    /// An address that is new counts as unchanged on the server of the API itself.
    /// </summary>
    private static bool GoesToAnotherServer(ApiEndpointConfig? before, ApiEndpointConfig? after)
    {
        var api = Server(before?.EndpointUrl);
        return Differs(api, after?.EndpointUrl)
               || Differs(Server(before?.Payload.TestEndpointUrl) ?? api, after?.Payload.TestEndpointUrl)
               || Differs(Server(before?.Auth.TokenUrl) ?? api, after?.Auth.TokenUrl);

        static bool Differs(string? old, string? address) => Server(address) is { } server && server != old;
        static string? Server(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var u) ? $"{u.Scheme}://{u.IdnHost}:{u.Port}".ToLowerInvariant() : null;
    }

    private void ReloadAll()
    {
        companies.Reload();
        settings.Reload();
        secrets.Reload();
    }

    // ------------------------------------------------------------------ zip helpers

    /// <summary>Path relative to the data folder, or null when the entry does not belong into one of the restorable folders.</summary>
    private string? SafeTarget(string entryName)
    {
        var folder = new[] { "Companies", "Settings", "History", "Templates" }.FirstOrDefault(a => entryName.StartsWith(a + "/", StringComparison.Ordinal));
        if (folder is null) return null;
        var root = Path.GetFullPath(paths.DataRoot);
        var full = Path.GetFullPath(Path.Combine(root, entryName.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(Path.Combine(root, folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            ? Path.GetRelativePath(root, full) : null; // blocks "../" zip-slip
    }

    private static void AddFolder(ZipArchive zip, string dir, string prefix, Func<string, bool> include, bool recursive)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.GetFiles(dir, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly).Where(include))
        {
            var rel = Path.GetRelativePath(dir, f).Replace(Path.DirectorySeparatorChar, '/');
            if (rel.StartsWith("Deleted/", StringComparison.OrdinalIgnoreCase)) continue;
            AddFile(zip, f, $"{prefix}/{rel}");
        }
    }

    private static void AddFile(ZipArchive zip, string file, string entryName)
    {
        if (!File.Exists(file)) return;
        var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
        using var src = AtomicFile.WhenUnlocked(file, () => new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        using var dst = entry.Open();
        src.CopyTo(dst);
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        using var w = new StreamWriter(zip.CreateEntry(name).Open());
        w.Write(content);
    }

    private static string ReadEntry(ZipArchiveEntry e)
    {
        using var r = new StreamReader(e.Open());
        return r.ReadToEnd();
    }
}

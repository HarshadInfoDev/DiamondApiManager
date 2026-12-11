using System.Text;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Infrastructure.Security;
using DiamondApiManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiamondApiManager.UnitTests;

public class SanitizerTests
{
    private static readonly string[] Secrets = ["super-secret-key-123", "p@ss word!"];

    [Fact]
    public void Masks_sensitive_headers_and_known_values()
    {
        var text = Sanitizer.SanitizeHeaders(
        [
            new("Authorization", "Bearer abc.def.ghi"),
            new("X-Api-Key", "super-secret-key-123"),
            new("X-Custom", "token is super-secret-key-123"),
            new("Accept", "application/json")
        ], Secrets);
        Assert.DoesNotContain("abc.def.ghi", text);
        Assert.DoesNotContain("super-secret-key-123", text);
        Assert.Contains("Accept: application/json", text);
        Assert.Contains("Authorization: ***", text);
    }

    [Fact]
    public void Masks_query_parameters_userinfo_and_url_encoded_secrets()
    {
        var url = Sanitizer.SanitizeUrl("https://user:pw@api.test/x?apikey=abc123&page=2&key=p%40ss%20word%21", Secrets, ["key"]);
        Assert.Contains("page=2", url);
        Assert.Contains("apikey=***", url);
        Assert.Contains("key=***", url);
        Assert.DoesNotContain("abc123", url);
        Assert.DoesNotContain("user:pw", url);
    }

    [Fact]
    public void Masks_json_and_form_bodies()
    {
        var json = Sanitizer.SanitizeBody("""{"client_secret":"zzz","nested":{"access_token":"t0k3n"},"stock_no":"A1","note":"uses super-secret-key-123"}""", Secrets);
        Assert.DoesNotContain("zzz", json);
        Assert.DoesNotContain("t0k3n", json);
        Assert.DoesNotContain("super-secret-key-123", json);
        Assert.Contains("A1", json);
        var form = Sanitizer.SanitizeBody("grant_type=client_credentials&client_id=abc&client_secret=xyz789", []);
        Assert.Contains("client_secret=***", form);
        Assert.Contains("client_id=abc", form);
    }

    [Fact]
    public void Masks_basic_credentials_in_base64_and_free_text()
    {
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("p@ss word!"));
        Assert.DoesNotContain(basic, Sanitizer.SanitizeText("value " + basic, Secrets));
        Assert.Equal("Header Bearer ***", Sanitizer.SanitizeText("Header Bearer eyJhbGciOi.xyz", []));
    }

    [Fact]
    public void Truncates_very_long_bodies()
    {
        var body = new string('x', Sanitizer.MaxBodyLength + 500);
        Assert.Contains("truncated", Sanitizer.SanitizeBody(body, []));
    }
}

public class PasswordCryptoTests
{
    [Fact]
    public void Round_trips_and_rejects_wrong_password()
    {
        var enc = PasswordCrypto.Encrypt("secret data", "Correct Horse");
        Assert.DoesNotContain("secret data", enc);
        Assert.Equal("secret data", PasswordCrypto.Decrypt(enc, "Correct Horse"));
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() => PasswordCrypto.Decrypt(enc, "wrong"));
        Assert.NotEqual(enc, PasswordCrypto.Encrypt("secret data", "Correct Horse")); // random salt/nonce
    }
}

public class SecretStoreTests
{
    [Fact]
    public void Dpapi_store_encrypts_on_disk_and_survives_restart()
    {
        if (!OperatingSystem.IsWindows()) return; // DPAPI exists only on Windows (CI runs on Windows)
        using var tmp = new TempDir();
        var paths = tmp.AppPaths();
        var id = Guid.NewGuid();
        var key = SecretKeys.For(id, ApiDirection.Get, SecretKeys.ApiKey);

        var store = new DpapiSecretStore(paths, new DpapiProtector(), NullLogger<DpapiSecretStore>.Instance);
        store.Set(key, "my-very-secret-api-key");
        var raw = File.ReadAllText(Path.Combine(paths.SettingsDir, "secrets.dat"));
        Assert.DoesNotContain("my-very-secret-api-key", raw);

        var restarted = new DpapiSecretStore(paths, new DpapiProtector(), NullLogger<DpapiSecretStore>.Instance);
        Assert.Equal("my-very-secret-api-key", restarted.Get(key));
        restarted.RemoveAllForCompany(id);
        Assert.Null(new DpapiSecretStore(paths, new DpapiProtector(), NullLogger<DpapiSecretStore>.Instance).Get(key));
    }

    [Fact]
    public void Undecryptable_values_are_skipped_not_crashing()
    {
        using var tmp = new TempDir();
        var paths = tmp.AppPaths();
        File.WriteAllText(Path.Combine(paths.SettingsDir, "secrets.dat"), """{ "a:Get:apiKey": "AAAA", "b:Get:apiKey": "not base64!" }""");
        var store = new DpapiSecretStore(paths, new TestProtector(), NullLogger<DpapiSecretStore>.Instance);
        Assert.Null(store.Get("a:Get:apiKey"));
        Assert.Empty(store.KnownValues);
    }
}

public class StorageTests
{
    private static Company NewCompany(string code) => new() { Name = "Company " + code, Code = code, GetApi = new ApiEndpointConfig { EndpointUrl = "https://example.test/api" } };

    [Fact]
    public async Task Companies_persist_across_restart_with_mappings()
    {
        using var tmp = new TempDir();
        var paths = tmp.AppPaths();
        var repo = new JsonCompanyRepository(paths, NullLogger<JsonCompanyRepository>.Instance);
        var c = NewCompany("ABC");
        c.GetApi!.Mapping.Fields.Add(new("Carat", "weight", true));
        c.DefaultMarkupPercent = 4.5m;
        await repo.SaveAsync(c);

        var restarted = new JsonCompanyRepository(paths, NullLogger<JsonCompanyRepository>.Instance);
        var loaded = Assert.Single(await restarted.GetAllAsync());
        Assert.Equal("ABC", loaded.Code);
        Assert.Equal(4.5m, loaded.DefaultMarkupPercent);
        Assert.Equal("weight", loaded.GetApi!.Mapping.Fields[0].CompanyPath);
        Assert.True(loaded.GetApi.Mapping.Fields[0].IsRequired);
    }

    [Fact]
    public async Task Duplicate_codes_and_invalid_companies_are_rejected()
    {
        using var tmp = new TempDir();
        var repo = new JsonCompanyRepository(tmp.AppPaths(), NullLogger<JsonCompanyRepository>.Instance);
        await repo.SaveAsync(NewCompany("X1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.SaveAsync(NewCompany("x1")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repo.SaveAsync(new Company { Name = "", Code = "" }));
    }

    [Fact]
    public async Task Delete_moves_file_to_deleted_folder()
    {
        using var tmp = new TempDir();
        var paths = tmp.AppPaths();
        var repo = new JsonCompanyRepository(paths, NullLogger<JsonCompanyRepository>.Instance);
        var c = NewCompany("DEL");
        await repo.SaveAsync(c);
        await repo.DeleteAsync(c.Id);
        Assert.Empty(await repo.GetAllAsync());
        Assert.Single(Directory.GetFiles(Path.Combine(paths.CompaniesDir, "Deleted")));
    }

    [Fact]
    public async Task Corrupt_company_file_recovers_from_backup()
    {
        using var tmp = new TempDir();
        var paths = tmp.AppPaths();
        var repo = new JsonCompanyRepository(paths, NullLogger<JsonCompanyRepository>.Instance);
        var c = NewCompany("REC");
        await repo.SaveAsync(c);
        c.Description = "second save";
        await repo.SaveAsync(c); // creates .bak of first save
        var file = Path.Combine(paths.CompaniesDir, $"{c.Id:N}.json");
        File.WriteAllText(file, "{ broken json");

        var restarted = new JsonCompanyRepository(paths, NullLogger<JsonCompanyRepository>.Instance);
        var loaded = Assert.Single(await restarted.GetAllAsync());
        Assert.Equal("REC", loaded.Code);
        Assert.NotEmpty(restarted.RecoveryMessages);
        Assert.Single(Directory.GetFiles(paths.CompaniesDir, "*.corrupt-*"));
    }

    [Fact]
    public void Atomic_write_leaves_no_temp_file()
    {
        using var tmp = new TempDir();
        var path = tmp.File("x.json");
        AtomicFile.WriteJson(path, new { a = 1 });
        AtomicFile.WriteJson(path, new { a = 2 });
        Assert.False(File.Exists(path + ".tmp"));
        Assert.True(File.Exists(path + ".bak"));
        Assert.Contains("2", File.ReadAllText(path));
    }

    [Fact]
    public async Task Settings_persist()
    {
        using var tmp = new TempDir();
        var paths = tmp.AppPaths();
        var s = new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance);
        var settings = s.Current;
        settings.Theme = "Dark";
        settings.LastCommonMarkupPercent = 7.5m;
        await s.SaveAsync(settings);
        var again = new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance).Current;
        Assert.Equal("Dark", again.Theme);
        Assert.Equal(7.5m, again.LastCommonMarkupPercent);
    }

    [Fact]
    public async Task History_store_filters_and_returns_newest_first()
    {
        using var tmp = new TempDir();
        var h = new JsonlHistoryStore(tmp.AppPaths(), NullLogger<JsonlHistoryStore>.Instance);
        var company = Guid.NewGuid();
        await h.AddAsync(new ApiHistoryEntry { Category = HistoryCategory.GetRequest, Status = HistoryStatus.Success, CompanyId = company, Timestamp = DateTimeOffset.Now.AddMinutes(-2) });
        await h.AddAsync(new ApiHistoryEntry { Category = HistoryCategory.Upload, Status = HistoryStatus.Failed, CompanyId = company, DiamondCodes = ["S-77"], Message = "x" });
        await h.AddAsync(new ApiHistoryEntry { Category = HistoryCategory.Upload, Status = HistoryStatus.Success, CompanyId = Guid.NewGuid() });

        Assert.Equal(3, (await h.QueryAsync(new HistoryQuery())).Count);
        Assert.Equal(2, (await h.QueryAsync(new HistoryQuery { CompanyId = company })).Count);
        Assert.Single(await h.QueryAsync(new HistoryQuery { Status = HistoryStatus.Failed }));
        Assert.Single(await h.QueryAsync(new HistoryQuery { DiamondCode = "s-77" }));
        Assert.Empty(await h.QueryAsync(new HistoryQuery { From = DateTimeOffset.Now.AddDays(1) }));
        var all = await h.QueryAsync(new HistoryQuery());
        Assert.True(all[0].Timestamp >= all[^1].Timestamp);
    }
}

public class BackupTests
{
    private static (BackupService Backup, JsonCompanyRepository Repo, DpapiSecretStore Secrets, AppPaths Paths) Build(TempDir tmp, string sub)
    {
        var paths = new AppPaths(Path.Combine(tmp.Path, sub));
        paths.EnsureCreated();
        var repo = new JsonCompanyRepository(paths, NullLogger<JsonCompanyRepository>.Instance);
        var secrets = new DpapiSecretStore(paths, new TestProtector(), NullLogger<DpapiSecretStore>.Instance);
        var settings = new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance);
        var history = new JsonlHistoryStore(paths, NullLogger<JsonlHistoryStore>.Instance);
        return (new BackupService(paths, repo, secrets, settings, history, NullLogger<BackupService>.Instance), repo, secrets, paths);
    }

    [Fact]
    public async Task Backup_without_password_contains_no_secrets_and_restores_companies()
    {
        using var tmp = new TempDir();
        var a = Build(tmp, "A");
        var c = new Company { Name = "One", Code = "ONE" };
        await a.Repo.SaveAsync(c);
        a.Secrets.Set(SecretKeys.For(c.Id, ApiDirection.Get, SecretKeys.ApiKey), "KEY-VALUE-123456");
        var zip = tmp.File("b.zip");
        var result = await a.Backup.CreateBackupAsync(zip, null);
        Assert.False(result.SecretsIncluded);
        Assert.DoesNotContain("KEY-VALUE-123456", ReadAllZipText(zip));

        var b = Build(tmp, "B");
        var restore = await b.Backup.RestoreAsync(zip, null);
        Assert.True(restore.Success, restore.Message);
        Assert.Single(await b.Repo.GetAllAsync());
        Assert.Null(b.Secrets.Get(SecretKeys.For(c.Id, ApiDirection.Get, SecretKeys.ApiKey)));
        Assert.True(File.Exists(restore.SafetyBackupPath));
    }

    [Fact]
    public async Task Password_backup_restores_secrets_and_wrong_password_changes_nothing()
    {
        using var tmp = new TempDir();
        var a = Build(tmp, "A");
        var c = new Company { Name = "Two", Code = "TWO" };
        await a.Repo.SaveAsync(c);
        var key = SecretKeys.For(c.Id, ApiDirection.Post, SecretKeys.BearerToken);
        a.Secrets.Set(key, "TOKEN-ABCDEFGH");
        var zip = tmp.File("p.zip");
        await a.Backup.CreateBackupAsync(zip, "pw-123");
        Assert.DoesNotContain("TOKEN-ABCDEFGH", ReadAllZipText(zip));
        Assert.True(await a.Backup.BackupHasSecretsAsync(zip));

        var b = Build(tmp, "B");
        var wrong = await b.Backup.RestoreAsync(zip, "nope");
        Assert.False(wrong.Success);
        Assert.Empty(await b.Repo.GetAllAsync());

        var ok = await b.Backup.RestoreAsync(zip, "pw-123");
        Assert.True(ok.Success && ok.SecretsRestored, ok.Message);
        Assert.Equal("TOKEN-ABCDEFGH", b.Secrets.Get(key));
    }

    [Fact]
    public async Task Non_backup_zip_is_refused()
    {
        using var tmp = new TempDir();
        var a = Build(tmp, "A");
        var zip = tmp.File("other.zip");
        using (var z = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create)) z.CreateEntry("hello.txt");
        var r = await a.Backup.RestoreAsync(zip, null);
        Assert.False(r.Success);
    }

    [Fact]
    public async Task Configuration_export_import_with_encrypted_secrets()
    {
        using var tmp = new TempDir();
        var a = Build(tmp, "A");
        var c = new Company { Name = "Three", Code = "THREE" };
        await a.Repo.SaveAsync(c);
        a.Secrets.Set(SecretKeys.For(c.Id, ApiDirection.Get, SecretKeys.Password), "PASSWORD-XYZ");
        var file = tmp.File("config.json");
        await a.Backup.ExportConfigurationAsync(file, [], "export-pw");
        Assert.DoesNotContain("PASSWORD-XYZ", File.ReadAllText(file));

        var b = Build(tmp, "B");
        var r = await b.Backup.ImportConfigurationAsync(file, "export-pw", overwriteExisting: false);
        Assert.Equal(1, r.Added);
        Assert.True(r.SecretsImported);
        Assert.Equal("PASSWORD-XYZ", b.Secrets.Get(SecretKeys.For(c.Id, ApiDirection.Get, SecretKeys.Password)));
        var again = await b.Backup.ImportConfigurationAsync(file, null, overwriteExisting: false);
        Assert.Equal(1, again.Skipped);
    }

    private static string ReadAllZipText(string zip)
    {
        using var z = System.IO.Compression.ZipFile.OpenRead(zip);
        var sb = new StringBuilder();
        foreach (var e in z.Entries)
        {
            using var r = new StreamReader(e.Open());
            sb.Append(r.ReadToEnd());
        }
        return sb.ToString();
    }
}

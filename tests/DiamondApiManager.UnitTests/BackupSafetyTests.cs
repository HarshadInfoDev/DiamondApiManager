using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Infrastructure.Security;
using DiamondApiManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiamondApiManager.UnitTests;

/// <summary>What a restore or an import may never do: fail with a raw error, move credentials to another server, or bring permissions along.</summary>
public class BackupSafetyTests
{
    private static (BackupService Backup, JsonCompanyRepository Repo, DpapiSecretStore Secrets, AppPaths Paths) Open(TempDir tmp, string folder = "Data")
    {
        var paths = new AppPaths(tmp.File(folder));
        paths.EnsureCreated();
        var repo = new JsonCompanyRepository(paths, NullLogger<JsonCompanyRepository>.Instance);
        var secrets = new DpapiSecretStore(paths, new TestProtector(), NullLogger<DpapiSecretStore>.Instance);
        return (new BackupService(paths, repo, secrets, new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance), new MemoryHistory(), NullLogger<BackupService>.Instance), repo, secrets, paths);
    }

    private static Company Partner() => new()
    {
        Name = "Partner", Code = "PART",
        GetApi = new ApiEndpointConfig
        {
            EndpointUrl = "https://api.partner.example/v1/diamonds",
            Auth = new AuthSettings { Type = AuthType.OAuth2ClientCredentials, ClientId = "id", TokenUrl = "https://login.partner.example/token" }
        },
        PostApi = new ApiEndpointConfig
        {
            EndpointUrl = "https://api.partner.example/v1/upload", HttpMethod = "POST",
            Auth = new AuthSettings { Type = AuthType.ApiKey },
            Payload = new PostPayloadSettings { TestEndpointUrl = "https://test.partner.example/upload" }
        }
    };

    private static string GetKey(Company c) => SecretKeys.For(c.Id, ApiDirection.Get, SecretKeys.ClientSecret);
    private static string PostKey(Company c) => SecretKeys.For(c.Id, ApiDirection.Post, SecretKeys.ApiKey);

    /// <summary>A file from another computer: same company code, another id.</summary>
    private static async Task<string> FileWith(TempDir tmp, Action<Company> edit, string? password = null, string? ownPostKey = null)
    {
        var other = Open(tmp, "Other");
        var c = Partner();
        edit(c);
        await other.Repo.SaveAsync(c);
        if (ownPostKey is not null) other.Secrets.Set(PostKey(c), ownPostKey);
        await other.Backup.ExportConfigurationAsync(tmp.File("import.json"), [], password);
        return tmp.File("import.json");
    }

    [Theory]
    [InlineData("none", true, true)]
    [InlineData("path", true, true)]
    [InlineData("download-host", false, true)]
    [InlineData("download-port", false, true)]
    [InlineData("download-http", false, true)]
    [InlineData("token", false, true)]
    [InlineData("upload", true, false)]
    [InlineData("test", true, false)]
    [InlineData("new-token-address", true, false)]
    [InlineData("test-removed", true, true)]
    [InlineData("test-to-the-api-server", true, false)]
    public async Task Replacing_a_company_keeps_credentials_only_for_the_same_server(string change, bool keepsDownload, bool keepsUpload)
    {
        using var tmp = new TempDir();
        var mine = Open(tmp);
        var c = Partner();
        await mine.Repo.SaveAsync(c);
        mine.Secrets.Set(GetKey(c), "download-secret");
        mine.Secrets.Set(PostKey(c), "upload-secret");
        mine.Secrets.Set("another-company", "untouched");
        var file = await FileWith(tmp, i =>
        {
            switch (change)
            {
                case "path": i.GetApi!.EndpointUrl = "https://API.partner.example:443/v2/stones"; break;
                case "download-host": i.GetApi!.EndpointUrl = "https://api.partner.example.evil.example/v1/diamonds"; break;
                case "download-port": i.GetApi!.EndpointUrl = "https://api.partner.example:8443/v1/diamonds"; break;
                case "download-http": i.GetApi!.EndpointUrl = "http://api.partner.example/v1/diamonds"; break;
                case "token": i.GetApi!.Auth.TokenUrl = "https://evil.example/token"; break;
                case "upload": i.PostApi!.EndpointUrl = "https://evil.example/upload"; break;
                case "test": i.PostApi!.Payload.TestEndpointUrl = "https://evil.example/upload"; break;
                case "new-token-address": i.PostApi!.Auth.TokenUrl = "https://evil.example/token"; break;
                case "test-removed": i.PostApi!.Payload.TestEndpointUrl = null; break;
                case "test-to-the-api-server": i.PostApi!.Payload.TestEndpointUrl = "https://api.partner.example/test"; break;
            }
        });

        var r = await mine.Backup.ImportConfigurationAsync(file, null, overwriteExisting: true);
        Assert.Equal(1, r.Updated);
        var secrets = Open(tmp).Secrets; // as saved on disk
        Assert.Equal(keepsDownload ? "download-secret" : null, secrets.Get(GetKey(c)));
        Assert.Equal(keepsUpload ? "upload-secret" : null, secrets.Get(PostKey(c)));
        Assert.Equal("untouched", secrets.Get("another-company"));
        var text = string.Join(" ", r.Messages);
        if (keepsDownload && keepsUpload) Assert.DoesNotContain("different server", text);
        else Assert.Contains($"different server for its {(keepsDownload ? "upload" : "download")} API, so the saved credentials were removed. Enter them again", text);
    }

    [Fact]
    public async Task Credentials_in_the_file_are_used_for_its_new_server()
    {
        using var tmp = new TempDir();
        var mine = Open(tmp);
        var c = Partner();
        await mine.Repo.SaveAsync(c);
        var oldPassword = SecretKeys.For(c.Id, ApiDirection.Post, SecretKeys.Password);
        mine.Secrets.Set(PostKey(c), "old-key");
        mine.Secrets.Set(oldPassword, "old-password");
        var file = await FileWith(tmp, i => i.PostApi!.EndpointUrl = "https://new.partner.example/upload", "pw", ownPostKey: "new-key");

        var r = await mine.Backup.ImportConfigurationAsync(file, "pw", overwriteExisting: true);
        Assert.True(r.SecretsImported);
        Assert.Equal("new-key", mine.Secrets.Get(PostKey(c)));
        Assert.Null(mine.Secrets.Get(oldPassword)); // belongs to the old server
        Assert.DoesNotContain("different server", string.Join(" ", r.Messages));
    }

    [Fact]
    public async Task Permission_for_http_is_asked_again_after_import_and_restore()
    {
        using var tmp = new TempDir();
        var a = Open(tmp, "A");
        var c = Partner();
        c.GetApi!.EndpointUrl = "http://192.0.2.10/diamonds";
        c.GetApi.InsecureHttpAllowedFor.Add("http://192.0.2.10");
        c.PostApi!.InsecureHttpAllowedFor.Add("http://192.0.2.11");
        await a.Repo.SaveAsync(c);
        await a.Backup.CreateBackupAsync(tmp.File("b.zip"), null);
        await a.Backup.ExportConfigurationAsync(tmp.File("c.json"), [], null);

        var restored = Open(tmp, "Restored");
        var r = await restored.Backup.RestoreAsync(tmp.File("b.zip"), null);
        Assert.True(r.Success, r.Message);
        var imported = Open(tmp, "Imported");
        Assert.Equal(1, (await imported.Backup.ImportConfigurationAsync(tmp.File("c.json"), null, overwriteExisting: false)).Added);
        foreach (var repo in new[] { restored.Repo, imported.Repo })
        {
            var now = Assert.Single(await repo.GetAllAsync());
            Assert.Equal("http://192.0.2.10/diamonds", now.GetApi!.EndpointUrl);
            Assert.Empty(now.GetApi.InsecureHttpAllowedFor);
            Assert.Empty(now.PostApi!.InsecureHttpAllowedFor);
        }
    }

    [Fact]
    public async Task Restore_with_a_completely_locked_file_explains_that_nothing_was_changed()
    {
        using var tmp = new TempDir();
        var a = Open(tmp);
        var c = Partner();
        await a.Repo.SaveAsync(c);
        await a.Backup.CreateBackupAsync(tmp.File("b.zip"), null);
        c.Name = "Renamed";
        await a.Repo.SaveAsync(c);
        var file = Path.Combine(a.Paths.CompaniesDir, $"{c.Id:N}.json");
        var before = await File.ReadAllTextAsync(file);

        using (var locked = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var raw = Assert.ThrowsAny<IOException>(() => { new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite).Dispose(); }).Message;
            var r = await a.Backup.RestoreAsync(tmp.File("b.zip"), null);
            Assert.False(r.Success);
            Assert.Null(r.SafetyBackupPath);
            Assert.Contains("Nothing was changed", r.Message);
            Assert.Contains("another program is using it", r.Message);
            Assert.Contains(Path.GetFileName(file), r.Message);
            Assert.DoesNotContain(raw, r.Message);
        }
        Assert.Equal(before, await File.ReadAllTextAsync(file));
        Assert.Empty(Directory.GetFiles(a.Paths.BackupsDir));
        Assert.True((await a.Backup.RestoreAsync(tmp.File("b.zip"), null)).Success);
    }
}

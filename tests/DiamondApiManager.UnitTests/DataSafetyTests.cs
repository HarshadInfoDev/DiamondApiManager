using System.IO.Compression;
using System.Text.Json.Nodes;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Mapping;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;
using DiamondApiManager.Infrastructure.Http;
using DiamondApiManager.Infrastructure.Security;
using DiamondApiManager.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace DiamondApiManager.UnitTests;

/// <summary>Uploads whose outcome is unknown must never be repeated silently.</summary>
public class UnconfirmedUploadTests
{
    private static Company Company(string? idempotencyHeader = null) => new()
    {
        Name = "Up Co", Code = "UP",
        PostApi = new ApiEndpointConfig
        {
            EndpointUrl = "https://api.test/upload", HttpMethod = "POST",
            Payload = new PostPayloadSettings
            {
                Mode = PayloadMode.Array, BatchSize = 2, IdempotencyHeaderName = idempotencyHeader,
                RecordResultsPath = "results", RecordIdPath = "id", RecordStatusPath = "status", RecordSuccessValue = "ok"
            },
            Mapping = new MappingProfile { Fields = [new(CanonicalFields.StockNumber, "id", true), new(CanonicalFields.Price, "price")] }
        }
    };

    private static List<Diamond> Diamonds(int n, decimal price = 100m) =>
        Enumerable.Range(1, n).Select(i => new Diamond { StockNumber = $"S{i}", Price = price }).ToList();

    /// <summary>A freshly started application on the same data folder.</summary>
    private static UploadService Start(IApiClient api, TempDir tmp) => new(api, new MappingEngine(), new MemoryHistory(),
        new JsonUploadLedger(tmp.AppPaths()), new JsonUploadSessionStore(tmp.AppPaths()));

    private static ApiResponse AllOk(ApiRequest r, int _) => FakeApiClient.Json(200, new JsonObject
    {
        ["results"] = new JsonArray(JsonNode.Parse(r.JsonBody!)!.AsArray().Select(i => (JsonNode)new JsonObject { ["id"] = i!["id"]!.ToString(), ["status"] = "ok" }).ToArray())
    });
    private static ApiResponse Lost(ApiRequest r, int n) => ApiResponse.Fail(ApiErrorKind.Network, "reset");
    private static readonly UploadOptions SendAgain = new() { AllowResendOfAccepted = true, AllowResendOfUnconfirmed = true };

    private static async Task<UploadSession> Upload(UploadService svc, Company co, List<Diamond> data, UploadOptions? options = null) =>
        await svc.SendAsync(co, await svc.PrepareAsync(co, data, options ?? new UploadOptions()), null, CancellationToken.None);

    [Fact]
    public async Task Importing_the_same_file_after_a_lost_answer_warns_instead_of_sending()
    {
        using var tmp = new TempDir();
        var co = Company();
        var first = await Upload(Start(new FakeApiClient(Lost), tmp), co, Diamonds(2));
        Assert.Equal(2, first.UnknownCount);

        var api = new FakeApiClient(AllOk);
        var svc = Start(api, tmp);
        var again = await Upload(svc, co, Diamonds(2));
        Assert.Empty(api.Requests);
        Assert.All(again.Records, r => Assert.True(r.SkippedAsUnconfirmed));
        Assert.Contains("never confirmed", again.Records[0].Message);
        Assert.Contains("not confirmed", again.Records[0].StatusText);

        var forced = await Upload(svc, co, Diamonds(2), SendAgain); // the user decided to
        Assert.Equal(2, forced.SuccessCount);
        var later = await svc.PrepareAsync(co, Diamonds(2), new UploadOptions());
        Assert.All(later.Records, r => Assert.Contains("already accepted", r.Message));
    }

    [Fact]
    public async Task Ledger_files_of_version_1_0_0_load_unchanged()
    {
        using var tmp = new TempDir();
        var co = Company();
        var svc = Start(new FakeApiClient(AllOk), tmp);
        var hash = (await svc.PrepareAsync(co, Diamonds(1), new UploadOptions())).Records[0].PayloadHash;
        var file = Path.Combine(tmp.AppPaths().HistoryDir, "upload-ledger.json");
        var old = $$"""{ "{{co.Id:N}}|S1": { "hash": "{{hash}}", "at": "2026-12-01T10:00:00+05:30" } }""";
        await File.WriteAllTextAsync(file, old);
        var s = await Start(new FakeApiClient(AllOk), tmp).PrepareAsync(co, Diamonds(1), new UploadOptions());
        Assert.Equal(UploadRecordStatus.Skipped, s.Records[0].Status);
        Assert.False(s.Records[0].SkippedAsUnconfirmed);
        Assert.Equal(old, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task A_crash_after_sending_leaves_the_records_not_confirmed()
    {
        using var tmp = new TempDir();
        var co = Company();
        var crash = new TaskCompletionSource<ApiResponse>();
        var api = new HangingClient(crash.Task);
        var svc = Start(api, tmp);
        var s = await svc.PrepareAsync(co, Diamonds(4), new UploadOptions());
        _ = svc.SendAsync(co, s, null, CancellationToken.None); // the process "dies" while waiting for the answer
        await api.Received.Task;

        var after = await Start(new FakeApiClient(AllOk), tmp).PrepareAsync(co, Diamonds(4), new UploadOptions());
        Assert.True(after.Records[0].SkippedAsUnconfirmed && after.Records[1].SkippedAsUnconfirmed);
        Assert.Equal(2, after.PendingCount); // the second request was never sent
    }

    private sealed class HangingClient(Task<ApiResponse> answer) : IApiClient
    {
        public TaskCompletionSource Received { get; } = new();
        public Task<ApiResponse> SendAsync(ApiCallContext context, ApiEndpointConfig config, ApiRequest request, CancellationToken ct) { Received.TrySetResult(); return answer; }
        public Task<(bool Success, string Message)> TestAuthenticationAsync(ApiCallContext context, ApiEndpointConfig config, CancellationToken ct) => Task.FromResult((true, ""));
    }

    [Fact]
    public async Task Two_windows_sending_the_same_file_send_each_record_once()
    {
        using var tmp = new TempDir();
        var co = Company();
        var a = new FakeApiClient(AllOk);
        var b = new FakeApiClient(AllOk);
        var one = Start(a, tmp);
        var two = Start(b, tmp);
        var s1 = await one.PrepareAsync(co, Diamonds(40), new UploadOptions());
        var s2 = await two.PrepareAsync(co, Diamonds(40), new UploadOptions()); // both think nothing was sent yet
        await Task.WhenAll(Task.Run(() => one.SendAsync(co, s1, null, CancellationToken.None)), Task.Run(() => two.SendAsync(co, s2, null, CancellationToken.None)));
        var ids = a.Requests.Concat(b.Requests).SelectMany(r => JsonNode.Parse(r.JsonBody!)!.AsArray().Select(i => i!["id"]!.ToString())).ToList();
        Assert.Equal(40, ids.Count);
        Assert.Equal(40, ids.Distinct().Count());
        Assert.Equal(40, s1.SuccessCount + s2.SuccessCount);
        var later = await Start(a, tmp).PrepareAsync(co, Diamonds(40), new UploadOptions());
        Assert.All(later.Records, r => Assert.Contains("already accepted", r.Message));
    }

    [Fact]
    public async Task Refused_records_can_be_sent_again_but_an_older_doubt_is_kept()
    {
        using var tmp = new TempDir();
        var co = Company();
        var refuse = new FakeApiClient((_, _) => new ApiResponse { StatusCode = 401, ErrorKind = ApiErrorKind.Authentication, ErrorMessage = "denied" });
        await Upload(Start(refuse, tmp), co, Diamonds(2));
        Assert.Equal(2, (await Start(refuse, tmp).PrepareAsync(co, Diamonds(2), new UploadOptions())).PendingCount);

        await Upload(Start(new FakeApiClient(Lost), tmp), co, Diamonds(2));
        await Upload(Start(refuse, tmp), co, Diamonds(2), SendAgain);
        Assert.All((await Start(refuse, tmp).PrepareAsync(co, Diamonds(2), new UploadOptions())).Records, r => Assert.True(r.SkippedAsUnconfirmed));
    }

    [Fact]
    public async Task Idempotent_retry_is_refused_when_the_data_changed_since()
    {
        using var tmp = new TempDir();
        var co = Company("Idempotency-Key");
        var svc = Start(new FakeApiClient(Lost), tmp);
        var data = Diamonds(2);
        var s = await Upload(svc, co, data);
        Assert.True(s.Records[0].CanRetrySafely);
        data[0].Price = 120m; // edited on the download page: a new key, so the company could not recognise it
        var retry = await svc.PrepareRetryAsync(co, s, includeUnconfirmed: false);
        Assert.Equal(0, retry.PendingCount);
        Assert.Equal(2, (await svc.PrepareRetryAsync(co, s, includeUnconfirmed: true)).PendingCount);
    }

    [Fact]
    public async Task Continuing_a_stopped_upload_keeps_batches_apart()
    {
        using var tmp = new TempDir();
        using var cts = new CancellationTokenSource();
        var keys = new List<string>();
        var api = new FakeApiClient((r, n) =>
        {
            keys.Add(r.ExtraHeaders["Idempotency-Key"]);
            if (n == 1) { cts.Cancel(); throw new OperationCanceledException(cts.Token); }
            return n == 2 ? Lost(r, n) : AllOk(r, n);
        });
        var co = Company("Idempotency-Key");
        var svc = Start(api, tmp);
        var s = await svc.PrepareAsync(co, Diamonds(4), new UploadOptions());
        await svc.SendAsync(co, s, null, cts.Token);
        await svc.SendAsync(co, s, null, CancellationToken.None); // Back → Upload now
        var retry = await svc.PrepareRetryAsync(co, s, includeUnconfirmed: false);
        await svc.SendAsync(co, retry, null, CancellationToken.None);
        Assert.Equal(4, retry.SuccessCount);
        Assert.Equal(keys.Take(2), keys.Skip(2)); // both requests repeated with their own keys
    }

    [Fact]
    public async Task Nothing_is_sent_when_the_ledger_cannot_be_written()
    {
        using var tmp = new TempDir();
        var api = new FakeApiClient(AllOk);
        Directory.CreateDirectory(Path.Combine(tmp.AppPaths().HistoryDir, "upload-ledger.json.tmp")); // blocks the write
        var s = await Upload(Start(api, tmp), Company(), Diamonds(4));
        Assert.Empty(api.Requests);
        Assert.Equal(0, s.SuccessCount);
        Assert.Contains("Not sent", s.Records[0].Message);
    }

    [Fact]
    public async Task An_upload_with_method_get_is_refused()
    {
        using var tmp = new TempDir();
        var api = new FakeApiClient(AllOk);
        var co = Company();
        co.PostApi!.HttpMethod = "GET";
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Upload(Start(api, tmp), co, Diamonds(1)));
        Assert.Contains("cannot send data", ex.Message);
        Assert.Empty(api.Requests);
    }

    [Theory]
    [InlineData(200, "")]
    [InlineData(200, "{}")]
    [InlineData(200, "{\"error\":\"maintenance\"}")]
    [InlineData(200, "{\"results\":[")]
    [InlineData(200, "{\"results\":[{\"id\":\"S1\",\"status\":\"ok\"},{\"id\":\"S1\",\"status\":\"bad\"}]}")]
    [InlineData(204, "")]
    [InlineData(303, "")]
    [InlineData(408, "")]
    [InlineData(500, "{\"results\":[]}")]
    [InlineData(503, "busy")]
    public async Task Unclear_answers_are_not_confirmed(int status, string body)
    {
        using var tmp = new TempDir();
        var s = await Upload(Start(new FakeApiClient((_, _) => FakeApiClient.Text(status, body)), tmp), Company(), Diamonds(2));
        Assert.All(s.Records, r => Assert.Equal(UploadRecordStatus.Unknown, r.Status));
    }

    [Fact]
    public async Task Results_by_position_need_one_result_per_record()
    {
        using var tmp = new TempDir();
        var co = Company();
        co.PostApi!.Payload.RecordIdPath = null;
        var s = await Upload(Start(new FakeApiClient((_, _) => FakeApiClient.Text(200, """{"results":[{"status":"ok"}]}""")), tmp), co, Diamonds(2));
        Assert.Equal(2, s.UnknownCount);
    }
}

public class LockedFileTests
{
    [Fact]
    public void Locked_file_is_reported_and_never_replaced_by_the_older_backup()
    {
        using var tmp = new TempDir();
        var file = tmp.File("data.json");
        AtomicFile.WriteJson(file, new[] { "old" });
        AtomicFile.WriteJson(file, new[] { "new" });
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var ex = Assert.Throws<FileInUseException>(() => { AtomicFile.ReadJson<string[]>(file, out _); });
            Assert.Contains("another program", ex.Message);
        }
        Assert.Equal(["new"], AtomicFile.ReadJson<string[]>(file, out var recovered)!);
        Assert.Null(recovered);
        Assert.Empty(Directory.GetFiles(tmp.Path, "*.corrupt-*"));

        var brief = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        // Its own thread: the shared pool can be busy with other tests for longer than the reader waits.
        var release = new Thread(() => { Thread.Sleep(250); brief.Dispose(); });
        release.Start();
        Assert.Equal(["new"], AtomicFile.ReadJson<string[]>(file, out _)!); // waits for a short lock
        release.Join();
    }

    [Fact]
    public void Locked_credentials_are_not_lost_by_saving_another_one()
    {
        using var tmp = new TempDir();
        var paths = tmp.AppPaths();
        DpapiSecretStore Open() => new(paths, new TestProtector(), NullLogger<DpapiSecretStore>.Instance);
        Open().Set("a", "first-secret");
        using (new FileStream(Path.Combine(paths.SettingsDir, "secrets.dat"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<FileInUseException>(() => { Open().Set("b", "second-secret"); });
        Assert.Equal("first-secret", Open().Get("a"));
    }
}

public class RestoreRollbackTests
{
    private sealed class BrokenProtector : IDataProtector
    {
        public bool Broken;
        private readonly TestProtector _inner = new();
        public byte[] Protect(byte[] data) => Broken ? throw new InvalidOperationException("DPAPI failed") : _inner.Protect(data);
        public byte[] Unprotect(byte[] data) => _inner.Unprotect(data);
    }

    private static (BackupService Backup, JsonCompanyRepository Repo, DpapiSecretStore Secrets) Open(AppPaths paths, IDataProtector? protector = null)
    {
        var repo = new JsonCompanyRepository(paths, NullLogger<JsonCompanyRepository>.Instance);
        var secrets = new DpapiSecretStore(paths, protector ?? new TestProtector(), NullLogger<DpapiSecretStore>.Instance);
        return (new BackupService(paths, repo, secrets, new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance), new MemoryHistory(), NullLogger<BackupService>.Instance), repo, secrets);
    }

    /// <summary>Everything except logs, automatic backups and the restore folder itself.</summary>
    private static string Snapshot(AppPaths paths) => string.Join("\n", Directory.GetFiles(paths.DataRoot, "*", SearchOption.AllDirectories)
        .Where(f => !f.Contains(".restore") && !f.StartsWith(paths.BackupsDir) && !f.EndsWith(".lock")).Order()
        .Select(f => Path.GetRelativePath(paths.DataRoot, f) + "=" + File.ReadAllText(f)));

    private static async Task<string> BackupOfOtherComputer(TempDir tmp)
    {
        var paths = new AppPaths(tmp.File("Other"));
        paths.EnsureCreated();
        var o = Open(paths);
        await o.Repo.SaveAsync(new Company { Name = "From backup", Code = "BK" });
        o.Secrets.Set("x", "backup-secret");
        await File.WriteAllTextAsync(Path.Combine(paths.TemplatesDir, "t.txt"), "template");
        await o.Backup.CreateBackupAsync(tmp.File("o.zip"), "pw");
        return tmp.File("o.zip");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_restore_puts_everything_back(bool failAtTheVeryEnd)
    {
        using var tmp = new TempDir();
        var zip = await BackupOfOtherComputer(tmp);
        var paths = tmp.AppPaths();
        var protector = new BrokenProtector();
        var mine = Open(paths, protector);
        await mine.Repo.SaveAsync(new Company { Name = "Mine", Code = "ME" });
        mine.Secrets.Set("m", "my-secret-value");
        new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance).Current.Theme = "Dark";
        if (failAtTheVeryEnd) protector.Broken = true;                              // credentials cannot be encrypted
        else Directory.CreateDirectory(Path.Combine(paths.TemplatesDir, "t.txt"));  // a file cannot be put in place
        var before = Snapshot(paths);

        var r = await mine.Backup.RestoreAsync(zip, "pw");
        Assert.False(r.Success);
        Assert.Contains("put back", r.Message);
        Assert.Equal(before, Snapshot(paths));
        protector.Broken = false;
        Assert.Equal("Mine", Assert.Single(await mine.Repo.GetAllAsync()).Name);
        Assert.Equal("my-secret-value", mine.Secrets.Get("m"));

        if (!failAtTheVeryEnd) Directory.Delete(Path.Combine(paths.TemplatesDir, "t.txt"));
        var second = await mine.Backup.RestoreAsync(zip, "pw"); // and it can be repeated
        Assert.True(second.Success, second.Message);
        Assert.Equal("From backup", Assert.Single(await mine.Repo.GetAllAsync()).Name);
        Assert.Equal("backup-secret", mine.Secrets.Get("x"));
        Assert.Null(mine.Secrets.Get("m"));
    }

    [Fact]
    public void Restore_cut_off_by_a_crash_is_undone_at_the_next_start()
    {
        using var tmp = new TempDir();
        var paths = tmp.AppPaths();
        File.WriteAllText(Path.Combine(paths.CompaniesDir, "a.json"), "old a");
        File.WriteAllText(Path.Combine(paths.CompaniesDir, "b.json"), "old b");
        var before = Snapshot(paths);
        using (var t = RestoreTransaction.Begin(paths.DataRoot)) // no Commit: the process ends here
        {
            string[] files = [Path.Combine("Companies", "a.json"), Path.Combine("Companies", "b.json"), Path.Combine("Companies", "c.json")];
            foreach (var f in files.Where(f => !f.EndsWith("b.json"))) File.WriteAllText(t.Stage(f), "new");
            t.Apply(files);
        }
        Assert.NotEqual(before, Snapshot(paths));
        Assert.True(RestoreTransaction.RecoverInterrupted(paths.DataRoot));
        Assert.Equal(before, Snapshot(paths));
        Assert.False(RestoreTransaction.RecoverInterrupted(paths.DataRoot));
    }

    [Fact]
    public async Task Backup_entries_cannot_leave_their_folder()
    {
        using var tmp = new TempDir();
        var zip = await BackupOfOtherComputer(tmp);
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Update))
            foreach (var name in new[] { "History/../.restore/journal.json", "History/../planted.txt", "History/../../planted.txt" })
                using (var w = new StreamWriter(z.CreateEntry(name).Open())) w.Write("[]");
        var paths = tmp.AppPaths();
        var r = await Open(paths).Backup.RestoreAsync(zip, null);
        Assert.True(r.Success, r.Message);
        Assert.Empty(Directory.GetFiles(tmp.Path, "planted.txt", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(paths.DataRoot, ".restore", "journal.json")));
    }
}

public class InsecureHttpTests
{
    private static ApiEndpointConfig Config(string url, AuthType auth = AuthType.ApiKey) => new() { EndpointUrl = url, Auth = new AuthSettings { Type = auth } };

    [Theory]
    [InlineData("http://api.partner.example/x", 1)]
    [InlineData("http://192.168.1.20:8080/x", 1)]
    [InlineData("http://localhost.partner.example/x", 1)]
    [InlineData("https://api.partner.example/x", 0)]
    [InlineData("http://localhost:5080/x", 0)]
    [InlineData("http://127.0.0.1:5080/x", 0)]
    [InlineData("http://[::1]:5080/x", 0)]
    public void Only_credentials_over_http_to_other_computers_need_consent(string url, int expected)
    {
        Assert.Equal(expected, InsecureHttp.UnconfirmedServers(Config(url)).Count);
        Assert.Empty(InsecureHttp.UnconfirmedServers(Config(url, AuthType.None))); // nothing secret is sent
    }

    [Fact]
    public void Consent_is_bound_to_the_server_and_covers_token_and_test_addresses()
    {
        var c = Config("http://a.example/x", AuthType.OAuth2ClientCredentials);
        c.Auth.TokenUrl = "http://login.example/token";
        c.Payload.TestEndpointUrl = "http://test.example/x";
        Assert.Equal(3, InsecureHttp.UnconfirmedServers(c).Count);
        c.InsecureHttpAllowedFor.AddRange(InsecureHttp.UnconfirmedServers(c));
        Assert.Empty(InsecureHttp.UnconfirmedServers(c));
        c.EndpointUrl = "http://b.example/x";
        Assert.Equal(["http://b.example"], InsecureHttp.UnconfirmedServers(c));
    }
}

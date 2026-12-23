using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Testing;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;
using DiamondApiManager.Infrastructure.Http;
using DiamondApiManager.Infrastructure.Security;
using DiamondApiManager.Infrastructure.Storage;

namespace DiamondApiManager.IntegrationTests;

/// <summary>The log file is shared by the whole test process, so these tests do not run beside others that use it.</summary>
[CollectionDefinition(nameof(RunsAlone), DisableParallelization = true)]
public class RunsAlone;

/// <summary>
/// What the first uploads of one or two diamonds to a real company can run into: every kind of answer, duplicates, limits and
/// credentials. The "company" is a scripted server on this computer. No real company is contacted, so passing these tests
/// does not prove that any real company works.
/// </summary>
[Collection(nameof(RunsAlone))]
public class CompanyApiReadinessTests
{
    private const string Key = "partner-key-9f27c1";

    private static string Http(int code, string body, string headers = "", string type = "application/json") =>
        $"HTTP/1.1 {code} X\r\nContent-Type: {type}\r\n{headers}Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

    private static JsonNode BodyOf(string request) => JsonNode.Parse(request[(request.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..])!;
    private static List<string> StockNumbers(string request) => BodyOf(request)["items"]!.AsArray().Select(i => i!["stock_no"]!.ToString()).ToList();
    private static string? Header(string request, string name) =>
        request.Split("\r\n").FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))?[(name.Length + 1)..].Trim();

    /// <summary>The company accepts every diamond in the request.</summary>
    private static string AcceptAll(string request) => Http(200, new JsonObject
    {
        ["results"] = new JsonArray(StockNumbers(request).Select(s => (JsonNode)new JsonObject { ["stock_no"] = s, ["status"] = "accepted" }).ToArray())
    }.ToJsonString());

    private static Company NewCompany(string url, Action<PostPayloadSettings>? change = null, string name = "Scripted company", string code = "SC")
    {
        var payload = new PostPayloadSettings { Mode = PayloadMode.Envelope, EnvelopeArrayPath = "items", ErrorMessagePath = "error" };
        (change ?? PerRecord)(payload);
        return new Company
        {
            Name = name, Code = code,
            PostApi = new ApiEndpointConfig
            {
                EndpointUrl = url + "/upload", HttpMethod = "POST", TimeoutSeconds = 10, Payload = payload,
                Auth = new AuthSettings { Type = AuthType.ApiKey, ApiKeyName = "X-Partner-Key" },
                Mapping = new MappingProfile { Fields = [new(CanonicalFields.StockNumber, "stock_no", true), new(CanonicalFields.FinalPrice, "price")] }
            }
        };
    }

    private static void PerRecord(PostPayloadSettings p) =>
        (p.RecordResultsPath, p.RecordIdPath, p.RecordStatusPath, p.RecordSuccessValue, p.RecordErrorPath) = ("results", "stock_no", "status", "accepted", "message");
    private static void Flag(PostPayloadSettings p) => (p.SuccessFlagPath, p.SuccessValue) = ("success", "true");
    private static void OneByOne(PostPayloadSettings p) => (p.Mode, p.SuccessStatusCodes) = (PayloadMode.SingleObject, [200, 201]);

    private static AppHost Host(params Company[] companies)
    {
        var host = new AppHost();
        foreach (var c in companies) host.Get<ISecretStore>().Set(SecretKeys.For(c.Id, ApiDirection.Post, SecretKeys.ApiKey), Key);
        return host;
    }

    private static List<Diamond> File(int count, decimal price = 1000m) =>
        Enumerable.Range(1, count).Select(i => new Diamond { StockNumber = $"T-{i}", Price = price + i, SourceRow = i + 1 }).ToList();

    private static async Task<UploadSession> Upload(AppHost host, Company c, List<Diamond> file, UploadOptions? options = null)
    {
        var upload = host.Get<UploadService>();
        return await upload.SendAsync(c, await upload.PrepareAsync(c, file, options ?? new UploadOptions()), null, CancellationToken.None);
    }

    private static UploadRecordStatus[] Statuses(UploadSession s) => s.Records.Select(r => r.Status).ToArray();

    // ------------------------------------------------------------------ response confirmation

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Diamonds_confirmed_one_by_one_in_the_answer_are_uploaded_and_reported(int count)
    {
        using var server = new ScriptedServer(AcceptAll);
        var c = NewCompany(server.Url);
        using var host = Host(c);
        var s = await Upload(host, c, File(count));

        var sent = BodyOf(Assert.Single(server.Requests))["items"]!.AsArray();
        Assert.Equal(count, sent.Count);
        Assert.Equal(1000m + count, sent[count - 1]!["price"]!.GetValue<decimal>());
        Assert.All(s.Records, r => Assert.True(r is { Status: UploadRecordStatus.Success, HttpStatus: 200, UploadedAt: not null }));
        var saved = Assert.Single(await host.Get<IUploadSessionStore>().ListAsync());
        Assert.Equal((count, false), (saved.SuccessCount, saved.TestMode));
        var line = Assert.Single(await host.Get<IApiHistoryStore>().QueryAsync(new HistoryQuery { Category = HistoryCategory.Upload }));
        Assert.Equal((HistoryStatus.Success, count, count), (line.Status, line.RecordCount, line.SuccessCount));
    }

    [Fact]
    public async Task Mixed_result_for_two_diamonds_sends_only_the_refused_one_again()
    {
        using var server = new ScriptedServer(r => StockNumbers(r).Count == 2
            ? Http(200, """{"success":true,"results":[{"stock_no":"T-2","status":"rejected","message":"certificate missing"},{"stock_no":"T-1","status":"accepted"}]}""")
            : AcceptAll(r));
        var c = NewCompany(server.Url);
        using var host = Host(c);
        var first = await Upload(host, c, File(2));
        Assert.Equal([UploadRecordStatus.Success, UploadRecordStatus.Failed], Statuses(first));
        Assert.Equal("certificate missing", first.Records[1].Message);

        var second = await Upload(host, c, File(2));
        Assert.Equal([UploadRecordStatus.Skipped, UploadRecordStatus.Success], Statuses(second));
        Assert.Equal(["T-2"], StockNumbers(server.Requests.Last()));
    }

    [Fact]
    public async Task Success_code_with_an_error_inside_is_a_refusal()
    {
        using var server = new ScriptedServer(_ => Http(200, """{"success":false,"error":"daily limit reached"}"""));
        var c = NewCompany(server.Url, Flag);
        using var host = Host(c);
        var s = await Upload(host, c, File(1)); // for two diamonds it would not say which one: see CompanyAnswerTests
        Assert.All(s.Records, r => Assert.Equal((UploadRecordStatus.Failed, "daily limit reached"), (r.Status, r.Message)));
    }

    [Theory]
    [InlineData(true, 202, "{\"job\":\"77\",\"state\":\"queued\"}", "application/json")]
    [InlineData(false, 202, "{\"job\":\"77\",\"state\":\"queued\"}", "application/json")]
    [InlineData(true, 202, "", "application/json")]
    [InlineData(false, 200, "", "application/json")]
    [InlineData(true, 200, "<html><body>Please sign in</body></html>", "text/html")]
    [InlineData(false, 200, "<html><body>Please sign in</body></html>", "text/html")]
    public async Task Answer_without_the_expected_confirmation_is_not_confirmed_and_the_same_file_is_held_back(bool perRecord, int code, string body, string type)
    {
        using var server = new ScriptedServer(_ => Http(code, body, type: type));
        var c = NewCompany(server.Url, perRecord ? PerRecord : Flag);
        using var host = Host(c);
        Assert.All((await Upload(host, c, File(2))).Records, r => Assert.Equal((UploadRecordStatus.Unknown, code), (r.Status, r.HttpStatus)));

        var again = await Upload(host, c, File(2));
        Assert.All(again.Records, r => Assert.True(r is { Status: UploadRecordStatus.Skipped, SkippedAsUnconfirmed: true }));
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("1001", "1001")]                // the id comes back as a number
    [InlineData("ab-1", "\"AB-1\"")]            // in capitals
    [InlineData("AB-1", "\" ab-1 \"")]          // with spaces
    public async Task Id_returned_in_another_form_is_recognised(string stockNumber, string returned)
    {
        using var server = new ScriptedServer(_ => Http(200, $$"""{"Results":[{"Stock_No":{{returned}},"Status":"ACCEPTED"}]}"""));
        var c = NewCompany(server.Url);
        using var host = Host(c);
        Assert.Equal([UploadRecordStatus.Success], Statuses(await Upload(host, c, [new Diamond { StockNumber = stockNumber, Price = 1m }])));
    }

    [Theory]
    [InlineData("0123", "123")]                 // leading zero lost: could be another diamond
    [InlineData("T-1", "\"COMPANY-ID-5\"")]     // only the company's own number
    public async Task Id_that_is_not_clearly_the_same_is_not_confirmed(string stockNumber, string returned)
    {
        using var server = new ScriptedServer(_ => Http(200, $$"""{"results":[{"stock_no":{{returned}},"status":"accepted"}]}"""));
        var c = NewCompany(server.Url);
        using var host = Host(c);
        Assert.Equal([UploadRecordStatus.Unknown], Statuses(await Upload(host, c, [new Diamond { StockNumber = stockNumber, Price = 1m }])));
    }

    // ------------------------------------------------------------------ duplicate prevention

    [Fact]
    public async Task Same_file_is_not_sent_again_even_after_a_restart_but_a_changed_price_is()
    {
        using var server = new ScriptedServer(AcceptAll);
        var c = NewCompany(server.Url);
        using var host = Host(c);
        await Upload(host, c, File(2));
        Assert.Equal(2, (await Upload(host, c, File(2))).SkippedCount);

        using var restarted = new AppHost(host.DataRoot);
        Assert.Equal(2, (await Upload(restarted, c, File(2))).SkippedCount);
        Assert.Single(server.Requests);

        var changed = File(2);
        changed[1].Price = 900m;
        Assert.Equal([UploadRecordStatus.Skipped, UploadRecordStatus.Success], Statuses(await Upload(restarted, c, changed)));
        Assert.Equal(900m, BodyOf(server.Requests.Last())["items"]![0]!["price"]!.GetValue<decimal>());

        // Back to the first price: the company now has 900, so this is a change again.
        Assert.Equal([UploadRecordStatus.Skipped, UploadRecordStatus.Success], Statuses(await Upload(restarted, c, File(2))));
        Assert.Equal(3, server.Requests.Count);
    }

    [Fact]
    public async Task Two_companies_do_not_influence_each_other()
    {
        using var good = new ScriptedServer(AcceptAll);
        using var lost = new ScriptedServer(_ => null);
        var a = NewCompany(good.Url, name: "Scripted A", code: "SA");
        var b = NewCompany(lost.Url, name: "Scripted B", code: "SB");
        using var host = Host(a, b);
        Assert.Equal(2, (await Upload(host, b, File(2))).UnknownCount);
        Assert.Equal(2, (await Upload(host, a, File(2))).SuccessCount); // not held back by the doubt at B
        Assert.Equal(2, (await Upload(host, a, File(2))).SkippedCount);
        Assert.All((await Upload(host, b, File(2))).Records, r => Assert.True(r.SkippedAsUnconfirmed));
        Assert.Equal((1, 1), (good.Requests.Count, lost.Requests.Count));
    }

    [Fact]
    public async Task Lost_answer_then_the_same_file_after_a_restart_is_held_back_until_the_user_allows_it()
    {
        var stored = new List<string>();
        using var server = new ScriptedServer(r =>
        {
            var known = stored.Count > 0;
            if (known) return Http(409, """{"error":"stock number already exists"}""");
            stored.AddRange(StockNumbers(r));
            return null; // stored, but the answer is lost
        });
        var c = NewCompany(server.Url);
        using var host = Host(c);
        Assert.Equal(2, (await Upload(host, c, File(2))).UnknownCount);
        using var restarted = new AppHost(host.DataRoot);
        Assert.Equal(2, (await Upload(restarted, c, File(2))).SkippedCount);
        Assert.Single(server.Requests);

        // The user sends again on purpose: "already exists" is shown and never counted as uploaded.
        var allowed = await Upload(restarted, c, File(2), new UploadOptions { AllowResendOfUnconfirmed = true });
        Assert.All(allowed.Records, r => Assert.Equal((UploadRecordStatus.Failed, 409, "stock number already exists"), (r.Status, r.HttpStatus, r.Message)));
        Assert.Equal(2, (await Upload(restarted, c, File(2))).SkippedCount); // the older doubt is kept
        Assert.Equal(2, server.Requests.Count);
        Assert.Equal(2, stored.Count);
    }

    [Fact]
    public async Task Lost_answer_with_idempotency_keys_is_repeated_with_the_same_key_and_stored_once()
    {
        var answers = new Dictionary<string, string>();
        var stored = 0;
        using var server = new ScriptedServer(r =>
        {
            var key = Header(r, "Idempotency-Key")!;
            if (answers.TryGetValue(key, out var known)) return known;
            stored += StockNumbers(r).Count;
            answers[key] = AcceptAll(r);
            return null;
        });
        var c = NewCompany(server.Url, p => { PerRecord(p); p.IdempotencyHeaderName = "Idempotency-Key"; });
        using var host = Host(c);
        var first = await Upload(host, c, File(2));
        Assert.All(first.Records, r => Assert.True(r.CanRetrySafely));
        var upload = host.Get<UploadService>();
        var retry = await upload.SendAsync(c, await upload.PrepareRetryAsync(c, first, includeUnconfirmed: false), null, CancellationToken.None);
        Assert.Equal((2, 2, 1), (retry.SuccessCount, stored, answers.Count));
    }

    // ------------------------------------------------------------------ limits and credentials

    [Fact]
    public async Task Too_many_requests_waits_as_asked_and_repeats_exactly_the_same_request_once()
    {
        var calls = 0;
        using var server = new ScriptedServer(r => ++calls == 1 ? Http(429, "", "Retry-After: 3\r\n") : AcceptAll(r));
        var c = NewCompany(server.Url, p => { PerRecord(p); p.IdempotencyHeaderName = "Idempotency-Key"; });
        using var host = Host(c);
        var watch = Stopwatch.StartNew();
        Assert.Equal(2, (await Upload(host, c, File(2))).SuccessCount);
        Assert.True(watch.Elapsed >= TimeSpan.FromSeconds(2.9), $"Waited only {watch.Elapsed}.");
        var requests = server.Requests.ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Equal(BodyOf(requests[0]).ToJsonString(), BodyOf(requests[1]).ToJsonString());
        Assert.Equal(Header(requests[0], "Idempotency-Key"), Header(requests[1], "Idempotency-Key"));
    }

    [Fact]
    public async Task Too_many_requests_every_time_is_refused_and_can_be_sent_later()
    {
        var busy = true;
        using var server = new ScriptedServer(r => busy ? Http(429, """{"error":"slow down"}""", "Retry-After: 0\r\n") : AcceptAll(r));
        var c = NewCompany(server.Url);
        using var host = Host(c);
        Assert.All((await Upload(host, c, File(2))).Records, r => Assert.Equal((UploadRecordStatus.Failed, "slow down"), (r.Status, r.Message)));
        Assert.Equal(2, server.Requests.Count); // one repeat, then it stops
        busy = false;
        Assert.Equal(2, (await Upload(host, c, File(2))).SuccessCount);
    }

    [Fact]
    public async Task Refused_key_stops_before_the_second_diamond_and_both_can_be_sent_with_the_right_key()
    {
        using var server = new ScriptedServer(r => Header(r, "X-Partner-Key") == "the-new-key-77" ? Http(201, "{}") : Http(401, """{"error":"key expired"}"""));
        var c = NewCompany(server.Url, OneByOne);
        using var host = Host(c);
        var s = await Upload(host, c, File(2));
        Assert.Equal([UploadRecordStatus.Failed, UploadRecordStatus.Pending], Statuses(s));
        Assert.Single(server.Requests);

        host.Get<ISecretStore>().Set(SecretKeys.For(c.Id, ApiDirection.Post, SecretKeys.ApiKey), "the-new-key-77");
        Assert.Equal(2, (await Upload(host, c, File(2))).SuccessCount);
    }

    [Theory]
    [InlineData(true)]  // the new token works
    [InlineData(false)] // the company refuses every token
    public async Task Expired_token_during_an_upload_is_renewed_once(bool newTokenWorks)
    {
        var tokens = 0;
        var stored = 0;
        using var server = new ScriptedServer(r =>
        {
            if (r.StartsWith("POST /token")) return Http(200, $$"""{"access_token":"tok-{{++tokens}}-abcdef","expires_in":3600}""");
            if (!newTokenWorks || Header(r, "Authorization") == "Bearer tok-1-abcdef") return Http(401, "");
            stored += StockNumbers(r).Count;
            return AcceptAll(r);
        });
        var c = NewCompany(server.Url);
        c.PostApi!.Auth = new AuthSettings { Type = AuthType.OAuth2ClientCredentials, ClientId = "client", TokenUrl = server.Url + "/token" };
        using var host = Host(c);
        host.Get<ISecretStore>().Set(SecretKeys.For(c.Id, ApiDirection.Post, SecretKeys.ClientSecret), "client-secret-551");
        var s = await Upload(host, c, File(2));
        Assert.All(s.Records, r => Assert.Equal(newTokenWorks ? UploadRecordStatus.Success : UploadRecordStatus.Failed, r.Status));
        Assert.Equal((2, newTokenWorks ? 2 : 0), (tokens, stored));
        Assert.Equal(2, server.Requests.Count(r => r.StartsWith("POST /upload")));
    }

    [Fact]
    public async Task Test_upload_is_never_noted_as_a_real_upload()
    {
        using var server = new ScriptedServer(AcceptAll);
        var c = NewCompany(server.Url, p => { PerRecord(p); p.TestEndpointUrl = server.Url + "/sandbox"; p.TestModeHeaderName = "X-Dry-Run"; p.TestModeHeaderValue = "yes"; });
        using var host = Host(c);
        Assert.True((await host.Get<ConnectionTestService>().TestPostAsync(c, File(1)[0], CancellationToken.None)).Success);
        Assert.Equal(2, (await Upload(host, c, File(2), new UploadOptions { TestMode = true })).SuccessCount);
        Assert.All(server.Requests, r => Assert.True(r.StartsWith("POST /sandbox ") && Header(r, "X-Dry-Run") == "yes"));
        Assert.All(await host.Get<IApiHistoryStore>().QueryAsync(new HistoryQuery()), h => Assert.True(h.TestMode));
        Assert.All(await host.Get<IUploadSessionStore>().ListAsync(), x => Assert.True(x.TestMode));

        // The real upload is not skipped because of the test, and carries no test marker.
        Assert.Equal(2, (await Upload(host, c, File(2))).SuccessCount);
        var live = server.Requests.Last();
        Assert.StartsWith("POST /upload ", live);
        Assert.Null(Header(live, "X-Dry-Run"));

        // And the other way round: a test after the real upload does not change what is known about it.
        await Upload(host, c, File(2, 5000m), new UploadOptions { TestMode = true });
        Assert.Equal(2, (await Upload(host, c, File(2))).SkippedCount);
    }

    [Theory]
    [InlineData(AuthType.ApiKey)]
    [InlineData(AuthType.BearerToken)]
    [InlineData(AuthType.Basic)]
    public async Task Upload_credentials_are_sent_but_never_written_to_history_or_logs(AuthType type)
    {
        using var server = new ScriptedServer(r => StockNumbers(r).Count == 1 ? Http(500, "") : AcceptAll(r));
        var c = NewCompany(server.Url);
        c.PostApi!.Auth = new AuthSettings { Type = type, ApiKeyName = "partner", ApiKeyLocation = ApiKeyLocation.QueryString, Username = "office" };
        using var host = new AppHost(fileLogging: true);
        foreach (var name in new[] { SecretKeys.ApiKey, SecretKeys.BearerToken, SecretKeys.Password })
            host.Get<ISecretStore>().Set(SecretKeys.For(c.Id, ApiDirection.Post, name), Key);
        await Upload(host, c, File(2));
        await Upload(host, c, [new Diamond { StockNumber = "T-9", Price = 1m }]);
        await Serilog.Log.CloseAndFlushAsync();

        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("office:" + Key));
        Assert.All(server.Requests, r => Assert.True(r.Contains(Key) || r.Contains(base64)));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(host.DataRoot, "Logs")));
        var text = host.AllDataText();
        Assert.Contains("T-9", text);
        Assert.DoesNotContain(Key, text);
        Assert.DoesNotContain(base64, text);
    }

    // ------------------------------------------------------------------ answers that are neither yes nor no

    [Theory]
    [InlineData(202)]
    [InlineData(204)]
    public async Task Success_code_that_is_not_in_the_list_is_not_confirmed_and_not_sent_twice(int code)
    {
        using var server = new ScriptedServer(_ => Http(code, ""));
        var c = NewCompany(server.Url, OneByOne); // 200, 201
        using var host = Host(c);
        var s = await Upload(host, c, File(1));
        Assert.Equal([UploadRecordStatus.Unknown], Statuses(s));
        Assert.Contains($"HTTP {code}", s.Records[0].Message);
        await Upload(host, c, File(1));
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(null, "<!DOCTYPE html><html><body>Please sign in</body></html>", "text/html", "web page")]
    [InlineData(null, "\r\n<!-- gateway --><HTML><body>Maintenance</body></HTML>", "application/json", "web page")]
    [InlineData(null, "{\"error\":\"account blocked\"}", "application/json", "account blocked")]
    [InlineData(null, "{\"errors\":[{\"message\":\"account blocked\"}]}", "application/json", "account blocked")]
    [InlineData("detail.reason", "{\"detail\":{\"reason\":\"account blocked\"}}", "application/json", "account blocked")]
    [InlineData("data.error.message", "{\"data\":{\"error\":{\"code\":17,\"message\":\"account blocked\"}}}", "application/json", "account blocked")]
    [InlineData("message", "{\"message\":\"Upload failed\"}", "application/json", "Upload failed")]
    [InlineData("detail", "{\"detail\":\"Invalid fields were ignored, diamond stored\"}", "application/json", "Invalid fields")] // both yes and no
    [InlineData("message", "{\"error\":{\"code\":17},\"message\":\"see code\"}", "application/json", "17")]
    [InlineData(null, "{\"success\":false}", "application/json", "false")]
    [InlineData(null, "{\"Success\":\"False\",\"message\":\"account on hold\"}", "application/json", "account on hold")]
    [InlineData(null, "{\"status\":\"error\"}", "application/json", "error")]
    [InlineData(null, "{\"status\":\"FAILED\",\"id\":3}", "application/json", "FAILED")]
    [InlineData(null, "{\"result\":\"ValidationError\"}", "application/json", "ValidationError")]
    [InlineData(null, "[{\"error\":\"account blocked\"}]", "application/json", "account blocked")]
    [InlineData(null, "[{\"id\":1},{\"success\":false}]", "application/json", "false")]
    public async Task Web_page_or_error_with_status_200_is_not_confirmed(string? errorPath, string body, string type, string shown)
    {
        using var server = new ScriptedServer(_ => Http(200, body, type: type));
        var c = NewCompany(server.Url, p => p.ErrorMessagePath = errorPath); // no success flag, no results path
        using var host = Host(c);
        var r = (await Upload(host, c, File(1))).Records[0];
        Assert.Equal(UploadRecordStatus.Unknown, r.Status);
        Assert.Contains(shown, r.Message);
        Assert.True((await Upload(host, c, File(1))).Records[0].SkippedAsUnconfirmed);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(200, "")]
    [InlineData(204, "")]
    [InlineData(200, "OK")]
    [InlineData(200, "<?xml version=\"1.0\"?><result>stored</result>")]
    [InlineData(201, "{\"id\":\"B-1\",\"message\":\"stored\"}")]
    [InlineData(200, "[{\"id\":1}]")]
    [InlineData(200, "{\"errors\":[],\"error\":null}")]
    [InlineData(200, "{\"errors\":{},\"error\":\"\"}")]
    [InlineData(200, "{\"errors\":0,\"error\":false}")]
    [InlineData(200, "{\"errors\":{\"price\":[]},\"error\":\" \"}")]
    [InlineData(200, "{\"error\":\"No error\"}")]
    [InlineData(200, "{\"error\":\"none\",\"errors\":\"No errors.\"}")]
    [InlineData(200, "{\"error\":{\"code\":0,\"message\":\"Success\"}}")]
    [InlineData(200, "{\"error\":{\"code\":\"200\",\"message\":\"Request processed\"}}")]
    [InlineData(200, "{\"error\":{\"message\":\"OK\"}}")]
    [InlineData(200, "{\"success\":true,\"status\":\"queued\"}")]
    [InlineData(200, "{\"status\":\"0 failed\"}")]
    [InlineData(201, "{\"id\":1,\"message\":\"Diamond created successfully\"}", "message")]
    [InlineData(201, "{\"id\":1,\"Msg\":\"Thank you\"}", "msg")]
    [InlineData(200, "{\"result\":{\"description\":\"Stored, 0 errors\"}}", "result.description")]
    [InlineData(200, "{\"error\":{\"code\":0,\"message\":\"Operation completed\"}}", "error.message")]
    [InlineData(200, "{\"id\":1}", "$")]
    public async Task Plain_success_answer_without_a_real_error_is_a_confirmation(int code, string body, string? errorPath = null)
    {
        using var server = new ScriptedServer(_ => Http(code, body));
        var c = NewCompany(server.Url, p => p.ErrorMessagePath = errorPath);
        using var host = Host(c);
        Assert.Equal([UploadRecordStatus.Success], Statuses(await Upload(host, c, File(1))));
    }

    [Fact]
    public async Task Result_with_an_error_message_but_no_status_is_not_confirmed()
    {
        using var server = new ScriptedServer(_ => Http(200, """{"results":[{"stock_no":"T-1","message":"Created successfully"},{"stock_no":"T-2","message":"certificate missing"}]}"""));
        var c = NewCompany(server.Url, p => (p.RecordResultsPath, p.RecordIdPath, p.RecordErrorPath) = ("results", "stock_no", "message"));
        using var host = Host(c);
        var s = await Upload(host, c, File(2));
        Assert.Equal([UploadRecordStatus.Success, UploadRecordStatus.Unknown], Statuses(s));
        Assert.Contains("certificate missing", s.Records[1].Message);
    }

    [Theory]
    [InlineData("status", "\"state\":\"accepted\"")]        // another name than configured
    [InlineData("status", "\"status\":null")]
    [InlineData("status", "\"status\":{\"code\":\"accepted\"}")]
    [InlineData(null, "\"status\":\"accepted\"")]             // the path was forgotten
    public async Task Result_without_a_readable_status_is_not_confirmed_and_not_sent_twice(string? statusPath, string status)
    {
        using var server = new ScriptedServer(_ => Http(200, $$"""{"results":[{"stock_no":"T-1",{{status}}},{"stock_no":"T-2",{{status}}}]}"""));
        var c = NewCompany(server.Url, p => { PerRecord(p); p.RecordStatusPath = statusPath; });
        using var host = Host(c);
        var s = await Upload(host, c, File(2));
        Assert.All(s.Records, r => Assert.True(r is { Status: UploadRecordStatus.Unknown, CanRetrySafely: false }));
        Assert.All(s.Records, r => Assert.Contains("without a status", r.Message));
        var upload = host.Get<UploadService>();
        Assert.Empty((await upload.PrepareRetryAsync(c, s, includeUnconfirmed: false)).Records);
        Assert.Equal(2, (await Upload(host, c, File(2))).SkippedCount);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("\"queued\"")]
    [InlineData("\"PENDING\"")]
    [InlineData("\"processing\",\"message\":\"will be checked\"")]
    [InlineData("\"stored\",\"message\":\"see our website\"")]    // a success under another name
    [InlineData("\"partially failed\"")]
    [InlineData("\"on hold\"")]                                  // unknown word, no error
    [InlineData("\"X7\",\"message\":\"No error\"")]
    [InlineData("\"X7\",\"message\":\"price missing\"")]
    [InlineData("\"listed\",\"message\":\"Live on marketplace\"")]
    public async Task Status_that_is_neither_accepted_nor_refused_is_not_confirmed_and_not_sent_twice(string status)
    {
        using var server = new ScriptedServer(_ => Http(200, $$"""{"results":[{"stock_no":"T-1","status":{{status}}}]}"""));
        var c = NewCompany(server.Url);
        using var host = Host(c);
        var s = await Upload(host, c, File(1));
        Assert.True(s.Records[0] is { Status: UploadRecordStatus.Unknown, CanRetrySafely: false }, s.Records[0].Message);
        Assert.True((await Upload(host, c, File(1))).Records[0].SkippedAsUnconfirmed);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("\"rejected\"")]
    [InlineData("\"ERROR\"")]
    [InlineData("\"validation_failed\"")]
    [InlineData("\"InvalidPrice\"")]
    [InlineData("\"duplicate\"")]
    [InlineData("\"declined\"")]
    [InlineData("\"not accepted\"")]
    [InlineData("422")]
    [InlineData("false", "true")]
    [InlineData("0", "1")]
    public async Task Clear_refusal_of_one_diamond_is_rejected_and_can_be_sent_again(string status, string accepted = "accepted")
    {
        using var server = new ScriptedServer(_ => Http(200, $$"""{"results":[{"stock_no":"T-1","status":{{status}}}]}"""));
        var c = NewCompany(server.Url, p => { PerRecord(p); p.RecordSuccessValue = accepted; });
        using var host = Host(c);
        Assert.True((await Upload(host, c, File(1))).Records[0] is { Status: UploadRecordStatus.Failed, CanRetrySafely: true });
        Assert.Equal(1, (await Upload(host, c, File(1))).FailedCount);
        Assert.Equal(2, server.Requests.Count);
    }

    // ------------------------------------------------------------------ credentials quoted by the company

    [Theory]
    [InlineData(AuthType.ApiKey)]
    [InlineData(AuthType.BearerToken)]
    [InlineData(AuthType.Basic)]
    [InlineData(AuthType.OAuth2ClientCredentials)]
    public async Task Credentials_quoted_in_an_error_are_masked_everywhere_and_the_reason_stays_readable(AuthType type)
    {
        const string token = "tok-secret-abcdef";
        using var server = new ScriptedServer(r =>
        {
            if (r.StartsWith("POST /token")) return Http(200, $$"""{"access_token":"{{token}}","expires_in":3600}""");
            var quoted = type == AuthType.ApiKey ? Header(r, "X-Partner-Key") : Header(r, "Authorization")!.Split(' ')[1];
            // Once in the middle, and once from character 490, where a text is cut off after 500.
            var start = $"No upload right for {quoted} on this account. ";
            return Http(403, $$"""{"error":"{{start.PadRight(490, '.')}}{{quoted}}"}""");
        });
        var c = NewCompany(server.Url);
        c.PostApi!.Auth = new AuthSettings { Type = type, ApiKeyName = "X-Partner-Key", Username = "office", ClientId = "client", TokenUrl = server.Url + "/token" };
        using var host = new AppHost(fileLogging: true);
        foreach (var name in new[] { SecretKeys.ApiKey, SecretKeys.BearerToken, SecretKeys.Password, SecretKeys.ClientSecret })
            host.Get<ISecretStore>().Set(SecretKeys.For(c.Id, ApiDirection.Post, name), Key);
        var s = await Upload(host, c, File(1));
        await Serilog.Log.CloseAndFlushAsync();

        var text = host.AllDataText();
        foreach (var secret in new[] { Key, token, Convert.ToBase64String(Encoding.UTF8.GetBytes("office:" + Key)) })
        {
            Assert.DoesNotContain(secret[..8], text); // not even the beginning
            Assert.DoesNotContain(secret[..8], s.Records[0].Message);
        }
        Assert.Contains("No upload right for *** on this account.", text);
        Assert.Contains("No upload right for *** on this account.", s.Records[0].Message);
    }

    [Fact]
    public async Task Whatever_is_handed_to_the_stores_is_masked()
    {
        var c = NewCompany("http://127.0.0.1:1");
        using var host = Host(c);
        var entry = new ApiHistoryEntry { Message = $"a {Key} b", Url = $"http://x/{Key}", RequestHeaders = $"H: {Key}", RequestBody = Key, ResponseBody = Key };
        await host.Get<IApiHistoryStore>().AddAsync(entry);
        await host.Get<IUploadSessionStore>().SaveAsync(new UploadSession { Records = [new UploadRecord { Key = "T-1", Message = $"a {Key} b" }] });
        Assert.DoesNotContain(Key, host.AllDataText());
        Assert.Equal("a *** b", (await host.Get<IApiHistoryStore>().QueryAsync(new HistoryQuery())).Single().Message);
        Assert.Equal("a *** b", (await host.Get<IUploadSessionStore>().ListAsync()).Single().Records[0].Message);
    }

    [Fact]
    public async Task Only_whole_credentials_are_masked()
    {
        var c = NewCompany("http://127.0.0.1:1");
        using var host = new AppHost();
        var secrets = host.Get<ISecretStore>();
        secrets.Set("a", "test");
        secrets.Set("b", "S100");
        secrets.Set("c", "p=w/1");
        secrets.Set("d", "K9x27hQm41LzTb"); // long enough to be unique: also masked where it touches other letters
        string Masked(string text) => host.Get<ISecretMasker>().Mask(text)!;
        const string harmless = "The latest tests: S1001, XS100, contest, testé.";
        Assert.Equal(harmless, Masked(harmless));
        Assert.Equal("***, '***' (***) k=*** latest ***", Masked("test, 'S100' (test) k=S100 latest test"));
        Assert.Equal("key*** invalid, 密钥***无效", Masked("keyK9x27hQm41LzTb invalid, 密钥K9x27hQm41LzTb无效"));
        // Directly after an escaped character it is still the whole value.
        Assert.Equal(@"k%3D***&x \n*** \u0022***\u0022", Masked(@"k%3Dtest&x \nS100 \u0022test\u0022"));
        Assert.Equal("*** and ***", Masked("p=w/1 and p%3Dw%2F1"));
        await host.Get<IApiHistoryStore>().AddAsync(new ApiHistoryEntry { Message = harmless, ResponseBody = "{\"k\":\"S100\"}" });
        var line = Assert.Single(await host.Get<IApiHistoryStore>().QueryAsync(new HistoryQuery()));
        Assert.Equal((harmless, "{\"k\":\"***\"}"), (line.Message, line.ResponseBody));
    }

    [Fact]
    public async Task Credentials_are_read_once_per_saved_report()
    {
        using var host = Host();
        var store = new CountingSecrets();
        var masker = new SecretMasker(store);
        var session = new UploadSession { Records = Enumerable.Range(1, 500).Select(i => new UploadRecord { Key = $"T-{i}", Message = $"a {Key} {i}" }).ToList() };
        await new JsonUploadSessionStore(host.Get<IAppPaths>(), masker).SaveAsync(session);
        Assert.Equal(1, store.Reads);
        Assert.Equal("a *** 500", session.Records[^1].Message);
    }

    private sealed class CountingSecrets : ISecretStore
    {
        public int Reads { get; private set; }
        public IReadOnlyCollection<string> KnownValues { get { Reads++; return [Key]; } }
        public string? Get(string key) => null;
        public void Set(string key, string? value) { }
        public bool Has(string key) => false;
        public void RemoveAllForCompany(Guid companyId) { }
        public IReadOnlyDictionary<string, string> ExportAll() => new Dictionary<string, string>();
        public void ImportAll(IReadOnlyDictionary<string, string> secrets, bool replace) { }
        public void Reload() { }
    }

    // ------------------------------------------------------------------ one idempotency key per attempt

    public enum Answer { Accepted, LostButStored, LostNotStored }

    /// <summary>Holds the last price of each diamond, like a company that updates by stock number.</summary>
    private sealed class PriceCompany(bool replaysKnownKeys)
    {
        private readonly Dictionary<string, string> _answers = [];
        public Dictionary<string, decimal> Prices { get; } = [];
        public List<(string Key, string Body, bool Replayed)> Received { get; } = [];
        public Answer Next { get; set; }

        public string? Respond(string request)
        {
            var key = Header(request, "Idempotency-Key")!;
            var replay = replaysKnownKeys && _answers.ContainsKey(key);
            Received.Add((key, BodyOf(request).ToJsonString(), replay));
            if (Next == Answer.LostNotStored) return null;
            if (!replay)
                foreach (var i in BodyOf(request)["items"]!.AsArray()) Prices[i!["stock_no"]!.ToString()] = i["price"]!.GetValue<decimal>();
            _answers[key] = AcceptAll(request);
            return Next == Answer.Accepted ? _answers[key] : null;
        }
    }

    private static Company KeyCompany(string url) => NewCompany(url, p => { PerRecord(p); p.IdempotencyHeaderName = "Idempotency-Key"; });
    private static readonly UploadOptions SendAgain = new() { AllowResendOfAccepted = true, AllowResendOfUnconfirmed = true };

    [Fact]
    public async Task Price_100_110_100_ends_at_100_whatever_answers_were_lost()
    {
        var problems = new List<string>();
        foreach (var replays in new[] { true, false })
        foreach (var first in Enum.GetValues<Answer>())
        foreach (var second in Enum.GetValues<Answer>())
        foreach (var third in Enum.GetValues<Answer>())
        {
            var name = $"replays {replays}: {first}, {second}, {third}";
            void Check(bool ok, string what) { if (!ok) problems.Add($"{name}: {what}"); }
            var company = new PriceCompany(replays);
            using var server = new ScriptedServer(company.Respond);
            var c = KeyCompany(server.Url);
            using var host = Host(c);

            async Task<UploadRecord> Send(AppHost h, decimal price, Answer answer, UploadOptions? options = null)
            {
                company.Next = answer;
                var r = (await Upload(h, c, File(1, price - 1), options)).Records[0]; // File adds 1
                Check(r.Status != UploadRecordStatus.Success || company.Prices["T-1"] == price, $"{price} shown as uploaded, company has {company.Prices.GetValueOrDefault("T-1")}");
                return r;
            }

            await Send(host, 100m, first);
            await Send(host, 110m, second);
            Check(company.Received.Count == 2, "a changed price is sent without asking");
            using var restarted = new AppHost(host.DataRoot);
            var back = await Send(restarted, 100m, third);
            var held = first != Answer.Accepted || second != Answer.Accepted;
            Check(back.SkippedAsUnconfirmed == held, $"back to 100: {back.Status} {back.Message}");
            if (held) await Send(restarted, 100m, third, SendAgain); // the user decides
            Check(company.Received.Count == 3 && company.Received.Select(r => r.Key).Distinct().Count() == 3, "three sends, three keys");

            if (third != Answer.Accepted)
            {
                using var again = new AppHost(host.DataRoot);
                Check((await Send(again, 100m, Answer.Accepted)).SkippedAsUnconfirmed, "not sent again without asking");
                Check((await Send(again, 100m, Answer.Accepted, SendAgain)).Status == UploadRecordStatus.Success, "repeat accepted");
                Check(company.Received[3].Key == company.Received[2].Key && company.Received[3].Body == company.Received[2].Body, "the repeat is the same request");
                Check(company.Received[3].Replayed == (replays && third == Answer.LostButStored), "recognised by the company");
            }
            Check(company.Prices["T-1"] == 100m, $"the company ends with {company.Prices["T-1"]}");
            var requests = company.Received.Count;
            Check((await Send(restarted, 100m, Answer.Accepted)) is { Status: UploadRecordStatus.Skipped, SkippedAsUnconfirmed: false }, "settled");
            Check(company.Received.Count == requests, "nothing sent after it is settled");
        }
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    [Fact]
    public async Task Accepted_data_sent_again_on_purpose_gets_a_new_key()
    {
        var company = new PriceCompany(replaysKnownKeys: true);
        using var server = new ScriptedServer(company.Respond);
        var c = KeyCompany(server.Url);
        using var host = Host(c);
        await Upload(host, c, File(2));
        Assert.Equal(2, (await Upload(host, c, File(2), SendAgain)).SuccessCount);
        Assert.Equal((2, false), (company.Received.Select(r => r.Key).Distinct().Count(), company.Received[1].Replayed));
    }

    [Fact]
    public async Task Repeat_after_a_restart_is_the_same_request_even_when_the_file_has_changed_around_it()
    {
        var company = new PriceCompany(replaysKnownKeys: true) { Next = Answer.LostButStored };
        using var server = new ScriptedServer(company.Respond);
        var c = KeyCompany(server.Url);
        using var host = Host(c);
        await Upload(host, c, File(2));
        company.Next = Answer.Accepted;
        using var restarted = new AppHost(host.DataRoot);
        var file = File(3);
        file.Reverse(); // T-3 is new, T-2 and T-1 are in another order
        var s = await Upload(restarted, c, file, SendAgain);
        Assert.Equal(3, s.SuccessCount);
        Assert.Equal((company.Received[0].Key, company.Received[0].Body, true), company.Received[1]);
        Assert.NotEqual(company.Received[0].Key, company.Received[2].Key);

        // Only one of two unconfirmed diamonds: another request, so another key and a warning for the user.
        company.Next = Answer.LostButStored;
        await Upload(restarted, c, File(2, 5000m));
        var half = await restarted.Get<UploadService>().PrepareAsync(c, File(1, 5000m), SendAgain);
        Assert.True(half.Records[0] is { Status: UploadRecordStatus.Pending, RepeatBatch: null, EarlierUnconfirmedAt: not null });
        await restarted.Get<UploadService>().SendAsync(c, half, null, CancellationToken.None);
        Assert.NotEqual(company.Received[3].Key, company.Received[4].Key);
    }

    [Fact]
    public async Task Safe_retry_is_refused_after_other_data_was_sent()
    {
        var company = new PriceCompany(replaysKnownKeys: true);
        using var server = new ScriptedServer(company.Respond);
        var c = KeyCompany(server.Url);
        using var host = Host(c);
        var upload = host.Get<UploadService>();
        company.Next = Answer.LostNotStored;
        var lost = await Upload(host, c, File(1, 2000m));
        Assert.True(lost.Records[0].CanRetrySafely);
        var prepared = await upload.PrepareRetryAsync(c, lost, includeUnconfirmed: false); // still possible here
        Assert.Equal(1, prepared.PendingCount);
        company.Next = Answer.Accepted;
        await Upload(host, c, File(1));

        Assert.Equal(0, (await upload.PrepareRetryAsync(c, lost, includeUnconfirmed: false)).PendingCount);
        await upload.SendAsync(c, prepared, null, CancellationToken.None); // checked again at the moment of sending
        Assert.True(prepared.Records[0].SkippedAsUnconfirmed);
        Assert.Equal((2, 1001m), (company.Received.Count, company.Prices["T-1"]));
    }

    [Fact]
    public async Task Refused_new_attempt_is_not_offered_as_a_safe_repeat_of_the_older_doubt()
    {
        var calls = 0;
        using var server = new ScriptedServer(r => ++calls == 1 ? null : Http(422, """{"error":"closed today"}"""));
        var c = KeyCompany(server.Url);
        using var host = Host(c);
        await Upload(host, c, File(2)); // stored?
        Assert.Equal(1, (await Upload(host, c, File(1), SendAgain)).FailedCount); // one of them, new key, refused
        var again = await host.Get<UploadService>().PrepareAsync(c, File(1), SendAgain);
        Assert.True(again.Records[0] is { RepeatBatch: null, EarlierUnconfirmedAt: not null }); // so the user is warned about duplicates
        Assert.Equal(1, (await Upload(host, c, File(1))).SkippedCount);
    }

    [Fact]
    public async Task Ledger_of_an_older_version_loads_and_its_unconfirmed_data_is_never_sent_automatically()
    {
        var company = new PriceCompany(replaysKnownKeys: true);
        using var server = new ScriptedServer(company.Respond);
        var c = KeyCompany(server.Url);
        using var host = Host(c);
        var upload = host.Get<UploadService>();
        var hashes = (await upload.PrepareAsync(c, File(2), new UploadOptions())).Records.Select(r => r.PayloadHash).ToList();
        await System.IO.File.WriteAllTextAsync(Path.Combine(host.Get<IAppPaths>().HistoryDir, JsonUploadLedger.FileName), $$"""
            { "{{c.Id:N}}|T-1": { "hash": "{{hashes[0]}}", "at": "2026-12-01T10:00:00+05:30" },
              "{{c.Id:N}}|T-2": { "hash": "", "at": "0001-01-01T00:00:00+00:00", "unconfirmed": { "{{hashes[1]}}": "2026-12-01T10:00:00+05:30" } } }
            """);
        var s = await Upload(host, c, File(2));
        Assert.Equal([false, true], s.Records.Select(r => r.SkippedAsUnconfirmed));
        Assert.Equal(2, s.SkippedCount);
        Assert.Empty(company.Received);
        var allowed = await upload.PrepareAsync(c, File(2), new UploadOptions { AllowResendOfUnconfirmed = true });
        Assert.True(allowed.Records[1] is { Status: UploadRecordStatus.Pending, RepeatBatch: null }); // the user is warned
        await upload.SendAsync(c, allowed, null, CancellationToken.None);
        Assert.Equal(1, allowed.SuccessCount);
    }

    [Fact]
    public async Task Restoring_an_old_backup_does_not_bring_an_old_key_back()
    {
        var company = new PriceCompany(replaysKnownKeys: true) { Next = Answer.LostButStored };
        using var server = new ScriptedServer(company.Respond);
        var c = KeyCompany(server.Url);
        using var host = Host(c);
        await Upload(host, c, File(1));
        var ledger = Path.Combine(host.Get<IAppPaths>().HistoryDir, JsonUploadLedger.FileName);
        var backup = Path.Combine(host.DataRoot, "ledger-from-backup.json");
        System.IO.File.Copy(ledger, backup);
        company.Next = Answer.Accepted;
        await Upload(host, c, File(1, 2000m));

        JsonUploadLedger.MergeInto(backup, ledger);
        System.IO.File.Copy(backup, ledger, overwrite: true);
        using var restored = new AppHost(host.DataRoot);
        Assert.Equal(1, (await Upload(restored, c, File(1), SendAgain)).SuccessCount);
        Assert.NotEqual(company.Received[0].Key, company.Received[2].Key);
        Assert.Equal(1001m, company.Prices["T-1"]);
    }

    // ------------------------------------------------------------------ price changes and waiting

    [Fact]
    public async Task Old_price_after_an_unconfirmed_new_price_is_held_back_until_the_user_decides()
    {
        var calls = 0;
        using var server = new ScriptedServer(r => ++calls == 2 ? null : AcceptAll(r)); // the second price is stored, its answer lost
        var c = NewCompany(server.Url);
        using var host = Host(c);
        await Upload(host, c, File(1));
        Assert.Equal([UploadRecordStatus.Unknown], Statuses(await Upload(host, c, File(1, 2000m))));

        // The company may have either price: not "already accepted", and not sent without asking. Also not by an upload prepared earlier.
        using var restarted = new AppHost(host.DataRoot);
        var back = (await Upload(restarted, c, File(1))).Records[0];
        Assert.True(back is { Status: UploadRecordStatus.Skipped, SkippedAsUnconfirmed: true }, back.Message);
        Assert.Contains("never confirmed", back.Message);
        Assert.Equal(2, calls);

        // The user decides to send it; once accepted it is settled and never sent again.
        Assert.Equal(1, (await Upload(restarted, c, File(1), new UploadOptions { AllowResendOfUnconfirmed = true })).SuccessCount);
        var settled = (await Upload(restarted, c, File(1))).Records[0];
        Assert.True(settled is { Status: UploadRecordStatus.Skipped, SkippedAsUnconfirmed: false }, settled.Message);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Old_price_prepared_before_the_new_price_got_lost_is_not_sent_either()
    {
        var calls = 0;
        using var server = new ScriptedServer(r => ++calls == 2 ? null : AcceptAll(r));
        var c = NewCompany(server.Url);
        using var host = Host(c);
        var upload = host.Get<UploadService>();
        var prepared = await upload.PrepareAsync(c, File(1), new UploadOptions()); // window 1 waits on the review page
        await Upload(host, c, File(1));
        await Upload(host, c, File(1, 2000m));
        await upload.SendAsync(c, prepared, null, CancellationToken.None);
        Assert.True(prepared.Records[0] is { Status: UploadRecordStatus.Skipped, SkippedAsUnconfirmed: true }, prepared.Records[0].Message);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData(6, 5, 6.5)]
    [InlineData(3600, 30, 30)]  // never longer than 30 seconds, like a number of seconds
    [InlineData(-60, 0, 0)]     // already over
    public async Task Too_many_requests_with_a_date_waits_until_then(int seconds, double atLeast, double atMost)
    {
        var calls = 0;
        // The company's clock is two hours ahead of this computer: only the difference between its own times counts.
        using var server = new ScriptedServer(r => ++calls == 1
            ? Http(429, "", $"Date: {DateTimeOffset.UtcNow.AddHours(2):R}\r\nRetry-After: {DateTimeOffset.UtcNow.AddHours(2).AddSeconds(seconds):R}\r\n")
            : AcceptAll(r));
        var c = NewCompany(server.Url);
        using var host = Host(c);
        var waited = new List<TimeSpan>();
        ((ApiHttpClient)host.Get<IApiClient>()).Delay = (t, _) => { waited.Add(t); return Task.CompletedTask; };
        Assert.Equal(1, (await Upload(host, c, File(1))).SuccessCount);
        Assert.InRange(Assert.Single(waited).TotalSeconds, atLeast, atMost);
    }
}

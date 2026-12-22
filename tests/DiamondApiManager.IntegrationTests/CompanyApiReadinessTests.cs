using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Testing;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;

namespace DiamondApiManager.IntegrationTests;

/// <summary>The log file is shared by the whole test process, so these tests do not run beside others that use it.</summary>
[CollectionDefinition(nameof(RunsAlone), DisableParallelization = true)]
public class RunsAlone;

/// <summary>
/// What the first uploads of one or two diamonds to a real company can run into: every kind of answer, duplicates, limits and
/// credentials. The "company" is a scripted server on this computer. No real company is contacted, so passing these tests
/// does not prove that any real company works.
/// Tests with a Skip reason show a known defect: they state the wanted result and fail today.
/// </summary>
[Collection(nameof(RunsAlone))]
public class CompanyApiReadinessTests
{
    private const string Key = "partner-key-9f27c1";
    private const string Defect = "Known defect, not fixed yet: ";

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
    private static void StatusCodeOnly(PostPayloadSettings p) { }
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
        var s = await Upload(host, c, File(2));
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

    // ------------------------------------------------------------------ known defects

    [Theory(Skip = Defect + "a 2xx code missing from 'Success HTTP codes' is shown as Rejected, so the same file is sent twice.")]
    [InlineData(202)]
    [InlineData(204)]
    public async Task Success_code_that_is_not_in_the_list_is_not_confirmed(int code)
    {
        using var server = new ScriptedServer(_ => Http(code, ""));
        var c = NewCompany(server.Url, OneByOne); // 200, 201
        using var host = Host(c);
        Assert.Equal([UploadRecordStatus.Unknown], Statuses(await Upload(host, c, File(1))));
        await Upload(host, c, File(1));
        Assert.Single(server.Requests);
    }

    [Theory(Skip = Defect + "without a success flag or results path, any 200 answer is shown as Uploaded.")]
    [InlineData("<html><body>Please sign in</body></html>", "text/html")]
    [InlineData("{\"error\":\"account blocked\"}", "application/json")]
    public async Task Web_page_or_error_with_status_200_is_not_shown_as_uploaded(string body, string type)
    {
        using var server = new ScriptedServer(_ => Http(200, body, type: type));
        var c = NewCompany(server.Url, StatusCodeOnly);
        using var host = Host(c);
        Assert.NotEqual(UploadRecordStatus.Success, (await Upload(host, c, File(1))).Records[0].Status);
    }

    [Fact(Skip = Defect + "without a status path in the results, a diamond with an error message is shown as Uploaded.")]
    public async Task Result_with_an_error_message_but_no_status_is_not_shown_as_uploaded()
    {
        using var server = new ScriptedServer(_ => Http(200, """{"results":[{"stock_no":"T-1"},{"stock_no":"T-2","message":"certificate missing"}]}"""));
        var c = NewCompany(server.Url, p => (p.RecordResultsPath, p.RecordIdPath, p.RecordErrorPath) = ("results", "stock_no", "message"));
        using var host = Host(c);
        Assert.Equal([UploadRecordStatus.Success, UploadRecordStatus.Failed], Statuses(await Upload(host, c, File(2))));
    }

    [Fact(Skip = Defect + "a key repeated in the company's error message is saved as plain text in history and in the upload report.")]
    public async Task Key_repeated_in_the_error_message_is_not_written_to_disk()
    {
        using var server = new ScriptedServer(r => Http(401, $$"""{"error":"Invalid key {{Header(r, "X-Partner-Key")}}"}"""));
        var c = NewCompany(server.Url);
        using var host = Host(c);
        await Upload(host, c, File(1));
        Assert.DoesNotContain(Key, host.AllDataText());
    }

    [Fact(Skip = Defect + "an access token repeated in the company's error message is saved as plain text.")]
    public async Task Access_token_repeated_in_the_error_message_is_not_written_to_disk()
    {
        using var server = new ScriptedServer(r => r.StartsWith("POST /token")
            ? Http(200, """{"access_token":"tok-secret-abcdef","expires_in":3600}""")
            : Http(403, """{"error":"No upload right for tok-secret-abcdef"}"""));
        var c = NewCompany(server.Url);
        c.PostApi!.Auth = new AuthSettings { Type = AuthType.OAuth2ClientCredentials, ClientId = "client", TokenUrl = server.Url + "/token" };
        using var host = Host(c);
        host.Get<ISecretStore>().Set(SecretKeys.For(c.Id, ApiDirection.Post, SecretKeys.ClientSecret), "client-secret-551");
        await Upload(host, c, File(1));
        Assert.DoesNotContain("tok-secret-abcdef", host.AllDataText());
    }

    [Fact(Skip = Defect + "going back to the old price is skipped although a newer price may have reached the company.")]
    public async Task Old_price_after_an_unconfirmed_new_price_is_not_called_already_accepted()
    {
        var calls = 0;
        using var server = new ScriptedServer(r => ++calls == 2 ? null : AcceptAll(r)); // the second price is stored, its answer lost
        var c = NewCompany(server.Url);
        using var host = Host(c);
        await Upload(host, c, File(1));
        await Upload(host, c, File(1, 2000m));
        var back = (await Upload(host, c, File(1))).Records[0];
        Assert.False(back is { Status: UploadRecordStatus.Skipped, SkippedAsUnconfirmed: false }, back.Message);
    }

    [Fact(Skip = Defect + "a Retry-After given as a date is ignored; the request is repeated after 2 seconds.")]
    public async Task Too_many_requests_with_a_date_waits_until_then()
    {
        var calls = 0;
        var until = DateTimeOffset.UtcNow.AddSeconds(6);
        var repeatedAt = DateTimeOffset.MinValue;
        using var server = new ScriptedServer(r =>
        {
            if (++calls == 1) return Http(429, "", $"Retry-After: {until:R}\r\n");
            repeatedAt = DateTimeOffset.UtcNow;
            return AcceptAll(r);
        });
        var c = NewCompany(server.Url);
        using var host = Host(c);
        await Upload(host, c, File(1));
        Assert.True(repeatedAt >= until.AddSeconds(-1), $"Repeated {(until - repeatedAt).TotalSeconds:N1} seconds too early.");
    }
}

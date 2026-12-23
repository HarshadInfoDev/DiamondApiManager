using System.Text;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;
using DiamondApiManager.Infrastructure.Http;
using DiamondApiManager.Infrastructure.Security;

namespace DiamondApiManager.IntegrationTests;

/// <summary>
/// "Uploaded" only when the answer says so, "Rejected" (free to send again) only on a clear refusal, everything else "Not confirmed".
/// The "company" is a scripted server on this computer. No real company is contacted.
/// </summary>
public class CompanyAnswerTests
{
    private const UploadRecordStatus Uploaded = UploadRecordStatus.Success;
    private const UploadRecordStatus Rejected = UploadRecordStatus.Failed;
    private const UploadRecordStatus NotConfirmed = UploadRecordStatus.Unknown;

    private static string Http(int code, string body, string type = "application/json") =>
        $"HTTP/1.1 {code} X\r\nContent-Type: {type}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

    private static Company NewCompany(string url, Action<PostPayloadSettings> change)
    {
        var payload = new PostPayloadSettings { Mode = PayloadMode.Array, ErrorMessagePath = "error" };
        change(payload);
        return new Company
        {
            Name = "Scripted company", Code = "SC",
            PostApi = new ApiEndpointConfig
            {
                EndpointUrl = url + "/upload", HttpMethod = "POST", TimeoutSeconds = 10, Payload = payload,
                Auth = new AuthSettings { Type = AuthType.ApiKey, ApiKeyName = "X-Partner-Key" },
                Mapping = new MappingProfile { Fields = [new(CanonicalFields.StockNumber, "stock_no", true), new(CanonicalFields.FinalPrice, "price")] }
            }
        };
    }

    private static void Plain(PostPayloadSettings p) { }
    private static void PerRecord(PostPayloadSettings p) =>
        (p.RecordResultsPath, p.RecordIdPath, p.RecordStatusPath, p.RecordSuccessValue, p.RecordErrorPath) = ("results", "stock_no", "status", "accepted", "message");

    private static AppHost Host(Company c, string key = "partner-key-9f27c1")
    {
        var host = new AppHost();
        host.Get<ISecretStore>().Set(SecretKeys.For(c.Id, ApiDirection.Post, SecretKeys.ApiKey), key);
        return host;
    }

    private static List<Diamond> File(int count) =>
        Enumerable.Range(1, count).Select(i => new Diamond { StockNumber = $"T-{i}", Price = 1000m + i, SourceRow = i + 1 }).ToList();

    private static async Task<UploadSession> Upload(AppHost host, Company c, int count)
    {
        var upload = host.Get<UploadService>();
        return await upload.SendAsync(c, await upload.PrepareAsync(c, File(count), new UploadOptions()), null, CancellationToken.None);
    }

    /// <summary>Uploads and checks the results, and that exactly the clearly refused diamonds may be sent again.</summary>
    private static async Task Check(Action<PostPayloadSettings> settings, int code, string body, params UploadRecordStatus[] expected)
    {
        using var server = new ScriptedServer(_ => Http(code, body));
        var c = NewCompany(server.Url, settings);
        using var host = Host(c);
        var s = await Upload(host, c, expected.Length);
        Assert.True(expected.SequenceEqual(s.Records.Select(r => r.Status)), $"HTTP {code} {body}: " + string.Join("; ", s.Records.Select(r => $"{r.Status} {r.Message}")));

        var again = await host.Get<UploadService>().PrepareAsync(c, File(expected.Length), new UploadOptions());
        Assert.Equal(expected.Select(e => e == Rejected ? UploadRecordStatus.Pending : UploadRecordStatus.Skipped), again.Records.Select(r => r.Status));
        Assert.Equal(expected.Select(e => e == NotConfirmed), again.Records.Select(r => r.SkippedAsUnconfirmed));
    }

    // ------------------------------------------------------------------ success flag

    [Theory]
    [InlineData("status", "ok", "{\"status\":\"OK\"}", Uploaded)]
    [InlineData("status", "ok", "{\"status\":\"queued\"}", NotConfirmed)]
    [InlineData("status", "ok", "{\"status\":\"success\"}", NotConfirmed)]
    [InlineData("status", "ok", "{\"status\":\"partially failed\"}", NotConfirmed)]
    [InlineData("status", "ok", "{\"status\":\"not yet accepted\"}", NotConfirmed)]
    [InlineData("status", "ok", "{\"status\":\"0 of 2 failed\"}", NotConfirmed)]
    [InlineData("status", "ok", "{\"status\":500}", NotConfirmed)]
    [InlineData("status", "ok", "{\"status\":{\"failed\":0}}", NotConfirmed)]
    [InlineData("status", "ok", "{\"status\":\"rejected\"}", Rejected)]
    [InlineData("status", "ok", "{\"status\":401}", Rejected)]
    [InlineData("success", "true", "{\"success\":true}", Uploaded)]
    [InlineData("success", "true", "{\"success\":1}", Uploaded)]
    [InlineData("success", "1", "{\"success\":true}", Uploaded)]
    [InlineData("success", null, "{\"success\":true}", Uploaded)]
    [InlineData("success", "true", "{\"success\":true,\"status\":\"queued\"}", Uploaded)]
    [InlineData("success", "true", "{\"success\":true,\"failed\":1}", NotConfirmed)]
    [InlineData("success", "true", "{\"success\":false}", Rejected)]
    [InlineData("success", "true", "{\"success\":0}", Rejected)]
    [InlineData("success", "true", "{\"success\":false,\"error\":\"unknown shape, accepted are RD and OV\"}", Rejected)]
    [InlineData("success", "true", "{\"success\":false,\"inserted\":0,\"failed\":2}", Rejected)]
    [InlineData("success", "true", "{\"success\":false,\"inserted\":1,\"failed\":1}", NotConfirmed)]
    [InlineData("success", "true", "{\"success\":false,\"status\":\"processing\"}", NotConfirmed)]
    public async Task Success_flag_is_a_refusal_only_when_it_clearly_says_so(string path, string? value, string body, UploadRecordStatus expected) =>
        await Check(p => (p.SuccessFlagPath, p.SuccessValue) = (path, value), 200, body, expected, expected);

    // ------------------------------------------------------------------ results per diamond

    private const string T1Accepted = "{\"stock_no\":\"T-1\",\"status\":\"accepted\"}";
    private const string T2Rejected = "{\"stock_no\":\"T-2\",\"status\":\"rejected\",\"message\":\"price missing\"}";

    [Theory]
    [InlineData(200, "[" + T1Accepted + "," + T2Rejected + "]", Uploaded, Rejected)]
    [InlineData(400, "[" + T1Accepted + "," + T2Rejected + "]", Uploaded, Rejected)] // T-2 explains the 400
    [InlineData(400, "[" + T1Accepted + ",{\"stock_no\":\"T-2\",\"status\":\"accepted\"}]", NotConfirmed, NotConfirmed)]
    [InlineData(400, "[{\"stock_no\":\"T-1\",\"status\":\"stored\"}," + T2Rejected + "]", NotConfirmed, Rejected)]
    [InlineData(400, "[" + T2Rejected + "]", NotConfirmed, Rejected)]
    [InlineData(422, "[" + T1Accepted + ",{\"stock_no\":\"T-1\",\"status\":\"rejected\"}," + T2Rejected + "]", NotConfirmed, Rejected)]
    [InlineData(422, "[{\"stock_no\":\"T-1\"},{\"stock_no\":\"T-2\",\"message\":\"price missing\"}]", NotConfirmed, Rejected)]
    [InlineData(422, "[]", Rejected, Rejected)]
    [InlineData(200, "[]", NotConfirmed, NotConfirmed)]
    [InlineData(500, "[" + T1Accepted + "," + T2Rejected + "]", NotConfirmed, Rejected)]
    [InlineData(200, "[{\"stock_no\":\"T-1\",\"status\":\"accepted\",\"message\":\"failed: not stored\"}," + T2Rejected + "]", NotConfirmed, Rejected)]
    [InlineData(200, "[{\"stock_no\":\"T-1\",\"status\":\"accepted\",\"message\":\"Live on marketplace, no remarks, images pending\"}," + T2Rejected + "]", Uploaded, Rejected)]
    public async Task Each_diamond_gets_only_what_its_own_result_clearly_says(int code, string results, UploadRecordStatus first, UploadRecordStatus second) =>
        await Check(PerRecord, code, $$"""{"results":{{results}}}""", first, second);

    [Theory]
    [InlineData("\"success\":false,\"error\":\"rolled back\"", NotConfirmed)]
    [InlineData("\"error\":\"rolled back\"", NotConfirmed)]
    [InlineData("\"success\":true,\"error\":null", Uploaded)]
    public async Task Accepted_diamond_in_an_answer_that_failed_as_a_whole_is_not_confirmed(string rest, UploadRecordStatus expected)
    {
        var body = $$"""{{{rest}},"results":[{{T1Accepted}}]}""";
        await Check(PerRecord, 200, body, expected);
        await Check(p => { PerRecord(p); (p.SuccessFlagPath, p.SuccessValue) = ("success", "true"); }, 200, body, expected);
    }

    [Theory]
    [InlineData("{\"success\":true}", NotConfirmed)]
    [InlineData("{\"success\":true,\"results\":null}", NotConfirmed)]
    [InlineData("{\"success\":true,\"results\":\"2 stored\"}", NotConfirmed)]
    [InlineData("{\"success\":true,\"results\":{\"T-1\":{\"status\":\"rejected\"}}}", NotConfirmed)]
    [InlineData("{\"success\":false,\"error\":\"closed today\"}", Rejected)]
    public async Task Success_flag_does_not_replace_missing_results(string body, UploadRecordStatus expected) =>
        await Check(p => { PerRecord(p); (p.SuccessFlagPath, p.SuccessValue) = ("success", "true"); }, 200, body, expected, expected);

    [Theory]
    [InlineData("listed", "\"listed\"", Uploaded)]
    [InlineData("listed", "\"listed_with_errors\"", NotConfirmed)]
    [InlineData("listed", "\"not listed\"", Rejected)]
    [InlineData("1", "true", Uploaded)]
    [InlineData("true", "0", Rejected)]
    [InlineData(null, "\"rejected\"", Rejected)]
    [InlineData(null, "\"partially failed\"", NotConfirmed)]
    [InlineData(null, "\"queued\"", NotConfirmed)]
    [InlineData(null, "\"stored\",\"message\":\"Created\"", Uploaded)]
    [InlineData(null, "\"\",\"message\":\"Cannot be accepted: price missing\"", NotConfirmed)]
    [InlineData(null, "\"\",\"message\":\"Couldn't be stored\"", NotConfirmed)]
    public async Task Status_of_a_diamond_is_compared_with_the_accepted_value_or_read_when_there_is_none(string? accepted, string status, UploadRecordStatus expected) =>
        await Check(p => { PerRecord(p); p.RecordSuccessValue = accepted; }, 200, $$"""{"results":[{"stock_no":"T-1","status":{{status}}}]}""", expected);

    // ------------------------------------------------------------------ neither a flag nor results configured

    [Theory]
    [InlineData("{\"status\":401,\"message\":\"Invalid token\"}")]
    [InlineData("{\"statusCode\":500}")]
    [InlineData("{\"code\":401}")]
    [InlineData("{\"code\":1001,\"message\":\"Session expired\"}")]
    [InlineData("{\"status\":\"unsuccessful\"}")]
    [InlineData("{\"status\":\"partially failed\"}")]
    [InlineData("{\"status\":\"partially accepted\"}")]
    [InlineData("{\"status\":\"queued\"}")]
    [InlineData("{\"id\":7,\"status\":\"queued\",\"created\":1766480000}")] // a job; the number is a time stamp
    [InlineData("{\"success\":\"no\"}")]
    [InlineData("{\"accepted\":0}")]
    [InlineData("{\"data\":{\"success\":false}}")]
    [InlineData("{\"inserted\":0,\"failed\":2}")]
    [InlineData("{\"inserted\":1,\"failed\":200}")]
    [InlineData("{\"id\":1,\"errorMessage\":\"price missing\"}")]
    [InlineData("{\"error\":{\"code\":0,\"message\":\"failed to store\"}}")]
    [InlineData("{\"message\":\"Diamond couldn't be stored\"}")]
    [InlineData("{\"detail\":\"Please sign in\"}")]
    [InlineData("{\"succ")]
    [InlineData("{\"success\":true,\"id\":")]
    [InlineData("{\"success\":true,\"success\":false}")]
    [InlineData("\"Unauthorized\"")]
    [InlineData("false")]
    [InlineData("ERROR: invalid API key")]
    [InlineData("Please sign in")]
    [InlineData("<h1>502 Bad Gateway</h1>")]
    [InlineData("<result><success>false</success></result>")]
    public async Task Failure_or_doubt_inside_a_success_code_is_not_confirmed(string body) => await Check(Plain, 200, body, NotConfirmed, NotConfirmed);

    [Theory]
    [InlineData(200, "")]
    [InlineData(201, "")]
    [InlineData(204, "")]
    [InlineData(200, "{}")]
    [InlineData(200, "OK")]
    [InlineData(200, "true")]
    [InlineData(201, "4711")]
    [InlineData(200, "{\"success\":true}")]
    [InlineData(200, "{\"ok\":true}")]
    [InlineData(200, "{\"status\":\"ok\",\"dry_run\":true}")]
    [InlineData(201, "{\"status\":\"ok\",\"id\":\"B-UP-00001\"}")]
    [InlineData(200, "{\"code\":0,\"msg\":\"success\",\"data\":null}")]
    [InlineData(200, "{\"status\":200,\"message\":\"Thank you\"}")]
    [InlineData(200, "{\"created\":1,\"updated\":0,\"failed\":0,\"errors\":[]}")]
    [InlineData(200, "{\"message\":\"2 stored, 0 failed, no errors\"}")]
    [InlineData(200, "<result><stored>2</stored></result>")]
    [InlineData(200, "{\"stock_no\":\"T-1\",\"price\":1001,\"status\":\"Available\",\"description\":\"Not treated, no milky\",\"created_at\":\"2026-12-23T10:00:00Z\",\"updated_at\":null}")]
    [InlineData(201, "{\"data\":[{\"stock_no\":\"T-1\",\"state\":\"Available\"},{\"stock_no\":\"T-2\",\"eyeClean\":\"no\"}]}")]
    public async Task Normal_success_is_uploaded(int code, string body) => await Check(Plain, code, body, Uploaded, Uploaded);

    [Theory]
    [InlineData(409, "{\"error\":\"request is still being processed\"}", NotConfirmed)]
    [InlineData(409, "{\"error\":{\"message\":\"a request with this key is still running\"}}", NotConfirmed)]
    [InlineData(409, "This request was already processed", NotConfirmed)]
    [InlineData(409, "{\"error\":\"stock number already exists\"}", Rejected)]
    [InlineData(422, "{\"error\":\"The request could not be processed\"}", Rejected)]
    [InlineData(400, "{\"error\":\"unknown shape code\"}", Rejected)]
    [InlineData(400, "{\"inserted\":1,\"failed\":1}", NotConfirmed)]
    [InlineData(500, "{\"error\":\"rejected\"}", NotConfirmed)]
    public async Task Error_code_is_a_refusal_unless_the_diamond_may_be_stored(int code, string body, UploadRecordStatus expected) =>
        await Check(Plain, code, body, expected, expected);

    // ------------------------------------------------------------------ safe repeats

    [Theory]
    [InlineData("header")]
    [InlineData("url")]
    [InlineData("method")]
    [InlineData("parameter")]
    public async Task Unconfirmed_upload_is_not_repeated_silently_after_the_request_settings_changed(string changed)
    {
        using var server = new ScriptedServer(r => r.StartsWith("POST /upload HTTP", StringComparison.Ordinal) && r.Contains("X-Wrong", StringComparison.OrdinalIgnoreCase) ? null : Http(200, "{\"ok\":true}"));
        var c = NewCompany(server.Url, p => p.IdempotencyHeaderName = "X-Wrong");
        using var host = Host(c);
        var upload = host.Get<UploadService>();
        var lost = await Upload(host, c, 2);
        Assert.All(lost.Records, r => Assert.True(r.CanRetrySafely));
        var prepared = await upload.PrepareRetryAsync(c, lost, includeUnconfirmed: false);
        Assert.Equal(2, prepared.PendingCount); // nothing changed yet

        var api = c.PostApi!;
        if (changed == "header") api.Payload.IdempotencyHeaderName = "Idempotency-Key";
        else if (changed == "url") api.EndpointUrl = server.Url + "/v2/upload";
        else if (changed == "method") api.HttpMethod = "PUT";
        else api.QueryParameters.Add(new KeyValueItem("account", "2"));

        Assert.All((await upload.PrepareRetryAsync(c, lost, includeUnconfirmed: false)).Records, r => Assert.True(r.SkippedAsUnconfirmed));
        await upload.SendAsync(c, prepared, null, CancellationToken.None); // checked again at the moment of sending
        Assert.All(prepared.Records, r => Assert.True(r.SkippedAsUnconfirmed));
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Repeat_answered_with_still_running_keeps_the_same_key()
    {
        var calls = 0;
        using var server = new ScriptedServer(_ => ++calls switch { 1 => null, 2 => Http(409, "{\"error\":\"still running\"}"), _ => Http(200, "{\"ok\":true}") });
        var c = NewCompany(server.Url, p => p.IdempotencyHeaderName = "Idempotency-Key");
        using var host = Host(c);
        var upload = host.Get<UploadService>();
        var s = await Upload(host, c, 1);
        for (var i = 0; i < 2; i++) s = await upload.SendAsync(c, await upload.PrepareRetryAsync(c, s, includeUnconfirmed: false), null, CancellationToken.None);
        Assert.Equal(Uploaded, s.Records[0].Status);
        var keys = server.Requests.Select(r => r.Split("\r\n").Single(l => l.StartsWith("Idempotency-Key:", StringComparison.OrdinalIgnoreCase))).ToList();
        Assert.Equal(3, keys.Count);
        Assert.Single(keys.Distinct());
    }

    // ------------------------------------------------------------------ credentials

    /// <summary>The key as a company may write it: name of the notation, the key, and the text inside a JSON string.</summary>
    [Theory]
    [InlineData("Ab3+dE7/gH1kLmN0p==", "Ab3+dE7/gH1kLmN0p==")]
    [InlineData("Ab3+dE7/gH1kLmN0p==", "Ab3\\u002BdE7\\/gH1kLmN0p\\u003d\\u003D")]
    [InlineData("Ab3+dE7/gH1kLmN0p==", "Ab3%2bdE7%2fgH1kLmN0p%3d%3d")]
    [InlineData("Ab3+dE7/gH1kLmN0p==", "Ab3%2BdE7/gH1kLmN0p%3D=")]
    [InlineData("Ab3+dE7/gH1kLmN0p==", "Ab3%252bdE7%252fgH1kLmN0p%253d%253d")]
    [InlineData("Ab3+dE7/gH1kLmN0p==", "Ab3&#43;dE7&#x2F;gH1kLmN0p==")]
    [InlineData("Pa\"ss\\word12345", "Pa\\\"ss\\\\word12345")]
    [InlineData("Pa\"ss\\word12345", "Pa\\u0022ss\\u005cword12345")]
    [InlineData("Pa\"ss\\word12345", "Pa&quot;ss\\\\word12345")]
    [InlineData("Pa\"ss\\word12345", "Pa\\\\\\\"ss\\\\\\\\word12345")] // JSON quoted inside JSON
    [InlineData("my password 12345", "my%20password+12345")]
    public async Task Key_is_masked_in_every_notation(string key, string written)
    {
        // As a text, inside an error object (which is shown as JSON), and in an answer that is not valid JSON.
        foreach (var body in new[] { $$"""{"error":"key {{written}} unknown"}""", $$$"""{"error":{"code":17,"detail":"key {{{written}}} unknown"}}""", $$"""{"error":"key {{written}} unknown"} x""" })
        {
            using var server = new ScriptedServer(_ => Http(400, body));
            var c = NewCompany(server.Url, Plain);
            using var host = Host(c, key);
            var s = await Upload(host, c, 1);
            var history = await host.Get<IApiHistoryStore>().QueryAsync(new HistoryQuery());
            Assert.Contains(history, h => h.ResponseBody?.Contains("key *** unknown") == true);
            var report = Assert.Single(await host.Get<IUploadSessionStore>().ListAsync()).Records[0].Message;
            var texts = history.SelectMany(h => new[] { h.Message, h.ResponseBody }).Append(s.Records[0].Message).Append(report).Append(host.AllDataText());
            foreach (var part in new[] { "gH1kLmN0p", "word12345", "password" }) Assert.All(texts, t => Assert.DoesNotContain(part, t ?? ""));
        }
    }

    [Theory]
    [InlineData("{\"error\":\"no\",\"error\":\"twice\",\"access_token\":\"zzz-unknown-1\"}")]
    [InlineData("{\"error\":\"broken \\ud800 escape\",\"access_token\":\"zzz-unknown-1\"}")]
    [InlineData("{\"error\":\"cut off\",\"access_token\":\"zzz-unknown-1")]
    [InlineData("{\"error\":\"list\",\"refresh_tokens\":[\"zzz-unknown-1\",\"zzz-unknown-2\"]}")]
    [InlineData("{\"error\":\"list\",\"refresh_tokens\":[\"zzz-unknown-1\",\"zzz-unknown-2\"]} x")]
    public async Task Damaged_answer_stays_in_the_history_without_its_credentials(string body)
    {
        using var server = new ScriptedServer(_ => Http(400, body));
        var c = NewCompany(server.Url, Plain);
        using var host = Host(c);
        await Upload(host, c, 1);
        var call = Assert.Single(await host.Get<IApiHistoryStore>().QueryAsync(new HistoryQuery { Category = HistoryCategory.PostRequest }));
        Assert.Contains("\"error\"", call.ResponseBody);
        Assert.Contains("***", call.ResponseBody);
        Assert.DoesNotContain("zzz-unknown", host.AllDataText());
    }

    [Fact]
    public void Masking_leaves_all_other_text_as_it_is()
    {
        const string text = "100% sure, C:\\new\\u12, 5 %zz &amp; &x; \\";
        Assert.Equal(text, Sanitizer.MaskValues(text, ["Ab3+dE7/gH1kLmN0p==", "test"]));
        Assert.Equal("a%20*** \\n*** latest", Sanitizer.MaskValues("a%20test \\ntest latest", ["test"]));
        foreach (var written in new[] { "p\\u00E4ss 12345", "p%c3%a4ss+12345", "p&auml;ss%2012345" }) Assert.Equal("k=***.", Sanitizer.MaskValues($"k={written}.", ["päss 12345"]));
        Assert.Equal("******", Sanitizer.MaskValues("Ab3+dE7/gH1kLmN0p==Ab3%2BdE7%2FgH1kLmN0p==", ["Ab3+dE7/gH1kLmN0p=="]));
    }

    [Theory]
    [InlineData("http://partner.invalid/api?apikey=abc123", null, true)]
    [InlineData("http://partner.invalid/api?v=2&key=abc123", null, true)]
    [InlineData("http://user:abc123@partner.invalid/api", null, true)]
    [InlineData("http://partner.invalid/api", "X-Partner-Key", true)]
    [InlineData("http://partner.invalid/api?v=2", "Accept-Version", false)]
    [InlineData("https://partner.invalid/api?key=abc123", "X-Partner-Key", false)]
    [InlineData("http://localhost/api?key=abc123", "X-Partner-Key", false)]
    public void Key_typed_into_the_address_or_a_header_needs_consent_for_http(string url, string? header, bool asks)
    {
        var config = new ApiEndpointConfig { EndpointUrl = url, HttpMethod = "POST", Auth = new AuthSettings { Type = AuthType.None } };
        if (header is not null) config.Headers.Add(new KeyValueItem(header, "abc123"));
        Assert.Equal(asks ? ["http://partner.invalid"] : [], InsecureHttp.UnconfirmedServers(config));
        config.InsecureHttpAllowedFor.Add("http://partner.invalid");
        Assert.Empty(InsecureHttp.UnconfirmedServers(config));
    }

    [Fact]
    public async Task Key_typed_into_the_address_or_a_header_is_not_shown_in_the_history()
    {
        using var server = new ScriptedServer(_ => Http(200, "{\"ok\":true}"));
        var c = NewCompany(server.Url, Plain);
        c.PostApi!.Auth = new AuthSettings { Type = AuthType.None };
        c.PostApi.EndpointUrl += "?key=typed-in-url-1";
        c.PostApi.Headers.Add(new KeyValueItem("X-Partner-Key", "typed-in-header-1"));
        using var host = Host(c);
        await Upload(host, c, 1);
        Assert.Contains("typed-in-url-1", Assert.Single(server.Requests));
        Assert.DoesNotContain("typed-in-", host.AllDataText());
    }
}

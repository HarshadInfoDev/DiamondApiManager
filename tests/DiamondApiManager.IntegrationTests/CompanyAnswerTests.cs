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
        await CheckOneAndTwo(p => (p.SuccessFlagPath, p.SuccessValue) = (path, value), body, expected);

    /// <summary>A refusal of two diamonds inside a success code does not say which of them were refused.</summary>
    private static async Task CheckOneAndTwo(Action<PostPayloadSettings> settings, string body, UploadRecordStatus expected)
    {
        if (expected == Rejected) await Check(settings, 200, body, Rejected);
        var two = expected == Rejected ? NotConfirmed : expected;
        await Check(settings, 200, body, two, two);
    }

    private static void Flag(PostPayloadSettings p) => (p.SuccessFlagPath, p.SuccessValue) = ("success", "true");

    [Theory]
    [InlineData("\"error\":\"1 diamond could not be saved\"")]
    [InlineData("\"error\":\"T-1 ok, T-2 price missing\"")]
    [InlineData("\"error\":\"price missing\"")]
    [InlineData("\"data\":[{\"id\":55,\"stock_no\":\"T-1\"}]")]
    public async Task Two_diamonds_refused_without_saying_which_are_not_confirmed(string rest)
    {
        await Check(Flag, 200, "{\"success\":false," + rest + "}", NotConfirmed, NotConfirmed);
        await Check(p => { PerRecord(p); Flag(p); }, 200, "{\"success\":false," + rest + "}", NotConfirmed, NotConfirmed);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(413)]
    [InlineData(415)]
    [InlineData(422)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Two_diamonds_refused_by_the_http_code_are_rejected(int code) =>
        await Check(Flag, code, "{\"success\":false,\"error\":\"price missing\"}", Rejected, Rejected);

    /// <summary>What it says about one diamond is no answer for the others.</summary>
    [Theory]
    [InlineData(400, "{\"success\":false,\"message\":\"T-1 ok, T-2 price missing\"}")]
    [InlineData(422, "{\"success\":false,\"errors\":[{\"stock_no\":\"T-2\",\"error\":\"price missing\"}]}")]
    [InlineData(409, "{\"success\":false,\"errors\":{\"t-2\":\"already exists\"}}")]
    [InlineData(400, "T-2: price missing")]
    public async Task Two_diamonds_refused_by_the_http_code_with_only_single_ones_named_are_not_confirmed(int code, string body)
    {
        await Check(Flag, code, body, NotConfirmed, NotConfirmed);
        await Check(Plain, code, body, NotConfirmed, NotConfirmed);
    }

    [Fact]
    public async Task One_diamond_refused_by_name_is_rejected() =>
        await Check(Flag, 400, "{\"success\":false,\"message\":\"T-1 price missing\"}", Rejected);

    [Theory]
    [InlineData("price missing", Rejected)]
    [InlineData("Gateway timeout", NotConfirmed)]
    [InlineData("Request timed out, please check later", NotConfirmed)]
    [InlineData("Internal server error", NotConfirmed)]
    [InlineData("INTERNAL_ERROR", NotConfirmed)]
    [InlineData("Service temporarily unavailable", NotConfirmed)]
    public async Task Refusal_of_one_diamond_is_not_clear_when_the_company_had_a_problem_itself(string error, UploadRecordStatus expected)
    {
        await Check(Flag, 200, $$"""{"success":false,"error":"{{error}}"}""", expected);
        await Check(Plain, 400, $$"""{"error":"{{error}}"}""", expected, expected);
        await Check(PerRecord, 200, $$"""{"results":[{"stock_no":"T-1","status":"error","message":"{{error}}"}]}""", expected);
        await Check(PerRecord, 200, $$"""{"results":[{"stock_no":"T-1","status":"{{(expected == Rejected ? "rejected" : error)}}"}]}""", expected);
    }

    [Theory]
    [InlineData("timeout while saving")]
    [InlineData("Bad gateway")]
    public async Task Diamond_refused_because_of_a_server_problem_is_not_confirmed(string message) =>
        await Check(PerRecord, 200, $$"""{"results":[{"stock_no":"T-1","status":"error","message":"{{message}}"},{"stock_no":"T-2","status":"error","message":"price missing"}]}""", NotConfirmed, Rejected);

    [Fact]
    public async Task Code_5xx_inside_a_refusal_is_not_confirmed() => await Check(Flag, 200, "{\"success\":false,\"code\":500}", NotConfirmed);

    [Theory]
    [InlineData("\"skipped\":[\"T-2\"]", NotConfirmed)]
    [InlineData("\"skipped\":1", NotConfirmed)]
    [InlineData("\"ignored\":[{\"stock_no\":\"T-2\"}]", NotConfirmed)]
    [InlineData("\"omitted\":{\"count\":1}", NotConfirmed)]
    [InlineData("\"not_processed\":1", NotConfirmed)]
    [InlineData("\"duplicates\":[\"T-2\"]", NotConfirmed)]
    [InlineData("\"message\":\"1 of 2 diamonds listed\"", NotConfirmed)]
    [InlineData("\"message\":\"2 of 2 diamonds listed\"", Uploaded)]
    [InlineData("\"message\":\"One diamond was skipped\"", NotConfirmed)]
    [InlineData("\"message\":\"2 added, 0 skipped\"", Uploaded)]
    [InlineData("\"message\":\"2 added, none ignored\"", Uploaded)]
    [InlineData("\"skipped\":0,\"ignored\":[],\"omitted\":{\"count\":0},\"not_processed\":0,\"duplicates\":null", Uploaded)]
    [InlineData("\"skip_duplicates\":true,\"duplicates\":false", Uploaded)]
    public async Task Success_for_two_diamonds_of_which_one_was_left_out_is_not_confirmed(string rest, UploadRecordStatus expected)
    {
        await Check(Flag, 200, "{\"success\":true," + rest + "}", expected, expected);
        await Check(Plain, 200, "{\"success\":true," + rest + "}", expected, expected);
    }

    [Fact]
    public async Task Results_per_diamond_say_themselves_which_one_was_skipped() =>
        await Check(PerRecord, 200, "{\"skipped\":1,\"results\":[" + T1Accepted + ",{\"stock_no\":\"T-2\",\"status\":\"skipped\"}]}", Uploaded, NotConfirmed);

    [Theory]
    [InlineData("{\"fault\":{\"faultstring\":\"Invalid key\"}}", NotConfirmed)]
    [InlineData("{\"title\":\"Unauthorized\"}", NotConfirmed)]
    [InlineData("{\"type\":\"about:blank\",\"title\":\"Session expired\",\"detail\":null}", NotConfirmed)]
    [InlineData("[]", NotConfirmed)]
    [InlineData("{\"data\":[]}", NotConfirmed)]
    [InlineData("{\"data\":[],\"errors\":[]}", NotConfirmed)]
    [InlineData("{\"data\":{}}", Uploaded)]
    [InlineData("{\"errors\":[]}", Uploaded)]
    public async Task Error_object_or_empty_list_without_any_rule_is_not_confirmed(string body, UploadRecordStatus expected)
    {
        await Check(Plain, 200, body, expected);
        await Check(Plain, 200, body, expected, expected);
    }

    [Fact]
    public async Task Diamonds_refused_without_saying_which_can_be_corrected_and_sent_again()
    {
        var refuse = true;
        using var server = new ScriptedServer(_ => Http(200, refuse ? "{\"success\":false,\"error\":\"T-2 price missing\"}" : "{\"success\":true}"));
        var c = NewCompany(server.Url, Flag);
        using var host = Host(c);
        var upload = host.Get<UploadService>();
        var s = await Upload(host, c, 2);
        Assert.All(s.Records, r => Assert.Contains("T-2 price missing", r.Message));
        Assert.All(s.Records, r => Assert.Contains("which of the 2 diamonds", r.Message));

        refuse = false;
        var corrected = File(2);
        corrected[1].Price = 2000m;
        var next = await upload.PrepareAsync(c, corrected, new UploadOptions());
        Assert.Equal([UploadRecordStatus.Skipped, UploadRecordStatus.Pending], next.Records.Select(r => r.Status)); // the correction is sent, the other waits for the user
        next = await upload.PrepareAsync(c, corrected, new UploadOptions { AllowResendOfUnconfirmed = true });
        await upload.SendAsync(c, next, null, CancellationToken.None);
        Assert.All(next.Records, r => Assert.Equal(Uploaded, r.Status));

        // Also from the result page, without a new file.
        var retry = await upload.PrepareRetryAsync(c, s, includeUnconfirmed: true);
        Assert.Equal(1, retry.PendingCount); // T-1 is accepted meanwhile
    }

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
        await CheckOneAndTwo(p => { PerRecord(p); Flag(p); }, body, expected);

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
    [InlineData(200, "{\"created\":2,\"updated\":0,\"failed\":0,\"errors\":[]}")]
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
    [InlineData(422, "{\"error\":\"request is still being processed\"}", NotConfirmed)]
    [InlineData(429, "{\"error\":\"too many requests are still running\"}", Rejected)]
    [InlineData(400, "{\"error\":\"unknown shape code\"}", Rejected)]
    [InlineData(400, "{\"inserted\":1,\"failed\":1}", NotConfirmed)]
    [InlineData(500, "{\"error\":\"rejected\"}", NotConfirmed)]
    public async Task Error_code_is_a_refusal_unless_the_diamond_may_be_stored(int code, string body, UploadRecordStatus expected) =>
        await Check(Plain, code, body, expected, expected);

    /// <summary>Two diamonds were sent. Any sign that one of them was stored forbids "Rejected", which would allow sending both again.</summary>
    [Theory]
    [InlineData("\"error\":\"1 diamond uploaded, 1 failed\"")]
    [InlineData("\"error\":\"Partially imported\"")]
    [InlineData("\"error\":\"1 stored, 1 invalid price\"")]
    [InlineData("\"error\":\"T-2 is not valid, T-1 was saved\"")]
    [InlineData("\"error\":\"T-2 is not valid but T-1 was saved\"")]
    [InlineData("\"error\":\"Not all diamonds were uploaded\"")]
    [InlineData("\"error\":\"1 accepted, 1 rejected\"")]
    [InlineData("\"error\":\"Success: 1, Failed: 1\"")]
    [InlineData("\"error\":\"still being processed\"")]
    [InlineData("\"errors\":[{\"stock_no\":\"T-1\",\"message\":\"Saved, image failed\"}]")]
    [InlineData("\"inserted_ids\":[55]")]
    [InlineData("\"INSERTEDIDS\":\"55\"")]
    [InlineData("\"created\":[{\"id\":55}]")]
    [InlineData("\"created\":{\"count\":1}")]
    [InlineData("\"Successful\":[{\"id\":55}],\"Failed\":[{\"id\":56}]")]
    public async Task Refusal_with_any_sign_of_a_stored_diamond_is_not_confirmed(string rest)
    {
        await Check(p => (p.SuccessFlagPath, p.SuccessValue) = ("success", "true"), 200, "{\"success\":false," + rest + "}", NotConfirmed, NotConfirmed);
        await Check(Plain, 400, "{" + rest + "}", NotConfirmed, NotConfirmed);
        await Check(Plain, 422, "{" + rest + "}", NotConfirmed, NotConfirmed);
    }

    [Theory]
    [InlineData("\"error\":\"Accepted values are RD, EM\"")]
    [InlineData("\"error\":\"Diamond could not be stored\"")]
    [InlineData("\"error\":\"Diamonds cannot be created or updated today\"")]
    [InlineData("\"error\":\"Upload failed, nothing was saved\"")]
    [InlineData("\"error\":\"No diamonds were added\"")]
    [InlineData("\"error\":\"0 uploaded, 2 failed\"")]
    [InlineData("\"inserted\":0,\"created\":[],\"updated\":{\"count\":0},\"failed\":2")]
    [InlineData("\"not_uploaded\":2")]
    [InlineData("\"error\":\"closed today\",\"updated_at\":\"2026-12-23T10:00:00Z\"")]
    public async Task Clear_refusal_of_the_whole_request_is_rejected(string rest)
    {
        await CheckOneAndTwo(Flag, "{\"success\":false," + rest + "}", Rejected);
        await Check(Plain, 422, "{" + rest + "}", Rejected, Rejected);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(422)]
    public async Task Refused_diamond_that_was_saved_anyway_is_not_confirmed(int code) =>
        await Check(PerRecord, code, """{"results":[{"stock_no":"T-1","status":"error","message":"Saved, image failed"},{"stock_no":"T-2","status":"error","message":"price missing"}]}""", NotConfirmed, Rejected);

    [Theory]
    [InlineData("0 diamonds uploaded")]
    [InlineData("No diamonds were added")]
    [InlineData("1 diamond uploaded")]
    [InlineData("1 of 2 diamonds uploaded")]
    [InlineData("Failed: 2, Success: 0")]
    [InlineData("{\"id\":1,\"message\":\"No diamonds were added\"}")]
    [InlineData("{\"id\":1,\"not_uploaded\":2}")]
    [InlineData("{\"uploadStatus\":\"FAILED\"}")]
    [InlineData("{\"id\":1,\"responseCode\":401}")]
    [InlineData("{\"data\":null,\"message\":\"Session expired\"}")]
    [InlineData("{\"data\":[],\"errors\":{},\"message\":\"Session expired\"}")]
    [InlineData("{\"inserted\":1}")]
    [InlineData("{\"success\":true,\"inserted\":1}")]
    [InlineData("{\"success\":true,\"Successful\":[1]}")]
    [InlineData("{\"success\":true,\"created\":1,\"updated\":0}")]
    [InlineData("{\"success\":true,\"accepted\":2,\"stored\":0}")]
    [InlineData("{\"success\":\"1 of 2\"}")]
    [InlineData("{\"errorMessage\":\"stock already uploaded\"}")]
    public async Task Fewer_stored_diamonds_than_sent_or_a_failure_in_other_words_is_not_confirmed(string body)
    {
        await Check(Plain, 200, body, NotConfirmed, NotConfirmed);
        if (body.Contains("\"success\":true")) await Check(p => (p.SuccessFlagPath, p.SuccessValue) = ("success", "true"), 200, body, NotConfirmed, NotConfirmed);
    }

    [Theory]
    [InlineData("Success: 2, Failed: 0")]
    [InlineData("Uploaded 2 diamonds. Errors: none")]
    [InlineData("{\"errorMessage\":\"Operation successful\"}")]
    [InlineData("{\"id\":7,\"error\":\"NO_ERROR\"}")]
    [InlineData("{\"status\":true}")]
    [InlineData("{\"uploadStatus\":\"SUCCESS\",\"responseCode\":200}")]
    [InlineData("{\"success\":true,\"created\":1,\"updated\":1}")]
    [InlineData("{\"inserted_ids\":[55,56]}")]
    [InlineData("{\"data\":null,\"message\":\"2 diamonds uploaded\"}")]
    public async Task Good_answer_in_other_words_is_uploaded(string body) => await Check(Plain, 200, body, Uploaded, Uploaded);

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

    [Fact]
    public void Basic_credentials_are_masked_in_every_form_of_base64()
    {
        var sent = Convert.ToBase64String(Encoding.UTF8.GetBytes("office:p\u00ff\u00ff?>~1")); // as remembered for a Basic login
        Assert.True(sent.EndsWith('=') && sent.Contains('/'), sent);
        var urlSafe = sent.Replace('+', '-').Replace('/', '_');
        foreach (var written in new[] { sent, sent.TrimEnd('='), urlSafe, urlSafe.TrimEnd('='), Uri.EscapeDataString(sent) })
            Assert.Equal("Basic *** refused", Sanitizer.MaskValues($"Basic {written} refused", [sent]));
        Assert.Equal("k=***;", Sanitizer.MaskValues("k=" + urlSafe.TrimEnd('=') + ";", ["office:p\u00ff\u00ff?>~1"])); // and from the plain text
    }

    [Theory]
    [InlineData("key 1234 unknown, '1234'", "key *** unknown, '***'")]
    [InlineData("{\"key\":1234,\"pin\":\"1234\"}", "{\"key\":***,\"pin\":\"***\"}")]
    [InlineData("{\"price\":1234,\"total\": 1234.50,\"list\":[1234, 1234]}", null)]
    [InlineData("{\\\"price\\\":1234,\\\"id\\\":1234}", null)]
    [InlineData("{\"price\":\"1234\"}", null)]
    [InlineData("price 1234 is too high, $1234, 1234 USD, 1,234, 0.1234, 1234.00", null)]
    public void Short_number_as_a_key_does_not_hide_prices_and_json_numbers(string text, string? expected) =>
        Assert.Equal(expected ?? text, Sanitizer.MaskValues(text, ["1234"]));

    [Fact]
    public void Short_number_under_a_sensitive_name_is_masked() =>
        Assert.DoesNotContain("1234", Sanitizer.SanitizeBody("{\"token\":1234,\"passwords\":[1234]}", []));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Large_answer_is_cut_without_leaving_a_part_of_a_key(bool json)
    {
        const string key = "Ab3+dE7/gH1kLmN0p==";
        // Many keys make the masked text much shorter, so the places where it is cut move; every offset is tried.
        for (var offset = 0; offset < 30; offset++)
        {
            var keys = string.Concat(Enumerable.Repeat("Ab3\\u002BdE7\\/gH1kLmN0p== ", 40_000));
            var text = Sanitizer.SanitizeBody((json ? "{\"a\":\"" : "x ") + new string('.', offset) + keys + (json ? "\"}" : ""), [key]);
            Assert.InRange(text.Length, 1, Sanitizer.MaxBodyLength + 100);
            Assert.DoesNotContain("Ab3", text);
            Assert.DoesNotContain("dE7", text);
            Assert.Contains("truncated", text);
        }
    }

    [Fact]
    public async Task Very_long_error_is_shown_without_a_part_of_a_key()
    {
        var key = "Zq9" + new string('k', 1500) + "x7";
        using var server = new ScriptedServer(_ => Http(400, "{\"error\":\"" + string.Concat(Enumerable.Repeat(key + " ", 40)) + "\"}"));
        var c = NewCompany(server.Url, Plain);
        using var host = Host(c, key);
        var s = await Upload(host, c, 1);
        Assert.False(string.IsNullOrWhiteSpace(s.Records[0].Message));
        Assert.DoesNotContain("Zq9", host.AllDataText() + s.Records[0].Message);
    }

    [Fact]
    public void Work_for_a_very_large_answer_is_limited()
    {
        var body = "[" + string.Join(",", Enumerable.Range(0, 30_000).Select(i => $"{{\"stock\":\"S{i}\",\"note\":\"50% + a & \\\"b\\\" \\u00e4\",\"url\":\"/?a=%2b{i}\"}}")) + "]";
        var secrets = Enumerable.Range(0, 200).Select(i => $"secret-value+{i}/abcdefgh").ToList();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Sanitizer.SanitizeBody(body, secrets);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 200_000_000); // was 2.7 GB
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

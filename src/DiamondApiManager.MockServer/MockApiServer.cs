using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DiamondApiManager.MockServer;

/// <summary>Mutable state of the mock companies (uploads received, tokens, counters).</summary>
public sealed class MockState
{
    public ConcurrentDictionary<string, JsonObject> CompanyAUploads { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, JsonObject> CompanyBUploads { get; } = new(StringComparer.OrdinalIgnoreCase);
    public ConcurrentDictionary<string, (int Status, string Body)> IdempotencyCache { get; } = new();
    public ConcurrentDictionary<string, DateTimeOffset> IssuedTokens { get; } = new();
    public int TokenLifetimeSeconds { get; set; } = 3600;
    private int _postRequests, _getRequests, _tokenRequests;
    public int PostRequests => _postRequests;
    public int GetRequests => _getRequests;
    public int TokenRequests => _tokenRequests;
    internal void CountPost() => Interlocked.Increment(ref _postRequests);
    internal void CountGet() => Interlocked.Increment(ref _getRequests);
    internal void CountToken() => Interlocked.Increment(ref _tokenRequests);

    public void ExpireAllTokens()
    {
        foreach (var k in IssuedTokens.Keys) IssuedTokens[k] = DateTimeOffset.UtcNow.AddSeconds(-1);
    }

    public void Reset()
    {
        CompanyAUploads.Clear();
        CompanyBUploads.Clear();
        IdempotencyCache.Clear();
        IssuedTokens.Clear();
        TokenLifetimeSeconds = 3600;
        _postRequests = _getRequests = _tokenRequests = 0;
    }
}

/// <summary>
/// Local mock of two diamond companies with deliberately different APIs.
/// <para>Company A: page-number pagination, nested "data.diamonds", short codes (RD, EX), bearer token or OAuth2,
/// bulk envelope upload with per-record results, test mode via header, idempotency keys.</para>
/// <para>Company B: offset pagination, nested specs/certificate, numbers as text ("4,150.00"), measurement text,
/// API key header, single-record upload, dry-run via query parameter, 422 validation errors.</para>
/// <para>Any request may carry header <c>X-Mock-Scenario</c>: invalid-json, timeout, server-error, unauthorized, drop-connection.</para>
/// </summary>
public sealed class MockApiServer : IAsyncDisposable
{
    public const string CompanyAStaticToken = "mock-a-static-token";
    public const string CompanyAClientId = "mock-client-a";
    public const string CompanyAClientSecret = "mock-secret-a";
    public const string CompanyBApiKey = "mock-b-key-456";

    private readonly WebApplication _app;
    public MockState State { get; }
    public string BaseUrl { get; }
    public static IReadOnlyList<JsonObject> CompanyAInventory { get; } = MockInventory.CompanyA(250);
    public static IReadOnlyList<JsonObject> CompanyBInventory { get; } = MockInventory.CompanyB(180);

    private MockApiServer(WebApplication app, MockState state, string baseUrl)
    {
        _app = app;
        State = state;
        BaseUrl = baseUrl.TrimEnd('/');
    }

    public static async Task<MockApiServer> StartAsync(int port = 0, bool consoleLogging = false, CancellationToken ct = default)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders();
        if (consoleLogging) builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        var state = new MockState();
        var app = builder.Build();
        Map(app, state);
        await app.StartAsync(ct).ConfigureAwait(false);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new MockApiServer(app, state, address.Replace("[::]", "127.0.0.1").Replace("0.0.0.0", "127.0.0.1"));
    }

    public Task WaitForShutdownAsync() => _app.WaitForShutdownAsync();

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ routes

    private static void Map(WebApplication app, MockState state)
    {
        app.Use(async (ctx, next) =>
        {
            // Count every business request, including ones answered by a failure scenario.
            var path = ctx.Request.Path.Value ?? "";
            if (path.StartsWith("/company-", StringComparison.OrdinalIgnoreCase) && !path.EndsWith("/oauth/token", StringComparison.OrdinalIgnoreCase))
            {
                if (HttpMethods.IsPost(ctx.Request.Method)) state.CountPost();
                else if (HttpMethods.IsGet(ctx.Request.Method)) state.CountGet();
            }
            var scenario = ctx.Request.Headers["X-Mock-Scenario"].ToString().Trim().ToLowerInvariant();
            switch (scenario)
            {
                case "invalid-json":
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("{ \"data\": [ this is not valid json");
                    return;
                case "timeout":
                    try { await Task.Delay(TimeSpan.FromMinutes(2), ctx.RequestAborted); } catch (OperationCanceledException) { }
                    return;
                case "server-error":
                    ctx.Response.StatusCode = 500;
                    await ctx.Response.WriteAsJsonAsync(new { error = "Internal server error (simulated)" });
                    return;
                case "unauthorized":
                    ctx.Response.StatusCode = 401;
                    await ctx.Response.WriteAsJsonAsync(new { error = "invalid_token" });
                    return;
                case "drop-connection":
                    ctx.Abort();
                    return;
            }
            await next();
        });

        app.MapGet("/", () => Results.Text(Help, "text/plain"));
        app.MapGet("/_mock/state", () => Results.Json(new
        {
            companyAUploads = state.CompanyAUploads.Count,
            companyBUploads = state.CompanyBUploads.Count,
            state.PostRequests,
            state.GetRequests,
            state.TokenRequests
        }));
        app.MapPost("/_mock/reset", () => { state.Reset(); return Results.Ok(); });
        app.MapPost("/_mock/expire-tokens", () => { state.ExpireAllTokens(); return Results.Ok(); });

        // ---------------- Company A ----------------
        app.MapPost("/company-a/oauth/token", async (HttpContext ctx) =>
        {
            state.CountToken();
            var form = ctx.Request.HasFormContentType ? await ctx.Request.ReadFormAsync() : null;
            if (form is null || form["grant_type"] != "client_credentials" || form["client_id"] != CompanyAClientId || form["client_secret"] != CompanyAClientSecret)
                return Results.Json(new { error = "invalid_client" }, statusCode: 401);
            var token = "mock-a-oauth-" + Guid.NewGuid().ToString("N");
            state.IssuedTokens[token] = DateTimeOffset.UtcNow.AddSeconds(state.TokenLifetimeSeconds);
            return Results.Json(new { access_token = token, token_type = "Bearer", expires_in = state.TokenLifetimeSeconds });
        });

        app.MapGet("/company-a/api/v1/diamonds", (HttpContext ctx) =>
        {
            if (CheckBearer(ctx, state) is { } denied) return denied;
            var q = ctx.Request.Query;
            var page = Int(q["page"], 1);
            var size = Math.Clamp(Int(q["pageSize"], 50), 1, 500);
            IEnumerable<JsonObject> items = CompanyAInventory;
            if (!string.IsNullOrEmpty(q["shape"])) items = items.Where(d => Eq(d["shape"], q["shape"]));
            if (!string.IsNullOrEmpty(q["color"])) items = items.Where(d => Eq(d["color"], q["color"]));
            if (Dec(q["min_carat"]) is { } minC) items = items.Where(d => d["carat"]!.GetValue<decimal>() >= minC);
            if (Dec(q["max_carat"]) is { } maxC) items = items.Where(d => d["carat"]!.GetValue<decimal>() <= maxC);
            if (Dec(q["min_price"]) is { } minP) items = items.Where(d => d["price"]!.GetValue<decimal>() >= minP);
            if (Dec(q["max_price"]) is { } maxP) items = items.Where(d => d["price"]!.GetValue<decimal>() <= maxP);
            var all = items.ToList();
            var totalPages = (int)Math.Ceiling(all.Count / (double)size);
            var pageItems = all.Skip((page - 1) * size).Take(size).Select(d => d.DeepClone()).ToArray();
            return Results.Json(new JsonObject
            {
                ["success"] = true,
                ["page"] = page,
                ["pageSize"] = size,
                ["totalPages"] = totalPages,
                ["totalCount"] = all.Count,
                ["data"] = new JsonObject { ["diamonds"] = new JsonArray(pageItems) }
            });
        });

        app.MapGet("/company-a/api/v1/diamonds/{stockNo}", (HttpContext ctx, string stockNo) =>
        {
            if (CheckBearer(ctx, state) is { } denied) return denied;
            var d = CompanyAInventory.FirstOrDefault(x => Eq(x["stock_no"], stockNo));
            return d is null
                ? Results.Json(new { success = false, error = $"Diamond {stockNo} not found" }, statusCode: 404)
                : Results.Json(new JsonObject { ["success"] = true, ["data"] = new JsonObject { ["diamonds"] = d.DeepClone() } });
        });

        app.MapPost("/company-a/api/v1/diamonds/bulk", async (HttpContext ctx) =>
        {
            if (CheckBearer(ctx, state) is { } denied) return denied;
            var idemKey = ctx.Request.Headers["Idempotency-Key"].ToString();
            if (!string.IsNullOrEmpty(idemKey) && state.IdempotencyCache.TryGetValue("A:" + idemKey, out var cached))
                return Results.Text(cached.Body, "application/json", statusCode: cached.Status);

            var test = string.Equals(ctx.Request.Headers["X-Test-Mode"], "true", StringComparison.OrdinalIgnoreCase);
            var body = await ReadJson(ctx);
            if (body is null) return Results.Json(new { success = false, error = "Request body is not valid JSON." }, statusCode: 400);
            if (body["items"] is not JsonArray items || items.Count == 0)
                return Results.Json(new { success = false, error = "'items' must be a non-empty array." }, statusCode: 422);
            if (items.Count > 100) return Results.Json(new { success = false, error = "At most 100 items per request." }, statusCode: 413);

            var results = new JsonArray();
            foreach (var node in items)
            {
                var item = node as JsonObject;
                var stock = item?["stock_no"]?.ToString();
                var error = item is null ? "Item must be an object."
                    : string.IsNullOrWhiteSpace(stock) ? "stock_no is required."
                    : !(Num(item["carat"]) > 0) ? "carat must be greater than 0."
                    : !(Num(item["price"]) > 0) ? "price must be greater than 0."
                    : item["shape"] is null ? "shape is required."
                    : null;
                if (error is null)
                {
                    if (!test) state.CompanyAUploads[stock!] = (JsonObject)item!.DeepClone();
                    results.Add(new JsonObject { ["stock_no"] = stock, ["status"] = "accepted" });
                }
                else results.Add(new JsonObject { ["stock_no"] = stock, ["status"] = "rejected", ["message"] = error });
            }
            var response = new JsonObject { ["success"] = true, ["testMode"] = test, ["results"] = results }.ToJsonString();
            if (!string.IsNullOrEmpty(idemKey)) state.IdempotencyCache["A:" + idemKey] = (200, response);
            return Results.Text(response, "application/json", statusCode: 200);
        });

        // ---------------- Company B ----------------
        app.MapGet("/company-b/inventory", (HttpContext ctx) =>
        {
            if (CheckApiKey(ctx) is { } denied) return denied;
            var q = ctx.Request.Query;
            var offset = Math.Max(0, Int(q["offset"], 0));
            var limit = Math.Clamp(Int(q["limit"], 25), 1, 200);
            IEnumerable<JsonObject> items = CompanyBInventory;
            if (!string.IsNullOrEmpty(q["shape_code"])) items = items.Where(d => Eq(d["specs"]!["shape"], q["shape_code"]));
            if (!string.IsNullOrEmpty(q["colour"])) items = items.Where(d => Eq(d["specs"]!["colour"], q["colour"]));
            if (Dec(q["weight_from"]) is { } wf) items = items.Where(d => decimal.Parse(d["weight"]!.ToString(), CultureInfo.InvariantCulture) >= wf);
            if (Dec(q["weight_to"]) is { } wt) items = items.Where(d => decimal.Parse(d["weight"]!.ToString(), CultureInfo.InvariantCulture) <= wt);
            var all = items.ToList();
            var page = all.Skip(offset).Take(limit).Select(d => d.DeepClone()).ToArray();
            var nextOffset = offset + page.Length;
            return Results.Json(new JsonObject
            {
                ["meta"] = new JsonObject
                {
                    ["total"] = all.Count,
                    ["offset"] = offset,
                    ["limit"] = limit,
                    ["next"] = nextOffset < all.Count ? $"/company-b/inventory?offset={nextOffset}&limit={limit}" : null
                },
                ["items"] = new JsonArray(page)
            });
        });

        app.MapPost("/company-b/inventory/upload", async (HttpContext ctx) =>
        {
            if (CheckApiKey(ctx) is { } denied) return denied;
            var dryRun = string.Equals(ctx.Request.Query["dry_run"], "true", StringComparison.OrdinalIgnoreCase);
            var body = await ReadJson(ctx) as JsonObject;
            if (body is null) return Results.Json(new { status = "error", errors = new[] { new { field = "", message = "Body must be a JSON object." } } }, statusCode: 400);

            var errors = new List<object>();
            var code = body["diamond_code"]?.ToString();
            if (string.IsNullOrWhiteSpace(code)) errors.Add(new { field = "diamond_code", message = "diamond_code is required" });
            if (!(Num(body["weight"]) > 0)) errors.Add(new { field = "weight", message = "weight must be greater than 0" });
            if (!(Num(body["price"]?["amount"]) > 0)) errors.Add(new { field = "price.amount", message = "price.amount must be greater than 0" });
            var colour = body["colour"]?.ToString();
            if (!string.IsNullOrEmpty(colour) && !(colour.Length == 1 && colour[0] is >= 'D' and <= 'Z'))
                errors.Add(new { field = "colour", message = "colour must be a single letter D-Z" });
            if (errors.Count > 0) return Results.Json(new { status = "error", errors }, statusCode: 422);
            if (!dryRun && state.CompanyBUploads.ContainsKey(code!))
                return Results.Json(new { status = "error", errors = new[] { new { field = "diamond_code", message = $"diamond_code {code} already exists" } } }, statusCode: 409);
            if (dryRun) return Results.Json(new { status = "ok", dry_run = true });
            state.CompanyBUploads[code!] = (JsonObject)body.DeepClone();
            return Results.Json(new { status = "ok", id = "B-UP-" + state.CompanyBUploads.Count.ToString("D5", CultureInfo.InvariantCulture) }, statusCode: 201);
        });
    }

    private static IResult? CheckBearer(HttpContext ctx, MockState state)
    {
        var auth = ctx.Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return Results.Json(new { error = "missing_token" }, statusCode: 401);
        var token = auth[7..].Trim();
        if (token == CompanyAStaticToken) return null;
        if (state.IssuedTokens.TryGetValue(token, out var exp))
            return exp > DateTimeOffset.UtcNow ? null : Results.Json(new { error = "token_expired" }, statusCode: 401);
        return Results.Json(new { error = "invalid_token" }, statusCode: 401);
    }

    private static IResult? CheckApiKey(HttpContext ctx) =>
        ctx.Request.Headers["X-API-KEY"].ToString() == CompanyBApiKey
            ? null
            : Results.Json(new { status = "error", errors = new[] { new { field = "", message = "Invalid or missing API key" } } }, statusCode: 401);

    private static async Task<JsonNode?> ReadJson(HttpContext ctx)
    {
        try { return await JsonNode.ParseAsync(ctx.Request.Body); }
        catch (JsonException) { return null; }
    }

    private static int Int(string? s, int fallback) => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;
    private static decimal? Dec(string? s) => decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    private static bool Eq(JsonNode? node, string? value) => string.Equals(node?.ToString(), value, StringComparison.OrdinalIgnoreCase);

    private static decimal? Num(JsonNode? node)
    {
        var s = node?.ToString().Replace(",", "");
        return decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    public const string Help = """
        Diamond API Manager - MOCK company APIs (for testing only; no real data)

        Company A  (bearer token or OAuth 2.0 client credentials)
          Static token:      mock-a-static-token
          OAuth token URL:   POST /company-a/oauth/token   client_id=mock-client-a  client_secret=mock-secret-a
          GET  /company-a/api/v1/diamonds?page=1&pageSize=50&shape=RD&color=G&min_carat=&max_carat=&min_price=&max_price=
          GET  /company-a/api/v1/diamonds/{stock_no}          (single diamond)
          POST /company-a/api/v1/diamonds/bulk                {"source":"...","items":[...]}  header X-Test-Mode: true = test

        Company B  (API key header X-API-KEY: mock-b-key-456)
          GET  /company-b/inventory?offset=0&limit=40&shape_code=Oval&colour=F&weight_from=&weight_to=
          POST /company-b/inventory/upload                    one diamond per request; ?dry_run=true = test

        Failure simulation: add header X-Mock-Scenario with one of
          invalid-json | timeout | server-error | unauthorized | drop-connection
        """;
}

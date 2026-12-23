using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Infrastructure.Security;
using Microsoft.Extensions.Logging;

namespace DiamondApiManager.Infrastructure.Http;

/// <summary>
/// The single gateway to external company APIs.
/// <list type="bullet">
/// <item>Applies authentication through <see cref="IAuthProvider"/> strategies.</item>
/// <item>Per-endpoint timeout; user cancellation is propagated.</item>
/// <item>GET is retried for transient failures (idempotent). POST is never blindly retried; only cases where the
/// company provably did not process the request (401 with refreshable OAuth token, 429) are resent once.</item>
/// <item>Every call is recorded in history with credentials removed.</item>
/// </list>
/// </summary>
public sealed class ApiHttpClient : IApiClient
{
    public const string ClientName = "company-api";
    private static readonly TimeSpan[] GetRetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    private readonly IHttpClientFactory _factory;
    private readonly AuthProviderFactory _auth;
    private readonly ISecretStore _secrets;
    private readonly SecretMasker _masker;
    private readonly IApiHistoryStore _history;
    private readonly ILogger<ApiHttpClient> _logger;

    /// <summary>Overridable for tests so retries do not slow the suite.</summary>
    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public ApiHttpClient(IHttpClientFactory factory, AuthProviderFactory auth, ISecretStore secrets, IApiHistoryStore history,
        ILogger<ApiHttpClient> logger, OAuth2ClientCredentialsProvider? oauth = null, SecretMasker? masker = null)
    {
        _factory = factory;
        _auth = auth;
        _secrets = secrets;
        _masker = masker ?? new SecretMasker(secrets);
        _history = history;
        _logger = logger;
        if (oauth is not null) oauth.TokenRequested += OnTokenRequested;
    }

    public async Task<ApiResponse> SendAsync(ApiCallContext context, ApiEndpointConfig config, ApiRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var authCtx = new AuthContext(context.Company.Id, context.Direction, config.Auth, _secrets.Get);
        var provider = request.SkipAuthentication ? _auth.For(AuthType.None) : _auth.For(config.Auth.Type);
        var isGet = request.Method == HttpMethod.Get || request.Method == HttpMethod.Head;

        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out _))
        {
            var bad = ApiResponse.Fail(ApiErrorKind.Configuration, $"'{request.Url}' is not a valid address.");
            await RecordAsync(context, config, request, null, bad, provider, authCtx).ConfigureAwait(false);
            return bad;
        }

        request.NotProcessed = true;
        if (InsecureHttp.Problem(config, request.Url) is { } insecure)
        {
            var blocked = ApiResponse.Fail(ApiErrorKind.Configuration, insecure);
            await RecordAsync(context, config, request, null, blocked, provider, authCtx).ConfigureAwait(false);
            return blocked;
        }

        ApiResponse response = ApiResponse.Fail(ApiErrorKind.Network, "Not sent.");
        HttpRequestMessage? lastMessage = null;
        var attempts = 0;
        var authRetried = false;
        var throttleRetried = false;

        while (true)
        {
            attempts++;
            lastMessage?.Dispose();
            lastMessage = BuildMessage(config, request);
            try
            {
                await provider.ApplyAsync(lastMessage, authCtx, ct).ConfigureAwait(false);
            }
            catch (AuthenticationFailedException ex)
            {
                response = new ApiResponse { ErrorKind = ApiErrorKind.Authentication, ErrorMessage = ex.Message, Duration = sw.Elapsed, Attempts = attempts };
                break;
            }

            request.NotProcessed = false;
            response = await SendOnceAsync(lastMessage, config, ct).ConfigureAwait(false);
            request.NotProcessed = response.StatusCode is 401 or 429;
            response = Copy(response, sw.Elapsed, attempts);

            // 401: if a cached OAuth token expired early, refresh once. The request was not processed, so resending is safe.
            if (response.StatusCode == 401 && config.Auth.Type == AuthType.OAuth2ClientCredentials && !authRetried && !request.SkipAuthentication)
            {
                authRetried = true;
                provider.Invalidate(authCtx);
                continue;
            }
            // 429 Too Many Requests: the company rejected without processing → one delayed resend is safe for any method.
            if (response.StatusCode == 429 && !throttleRetried)
            {
                throttleRetried = true;
                await Delay(RetryAfter(response.RetryAfter, TimeSpan.FromSeconds(2)), ct).ConfigureAwait(false);
                continue;
            }
            // GET only: transient network/server failures.
            if (isGet && attempts <= GetRetryDelays.Length && IsTransient(response))
            {
                await Delay(GetRetryDelays[attempts - 1], ct).ConfigureAwait(false);
                continue;
            }
            break;
        }

        if (response.StatusCode is 401 or 403)
            response = Copy(response, sw.Elapsed, attempts, ApiErrorKind.Authentication,
                response.StatusCode == 401 ? "The company did not accept the credentials (HTTP 401)." : "Access denied by the company (HTTP 403).");

        await RecordAsync(context, config, request, lastMessage, response, provider, authCtx).ConfigureAwait(false);
        lastMessage?.Dispose();
        return response;
    }

    public async Task<(bool Success, string Message)> TestAuthenticationAsync(ApiCallContext context, ApiEndpointConfig config, CancellationToken ct)
    {
        var authCtx = new AuthContext(context.Company.Id, context.Direction, config.Auth, _secrets.Get);
        if (InsecureHttp.Problem(config, config.EndpointUrl) is { } insecure) return (false, insecure);
        try
        {
            var message = await _auth.For(config.Auth.Type).VerifyAsync(authCtx, ct).ConfigureAwait(false);
            return (true, message);
        }
        catch (AuthenticationFailedException ex)
        {
            await _history.AddAsync(new ApiHistoryEntry
            {
                Category = HistoryCategory.Authentication,
                Status = HistoryStatus.Failed,
                CompanyId = context.Company.Id,
                CompanyName = context.Company.Name,
                Message = Sanitizer.SanitizeText(ex.Message, SecretValues)
            }, CancellationToken.None).ConfigureAwait(false);
            return (false, ex.Message);
        }
    }

    // ------------------------------------------------------------------ internals

    private IReadOnlyList<string> SecretValues => _masker.Values;

    private static HttpRequestMessage BuildMessage(ApiEndpointConfig config, ApiRequest request)
    {
        var msg = new HttpRequestMessage(request.Method, request.Url);
        msg.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        msg.Headers.UserAgent.Add(new ProductInfoHeaderValue("DiamondApiManager", "1.0"));
        foreach (var h in config.Headers.Where(h => !string.IsNullOrWhiteSpace(h.Key)))
            msg.Headers.TryAddWithoutValidation(h.Key.Trim(), h.Value ?? string.Empty);
        foreach (var (k, v) in request.ExtraHeaders)
        {
            msg.Headers.Remove(k);
            msg.Headers.TryAddWithoutValidation(k, v);
        }
        if (request.JsonBody is not null)
            msg.Content = new StringContent(request.JsonBody, Encoding.UTF8, "application/json");
        return msg;
    }

    private async Task<ApiResponse> SendOnceAsync(HttpRequestMessage message, ApiEndpointConfig config, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.TimeoutSeconds, 1, 600)));
        try
        {
            using var response = await _factory.CreateClient(ClientName)
                .SendAsync(message, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            var body = Decode(response.Content.Headers.ContentType?.CharSet, await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
            var code = (int)response.StatusCode;
            return new ApiResponse
            {
                StatusCode = code,
                Body = body,
                ErrorKind = response.IsSuccessStatusCode ? ApiErrorKind.None : ApiErrorKind.HttpError,
                ErrorMessage = response.IsSuccessStatusCode ? null : RedirectMessage(response) ?? $"{code} {response.ReasonPhrase}",
                RetryAfter = WaitTime(response.Headers)?.TotalSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ApiResponse.Fail(ApiErrorKind.Timeout, $"No response within {config.TimeoutSeconds} seconds.");
        }
        catch (HttpRequestException ex)
        {
            return ApiResponse.Fail(ApiErrorKind.Network, Friendly(ex));
        }
    }

    /// <summary>Reads the body as text. An unknown charset (e.g. "utf8") falls back to UTF-8 instead of failing the call.</summary>
    private static string Decode(string? charset, byte[] body)
    {
        var encoding = Encoding.UTF8;
        if (!string.IsNullOrWhiteSpace(charset))
        {
            var name = charset.Trim().Trim('"');
            try { encoding = CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name); }
            catch (ArgumentException) { /* unknown name: UTF-8 */ }
        }
        using var reader = new StreamReader(new MemoryStream(body), encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string? RedirectMessage(HttpResponseMessage response)
    {
        if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } location) return null;
        var target = response.RequestMessage?.RequestUri is { } from ? new Uri(from, location) : location;
        var address = target.IsAbsoluteUri ? target.GetLeftPart(UriPartial.Path) : target.OriginalString.Split('?')[0];
        return $"The address has moved to {address}. Enter the new address in API Configuration.";
    }

    private static string Friendly(HttpRequestException ex) => ex.InnerException switch
    {
        SocketException { SocketErrorCode: SocketError.HostNotFound } => "The server name could not be found (DNS).",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "The server refused the connection.",
        SocketException se => $"Network error ({se.SocketErrorCode}).",
        AuthenticationException => "Secure connection (TLS/SSL) failed – the server certificate was not accepted.",
        IOException => "The connection was closed unexpectedly.",
        _ => ex.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => "The server name could not be found (DNS).",
            HttpRequestError.ConnectionError => "Could not connect to the server.",
            HttpRequestError.SecureConnectionError => "Secure connection (TLS/SSL) failed.",
            _ => ex.Message
        }
    };

    private static bool IsTransient(ApiResponse r) =>
        r.ErrorKind is ApiErrorKind.Network or ApiErrorKind.Timeout
        || r.StatusCode is (int)HttpStatusCode.BadGateway or (int)HttpStatusCode.ServiceUnavailable or (int)HttpStatusCode.GatewayTimeout;

    /// <summary>Retry-After as seconds or as a date. A date is compared with the company's own clock when it is given.</summary>
    private static TimeSpan? WaitTime(HttpResponseHeaders headers) => headers.RetryAfter switch
    {
        { Delta: { } delta } => delta,
        { Date: { } date } => date - (headers.Date ?? DateTimeOffset.UtcNow),
        _ => null
    };

    private static TimeSpan RetryAfter(string? seconds, TimeSpan fallback) =>
        double.TryParse(seconds, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)
            ? TimeSpan.FromSeconds(Math.Clamp(s, 0, 30)) : fallback;

    private static ApiResponse Copy(ApiResponse r, TimeSpan duration, int attempts, ApiErrorKind? kind = null, string? message = null) => new()
    {
        StatusCode = r.StatusCode,
        Body = r.Body,
        ErrorKind = kind ?? r.ErrorKind,
        ErrorMessage = message ?? r.ErrorMessage,
        Duration = duration,
        Attempts = attempts,
        RetryAfter = r.RetryAfter
    };

    private async Task RecordAsync(ApiCallContext ctx, ApiEndpointConfig cfg, ApiRequest req, HttpRequestMessage? sent,
        ApiResponse r, IAuthProvider provider, AuthContext authCtx)
    {
        try
        {
            var secrets = SecretValues;
            var sensitiveNames = provider.SensitiveNames(authCtx).Concat(InsecureHttp.CredentialNames(cfg, req.Url)).ToList();
            var headers = sent is null
                ? []
                : sent.Headers.Select(h => new KeyValuePair<string, string>(h.Key, string.Join(", ", h.Value))).ToList();
            var url = sent?.RequestUri?.ToString() ?? req.Url;
            var category = ctx.Category;
            if (r.ErrorKind == ApiErrorKind.Authentication && category is HistoryCategory.GetRequest or HistoryCategory.PostRequest)
                category = HistoryCategory.Authentication;

            var entry = new ApiHistoryEntry
            {
                Category = category,
                Status = r.IsSuccessStatus || (ctx.Category == HistoryCategory.ConnectionTest && r.ResponseReceived) ? HistoryStatus.Success : HistoryStatus.Failed,
                CompanyId = ctx.Company.Id,
                CompanyName = ctx.Company.Name,
                Method = req.Method.Method,
                Url = Sanitizer.SanitizeUrl(url, secrets, sensitiveNames),
                StatusCode = r.StatusCode,
                DurationMs = (long)r.Duration.TotalMilliseconds,
                TestMode = ctx.TestMode,
                UploadSessionId = ctx.UploadSessionId,
                DiamondCodes = ctx.DiamondCodes?.Take(1000).ToList() ?? [],
                RecordCount = ctx.DiamondCodes?.Count ?? 0,
                RequestHeaders = Sanitizer.SanitizeHeaders(headers, secrets, sensitiveNames),
                RequestBody = Sanitizer.SanitizeBody(req.JsonBody, secrets),
                ResponseBody = Sanitizer.SanitizeBody(r.Body, secrets),
                Message = Sanitizer.SanitizeText(
                    (r.IsSuccessStatus ? $"HTTP {r.StatusCode}" : r.ErrorMessage ?? "Failed") +
                    (r.Attempts > 1 ? $" (after {r.Attempts} attempts)" : ""), secrets)
            };
            await _history.AddAsync(entry, CancellationToken.None).ConfigureAwait(false);
            _logger.LogInformation("{Method} {Company} {Url} → {Status} in {Ms} ms ({Kind})",
                entry.Method, ctx.Company.Code, entry.Url, r.StatusCode?.ToString() ?? "no response", entry.DurationMs, r.ErrorKind);
        }
        catch (Exception ex)
        {
            _logger.LogError("Failed to record API history: {Type}", ex.GetType().Name);
        }
    }

    private void OnTokenRequested(AuthContext ctx, bool ok, int? status, string message, TimeSpan duration)
    {
        _ = _history.AddAsync(new ApiHistoryEntry
        {
            Category = HistoryCategory.Authentication,
            Status = ok ? HistoryStatus.Success : HistoryStatus.Failed,
            CompanyId = ctx.CompanyId,
            Method = "POST",
            Url = Sanitizer.SanitizeUrl(ctx.Settings.TokenUrl, SecretValues),
            StatusCode = status,
            DurationMs = (long)duration.TotalMilliseconds,
            Message = Sanitizer.SanitizeText(message, SecretValues)
        });
    }
}

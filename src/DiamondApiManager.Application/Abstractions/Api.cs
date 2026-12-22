using DiamondApiManager.Domain.Companies;

namespace DiamondApiManager.Application.Abstractions;

public enum ApiErrorKind
{
    None,
    /// <summary>The company answered with a non-success HTTP status.</summary>
    HttpError,
    /// <summary>Credentials missing or rejected (401/403, token endpoint failure).</summary>
    Authentication,
    /// <summary>No answer within the configured timeout.</summary>
    Timeout,
    /// <summary>Could not reach the server (DNS, connection refused, TLS, connection dropped).</summary>
    Network,
    /// <summary>Configuration problem detected before sending (bad URL, missing secret).</summary>
    Configuration
}

public sealed record ApiCallContext(
    Company Company,
    ApiDirection Direction,
    HistoryCategory Category,
    bool TestMode = false,
    Guid? UploadSessionId = null,
    IReadOnlyList<string>? DiamondCodes = null);

public sealed class ApiRequest
{
    public required HttpMethod Method { get; init; }
    public required string Url { get; init; }
    public string? JsonBody { get; init; }
    public Dictionary<string, string> ExtraHeaders { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Send without credentials (pure reachability test).</summary>
    public bool SkipAuthentication { get; init; }
    /// <summary>
    /// Set by the client while it is certain that the company has not processed this request
    /// (nothing sent yet, or the last attempt was refused with 401/429). Tells a stopped upload what is safe.
    /// </summary>
    public bool NotProcessed { get; set; }
}

public sealed class ApiResponse
{
    public int? StatusCode { get; init; }
    public string? Body { get; init; }
    public ApiErrorKind ErrorKind { get; init; }
    public string? ErrorMessage { get; init; }
    public TimeSpan Duration { get; init; }
    public int Attempts { get; init; } = 1;
    public string? RetryAfter { get; init; }

    /// <summary>True when an HTTP response was received (the request reached the company).</summary>
    public bool ResponseReceived => StatusCode.HasValue;
    public bool IsSuccessStatus => StatusCode is >= 200 and < 300;

    public static ApiResponse Fail(ApiErrorKind kind, string message, TimeSpan duration = default) =>
        new() { ErrorKind = kind, ErrorMessage = message, Duration = duration };
}

/// <summary>Sends requests to company APIs: applies auth, headers, timeout, safe retries, and records sanitized history.</summary>
public interface IApiClient
{
    Task<ApiResponse> SendAsync(ApiCallContext context, ApiEndpointConfig config, ApiRequest request, CancellationToken ct);

    /// <summary>Checks credentials for an endpoint without sending business data (OAuth: fetches a fresh token).</summary>
    Task<(bool Success, string Message)> TestAuthenticationAsync(ApiCallContext context, ApiEndpointConfig config, CancellationToken ct);
}

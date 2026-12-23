using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Common;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Infrastructure.Security;

namespace DiamondApiManager.Infrastructure.Http;

/// <summary>Raised when credentials are missing or a token cannot be obtained.</summary>
public sealed class AuthenticationFailedException(string message) : Exception(message);

public sealed record AuthContext(Guid CompanyId, ApiDirection Direction, AuthSettings Settings, Func<string, string?> GetSecret)
{
    public string? Secret(string name) => GetSecret(SecretKeys.For(CompanyId, Direction, name));

    public string RequireSecret(string name, string label) =>
        string.IsNullOrEmpty(Secret(name))
            ? throw new AuthenticationFailedException($"The {label} has not been entered. Open API Configuration and enter it.")
            : Secret(name)!;
}

/// <summary>Strategy for one authentication type. New types are added by implementing this interface.</summary>
public interface IAuthProvider
{
    AuthType Type { get; }
    Task ApplyAsync(HttpRequestMessage request, AuthContext context, CancellationToken ct);
    /// <summary>Forget cached tokens (called after a 401 so a fresh token is fetched).</summary>
    void Invalidate(AuthContext context) { }
    /// <summary>Validates that credentials are complete (and, where possible, obtainable) without business calls.</summary>
    Task<string> VerifyAsync(AuthContext context, CancellationToken ct);
    /// <summary>Header/parameter names this provider fills, so they can be masked in logs.</summary>
    IEnumerable<string> SensitiveNames(AuthContext context) => [];
}

public sealed class NoAuthProvider : IAuthProvider
{
    public AuthType Type => AuthType.None;
    public Task ApplyAsync(HttpRequestMessage request, AuthContext context, CancellationToken ct) => Task.CompletedTask;
    public Task<string> VerifyAsync(AuthContext context, CancellationToken ct) => Task.FromResult("No authentication is required for this API.");
}

public sealed class ApiKeyAuthProvider : IAuthProvider
{
    public AuthType Type => AuthType.ApiKey;

    public Task ApplyAsync(HttpRequestMessage request, AuthContext context, CancellationToken ct)
    {
        var key = context.RequireSecret(SecretKeys.ApiKey, "API key");
        var name = string.IsNullOrWhiteSpace(context.Settings.ApiKeyName) ? "X-Api-Key" : context.Settings.ApiKeyName.Trim();
        if (context.Settings.ApiKeyLocation == ApiKeyLocation.QueryString)
            request.RequestUri = new Uri(UrlBuilder.SetParameter(request.RequestUri!.ToString(), name, key));
        else
        {
            request.Headers.Remove(name);
            request.Headers.TryAddWithoutValidation(name, key);
        }
        return Task.CompletedTask;
    }

    public Task<string> VerifyAsync(AuthContext context, CancellationToken ct)
    {
        context.RequireSecret(SecretKeys.ApiKey, "API key");
        return Task.FromResult($"API key is stored and will be sent as {(context.Settings.ApiKeyLocation == ApiKeyLocation.Header ? "header" : "query parameter")} '{context.Settings.ApiKeyName}'.");
    }

    public IEnumerable<string> SensitiveNames(AuthContext context) => [context.Settings.ApiKeyName];
}

public sealed class BearerTokenAuthProvider : IAuthProvider
{
    public AuthType Type => AuthType.BearerToken;

    public Task ApplyAsync(HttpRequestMessage request, AuthContext context, CancellationToken ct)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.RequireSecret(SecretKeys.BearerToken, "access token"));
        return Task.CompletedTask;
    }

    public Task<string> VerifyAsync(AuthContext context, CancellationToken ct)
    {
        context.RequireSecret(SecretKeys.BearerToken, "access token");
        return Task.FromResult("Access token is stored.");
    }
}

public sealed class BasicAuthProvider(SecretMasker? masker = null) : IAuthProvider
{
    public AuthType Type => AuthType.Basic;

    public Task ApplyAsync(HttpRequestMessage request, AuthContext context, CancellationToken ct)
    {
        var user = context.Settings.Username ?? throw new AuthenticationFailedException("The username has not been entered.");
        var pass = context.RequireSecret(SecretKeys.Password, "password");
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{pass}"));
        masker?.Remember(encoded);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
        return Task.CompletedTask;
    }

    public Task<string> VerifyAsync(AuthContext context, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(context.Settings.Username)) throw new AuthenticationFailedException("The username has not been entered.");
        context.RequireSecret(SecretKeys.Password, "password");
        return Task.FromResult("Username and password are stored.");
    }
}

/// <summary>OAuth 2.0 client credentials grant with in-memory token cache (never written to disk).</summary>
public sealed class OAuth2ClientCredentialsProvider(IHttpClientFactory httpFactory, SecretMasker? masker = null) : IAuthProvider
{
    private sealed record CachedToken(string AccessToken, DateTimeOffset ExpiresAt);
    private readonly ConcurrentDictionary<string, CachedToken> _cache = new();
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    public AuthType Type => AuthType.OAuth2ClientCredentials;

    /// <summary>Raised after each token request with a sanitized description (for history).</summary>
    public event Action<AuthContext, bool, int?, string, TimeSpan>? TokenRequested;

    public async Task ApplyAsync(HttpRequestMessage request, AuthContext context, CancellationToken ct)
    {
        var token = await GetTokenAsync(context, forceRefresh: false, ct).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public void Invalidate(AuthContext context) => _cache.TryRemove(CacheKey(context), out _);

    public async Task<string> VerifyAsync(AuthContext context, CancellationToken ct)
    {
        await GetTokenAsync(context, forceRefresh: true, ct).ConfigureAwait(false);
        return "Access token obtained from the token URL.";
    }

    private async Task<string> GetTokenAsync(AuthContext context, bool forceRefresh, CancellationToken ct)
    {
        // Before looking for a remembered token: once the secret is gone (e.g. after an import that points to another server), so is the token.
        var secret = context.RequireSecret(SecretKeys.ClientSecret, "client secret");
        var key = CacheKey(context);
        if (!forceRefresh && _cache.TryGetValue(key, out var cached) && cached.ExpiresAt > DateTimeOffset.UtcNow) return cached.AccessToken;

        await _tokenLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _cache.TryGetValue(key, out cached) && cached.ExpiresAt > DateTimeOffset.UtcNow) return cached.AccessToken;

            var s = context.Settings;
            if (!Uri.TryCreate(s.TokenUrl, UriKind.Absolute, out var tokenUri))
                throw new AuthenticationFailedException("The OAuth token URL is missing or invalid.");
            if (string.IsNullOrWhiteSpace(s.ClientId)) throw new AuthenticationFailedException("The OAuth client ID has not been entered.");

            var form = new List<KeyValuePair<string, string>>
            {
                new("grant_type", "client_credentials"),
                new("client_id", s.ClientId),
                new("client_secret", secret)
            };
            if (!string.IsNullOrWhiteSpace(s.Scope)) form.Add(new("scope", s.Scope));

            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            HttpResponseMessage response;
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, tokenUri) { Content = new FormUrlEncodedContent(form) };
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                response = await httpFactory.CreateClient(ApiHttpClient.ClientName).SendAsync(req, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TokenRequested?.Invoke(context, false, null, "Token request timed out.", sw.Elapsed);
                throw new AuthenticationFailedException("The token server did not respond in time.");
            }
            catch (HttpRequestException ex)
            {
                TokenRequested?.Invoke(context, false, null, "Token request failed: " + ex.Message, sw.Elapsed);
                throw new AuthenticationFailedException("Could not reach the token server: " + ex.Message);
            }

            using (response)
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    TokenRequested?.Invoke(context, false, (int)response.StatusCode, "Token request rejected.", sw.Elapsed);
                    throw new AuthenticationFailedException($"The token server refused the client ID/secret (HTTP {(int)response.StatusCode}).");
                }
                string? token;
                int expiresIn;
                try
                {
                    var json = JsonNode.Parse(body);
                    token = json?["access_token"]?.GetValue<string>();
                    expiresIn = json?["expires_in"] is JsonValue ev && ev.TryGetValue<int>(out var e) ? e : 3600;
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
                {
                    token = null;
                    expiresIn = 0;
                }
                if (string.IsNullOrWhiteSpace(token))
                {
                    TokenRequested?.Invoke(context, false, (int)response.StatusCode, "Token response had no access_token.", sw.Elapsed);
                    throw new AuthenticationFailedException("The token server answered, but no access token was found in its response.");
                }
                masker?.Remember(token);
                // Refresh a minute early (or at half-life for very short tokens).
                var margin = Math.Min(60, Math.Max(1, expiresIn / 2));
                _cache[key] = new CachedToken(token, DateTimeOffset.UtcNow.AddSeconds(Math.Max(1, expiresIn - margin)));
                TokenRequested?.Invoke(context, true, (int)response.StatusCode, $"Access token obtained (valid {expiresIn} s).", sw.Elapsed);
                return token;
            }
        }
        finally { _tokenLock.Release(); }
    }

    private static string CacheKey(AuthContext c) =>
        $"{c.CompanyId:N}:{c.Direction}:{c.Settings.ClientId}:{c.Settings.TokenUrl}:{c.Settings.Scope}:{SecretMark(c.Secret(SecretKeys.ClientSecret))}";

    private static string SecretMark(string? secret) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret ?? "")));
}

public sealed class AuthProviderFactory(IEnumerable<IAuthProvider> providers)
{
    private readonly Dictionary<AuthType, IAuthProvider> _byType = providers.ToDictionary(p => p.Type);
    public IAuthProvider For(AuthType type) =>
        _byType.TryGetValue(type, out var p) ? p : throw new NotSupportedException($"Authentication type {type} is not supported.");
}

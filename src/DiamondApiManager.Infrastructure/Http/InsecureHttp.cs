using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Infrastructure.Security;

namespace DiamondApiManager.Infrastructure.Http;

/// <summary>Finds places where credentials would travel over http:// (readable by anyone on the way) without the user's consent.</summary>
public static class InsecureHttp
{
    /// <summary>Servers in this configuration that need the user's confirmation. This computer (localhost) never does.</summary>
    public static IReadOnlyList<string> UnconfirmedServers(ApiEndpointConfig config) =>
        Unconfirmed(config, config.EndpointUrl, config.Payload.TestEndpointUrl);

    /// <summary>Explains why a request must not be sent, or null when it may.</summary>
    internal static string? Problem(ApiEndpointConfig config, string? url)
    {
        var servers = Unconfirmed(config, url);
        return servers.Count == 0 ? null
            : $"Not sent: {string.Join(" and ", servers)} uses http://, so your credentials would travel unencrypted. " +
              "Use the https:// address, or open API Configuration and click Save to allow it for this server.";
    }

    private static List<string> Unconfirmed(ApiEndpointConfig config, params string?[] urls)
    {
        var everywhere = config.Auth.Type != AuthType.None || CredentialNames(config, null).Count > 0;
        var targets = urls.Where(u => everywhere || CredentialNames(config, u).Count > 0 || Uri.TryCreate(u, UriKind.Absolute, out var uri) && uri.UserInfo.Length > 0).ToList();
        if (config.Auth.Type == AuthType.OAuth2ClientCredentials) targets.Add(config.Auth.TokenUrl);
        return targets
            .Select(t => Uri.TryCreate(t, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback
                ? $"http://{uri.Authority}" : null)
            .OfType<string>()
            .Where(s => !config.InsecureHttpAllowedFor.Contains(s, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Names of custom headers and parameters (also typed into the address itself) that look like a credential. "key" and
    /// "X-Partner-Key" count too; in answers such names are too general, but here asking once too often is harmless.
    /// </summary>
    internal static List<string> CredentialNames(ApiEndpointConfig config, string? url) =>
        config.Headers.Concat(config.QueryParameters).Select(h => h.Key)
            .Concat(Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Query.TrimStart('?').Split('&').Select(p => Uri.UnescapeDataString(p.Split('=')[0])) : [])
            .Where(name => Sanitizer.IsSensitiveName(name) || name.Trim().EndsWith("key", StringComparison.OrdinalIgnoreCase))
            .ToList();
}

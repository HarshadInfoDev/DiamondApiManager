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
        var targets = new List<string?>();
        if (config.Auth.Type != AuthType.None || config.Headers.Concat(config.QueryParameters).Any(h => Sanitizer.IsSensitiveName(h.Key)))
            targets.AddRange(urls);
        if (config.Auth.Type == AuthType.OAuth2ClientCredentials) targets.Add(config.Auth.TokenUrl);
        return targets
            .Select(t => Uri.TryCreate(t, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback
                ? $"http://{uri.Authority}" : null)
            .OfType<string>()
            .Where(s => !config.InsecureHttpAllowedFor.Contains(s, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

using System.Net;
using DiamondApiManager.Application.Common;

namespace DiamondApiManager.Infrastructure.Http;

/// <summary>
/// Follows redirects without the two dangers of the built-in behaviour:
/// <list type="bullet">
/// <item>A POST is never turned into a GET (301/302/303), which would look like an accepted upload although nothing was sent.
/// It is repeated only for 307/308 on the same server.</item>
/// <item>Credentials (API-key headers, company headers) are never passed on to another server.</item>
/// </list>
/// A redirect that is not followed is returned as it is, so the caller can report it.
/// </summary>
internal sealed class SafeRedirectHandler : DelegatingHandler
{
    private const int MaxRedirects = 5;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await base.SendAsync(request, ct).ConfigureAwait(false);
        for (var i = 0; i < MaxRedirects && Target(request, response) is { } target; i++)
        {
            var next = new HttpRequestMessage(request.Method, target) { Content = request.Content };
            var sameServer = UrlBuilder.IsSameServer(request.RequestUri!, target);
            foreach (var h in request.Headers)
                if (sameServer || h.Key is "Accept" or "User-Agent")
                    next.Headers.TryAddWithoutValidation(h.Key, h.Value);
            response.Dispose();
            request = next;
            response = await base.SendAsync(request, ct).ConfigureAwait(false);
        }
        return response;
    }

    /// <summary>The address to follow, or null when the response is not a redirect or must not be followed.</summary>
    private static Uri? Target(HttpRequestMessage request, HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            || response.Headers.Location is not { } location) return null;

        var from = request.RequestUri!;
        var target = new Uri(from, location);
        if (target.Scheme != "https" && (target.Scheme != "http" || from.Scheme == "https")) return null; // never downgrade to http

        if (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head) return target;
        var keepsMethod = response.StatusCode is HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;
        return keepsMethod && UrlBuilder.IsSameServer(from, target) ? target : null;
    }
}

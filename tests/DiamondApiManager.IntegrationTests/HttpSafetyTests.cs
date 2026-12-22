using System.Text;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Download;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;

namespace DiamondApiManager.IntegrationTests;

/// <summary>Redirects and unusual responses, against a tiny scripted server and the real HTTP stack.</summary>
public class HttpSafetyTests
{
    private static string Ok(string body, string contentType = "application/json") =>
        $"HTTP/1.1 200 OK\r\nContent-Type: {contentType}\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
    private static string Redirect(int code, string location) =>
        $"HTTP/1.1 {code} Moved\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";

    private static Company Company(string url)
    {
        ApiEndpointConfig Endpoint(string method) => new()
        {
            EndpointUrl = url, HttpMethod = method, TimeoutSeconds = 10,
            Auth = new AuthSettings { Type = AuthType.ApiKey, ApiKeyName = "X-Partner-Key" },
            Mapping = new MappingProfile { Fields = [new(CanonicalFields.StockNumber, "id", true)] }
        };
        return new Company { Name = "Scripted", Code = "SC", GetApi = Endpoint("GET"), PostApi = Endpoint("POST") };
    }

    private static AppHost Host(Company c)
    {
        var host = new AppHost();
        host.Get<ISecretStore>().Set(SecretKeys.For(c.Id, ApiDirection.Get, SecretKeys.ApiKey), "partner-key-123");
        host.Get<ISecretStore>().Set(SecretKeys.For(c.Id, ApiDirection.Post, SecretKeys.ApiKey), "partner-key-123");
        return host;
    }

    private static async Task<UploadSession> UploadOne(AppHost host, Company c)
    {
        var upload = host.Get<UploadService>();
        var s = await upload.PrepareAsync(c, [new Diamond { StockNumber = "S1" }], new UploadOptions());
        return await upload.SendAsync(c, s, null, CancellationToken.None);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    public async Task Upload_turned_into_a_get_by_a_redirect_is_not_reported_as_accepted(int code)
    {
        using var server = new ScriptedServer(r => r.StartsWith("POST /old") ? Redirect(code, "/new") : Ok("[]"));
        var c = Company(server.Url + "/old");
        using var host = Host(c);
        var s = await UploadOne(host, c);
        Assert.Equal(UploadRecordStatus.Unknown, s.Records[0].Status);
        Assert.Contains("/new", s.Records[0].Message);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Upload_follows_a_method_preserving_redirect_on_the_same_server()
    {
        using var server = new ScriptedServer(r => r.StartsWith("POST /old") ? Redirect(308, "/new") : Ok("{}"));
        var c = Company(server.Url + "/old");
        using var host = Host(c);
        var s = await UploadOne(host, c);
        Assert.Equal(UploadRecordStatus.Success, s.Records[0].Status);
        var second = server.Requests.Last();
        Assert.StartsWith("POST /new", second);
        Assert.Contains("\"id\":\"S1\"", second);
        Assert.Contains("partner-key-123", second);
    }

    [Fact]
    public async Task Credentials_and_inventory_are_not_sent_to_another_server_by_a_redirect()
    {
        using var other = new ScriptedServer(_ => Ok("[{\"id\":\"X1\"}]"));
        using var server = new ScriptedServer(_ => Redirect(307, other.Url + "/elsewhere"));
        var c = Company(server.Url + "/api");
        using var host = Host(c);
        var get = await host.Get<DownloadService>().FetchAsync(c, new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.Single(get.Diamonds); // downloads still work, but without the key
        var post = await UploadOne(host, c);
        Assert.Equal(UploadRecordStatus.Unknown, post.Records[0].Status);
        Assert.Single(other.Requests);
        Assert.All(other.Requests, r => Assert.DoesNotContain("partner-key-123", r));
    }

    [Theory]
    [InlineData("application/json; charset=utf8")]
    [InlineData("application/json; charset=windows-1252")]
    [InlineData("application/json; charset=\"utf-8\"")]
    public async Task Upload_answer_with_an_unusual_charset_is_still_recorded(string contentType)
    {
        using var server = new ScriptedServer(_ => Ok("{\"ok\":true}", contentType));
        var c = Company(server.Url + "/api");
        using var host = Host(c);
        var s = await UploadOne(host, c);
        Assert.Equal(UploadRecordStatus.Success, s.Records[0].Status);
    }

    [Fact]
    public async Task Credentials_are_not_sent_over_http_to_another_computer_without_consent()
    {
        var c = Company("http://partner.invalid/api"); // never resolved: blocked before any network access
        using var host = Host(c);
        var get = await host.Get<DownloadService>().FetchAsync(c, new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.Equal(ApiErrorKind.Configuration, get.ErrorKind);
        Assert.Contains("unencrypted", get.Error);
        var post = await UploadOne(host, c);
        Assert.Equal(UploadRecordStatus.Failed, post.Records[0].Status);
        Assert.Contains("Not sent", post.Records[0].Message);

        c.GetApi!.InsecureHttpAllowedFor.Add("http://partner.invalid");
        var allowed = await host.Get<DownloadService>().FetchAsync(c, new SearchCriteria(), 10, null, CancellationToken.None);
        Assert.Equal(ApiErrorKind.Network, allowed.ErrorKind); // now it tried
    }
}

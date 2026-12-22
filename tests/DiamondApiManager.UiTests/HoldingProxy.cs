using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace DiamondApiManager.UiTests;

/// <summary>
/// Stands between the application and the mock server. Every upload reaches the mock server, but the answer to upload
/// number <c>holdAnswer</c> is kept back: the company has stored that diamond and the application does not know it.
/// </summary>
internal sealed class HoldingProxy : IDisposable
{
    private const string Mock = "http://127.0.0.1:5080";
    private readonly HttpListener _listener = new();
    private readonly HttpClient _http = new();
    private readonly TaskCompletionSource _release = new();
    private readonly int _holdAnswer;
    private int _count;
    private volatile bool _holding;

    public string BaseUrl { get; }
    /// <summary>The diamond codes that arrived, in order.</summary>
    public ConcurrentQueue<string> Received { get; } = new();
    /// <summary>True once the held upload has been stored by the mock server.</summary>
    public bool Holding => _holding;

    public HoldingProxy(int holdAnswer)
    {
        _holdAnswer = holdAnswer;
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        BaseUrl = $"http://127.0.0.1:{port}";
        _listener.Prefixes.Add(BaseUrl + "/");
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (Exception) { return; } // stopped
                _ = ForwardAsync(ctx);
            }
        });
    }

    private async Task ForwardAsync(HttpListenerContext ctx)
    {
        try
        {
            using var reader = new StreamReader(ctx.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            Received.Enqueue((string?)JsonNode.Parse(body)?["diamond_code"] ?? "?");
            var number = Interlocked.Increment(ref _count);

            using var request = new HttpRequestMessage(new HttpMethod(ctx.Request.HttpMethod), Mock + ctx.Request.RawUrl);
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            request.Headers.Add("X-API-KEY", ctx.Request.Headers["X-API-KEY"]);
            using var response = await _http.SendAsync(request);
            var answer = await response.Content.ReadAsByteArrayAsync();
            if (number == _holdAnswer)
            {
                _holding = true;
                await _release.Task;
            }
            ctx.Response.StatusCode = (int)response.StatusCode;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(answer);
            ctx.Response.Close();
        }
        catch (Exception) { ctx.Response.Abort(); } // the application hung up
    }

    public void Dispose()
    {
        _release.TrySetResult();
        _listener.Close();
        _http.Dispose();
    }
}

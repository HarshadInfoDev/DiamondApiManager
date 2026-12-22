using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace DiamondApiManager.IntegrationTests;

/// <summary>Answers each request with the raw HTTP response returned by the script; null closes the connection without an answer.</summary>
internal sealed class ScriptedServer : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    public ConcurrentQueue<string> Requests { get; } = new();
    public string Url { get; }

    public ScriptedServer(Func<string, string?> respond)
    {
        _listener.Start();
        Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException) { return; }
                using (client)
                try
                {
                    var stream = client.GetStream();
                    var text = new StringBuilder();
                    var buffer = new byte[8192];
                    while (!Complete(text.ToString()))
                    {
                        var n = await stream.ReadAsync(buffer);
                        if (n == 0) break;
                        text.Append(Encoding.UTF8.GetString(buffer, 0, n));
                    }
                    Requests.Enqueue(text.ToString());
                    if (respond(text.ToString()) is { } answer) await stream.WriteAsync(Encoding.UTF8.GetBytes(answer));
                }
                catch (IOException) { /* the client went away */ }
            }
        });
    }

    private static bool Complete(string request)
    {
        var end = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (end < 0) return false;
        var length = request[..end].Split("\r\n").FirstOrDefault(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        return length is null || request.Length - end - 4 >= int.Parse(length.Split(':')[1]);
    }

    public void Dispose() => _listener.Stop();
}

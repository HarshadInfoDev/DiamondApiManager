using DiamondApiManager.MockServer;

var port = 5080;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p):
            port = p;
            i++;
            break;
        case "--write-sample-config" when i + 1 < args.Length:
            var baseUrl = args.Length > i + 3 && args[i + 2] == "--base-url" ? args[i + 3] : $"http://127.0.0.1:{port}";
            MockCompanies.WriteSampleConfiguration(args[i + 1], baseUrl.TrimEnd('/'));
            Console.WriteLine($"Sample configuration written to {args[i + 1]} (base URL {baseUrl}).");
            return 0;
        case "--help" or "-h" or "/?":
            Console.WriteLine("DiamondApiManager.MockServer [--port 5080] [--write-sample-config <file.json> [--base-url http://127.0.0.1:5080]]");
            return 0;
    }
}

await using var server = await MockApiServer.StartAsync(port, consoleLogging: true);
Console.WriteLine("===============================================================");
Console.WriteLine(" Diamond API Manager - MOCK API SERVER (testing only)");
Console.WriteLine($" Listening on {server.BaseUrl}");
Console.WriteLine(" Keep this window open while testing. Press Ctrl+C to stop.");
Console.WriteLine("===============================================================");
Console.WriteLine(MockApiServer.Help);
await server.WaitForShutdownAsync();
return 0;

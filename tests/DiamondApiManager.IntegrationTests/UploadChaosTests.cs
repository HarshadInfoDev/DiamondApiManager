using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Upload;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;

namespace DiamondApiManager.IntegrationTests;

/// <summary>
/// Random uploads against a misbehaving company that counts what it really stored. The user in this test never chooses
/// "send again", so two rules must hold whatever happens (lost answers, redirects, stops, restarts, two windows):
/// a record shown as uploaded was stored, and no record is stored twice.
/// </summary>
public class UploadChaosTests
{
    private enum Report { PerRecord, Flag, StatusOnly }

    private sealed class Company1(int seed, Report report, bool idempotent)
    {
        private readonly Random _random = new(seed);
        private readonly Dictionary<string, string> _answers = [];
        public ConcurrentDictionary<string, int> Stored { get; } = new();
        public List<string> Log { get; } = [];
        public bool Healthy { get; set; }
        public Action? Stop { get; set; }

        public string? Answer(string request)
        {
            lock (_answers)
            {
                var end = request.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (request.StartsWith("GET ")) { Log.Add("GET"); return Http(200, "{\"ok\":true,\"results\":[]}"); } // a redirected POST that lost its body
                var key = request[..end].Split("\r\n").FirstOrDefault(l => l.StartsWith("Idempotency-Key:"));
                var body = JsonNode.Parse(request[(end + 4)..])!;
                var ids = (body is JsonArray a ? a.ToList() : [body]).Select(i => i!["id"]!.ToString()).ToList();
                if (key is not null && _answers.TryGetValue(key, out var known)) { Log.Add("replay"); return known; }

                var plan = Healthy ? 0 : _random.Next(22);
                Log.Add($"{plan}:{string.Join(",", ids)}");
                switch (plan)
                {
                    case 1: return Http(500, "{\"error\":\"x\"}");
                    case 2: return null;
                    case 3: return Http(422, "{\"error\":\"bad\"}");
                    case 4: return Http(409, "{\"error\":\"conflict\"}");
                    case 5: return Http(429, "", "Retry-After: 0\r\n");
                    case 6: return Http(403, "");
                    case 7: return Http(408, "");
                    case 8: return Http(301, "", "Location: /other\r\n");
                    case 9: return Http(302, "", "Location: /other\r\n");
                    case 10: return Http(303, "", "Location: /other\r\n");
                    case 11: return Http(307, "", "Location: /up\r\n");
                    case 12 when report != Report.StatusOnly: return Http(200, "<html>maintenance</html>");
                    case 13 when report != Report.StatusOnly: return Http(200, "");
                    case 14: Stop?.Invoke(); return null; // stopped by the user, not stored
                }
                var refused = plan == 15 && report == Report.PerRecord ? ids.Where(_ => _random.Next(2) == 0).ToHashSet() : [];
                foreach (var id in ids.Where(i => !refused.Contains(i))) Stored.AddOrUpdate(id, 1, (_, n) => n + 1);
                var results = ids.Select(i => (JsonNode)new JsonObject { ["id"] = i, ["status"] = refused.Contains(i) ? "bad" : "ok" }).ToList();
                var full = Http(200, new JsonObject { ["ok"] = true, ["results"] = new JsonArray(results.ToArray()) }.ToJsonString());
                if (key is not null && idempotent) _answers[key] = full;
                switch (plan)
                {
                    case 16: return null;                                   // stored, answer lost
                    case 17: return Http(500, "{\"error\":\"after storing\"}");
                    case 18: return full[..^5];                             // cut off
                    case 19: Stop?.Invoke(); return full;                   // stopped by the user, but stored
                    case 20 when report == Report.PerRecord: return Http(200, "{\"results\":[]}");
                    case 21 when report != Report.StatusOnly: return Http(200, "{\"ok\"");
                    default: return full;
                }
            }
        }

        private static string Http(int code, string body, string headers = "") =>
            $"HTTP/1.1 {code} X\r\nContent-Type: application/json\r\n{headers}Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";
    }

    private static List<Diamond> File(int n) => Enumerable.Range(1, n).Select(i => new Diamond { StockNumber = $"S{i}", Price = 100m + i }).ToList();

    [Fact]
    public async Task Nothing_is_shown_as_uploaded_without_being_stored_and_nothing_is_stored_twice()
    {
        var problems = new List<string>();
        for (var seed = 1; seed <= 200; seed++)
        {
            var current = seed;
            var problem = await Task.Run(() => RunAsync(current)).WaitAsync(TimeSpan.FromSeconds(60));
            if (problem is not null) problems.Add(problem);
        }
        Assert.True(problems.Count == 0, $"{problems.Count} of 200 runs failed. " + string.Join(" | ", problems.Take(3)));
    }

    private static async Task<string?> RunAsync(int seed)
    {
        var random = new Random(seed * 7919);
        var report = (Report)random.Next(3);
        var idempotent = random.Next(2) == 0;
        var company = new Company1(seed, report, idempotent);
        using var server = new ScriptedServer(company.Answer);
        var c = new Company
        {
            Name = "Chaos", Code = "CH",
            PostApi = new ApiEndpointConfig
            {
                EndpointUrl = server.Url + "/up", HttpMethod = "POST", TimeoutSeconds = 20,
                Payload = new PostPayloadSettings
                {
                    Mode = random.Next(3) == 0 ? PayloadMode.SingleObject : PayloadMode.Array, BatchSize = random.Next(1, 5),
                    IdempotencyHeaderName = idempotent ? "Idempotency-Key" : null,
                    SuccessFlagPath = report == Report.Flag ? "ok" : null, SuccessValue = "true",
                    RecordResultsPath = report == Report.PerRecord ? "results" : null, RecordIdPath = "id", RecordStatusPath = "status", RecordSuccessValue = "ok"
                },
                Mapping = new MappingProfile { Fields = [new(CanonicalFields.StockNumber, "id", true), new(CanonicalFields.Price, "price")] }
            }
        };
        var folder = Path.Combine(Path.GetTempPath(), "dam-chaos", Guid.NewGuid().ToString("N"));
        var steps = new List<string>();
        string? Problem(string text) => $"seed {seed} ({report}, idempotent {idempotent}): {text}; steps {string.Join(",", steps)}; server {string.Join(" ", company.Log)}";
        var host = new AppHost(folder);
        try
        {
            UploadSession? last = null;
            for (var step = 0; step < 9; step++)
            {
                company.Healthy = step == 8;
                var upload = host.Get<UploadService>();
                using var stop = new CancellationTokenSource();
                company.Stop = () => { try { _ = stop.CancelAsync(); } catch (ObjectDisposedException) { } };
                var sessions = new List<UploadSession>();
                var action = company.Healthy || last is null ? 0 : random.Next(5);
                steps.Add(new[] { "import", "retry", "continue", "restart", "two windows" }[action]);
                switch (action)
                {
                    case 0: sessions.Add(await upload.SendAsync(c, await upload.PrepareAsync(c, File(8), new UploadOptions()), null, stop.Token)); break;
                    case 1: sessions.Add(await upload.SendAsync(c, await upload.PrepareRetryAsync(c, last!, includeUnconfirmed: false), null, stop.Token)); break;
                    case 2: sessions.Add(await upload.SendAsync(c, last!, null, stop.Token)); break;
                    case 3: host.Dispose(); host = new AppHost(folder); last = null; continue;
                    case 4:
                        using (var second = new AppHost(folder))
                        {
                            var other = second.Get<UploadService>();
                            var s1 = await upload.PrepareAsync(c, File(8), new UploadOptions());
                            var s2 = await other.PrepareAsync(c, File(8), new UploadOptions());
                            sessions.AddRange(await Task.WhenAll(Task.Run(() => upload.SendAsync(c, s1, null, stop.Token)), Task.Run(() => other.SendAsync(c, s2, null, stop.Token))));
                        }
                        break;
                }
                last = sessions[0];
                foreach (var r in sessions.SelectMany(s => s.Records))
                    if (r.Status == UploadRecordStatus.Success && !company.Stored.ContainsKey(r.Key)) return Problem($"{r.Key} shown as uploaded but never stored");
                if (company.Stored.FirstOrDefault(x => x.Value > 1) is { Key: not null } twice) return Problem($"{twice.Key} stored {twice.Value} times");
            }
            // Nothing is lost either: with a healthy company every record is stored, or the user sees that it was rejected or not confirmed.
            foreach (var r in last!.Records)
                if (!company.Stored.ContainsKey(r.Key) && r.Status != UploadRecordStatus.Failed && r.Message?.Contains("never confirmed") != true) return Problem($"{r.Key} neither stored nor reported: {r.Status} {r.Message}");
            return null;
        }
        catch (Exception ex) { return Problem($"{ex.GetType().Name} {ex.Message}"); }
        finally
        {
            host.Dispose();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
    }
}

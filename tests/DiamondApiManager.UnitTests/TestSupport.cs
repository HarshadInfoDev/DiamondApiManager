using System.Text.Json.Nodes;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Infrastructure.Security;
using DiamondApiManager.Infrastructure.Storage;

namespace DiamondApiManager.UnitTests;

/// <summary>Temporary data folder, deleted after the test.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dam-tests", Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public AppPaths AppPaths() { var p = new AppPaths(System.IO.Path.Combine(Path, "Data")); p.EnsureCreated(); return p; }
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Records history in memory.</summary>
public sealed class MemoryHistory : IApiHistoryStore
{
    public List<ApiHistoryEntry> Entries { get; } = [];
    public event EventHandler<ApiHistoryEntry>? EntryAdded;
    public Task AddAsync(ApiHistoryEntry entry, CancellationToken ct = default)
    {
        lock (Entries) Entries.Add(entry);
        EntryAdded?.Invoke(this, entry);
        return Task.CompletedTask;
    }
    public Task<IReadOnlyList<ApiHistoryEntry>> QueryAsync(HistoryQuery query, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ApiHistoryEntry>>(Entries.AsEnumerable().Reverse().ToList());
    public Task<int> PruneAsync(int retentionDays, CancellationToken ct = default) => Task.FromResult(0);
}

/// <summary>Scripted IApiClient: each call is answered by a function of the request.</summary>
public sealed class FakeApiClient(Func<ApiRequest, int, ApiResponse> respond) : IApiClient
{
    public List<ApiRequest> Requests { get; } = [];
    public Task<ApiResponse> SendAsync(ApiCallContext context, DiamondApiManager.Domain.Companies.ApiEndpointConfig config, ApiRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Requests.Add(request);
        return Task.FromResult(respond(request, Requests.Count));
    }
    public Task<(bool Success, string Message)> TestAuthenticationAsync(ApiCallContext context, DiamondApiManager.Domain.Companies.ApiEndpointConfig config, CancellationToken ct) =>
        Task.FromResult((true, "ok"));

    public static ApiResponse Json(int status, JsonNode body) => new() { StatusCode = status, Body = body.ToJsonString(), ErrorKind = status is >= 200 and < 300 ? ApiErrorKind.None : ApiErrorKind.HttpError, ErrorMessage = status >= 300 ? $"HTTP {status}" : null };
    public static ApiResponse Text(int status, string body) => new() { StatusCode = status, Body = body };
}

/// <summary>Reversible non-Windows protector for tests that are not about DPAPI itself.</summary>
public sealed class TestProtector : IDataProtector
{
    public byte[] Protect(byte[] data) => data.Select(b => (byte)(b ^ 0x5A)).Prepend((byte)1).ToArray();
    public byte[] Unprotect(byte[] data) => data[0] == 1 ? data.Skip(1).Select(b => (byte)(b ^ 0x5A)).ToArray() : throw new System.Security.Cryptography.CryptographicException("bad");
}

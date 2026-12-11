namespace DiamondApiManager.Application.Abstractions;

public enum HistoryCategory
{
    GetRequest,
    PostRequest,
    Authentication,
    Download,
    Upload,
    Validation,
    Mapping,
    ConnectionTest,
    Backup,
    System
}

public enum HistoryStatus
{
    Success,
    Partial,
    Warning,
    Failed
}

/// <summary>One sanitized history entry. Contains no secrets by construction (all text passes the sanitizer).</summary>
public sealed class ApiHistoryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.Now;
    public HistoryCategory Category { get; set; }
    public HistoryStatus Status { get; set; }
    public Guid? CompanyId { get; set; }
    public string? CompanyName { get; set; }
    public string? Method { get; set; }
    public string? Url { get; set; }
    public int? StatusCode { get; set; }
    public long DurationMs { get; set; }
    public int RecordCount { get; set; }
    public int SuccessCount { get; set; }
    public int FailedCount { get; set; }
    public string? Message { get; set; }
    public List<string> DiamondCodes { get; set; } = [];
    public string? RequestHeaders { get; set; }
    public string? RequestBody { get; set; }
    public string? ResponseBody { get; set; }
    public bool TestMode { get; set; }
    public Guid? UploadSessionId { get; set; }
}

public sealed class HistoryQuery
{
    public Guid? CompanyId { get; set; }
    public HistoryCategory? Category { get; set; }
    public HistoryStatus? Status { get; set; }
    public DateTimeOffset? From { get; set; }
    public DateTimeOffset? To { get; set; }
    public string? DiamondCode { get; set; }
    public string? Text { get; set; }
    public int Max { get; set; } = 2000;
}

public interface IApiHistoryStore
{
    Task AddAsync(ApiHistoryEntry entry, CancellationToken ct = default);
    /// <summary>Newest first.</summary>
    Task<IReadOnlyList<ApiHistoryEntry>> QueryAsync(HistoryQuery query, CancellationToken ct = default);
    Task<int> PruneAsync(int retentionDays, CancellationToken ct = default);
    event EventHandler<ApiHistoryEntry>? EntryAdded;
}

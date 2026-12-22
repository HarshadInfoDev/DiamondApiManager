using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using DiamondApiManager.Domain.Diamonds;

namespace DiamondApiManager.Application.Upload;

public enum UploadRecordStatus
{
    /// <summary>Not sent yet.</summary>
    Pending,
    /// <summary>Accepted by the company.</summary>
    Success,
    /// <summary>Rejected by the company (it answered and refused). Safe to fix and resend.</summary>
    Failed,
    /// <summary>Sent, but no clear answer (timeout, dropped connection, server error). The company MAY have stored it.</summary>
    Unknown,
    /// <summary>Not sent: failed our own validation or mapping.</summary>
    Invalid,
    /// <summary>Not sent: identical data was already accepted earlier, or sent earlier without a clear answer.</summary>
    Skipped
}

/// <summary>One record of an upload with its outcome.</summary>
public sealed class UploadRecord : INotifyPropertyChanged
{
    private UploadRecordStatus _status = UploadRecordStatus.Pending;
    private string? _message;
    private int? _httpStatus;
    private int _attempts;
    private DateTimeOffset? _uploadedAt;

    public string Key { get; set; } = string.Empty;
    public int? SourceRow { get; set; }
    public string? PayloadJson { get; set; }
    public string? PayloadHash { get; set; }

    [JsonIgnore] public Diamond? Diamond { get; set; }

    public UploadRecordStatus Status { get => _status; set { if (Set(ref _status, value)) { OnPropertyChanged(nameof(CanRetrySafely)); OnPropertyChanged(nameof(StatusText)); } } }
    public string? Message { get => _message; set => Set(ref _message, value); }
    public int? HttpStatus { get => _httpStatus; set => Set(ref _httpStatus, value); }
    public int Attempts { get => _attempts; set => Set(ref _attempts, value); }
    public DateTimeOffset? UploadedAt { get => _uploadedAt; set => Set(ref _uploadedAt, value); }

    /// <summary>
    /// True when the whole request carried an idempotency key and is unconfirmed as a whole. Resending exactly
    /// that request (same key) is safe; resending only part of it would create a new key.
    /// </summary>
    public bool SentWithIdempotencyKey { get; set; }

    /// <summary>Number of the request this record was last sent in.</summary>
    [JsonIgnore] public int BatchNumber { get; set; }

    /// <summary>
    /// Set on a repeat of an unconfirmed attempt: records with the same number are sent together again, exactly as before and
    /// with the same idempotency key. If that is no longer possible they are not sent.
    /// </summary>
    [JsonIgnore] public int? RepeatBatch { get; set; }

    /// <summary>Not sent because an earlier upload of the same data was never confirmed. The user can choose to send it again.</summary>
    public bool SkippedAsUnconfirmed { get; set; }

    /// <summary>When the same data was sent before without a clear answer.</summary>
    [JsonIgnore] public DateTimeOffset? EarlierUnconfirmedAt { get; set; }

    /// <summary>The attempt this record was last sent in.</summary>
    [JsonIgnore] internal LedgerAttempt? Attempt { get; set; }
    /// <summary>The unconfirmed attempt that is still the last thing the company was sent for this record.</summary>
    [JsonIgnore] internal LedgerAttempt? EarlierAttempt { get; set; }

    [JsonIgnore] internal bool AllowAccepted { get; set; }
    [JsonIgnore] internal bool AllowUnconfirmed { get; set; }

    /// <summary>
    /// Whether resending cannot create a duplicate: the company clearly refused it (Failed),
    /// or the outcome is unknown but the company deduplicates with idempotency keys.
    /// </summary>
    public bool CanRetrySafely => Status == UploadRecordStatus.Failed
                                  || (Status == UploadRecordStatus.Unknown && SentWithIdempotencyKey);

    public string StatusText => Status switch
    {
        UploadRecordStatus.Pending => "Ready / not sent yet",
        UploadRecordStatus.Success => "Uploaded",
        UploadRecordStatus.Failed => "Rejected",
        UploadRecordStatus.Unknown => "Not confirmed",
        UploadRecordStatus.Invalid => "Invalid – not sent",
        UploadRecordStatus.Skipped => SkippedAsUnconfirmed ? "Skipped – not confirmed earlier" : "Skipped – already uploaded",
        _ => Status.ToString()
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
    private void OnPropertyChanged(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class UploadSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CompanyId { get; set; }
    public string CompanyName { get; set; } = string.Empty;
    public string? SourceFile { get; set; }
    public bool TestMode { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? FinishedAt { get; set; }
    public bool Cancelled { get; set; }
    public List<UploadRecord> Records { get; set; } = [];
    /// <summary>A problem after the upload itself, e.g. the report could not be saved.</summary>
    [JsonIgnore] public string? Warning { get; set; }

    public int Total => Records.Count;
    public int SuccessCount => Records.Count(r => r.Status == UploadRecordStatus.Success);
    public int FailedCount => Records.Count(r => r.Status is UploadRecordStatus.Failed or UploadRecordStatus.Invalid);
    public int UnknownCount => Records.Count(r => r.Status == UploadRecordStatus.Unknown);
    public int PendingCount => Records.Count(r => r.Status == UploadRecordStatus.Pending);
    public int SkippedCount => Records.Count(r => r.Status == UploadRecordStatus.Skipped);
}

public sealed class UploadOptions
{
    /// <summary>Send records even when identical data was already accepted earlier.</summary>
    public bool AllowResendOfAccepted { get; set; }
    /// <summary>Send records even when identical data was sent earlier and the company never confirmed it (it may be stored twice).</summary>
    public bool AllowResendOfUnconfirmed { get; set; }
    /// <summary>Send with the company's test-mode settings (never creates real inventory).</summary>
    public bool TestMode { get; set; }
    public string? SourceFile { get; set; }
}

public sealed record UploadProgress(int Sent, int Total, int Succeeded, int Failed, string Message);

public interface IUploadSessionStore
{
    Task SaveAsync(UploadSession session, CancellationToken ct = default);
    Task<IReadOnlyList<UploadSession>> ListAsync(int max = 200, CancellationToken ct = default);
}

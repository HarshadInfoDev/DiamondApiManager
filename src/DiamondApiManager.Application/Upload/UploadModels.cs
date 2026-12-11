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
    /// <summary>Not sent: identical data was already accepted earlier.</summary>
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

    /// <summary>True when the request carried an idempotency key, making a resend of an Unknown record safe.</summary>
    public bool SentWithIdempotencyKey { get; set; }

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
        UploadRecordStatus.Skipped => "Skipped – already uploaded",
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
    /// <summary>Send with the company's test-mode settings (never creates real inventory).</summary>
    public bool TestMode { get; set; }
    public string? SourceFile { get; set; }
}

public sealed record UploadProgress(int Sent, int Total, int Succeeded, int Failed, string Message);

public interface IUploadLedger
{
    /// <summary>When the same record key with the same payload hash was accepted before, returns the time; else null.</summary>
    Task<DateTimeOffset?> FindAcceptedAsync(Guid companyId, string key, string payloadHash, CancellationToken ct = default);
    Task RecordAcceptedAsync(Guid companyId, IEnumerable<(string Key, string PayloadHash)> records, CancellationToken ct = default);
}

public interface IUploadSessionStore
{
    Task SaveAsync(UploadSession session, CancellationToken ct = default);
    Task<IReadOnlyList<UploadSession>> ListAsync(int max = 200, CancellationToken ct = default);
}

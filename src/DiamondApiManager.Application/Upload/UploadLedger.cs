namespace DiamondApiManager.Application.Upload;

public enum LedgerClaimResult
{
    /// <summary>Noted; the record may be sent.</summary>
    Claimed,
    /// <summary>Noted; the same data was sent before without a clear answer and is now sent again on purpose.</summary>
    ClaimedAgain,
    /// <summary>Do not send: identical data was already accepted.</summary>
    AlreadyAccepted,
    /// <summary>Do not send: identical data, or a later change of accepted data, was sent (or is being sent by another window) and is not confirmed.</summary>
    AlreadySentUnconfirmed
}

/// <summary>
/// One request to a company with an idempotency key. The key belongs to the attempt, not to the data: the same data sent anew
/// (e.g. price 100, 110 and back to 100) gets another key, or the company would take it for a repeat and ignore it.
/// </summary>
/// <param name="Key">The idempotency key.</param>
/// <param name="Count">Number of records in the request.</param>
/// <param name="Index">Position of this record in the request.</param>
/// <param name="Format">Fingerprint of the request format; a repeat must be identical.</param>
public sealed record LedgerAttempt(string Key, int Count, int Index, string Format);

public sealed record LedgerClaim(LedgerClaimResult Result, DateTimeOffset? At = null, LedgerAttempt? Attempt = null)
{
    public bool MaySend => Result is LedgerClaimResult.Claimed or LedgerClaimResult.ClaimedAgain;
}

/// <param name="Key">Record key.</param>
/// <param name="PayloadHash">Hash of the data.</param>
/// <param name="AllowAccepted">Send even if identical data was accepted.</param>
/// <param name="AllowUnconfirmed">Send even if the same data is not confirmed.</param>
/// <param name="NewAttemptKey">Idempotency key for a new attempt; null when the company does not support keys.</param>
/// <param name="Format">Fingerprint of the request format.</param>
/// <param name="RepeatKey">Set to repeat an unconfirmed attempt. All records are refused when they are not exactly that attempt any more.</param>
public sealed record LedgerClaimRequest(string Key, string PayloadHash, bool AllowAccepted, bool AllowUnconfirmed,
    string? NewAttemptKey = null, string? Format = null, string? RepeatKey = null);

/// <summary>
/// Remembers what each company received. A record is noted as "unconfirmed" BEFORE it is sent and changed to
/// "accepted" (or removed) when the answer arrives, so a crash in between can never lead to a silent second upload.
/// </summary>
public interface IUploadLedger
{
    /// <summary>
    /// When the same record key with the same payload hash was accepted before, returns the time; else null.
    /// Also null when other data for the record was sent later without a clear answer.
    /// </summary>
    Task<DateTimeOffset?> FindAcceptedAsync(Guid companyId, string key, string payloadHash, CancellationToken ct = default);

    /// <summary>
    /// When the same data was sent before without a clear answer, returns the time; else null. Data that was accepted counts
    /// too when a later change was never confirmed, because the company may have either version.
    /// </summary>
    Task<DateTimeOffset?> FindUnconfirmedAsync(Guid companyId, string key, string payloadHash, CancellationToken ct = default);

    /// <summary>
    /// The unconfirmed attempt with this data, if it had an idempotency key and nothing else was sent for the record since.
    /// Null for entries of older versions.
    /// </summary>
    Task<LedgerAttempt?> FindRepeatableAsync(Guid companyId, string key, string payloadHash, CancellationToken ct = default) => Task.FromResult<LedgerAttempt?>(null);

    /// <summary>
    /// Checks and notes the records of one request in one step (also across two running windows). One result per record, same order.
    /// </summary>
    Task<IReadOnlyList<LedgerClaim>> ClaimAsync(Guid companyId, IReadOnlyList<LedgerClaimRequest> records, CancellationToken ct = default);

    Task RecordAcceptedAsync(Guid companyId, IEnumerable<(string Key, string PayloadHash)> records, CancellationToken ct = default);

    /// <summary>
    /// The company refused a new attempt with data that was already unconfirmed: the older doubt stays, but this attempt
    /// must not be offered as a safe repeat.
    /// </summary>
    Task ForgetAttemptAsync(Guid companyId, IEnumerable<(string Key, string PayloadHash)> records, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>Removes the "unconfirmed" note of records the company clearly refused or that were not sent.</summary>
    Task ReleaseAsync(Guid companyId, IEnumerable<(string Key, string PayloadHash)> records, CancellationToken ct = default);
}

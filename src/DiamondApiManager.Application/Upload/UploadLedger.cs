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

public sealed record LedgerClaim(LedgerClaimResult Result, DateTimeOffset? At = null)
{
    public bool MaySend => Result is LedgerClaimResult.Claimed or LedgerClaimResult.ClaimedAgain;
}

public sealed record LedgerClaimRequest(string Key, string PayloadHash, bool AllowAccepted, bool AllowUnconfirmed);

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

    /// <summary>Checks and notes the records in one step (also across two running windows). One result per request, same order.</summary>
    Task<IReadOnlyList<LedgerClaim>> ClaimAsync(Guid companyId, IReadOnlyList<LedgerClaimRequest> records, CancellationToken ct = default);

    Task RecordAcceptedAsync(Guid companyId, IEnumerable<(string Key, string PayloadHash)> records, CancellationToken ct = default);

    /// <summary>Removes the "unconfirmed" note of records the company clearly refused or that were not sent.</summary>
    Task ReleaseAsync(Guid companyId, IEnumerable<(string Key, string PayloadHash)> records, CancellationToken ct = default);
}

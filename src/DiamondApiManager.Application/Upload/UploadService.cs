using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Common;
using DiamondApiManager.Application.Download;
using DiamondApiManager.Application.Mapping;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;

namespace DiamondApiManager.Application.Upload;

/// <summary>
/// POST workflow. Safety rules:
/// <list type="bullet">
/// <item>Nothing is retried automatically except where the company clearly did not process the request.</item>
/// <item>Records already accepted with identical data are skipped unless the user explicitly allows a resend.</item>
/// <item>Every record is noted in the ledger before it is sent. Until the company answers it counts as "not confirmed",
/// so neither a crash nor a second window nor importing the file again can send it twice silently.</item>
/// <item>An idempotency key belongs to one attempt. Repeating an unconfirmed attempt reuses its key (also after a restart);
/// sending the same data anew gets a new one.</item>
/// </list>
/// </summary>
public sealed class UploadService(IApiClient api, MappingEngine mapper, IApiHistoryStore history,
    IUploadLedger ledger, IUploadSessionStore sessions, ISecretMasker? masker = null)
{
    /// <summary>Builds the records (mapping + validation + duplicate checks) without sending anything. Used for the JSON preview.</summary>
    public async Task<UploadSession> PrepareAsync(Company company, IReadOnlyList<Diamond> diamonds, UploadOptions options, CancellationToken ct = default)
    {
        var cfg = company.PostApi ?? throw new InvalidOperationException($"{company.Name} has no upload (POST) API configured.");
        var session = new UploadSession
        {
            CompanyId = company.Id,
            CompanyName = company.Name,
            SourceFile = options.SourceFile,
            TestMode = options.TestMode
        };
        var required = MappingEngine.RequiredFields(cfg.Mapping);
        var seen = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in diamonds)
        {
            var rec = new UploadRecord { Key = RecordKey(d, cfg), SourceRow = d.SourceRow, Diamond = d };
            session.Records.Add(rec);

            DiamondValidator.Validate(d, required);
            if (!d.IsValid)
            {
                rec.Status = UploadRecordStatus.Invalid;
                rec.Message = d.ValidationSummary;
                continue;
            }
            if (seen.TryGetValue(rec.Key, out var firstRow))
            {
                rec.Status = UploadRecordStatus.Invalid;
                rec.Message = $"Duplicate record '{rec.Key}'" + (firstRow.HasValue ? $" (same as row {firstRow})." : ".");
                continue;
            }
            seen[rec.Key] = d.SourceRow;

            var outbound = mapper.ToCompanyJson(d, cfg.Mapping);
            rec.PayloadJson = outbound.Json.ToJsonString();
            rec.PayloadHash = Hash(rec.PayloadJson);
            if (!outbound.IsValid)
            {
                rec.Status = UploadRecordStatus.Invalid;
                rec.Message = string.Join("; ", outbound.Errors);
                continue;
            }

            if (options.TestMode) continue;
            rec.AllowAccepted = options.AllowResendOfAccepted;
            rec.AllowUnconfirmed = options.AllowResendOfUnconfirmed;
            var accepted = await ledger.FindAcceptedAsync(company.Id, rec.Key, rec.PayloadHash, ct).ConfigureAwait(false);
            if (accepted is not null && !rec.AllowAccepted)
            {
                SkipAccepted(company, rec, accepted);
                continue;
            }
            rec.EarlierUnconfirmedAt = await ledger.FindUnconfirmedAsync(company.Id, rec.Key, rec.PayloadHash, ct).ConfigureAwait(false);
            if (rec.EarlierUnconfirmedAt is null) continue;
            rec.EarlierAttempt = await ledger.FindRepeatableAsync(company.Id, rec.Key, rec.PayloadHash, ct).ConfigureAwait(false);
            if (!rec.AllowUnconfirmed) SkipUnconfirmed(company, rec);
        }
        PlanRepeats(cfg, session.Records);
        return session;
    }

    /// <summary>Unconfirmed records that may be sent again are grouped as in their earlier request, when that request is complete.</summary>
    private static void PlanRepeats(ApiEndpointConfig cfg, List<UploadRecord> records)
    {
        if (string.IsNullOrWhiteSpace(cfg.Payload.IdempotencyHeaderName)) return;
        var number = records.Max(r => r.RepeatBatch) ?? 0;
        foreach (var attempt in records.Where(r => r is { Status: UploadRecordStatus.Pending, RepeatBatch: null, EarlierAttempt: not null }).GroupBy(r => r.EarlierAttempt!.Key))
        {
            if (!IsComplete(cfg, attempt.Select(r => r.EarlierAttempt!).ToList())) continue;
            number++;
            foreach (var r in attempt) r.RepeatBatch = number;
        }
    }

    private static bool IsComplete(ApiEndpointConfig cfg, List<LedgerAttempt> attempts) =>
        attempts.All(a => a.Count == attempts.Count && a.Format == Format(cfg))
        && attempts.Select(a => a.Index).Order().SequenceEqual(Enumerable.Range(0, attempts.Count));

    /// <summary>
    /// Everything besides the records that decides whether a repeat is the same request for the company. With another address,
    /// method or key header it would not recognise the key, so that is no safe repeat.
    /// </summary>
    private static string Format(ApiEndpointConfig cfg)
    {
        var p = cfg.Payload;
        var parts = new List<string?> { p.Mode.ToString(), p.IdempotencyHeaderName?.Trim().ToLowerInvariant(), Method(cfg).Method, cfg.EndpointUrl.Trim() };
        parts.AddRange(cfg.QueryParameters.Select(q => q.Key + "=" + q.Value));
        if (p.Mode == PayloadMode.Envelope)
        {
            parts.Add(p.EnvelopeArrayPath);
            parts.AddRange(p.EnvelopeFields.Select(f => f.Key + "=" + f.Value));
        }
        return Hash(JsonSerializer.Serialize(parts))[..16];
    }

    private static HttpMethod Method(ApiEndpointConfig cfg) => DownloadService.ToMethod(string.IsNullOrWhiteSpace(cfg.HttpMethod) ? "POST" : cfg.HttpMethod);

    private static void SkipAccepted(Company company, UploadRecord r, DateTimeOffset? when)
    {
        r.Status = UploadRecordStatus.Skipped;
        r.Message = $"Identical data was already accepted by {company.Name} on {when:g}. Not sent again.";
    }

    private static void SkipUnconfirmed(Company company, UploadRecord r)
    {
        r.Status = UploadRecordStatus.Skipped;
        r.SkippedAsUnconfirmed = true;
        // Either this data or a later change was sent, so it is not clear which version the company has.
        r.Message = $"This diamond was sent on {r.EarlierUnconfirmedAt:g}, but {company.Name} never confirmed it. Check with the company; allow sending again only if they do not have this data.";
    }

    /// <summary>The exact request bodies that will be sent for the pending records (for preview).</summary>
    public IReadOnlyList<string> BuildRequestBodies(Company company, UploadSession session) =>
        Batches(company.PostApi!, session.Records.Where(r => r.Status == UploadRecordStatus.Pending).ToList())
            .Select(b => BuildBody(company.PostApi!, b).ToJsonString(new JsonSerializerOptions { WriteIndented = true }))
            .ToList();

    /// <summary>Sends all Pending records of a prepared session.</summary>
    public async Task<UploadSession> SendAsync(Company company, UploadSession session, IProgress<UploadProgress>? progress, CancellationToken ct)
    {
        var cfg = company.PostApi ?? throw new InvalidOperationException($"{company.Name} has no upload (POST) API configured.");
        if (session.TestMode && !cfg.Payload.HasTestMode)
            throw new InvalidOperationException("This company has no test mode configured, so a test upload cannot be sent safely.");

        if (session.CompanyId != company.Id)
            throw new InvalidOperationException($"These records were prepared for {session.CompanyName}, not for {company.Name}. Prepare the upload again.");

        var method = Method(cfg);
        if (method == HttpMethod.Get || method == HttpMethod.Head)
            throw new InvalidOperationException($"The upload API of {company.Name} is set to {method}, which cannot send data. Choose POST, PUT or PATCH in API Configuration.");

        var pending = session.Records.Where(r => r.Status == UploadRecordStatus.Pending).ToList();
        var batches = Batches(cfg, pending);
        var sent = 0;
        // Continue counting when the rest of a stopped upload is sent, so batch numbers stay unique within the session.
        var batchNumber = session.Records.Count == 0 ? 0 : session.Records.Max(r => r.BatchNumber);
        var url = session.TestMode && !string.IsNullOrWhiteSpace(cfg.Payload.TestEndpointUrl) ? cfg.Payload.TestEndpointUrl! : cfg.EndpointUrl;
        url = UrlBuilder.Build(url, cfg.QueryParameters.Select(q => new KeyValuePair<string, string>(q.Key, q.Value)));
        // Last, so it replaces a fixed parameter with the same name (e.g. dry_run=false).
        if (session.TestMode && !string.IsNullOrWhiteSpace(cfg.Payload.TestModeQueryParam))
            url = UrlBuilder.SetParameter(url, cfg.Payload.TestModeQueryParam!, cfg.Payload.TestModeQueryValue ?? "true");

        try
        {
            foreach (var planned in batches)
            {
                ct.ThrowIfCancellationRequested();
                var batch = planned;
                var newClaims = new List<UploadRecord>();
                var useIdempotency = !string.IsNullOrWhiteSpace(cfg.Payload.IdempotencyHeaderName);
                var repeatKey = useIdempotency && planned[0].RepeatBatch is not null ? planned[0].EarlierAttempt?.Key : null;
                var newKey = useIdempotency ? IdempotencyKey(company.Id, planned, session.TestMode, Guid.NewGuid().ToString("N")) : null;
                for (var i = 0; i < planned.Count; i++)
                    planned[i].Attempt = useIdempotency ? new LedgerAttempt(repeatKey ?? newKey!, planned.Count, i, Format(cfg)) : null;
                if (!session.TestMode)
                {
                    try { batch = await ClaimAsync(company, cfg, planned, newClaims, newKey).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Without the note a crash could lead to a duplicate, so do not send at all.
                        foreach (var r in planned)
                        {
                            r.Status = UploadRecordStatus.Failed;
                            r.Message = "Not sent – the list that prevents duplicate uploads could not be updated: " + ex.Message;
                        }
                        break;
                    }
                    if (batch.Count == 0)
                    {
                        sent += planned.Count;
                        continue;
                    }
                }
                progress?.Report(new(sent, pending.Count, session.SuccessCount, session.FailedCount,
                    $"Sending records {sent + 1:N0}–{sent + batch.Count:N0} of {pending.Count:N0}…"));

                var body = BuildBody(cfg, batch).ToJsonString();
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (useIdempotency)
                    headers[cfg.Payload.IdempotencyHeaderName!] = batch[0].Attempt!.Key;
                if (session.TestMode && !string.IsNullOrWhiteSpace(cfg.Payload.TestModeHeaderName))
                    headers[cfg.Payload.TestModeHeaderName!] = cfg.Payload.TestModeHeaderValue ?? "true";

                var ctx = new ApiCallContext(company, ApiDirection.Post, HistoryCategory.PostRequest, session.TestMode,
                    session.Id, batch.Select(b => b.Key).ToList());
                batchNumber++;
                foreach (var r in batch)
                {
                    r.Attempts++;
                    r.BatchNumber = batchNumber;
                }
                ApiResponse? response = null;
                var request = new ApiRequest { Method = method, Url = url, JsonBody = body, ExtraHeaders = headers };
                try
                {
                    response = await api.SendAsync(ctx, cfg, request, ct).ConfigureAwait(false);
                    foreach (var r in batch) r.HttpStatus = response.StatusCode;
                    ApplyResponse(company, cfg, batch, response);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested && request.NotProcessed)
                {
                    foreach (var r in batch)
                    {
                        r.Status = UploadRecordStatus.Pending;
                        r.Attempts--;
                    }
                    await ReleaseAsync(company, batch, newClaims).ConfigureAwait(false);
                    throw;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    MarkUnconfirmed(batch, "Stopped while this record was being sent. The company may have stored it; check before resending.");
                    throw;
                }
                catch (Exception ex) when (request.NotProcessed && response is null)
                {
                    foreach (var r in batch)
                    {
                        r.Status = UploadRecordStatus.Failed;
                        r.Message = $"Not sent – {ex.Message}";
                    }
                }
                catch (Exception ex)
                {
                    MarkUnconfirmed(batch, $"The result could not be read ({ex.Message}). The company may have stored this record; check before resending.");
                }
                finally
                {
                    var repeatable = useIdempotency && batch.All(r => r.Status == UploadRecordStatus.Unknown);
                    foreach (var r in batch) r.SentWithIdempotencyKey = repeatable;
                }
                sent += planned.Count;

                if (!session.TestMode)
                {
                    await ReleaseAsync(company, batch.Where(r => r.Status == UploadRecordStatus.Failed).ToList(), newClaims).ConfigureAwait(false);
                    var accepted = batch.Where(r => r.Status == UploadRecordStatus.Success).ToList();
                    try
                    {
                        if (accepted.Count > 0)
                            await ledger.RecordAcceptedAsync(company.Id, accepted.Select(r => (r.Key, r.PayloadHash!)), CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Losing the note must not lose the results of the upload itself.
                        // The ledger still says "unconfirmed", so importing the file again will warn.
                        foreach (var r in accepted) r.Message = "Accepted, but this could not be noted for duplicate protection (" + ex.Message + ").";
                    }
                }
                progress?.Report(new(sent, pending.Count, session.SuccessCount, session.FailedCount,
                    $"Sent {sent:N0} of {pending.Count:N0}"));

                // Stop early on authentication problems: every further request would fail the same way.
                if (response?.ErrorKind == ApiErrorKind.Authentication) break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            session.Cancelled = true;
        }

        session.FinishedAt = DateTimeOffset.Now;
        try
        {
            await RecordHistoryAsync(company, session).ConfigureAwait(false);
            await sessions.SaveAsync(session, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            session.Warning = "The results are complete, but the report could not be saved: " + ex.Message;
        }
        return session;
    }

    /// <summary>Notes the batch in the ledger as "being sent". Returns the records that may be sent; the others are marked as skipped.</summary>
    private async Task<List<UploadRecord>> ClaimAsync(Company company, ApiEndpointConfig cfg, List<UploadRecord> batch, List<UploadRecord> newClaims, string? newKey)
    {
        // The user was told that a repeat cannot create duplicates, so it is sent exactly like the first time or not at all.
        var format = Format(cfg);
        string? RepeatKey(UploadRecord r) => r.RepeatBatch is null ? null : newKey is null ? "keys are no longer configured" : r.EarlierAttempt?.Key ?? "";
        var claims = await ledger.ClaimAsync(company.Id,
            batch.Select(r => new LedgerClaimRequest(r.Key, r.PayloadHash!, r.AllowAccepted, r.AllowUnconfirmed, newKey, format, RepeatKey(r))).ToList(), CancellationToken.None).ConfigureAwait(false);
        for (var i = 0; i < batch.Count; i++)
        {
            if (claims[i].Attempt is { } attempt) batch[i].Attempt = attempt;
            if (claims[i].Result == LedgerClaimResult.Claimed) newClaims.Add(batch[i]);
            else if (claims[i].Result == LedgerClaimResult.AlreadyAccepted) SkipAccepted(company, batch[i], claims[i].At);
            else if (claims[i].Result == LedgerClaimResult.AlreadySentUnconfirmed)
            {
                batch[i].EarlierUnconfirmedAt = claims[i].At ?? batch[i].EarlierUnconfirmedAt;
                SkipUnconfirmed(company, batch[i]);
            }
        }
        return batch.Where((_, i) => claims[i].MaySend).ToList();
    }

    /// <summary>These records were refused or not sent. Only what this upload noted itself is removed; an older doubt stays.</summary>
    private async Task ReleaseAsync(Company company, List<UploadRecord> records, List<UploadRecord> newClaims)
    {
        var own = records.Where(newClaims.Contains).ToList();
        var again = records.Where(r => r.RepeatBatch is null && r.Attempt is not null && !newClaims.Contains(r)).ToList();
        try
        {
            if (own.Count > 0) await ledger.ReleaseAsync(company.Id, own.Select(r => (r.Key, r.PayloadHash!)), CancellationToken.None).ConfigureAwait(false);
            if (again.Count > 0) await ledger.ForgetAttemptAsync(company.Id, again.Select(r => (r.Key, r.PayloadHash!)), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* stays "unconfirmed": a later import warns, which is safe */ }
    }

    /// <summary>
    /// Creates a new session containing only records that can be resent without risk of duplicates
    /// (plus, when <paramref name="includeUnconfirmed"/> is set after the user has checked with the company, Unknown ones).
    /// </summary>
    public async Task<UploadSession> PrepareRetryAsync(Company company, UploadSession previous, bool includeUnconfirmed, CancellationToken ct = default)
    {
        var toRetry = previous.Records
            .Where(r => r.Diamond is not null && (r.CanRetrySafely || (includeUnconfirmed && r.Status == UploadRecordStatus.Unknown)))
            .ToList();
        var retry = await PrepareAsync(company, toRetry.Select(r => r.Diamond!).ToList(),
            new UploadOptions { TestMode = previous.TestMode, SourceFile = previous.SourceFile }, ct).ConfigureAwait(false);
        var pairs = toRetry.Zip(retry.Records, (Old, New) => (Old, New)).Where(p => p.Old.Status == UploadRecordStatus.Unknown).ToList(); // same order
        var keysSupported = !string.IsNullOrWhiteSpace(company.PostApi?.Payload.IdempotencyHeaderName);
        foreach (var batch in pairs.GroupBy(p => p.Old.BatchNumber))
        {
            // Only exactly the same records with exactly the same data, and only while nothing else was sent for them since.
            var repeatable = keysSupported && batch.All(p => p.Old is { SentWithIdempotencyKey: true, Attempt: not null } && p.Old.PayloadHash == p.New.PayloadHash
                    && (previous.TestMode ? p.New.Status == UploadRecordStatus.Pending : p.New.SkippedAsUnconfirmed && p.New.EarlierAttempt == p.Old.Attempt))
                && IsComplete(company.PostApi!, batch.Select(p => p.Old.Attempt!).ToList());
            foreach (var (old, rec) in batch)
            {
                if (rec.Status != UploadRecordStatus.Pending && !rec.SkippedAsUnconfirmed) continue; // invalid or accepted meanwhile
                rec.EarlierUnconfirmedAt ??= previous.StartedAt;
                if (repeatable || includeUnconfirmed)
                {
                    rec.Status = UploadRecordStatus.Pending;
                    rec.SkippedAsUnconfirmed = false;
                    rec.Message = null;
                    rec.AllowUnconfirmed = true;
                    if (!repeatable) continue;
                    rec.RepeatBatch = old.BatchNumber;
                    rec.EarlierAttempt = old.Attempt;
                }
                else SkipUnconfirmed(company, rec);
            }
        }
        PlanRepeats(company.PostApi!, retry.Records);
        return retry;
    }

    // ------------------------------------------------------------------ response handling

    private static void MarkUnconfirmed(List<UploadRecord> batch, string message)
    {
        foreach (var r in batch)
        {
            r.Status = UploadRecordStatus.Unknown;
            r.Message = message;
        }
    }

    private void ApplyResponse(Company company, ApiEndpointConfig cfg, List<UploadRecord> batch, ApiResponse response)
    {
        var masking = masker?.Snapshot();
        string? Mask(string? text) => masking is null ? text : masking.Mask(text);
        string? ExtractError(JsonNode? node, string? path) => UploadService.ExtractError(node, path, Mask);
        var now = DateTimeOffset.Now;
        var p = cfg.Payload;

        if (!response.ResponseReceived)
        {
            // Timeout or dropped connection: the company may or may not have stored the data.
            foreach (var r in batch)
            {
                r.Status = response.ErrorKind == ApiErrorKind.Configuration ? UploadRecordStatus.Failed : UploadRecordStatus.Unknown;
                r.Message = response.ErrorKind switch
                {
                    ApiErrorKind.Timeout => "No answer before the timeout. The company may have stored this record; check with them before resending.",
                    ApiErrorKind.Network => $"Connection problem: {response.ErrorMessage}. The company may have stored this record; check before resending.",
                    ApiErrorKind.Authentication => $"Not sent – authentication failed: {response.ErrorMessage}",
                    _ => response.ErrorMessage ?? "Not sent."
                };
                if (response.ErrorKind == ApiErrorKind.Authentication) r.Status = UploadRecordStatus.Failed;
            }
            return;
        }

        // A name that is there twice makes the answer unreadable: which of the two counts?
        JsonNode? root = null;
        try { if (!string.IsNullOrWhiteSpace(response.Body)) root = JsonNode.Parse(response.Body, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }); }
        catch (JsonException) { root = null; }

        string? Failure(JsonNode? node, string? errorPath, int sent, bool confirmed = false, params JsonNode?[] skip)
        {
            JsonNode? found;
            try { found = CompanyAnswer.FindFailure(node, errorPath, sent, confirmed, skip); }
            catch (FormatException) { found = CompanyAnswer.FindFailure(node, null, sent, confirmed, skip); } // invalid error path
            return found is null ? null : ShortMasked(ValueConverter.ToText(found), Mask) ?? "unreadable";
        }

        var code = response.StatusCode!.Value;
        var statusOk = p.SuccessStatusCodes.Count > 0 ? p.SuccessStatusCodes.Contains(code) : response.IsSuccessStatus;
        var errorMessage = ExtractError(root, p.ErrorMessagePath) ?? Mask(response.ErrorMessage);
        // 4xx: the company refused the request, nothing stored. 5xx or an unfollowed redirect: it may have stored part of it.
        // 408: a gateway gave up waiting, the company may still have finished the work.
        // 2xx that is not one of the configured success codes (e.g. 202): certainly not a refusal.
        var codeRefuses = !statusOk && code is >= 400 and < 500 and not 408;
        if (!statusOk && response.IsSuccessStatus)
            errorMessage ??= $"{company.Name} answered HTTP {code}, which is not one of the success codes in API Configuration. Check with the company before resending.";

        var hasFlag = !string.IsNullOrWhiteSpace(p.SuccessFlagPath);
        var flagNode = hasFlag ? JsonPath.Get(root, p.SuccessFlagPath) as JsonValue : null;
        var flag = ValueConverter.ToText(flagNode);
        var expected = string.IsNullOrWhiteSpace(p.SuccessValue) ? "true" : p.SuccessValue;
        var flagOk = flag is not null && CompanyAnswer.IsSame(flag, expected);
        var flagRefuses = flag is not null && !flagOk && CompanyAnswer.IsRefusedStatus(flag, expected);

        // Per-record results (bulk APIs with partial success) take priority when present. A refusal with an empty list is just a refusal.
        var hasResults = !string.IsNullOrWhiteSpace(p.RecordResultsPath);
        if (hasResults && JsonPath.Get(root, p.RecordResultsPath) is JsonArray results && (results.Count > 0 || !codeRefuses))
        {
            ApplyRecordResults(results);
            return;
        }

        if (statusOk)
        {
            // For several diamonds it does not say which ones were refused, so some of them may be stored.
            if (flagRefuses && batch.Count == 1 && !CompanyAnswer.MayBeStored(root, response.Body) && !CompanyAnswer.IsUndecided(root, response.Body))
            {
                foreach (var r in batch) (r.Status, r.Message) = (UploadRecordStatus.Failed, errorMessage ?? "The company reported the upload as unsuccessful.");
                return;
            }
            if (flagRefuses)
            {
                MarkUnconfirmed(batch, $"{company.Name} refused the upload{(errorMessage is null ? "" : $": {errorMessage}")}, but did not clearly say {(batch.Count == 1 ? "that this diamond was not stored" : $"which of the {batch.Count} diamonds were not stored")}. Check with the company before resending.");
                return;
            }
            if (flag is not null && !flagOk)
            {
                MarkUnconfirmed(batch, $"{company.Name} answered '{ShortMasked(flag, Mask)}', which is neither a clear yes nor a clear no{(errorMessage is null ? "" : $": {errorMessage}")}. Check with the company before resending.");
                return;
            }
            // E.g. a gateway's HTML page with status 200, or an answer without the per-diamond results: neither accepted nor refused.
            if (hasResults || hasFlag && !flagOk)
            {
                MarkUnconfirmed(batch, $"{company.Name} answered HTTP {code} without the expected confirmation. Check with the company before resending.");
                return;
            }
            // Without a flag the status code is the confirmation, unless the answer itself says otherwise.
            if ((root is null ? ShortMasked(CompanyAnswer.FindTextFailure(response.Body, batch.Count), Mask) : Failure(root, p.ErrorMessagePath, batch.Count, flagOk, flagNode)) is { } problem)
            {
                MarkUnconfirmed(batch, $"{company.Name} answered HTTP {code}, but not with a confirmation: {problem}. Check with the company before resending.");
                return;
            }
            foreach (var r in batch) (r.Status, r.Message, r.UploadedAt) = (UploadRecordStatus.Success, "Accepted.", now);
            return;
        }

        // A refusal is not clear when anything in the answer hints at stored diamonds, or when it is not known how far the company got
        // (401, 403 and 429 come before any work is done). A refusal of several diamonds
        // that names single ones ("T-1 ok, T-2 price missing") leaves open what happened to the others.
        var namesSingleOnes = batch.Count > 1 && batch.Any(r => response.Body?.Contains(r.Key, StringComparison.OrdinalIgnoreCase) == true);
        var refused = codeRefuses && !namesSingleOnes && !CompanyAnswer.MayBeStored(root, response.Body)
            && (code is 401 or 403 or 429 || !CompanyAnswer.IsUndecided(root, response.Body));
        foreach (var r in batch)
        {
            r.Status = refused ? UploadRecordStatus.Failed : UploadRecordStatus.Unknown;
            r.Message = (errorMessage ?? $"HTTP {code}") + (code >= 500 ? " (server error – check with the company before resending)"
                : codeRefuses && !refused ? $" (HTTP {code}, but it may be stored – check with the company before resending)" : string.Empty);
        }

        void ApplyRecordResults(JsonArray results)
        {
            var byId = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
            var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < results.Count; i++)
            {
                if (results[i] is not JsonNode item) continue;
                var id = ValueConverter.ToText(JsonPath.Get(item, p.RecordIdPath));
                if (string.IsNullOrWhiteSpace(p.RecordIdPath))
                {
                    // By position, but only when there is exactly one result per record (some companies list failures only).
                    if (results.Count == batch.Count) byId[batch[i].Key] = item;
                }
                else if (!string.IsNullOrWhiteSpace(id) && !byId.TryAdd(id.Trim(), item)) ambiguous.Add(id.Trim());
            }

            var accepted = p.RecordSuccessValue?.Trim() ?? string.Empty;
            var byStatus = accepted.Length > 0;
            string? StatusOf(JsonNode item) => JsonPath.Get(item, p.RecordStatusPath) is JsonValue status && ValueConverter.ToText(status) is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;
            bool IsAccepted(string? status) => byStatus && status is not null && CompanyAnswer.IsSame(status, accepted);
            bool IsRefused(string? status) => status is not null && !IsAccepted(status) && CompanyAnswer.IsRefusedStatus(status, accepted);

            // What the answer as a whole says against an accepted diamond. A failure is explained when another diamond was refused.
            var explained = results.Any(item => item is not null && IsRefused(StatusOf(item)));
            var against = !response.IsSuccessStatus && !statusOk && !codeRefuses ? $"HTTP {code}"
                : flagRefuses || !hasFlag && CompanyAnswer.SaysNo(root) ? errorMessage ?? "the answer as a whole reports a failure"
                : explained ? null
                : codeRefuses ? errorMessage ?? $"HTTP {code}"
                : flag is not null && !flagOk ? ShortMasked(flag, Mask)
                : Failure(root, p.ErrorMessagePath, batch.Count, true, results, flagNode);

            const string check = " Check with the company before resending.";
            foreach (var r in batch)
            {
                r.Status = UploadRecordStatus.Unknown;
                if (!byId.TryGetValue(r.Key, out var item) || ambiguous.Contains(r.Key))
                {
                    r.Message = $"{company.Name} did not report a clear result for this record." + check;
                    continue;
                }
                var status = StatusOf(item);
                var recordError = RecordError(item, p.RecordErrorPath) ? ExtractError(item, p.RecordErrorPath) : null;
                var suffix = recordError is null ? "." : $": {recordError}.";
                if (IsRefused(status) || status is null && codeRefuses && recordError is not null)
                {
                    if (CompanyAnswer.MayBeStored(item, null) || CompanyAnswer.IsUndecided(item, null))
                    {
                        r.Message = $"{company.Name} refused this record, but it may be stored{suffix}{check}"; // "Saved, image failed"
                        continue;
                    }
                    r.Status = UploadRecordStatus.Failed;
                    r.Message = recordError ?? ExtractError(item, p.RecordErrorPath) ?? $"Rejected (status '{Mask(status)}').";
                }
                else if (byStatus && status is null) r.Message = $"{company.Name} reported this record without a status{suffix}{check}";
                // Any other status is a refusal only when it clearly says so; "queued" or "stored" may already be a stored diamond.
                else if (byStatus && !IsAccepted(status))
                    r.Message = $"{company.Name} reported the status '{Mask(status)}' for this record, which is neither accepted nor refused{suffix}{check}";
                // Without a status to compare, only an answer without an error means accepted.
                else if (!byStatus && (!statusOk || recordError is not null))
                    r.Message = $"{company.Name} reported this record without a clear confirmation{suffix}{check}";
                else if ((Failure(item, p.RecordErrorPath, 1, byStatus, byStatus ? JsonPath.Get(item, p.RecordStatusPath) : null) ?? against) is { } contradiction)
                    r.Message = $"{company.Name} did not clearly confirm this record: {contradiction}.{check}";
                else (r.Status, r.Message, r.UploadedAt) = (UploadRecordStatus.Success, "Accepted.", now);
            }
        }
    }

    private static bool RecordError(JsonNode item, string? path)
    {
        try { return !string.IsNullOrWhiteSpace(path) && CompanyAnswer.IsRecordError(JsonPath.Get(item, path)); }
        catch (FormatException) { return false; }
    }

    private static string? ExtractError(JsonNode? node, string? path, Func<string?, string?> mask)
    {
        if (node is null || string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            return ShortMasked(ValueConverter.ToText(JsonPath.Get(node, path)), mask);
        }
        catch (FormatException) { return null; }
    }

    /// <summary>
    /// The start of a text, masked before it is cut so that no part of a key is left. Of a very long text only a piece is masked;
    /// the end of that piece is not shown, because a key may be cut off there.
    /// </summary>
    private static string? ShortMasked(string? text, Func<string?, string?> mask)
    {
        const int shown = 500, piece = 32_000, end = 16_000;
        if (string.IsNullOrWhiteSpace(text)) return null;
        var isPiece = text.Length > piece;
        var masked = mask(isPiece ? text[..piece] : text) ?? string.Empty;
        masked = masked[..Math.Clamp(isPiece ? masked.Length - end : masked.Length, 0, shown)];
        return string.IsNullOrWhiteSpace(masked) ? "…" : masked;
    }

    // ------------------------------------------------------------------ payloads

    private static List<List<UploadRecord>> Batches(ApiEndpointConfig cfg, List<UploadRecord> records)
    {
        var size = cfg.Payload.Mode == PayloadMode.SingleObject ? 1 : Math.Max(1, cfg.Payload.BatchSize);
        // Unconfirmed requests are repeated exactly as they were sent, so their idempotency key does not change.
        var repeats = records.Where(r => r.RepeatBatch.HasValue).GroupBy(r => r.RepeatBatch).Select(g => g.OrderBy(r => r.EarlierAttempt?.Index).ToList());
        return repeats.Concat(records.Where(r => !r.RepeatBatch.HasValue).Chunk(size).Select(c => c.ToList())).ToList();
    }

    private static JsonNode BuildBody(ApiEndpointConfig cfg, List<UploadRecord> batch)
    {
        var items = batch.Select(r => JsonNode.Parse(r.PayloadJson!)!).ToList();
        switch (cfg.Payload.Mode)
        {
            case PayloadMode.SingleObject:
                return items[0];
            case PayloadMode.Array:
                return new JsonArray(items.ToArray());
            default:
                var env = new JsonObject();
                foreach (var f in cfg.Payload.EnvelopeFields.Where(f => !string.IsNullOrWhiteSpace(f.Key)))
                    JsonPath.Set(env, f.Key, JsonValue.Create(f.Value));
                JsonPath.Set(env, string.IsNullOrWhiteSpace(cfg.Payload.EnvelopeArrayPath) ? "items" : cfg.Payload.EnvelopeArrayPath,
                    new JsonArray(items.ToArray()));
                return env;
        }
    }

    private static string RecordKey(Diamond d, ApiEndpointConfig cfg)
    {
        var v = d.GetValue(cfg.Payload.RecordKeyField);
        var s = v is decimal dec ? ValueConverter.FormatDecimal(dec) : v as string;
        return string.IsNullOrWhiteSpace(s) ? d.Key : s.Trim();
    }

    internal static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string IdempotencyKey(Guid companyId, IEnumerable<UploadRecord> batch, bool testMode, string attempt = "")
    {
        var material = companyId.ToString("N") + (testMode ? ":test" : ":live") + ":" + attempt + ":" +
                       string.Join("|", batch.Select(r => r.Key + "=" + r.PayloadHash));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return "dam-" + Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private async Task RecordHistoryAsync(Company company, UploadSession s)
    {
        var status = s.SuccessCount == s.Total ? HistoryStatus.Success
            : s.SuccessCount == 0 && s.SkippedCount < s.Total ? HistoryStatus.Failed
            : HistoryStatus.Partial;
        await history.AddAsync(new ApiHistoryEntry
        {
            Category = HistoryCategory.Upload,
            Status = status,
            CompanyId = company.Id,
            CompanyName = company.Name,
            Method = "POST",
            TestMode = s.TestMode,
            UploadSessionId = s.Id,
            DurationMs = (long)((s.FinishedAt ?? DateTimeOffset.Now) - s.StartedAt).TotalMilliseconds,
            RecordCount = s.Total,
            SuccessCount = s.SuccessCount,
            FailedCount = s.FailedCount + s.UnknownCount,
            DiamondCodes = s.Records.Select(r => r.Key).Take(1000).ToList(),
            Message = (s.TestMode ? "[TEST] " : "") +
                      $"Upload to {company.Name}: {s.SuccessCount} uploaded, {s.FailedCount} failed/invalid, {s.UnknownCount} not confirmed, {s.SkippedCount} skipped" +
                      (s.Cancelled ? " (cancelled)." : ".")
        }).ConfigureAwait(false);

        foreach (var r in s.Records.Where(r => r.Status is UploadRecordStatus.Failed or UploadRecordStatus.Unknown or UploadRecordStatus.Invalid).Take(1000))
        {
            await history.AddAsync(new ApiHistoryEntry
            {
                Category = r.Status == UploadRecordStatus.Invalid ? HistoryCategory.Validation : HistoryCategory.Upload,
                Status = r.Status == UploadRecordStatus.Unknown ? HistoryStatus.Warning : HistoryStatus.Failed,
                CompanyId = company.Id,
                CompanyName = company.Name,
                TestMode = s.TestMode,
                UploadSessionId = s.Id,
                StatusCode = r.HttpStatus,
                RecordCount = 1,
                FailedCount = 1,
                DiamondCodes = [r.Key],
                Message = $"{r.Key}: {r.StatusText} – {r.Message}"
            }).ConfigureAwait(false);
        }
    }
}

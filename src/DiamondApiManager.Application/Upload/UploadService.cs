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
/// <item>Idempotency keys are deterministic per batch content, so a manual retry reuses the same key.</item>
/// </list>
/// </summary>
public sealed class UploadService(IApiClient api, MappingEngine mapper, IApiHistoryStore history,
    IUploadLedger ledger, IUploadSessionStore sessions)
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

            if (!options.TestMode && !options.AllowResendOfAccepted)
            {
                var when = await ledger.FindAcceptedAsync(company.Id, rec.Key, rec.PayloadHash, ct).ConfigureAwait(false);
                if (when is not null)
                {
                    rec.Status = UploadRecordStatus.Skipped;
                    rec.Message = $"Identical data was already accepted by {company.Name} on {when:g}. Not sent again.";
                }
            }
        }
        return session;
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

        var pending = session.Records.Where(r => r.Status == UploadRecordStatus.Pending).ToList();
        var batches = Batches(cfg, pending);
        var sent = 0;
        var url = session.TestMode && !string.IsNullOrWhiteSpace(cfg.Payload.TestEndpointUrl) ? cfg.Payload.TestEndpointUrl! : cfg.EndpointUrl;
        if (session.TestMode && !string.IsNullOrWhiteSpace(cfg.Payload.TestModeQueryParam))
            url = UrlBuilder.SetParameter(url, cfg.Payload.TestModeQueryParam!, cfg.Payload.TestModeQueryValue ?? "true");
        url = UrlBuilder.Build(url, cfg.QueryParameters.Select(q => new KeyValuePair<string, string>(q.Key, q.Value)));

        try
        {
            foreach (var batch in batches)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new(sent, pending.Count, session.SuccessCount, session.FailedCount,
                    $"Sending records {sent + 1:N0}–{sent + batch.Count:N0} of {pending.Count:N0}…"));

                var body = BuildBody(cfg, batch).ToJsonString();
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var useIdempotency = !string.IsNullOrWhiteSpace(cfg.Payload.IdempotencyHeaderName);
                if (useIdempotency)
                    headers[cfg.Payload.IdempotencyHeaderName!] = IdempotencyKey(company.Id, batch, session.TestMode);
                if (session.TestMode && !string.IsNullOrWhiteSpace(cfg.Payload.TestModeHeaderName))
                    headers[cfg.Payload.TestModeHeaderName!] = cfg.Payload.TestModeHeaderValue ?? "true";

                var ctx = new ApiCallContext(company, ApiDirection.Post, HistoryCategory.PostRequest, session.TestMode,
                    session.Id, batch.Select(b => b.Key).ToList());
                var response = await api.SendAsync(ctx, cfg, new ApiRequest
                {
                    Method = DownloadService.ToMethod(string.IsNullOrWhiteSpace(cfg.HttpMethod) ? "POST" : cfg.HttpMethod),
                    Url = url,
                    JsonBody = body,
                    ExtraHeaders = headers
                }, ct).ConfigureAwait(false);

                foreach (var r in batch)
                {
                    r.Attempts++;
                    r.SentWithIdempotencyKey = useIdempotency;
                    r.HttpStatus = response.StatusCode;
                }
                ApplyResponse(company, cfg, batch, response);
                sent += batch.Count;

                if (!session.TestMode)
                {
                    var accepted = batch.Where(r => r.Status == UploadRecordStatus.Success).Select(r => (r.Key, r.PayloadHash!)).ToList();
                    if (accepted.Count > 0) await ledger.RecordAcceptedAsync(company.Id, accepted, CancellationToken.None).ConfigureAwait(false);
                }
                progress?.Report(new(sent, pending.Count, session.SuccessCount, session.FailedCount,
                    $"Sent {sent:N0} of {pending.Count:N0}"));

                // Stop early on authentication problems: every further request would fail the same way.
                if (response.ErrorKind == ApiErrorKind.Authentication) break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            session.Cancelled = true;
        }

        session.FinishedAt = DateTimeOffset.Now;
        await RecordHistoryAsync(company, session).ConfigureAwait(false);
        await sessions.SaveAsync(session, CancellationToken.None).ConfigureAwait(false);
        return session;
    }

    /// <summary>
    /// Creates a new session containing only records that can be resent without risk of duplicates
    /// (plus, when <paramref name="includeUnconfirmed"/> is set after the user has checked with the company, Unknown ones).
    /// </summary>
    public async Task<UploadSession> PrepareRetryAsync(Company company, UploadSession previous, bool includeUnconfirmed, CancellationToken ct = default)
    {
        var toRetry = previous.Records
            .Where(r => r.Diamond is not null && (r.CanRetrySafely || (includeUnconfirmed && r.Status == UploadRecordStatus.Unknown)))
            .Select(r => r.Diamond!)
            .ToList();
        return await PrepareAsync(company, toRetry, new UploadOptions { TestMode = previous.TestMode, SourceFile = previous.SourceFile }, ct).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ response handling

    private static void ApplyResponse(Company company, ApiEndpointConfig cfg, List<UploadRecord> batch, ApiResponse response)
    {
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

        JsonNode? root = null;
        try { if (!string.IsNullOrWhiteSpace(response.Body)) root = JsonNode.Parse(response.Body); }
        catch (JsonException) { root = null; }

        var statusOk = p.SuccessStatusCodes.Count > 0
            ? p.SuccessStatusCodes.Contains(response.StatusCode!.Value)
            : response.IsSuccessStatus;
        var errorMessage = ExtractError(root, p.ErrorMessagePath) ?? response.ErrorMessage;

        // Per-record results (bulk APIs with partial success) take priority when present.
        if (!string.IsNullOrWhiteSpace(p.RecordResultsPath) && JsonPath.Get(root, p.RecordResultsPath) is JsonArray results)
        {
            var byId = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < results.Count; i++)
            {
                if (results[i] is not JsonNode item) continue;
                var id = ValueConverter.ToText(JsonPath.Get(item, p.RecordIdPath));
                if (!string.IsNullOrWhiteSpace(id)) byId[id.Trim()] = item;
                else if (string.IsNullOrWhiteSpace(p.RecordIdPath) && i < batch.Count) byId[batch[i].Key] = item; // positional
            }
            foreach (var r in batch)
            {
                if (!byId.TryGetValue(r.Key, out var item))
                {
                    r.Status = statusOk ? UploadRecordStatus.Unknown : UploadRecordStatus.Failed;
                    r.Message = statusOk
                        ? $"{company.Name} did not report a result for this record. Check with the company before resending."
                        : errorMessage ?? $"Rejected (HTTP {response.StatusCode}).";
                    continue;
                }
                var statusText = ValueConverter.ToText(JsonPath.Get(item, p.RecordStatusPath));
                var ok = string.IsNullOrWhiteSpace(p.RecordSuccessValue)
                    ? statusOk
                    : string.Equals(statusText?.Trim(), p.RecordSuccessValue.Trim(), StringComparison.OrdinalIgnoreCase);
                r.Status = ok ? UploadRecordStatus.Success : UploadRecordStatus.Failed;
                r.Message = ok ? "Accepted." : ExtractError(item, p.RecordErrorPath) ?? $"Rejected (status '{statusText}').";
                if (ok) r.UploadedAt = now;
            }
            return;
        }

        if (statusOk)
        {
            var flagOk = string.IsNullOrWhiteSpace(p.SuccessFlagPath)
                || string.Equals(ValueConverter.ToText(JsonPath.Get(root, p.SuccessFlagPath))?.Trim(), (p.SuccessValue ?? "true").Trim(), StringComparison.OrdinalIgnoreCase);
            foreach (var r in batch)
            {
                r.Status = flagOk ? UploadRecordStatus.Success : UploadRecordStatus.Failed;
                r.Message = flagOk ? "Accepted." : errorMessage ?? "The company reported the upload as unsuccessful.";
                if (flagOk) r.UploadedAt = now;
            }
            return;
        }

        // Error status. 4xx: the company refused the request → nothing stored, safe to fix and resend.
        // 5xx: server failure → it may have stored part of it → Unknown.
        var code = response.StatusCode!.Value;
        var serverFault = code >= 500;
        foreach (var r in batch)
        {
            r.Status = serverFault ? UploadRecordStatus.Unknown : UploadRecordStatus.Failed;
            r.Message = (errorMessage ?? $"HTTP {code}") + (serverFault ? " (server error – check with the company before resending)" : string.Empty);
        }
    }

    private static string? ExtractError(JsonNode? node, string? path)
    {
        if (node is null || string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var text = ValueConverter.ToText(JsonPath.Get(node, path));
            return string.IsNullOrWhiteSpace(text) ? null : text.Length > 500 ? text[..500] : text;
        }
        catch (FormatException) { return null; }
    }

    // ------------------------------------------------------------------ payloads

    private static List<List<UploadRecord>> Batches(ApiEndpointConfig cfg, List<UploadRecord> records)
    {
        var size = cfg.Payload.Mode == PayloadMode.SingleObject ? 1 : Math.Max(1, cfg.Payload.BatchSize);
        return records.Chunk(size).Select(c => c.ToList()).ToList();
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

    internal static string IdempotencyKey(Guid companyId, IEnumerable<UploadRecord> batch, bool testMode)
    {
        var material = companyId.ToString("N") + (testMode ? ":test" : ":live") + ":" +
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

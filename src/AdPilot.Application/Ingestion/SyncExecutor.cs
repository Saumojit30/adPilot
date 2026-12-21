using AdPilot.Application.Connectors;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using Microsoft.Extensions.Logging;

namespace AdPilot.Application.Ingestion;

// T6 sync executor (FR-3.1/FR-3.5, design §1/§7). Runs one claimed
// SyncRun under the caller's per-org tenant scope: decrypt at the
// single T5 point, paged campaign/metric fetch with bounded retry
// against T5's typed errors, raw pages persisted before
// normalization, metrics landed in one transaction with health +
// audit. Failure shapes: auth/decrypt -> account Error, no retry;
// transient/rate-limit -> shared retry budget (decision 4);
// data-quality/FX -> visible run failure, no partial writes.

public enum SyncExecutionOutcome
{
    Succeeded,
    Failed,
    /// <summary>Not queued anymore (claimed elsewhere / gone).</summary>
    Skipped,
}

public sealed record SyncExecutionResult(
    SyncExecutionOutcome Outcome, Guid SyncRunId, int RowsUpserted,
    string? Error);

public sealed class SyncExecutor(
    ITenantContext tenant,
    ISyncStore store,
    IChannelConnectorFactory connectors,
    ICredentialProtector protector,
    IFxRateProvider fxRates,
    ISyncCompletionHook completionHook,
    SyncOptions options,
    TimeProvider clock,
    ILogger<SyncExecutor>? logger = null)
{
    public async Task<SyncExecutionResult> ExecuteRunAsync(
        Guid syncRunId, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var run = await store.FindRunAsync(syncRunId, ct);
        if (run is null || run.Status != SyncRunStatus.Queued)
        {
            return new SyncExecutionResult(
                SyncExecutionOutcome.Skipped, syncRunId, 0, null);
        }

        var account = await store.FindAccountAsync(run.AdAccountId, ct);
        if (account is null)
        {
            return new SyncExecutionResult(
                SyncExecutionOutcome.Skipped, syncRunId, 0, null);
        }

        if (!await store.ClaimRunAsync(
                syncRunId, clock.GetUtcNow().UtcDateTime, ct))
        {
            return new SyncExecutionResult(
                SyncExecutionOutcome.Skipped, syncRunId, 0, null);
        }

        run.Status = SyncRunStatus.Running;
        var budget = new RetryBudget(options);
        try
        {
            if (account.Status == AdAccountStatus.Disconnected)
            {
                throw new SyncFailureException(
                    "Ad account is disconnected.", markAccountError: false);
            }

            var reportingCurrency = await store.GetReportingCurrencyAsync(
                organizationId, ct)
                ?? throw new SyncFailureException(
                    "Organization reporting currency is missing.",
                    markAccountError: false);

            // Decision 1 pre-check: missing FX pair fails before any
            // fetch/write when the account currency is known.
            if (!fxRates.TryGetRate(
                    account.Currency, reportingCurrency, run.ToDate, out _))
            {
                throw new FxRateMissingException(
                    account.Currency, reportingCurrency);
            }

            ChannelCredential credential;
            try
            {
                credential = new ChannelCredential(protector.Unprotect(
                    account.EncryptedCredential, organizationId,
                    account.Channel, account.ExternalAccountId));
            }
            catch (CredentialDecryptionException)
            {
                // Generic text, no crypto detail (design §7).
                throw new SyncFailureException(
                    "Stored credential could not be decrypted.",
                    markAccountError: true);
            }

            var connector = connectors.For(account.Channel);
            var campaigns = await FetchAllCampaignsAsync(
                connector, credential, account, budget, ct);
            var campaignIds = await store.UpsertCampaignsAsync(
                account, campaigns, ct);

            var rawRows = await FetchAllMetricsAsync(
                connector, credential, account, run, budget, ct);
            var (stamped, duplicates) = NormalizeAndStamp(
                rawRows, reportingCurrency);
            var rowsUpserted = await store.CompleteRunSuccessAsync(
                run, account, stamped, campaignIds,
                AuditEntry.Create(
                    organizationId, null,
                    AuditActions.AdAccountSyncSucceeded,
                    account.Id.ToString(), RequestAuditContext.None,
                    ("syncRunId", run.Id.ToString()),
                    ("rowsUpserted", stamped.Count),
                    ("duplicateRawRows", duplicates),
                    ("from", run.FromDate.ToString("yyyy-MM-dd")),
                    ("to", run.ToDate.ToString("yyyy-MM-dd"))),
                clock.GetUtcNow().UtcDateTime, ct);

            try
            {
                await completionHook.OnSyncSucceededAsync(
                    organizationId, account.Id, run.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The sync is committed; a T7 hook failure must not
                // rewrite history. T7 owns its own retry/visibility.
            }

            return new SyncExecutionResult(
                SyncExecutionOutcome.Succeeded, run.Id, rowsUpserted, null);
        }
        catch (OperationCanceledException)
        {
            // Shutdown: leave the run Running for stale reclaim; metrics
            // were never half-written (design §5).
            throw;
        }
        catch (Exception ex)
        {
            var (error, markError) = Classify(ex);
            logger?.LogError(
                ex,
                "Sync run {SyncRunId} for account {AdAccountId} " +
                "failed: {Error}",
                run.Id, account.Id, error);
            await TryFailRunAsync(
                run, account, error, markError,
                AuditEntry.Create(
                    organizationId, null,
                    AuditActions.AdAccountSyncFailed,
                    account.Id.ToString(), RequestAuditContext.None,
                    ("syncRunId", run.Id.ToString()),
                    ("error", error)),
                clock.GetUtcNow().UtcDateTime, ct);
            return new SyncExecutionResult(
                SyncExecutionOutcome.Failed, run.Id, 0, error);
        }
    }

    /// <summary>
    /// Replay (decision 5): re-normalize a run's stored raw payloads
    /// through the same upsert, without re-calling the platform.
    /// Internal use case; no public endpoint in T6. The replay run is
    /// a new SyncRun over the original window.
    /// </summary>
    public async Task<SyncExecutionResult> ReplayRunAsync(
        Guid sourceSyncRunId, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var source = await store.FindRunAsync(sourceSyncRunId, ct)
            ?? throw new InvalidOperationException(
                $"Sync run {sourceSyncRunId} not found in this tenant.");
        var account = await store.FindAccountAsync(source.AdAccountId, ct)
            ?? throw new InvalidOperationException(
                "Ad account for the source run not found in this tenant.");
        var rawRows = await store.LoadRawRowsAsync(sourceSyncRunId, ct);
        var reportingCurrency = await store.GetReportingCurrencyAsync(
            organizationId, ct)
            ?? throw new InvalidOperationException(
                "Organization reporting currency is missing.");

        var now = clock.GetUtcNow().UtcDateTime;
        var replay = new SyncRun
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            AdAccountId = account.Id,
            FromDate = source.FromDate,
            ToDate = source.ToDate,
            Status = SyncRunStatus.Running,
            StartedUtc = now,
        };
        // Replay bypasses the queue: insert directly as Running via
        // the queued path would fight the one-active-run index when
        // the source run is still active. Guard explicitly instead.
        if (await store.FindActiveRunAsync(account.Id, ct) is not null)
        {
            throw new InvalidOperationException(
                "Cannot replay while a sync run is active for the account.");
        }

        replay.Status = SyncRunStatus.Queued;
        var audit = AuditEntry.Create(
            organizationId, null, AuditActions.AdAccountSyncRequested,
            account.Id.ToString(), RequestAuditContext.None,
            ("syncRunId", replay.Id.ToString()),
            ("trigger", "replay"),
            ("sourceSyncRunId", sourceSyncRunId.ToString()));
        if (!await store.CreateQueuedRunAsync(replay, audit, ct)
            || !await store.ClaimRunAsync(replay.Id, now, ct))
        {
            throw new InvalidOperationException(
                "Replay run could not be claimed.");
        }

        replay.Status = SyncRunStatus.Running;
        try
        {
            // Campaigns must exist for the upsert; replay assumes the
            // original sync upserted them (raw rows reference external
            // ids). Missing campaigns surface as a visible failure.
            var campaignIds = await store.GetCampaignIdsAsync(account.Id, ct);
            var missing = rawRows.Select(r => r.ExternalCampaignId)
                .Distinct().Where(id => !campaignIds.ContainsKey(id)).ToList();
            if (missing.Count > 0)
            {
                throw new DataQualityException(
                    "Replay raw rows reference campaigns that do not " +
                    $"exist: {string.Join(", ", missing)}.");
            }
            var (stamped, duplicates) = NormalizeAndStamp(
                rawRows, reportingCurrency);
            var rows = await store.CompleteRunSuccessAsync(
                replay, account, stamped, campaignIds,
                AuditEntry.Create(
                    organizationId, null,
                    AuditActions.AdAccountSyncSucceeded,
                    account.Id.ToString(), RequestAuditContext.None,
                    ("syncRunId", replay.Id.ToString()),
                    ("rowsUpserted", stamped.Count),
                    ("duplicateRawRows", duplicates),
                    ("trigger", "replay")),
                clock.GetUtcNow().UtcDateTime, ct);
            return new SyncExecutionResult(
                SyncExecutionOutcome.Succeeded, replay.Id, rows, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var (error, markError) = Classify(ex);
            logger?.LogError(
                ex,
                "Replay sync run {SyncRunId} for account " +
                "{AdAccountId} failed: {Error}",
                replay.Id, account.Id, error);
            await TryFailRunAsync(
                replay, account, error, markError,
                AuditEntry.Create(
                    organizationId, null,
                    AuditActions.AdAccountSyncFailed,
                    account.Id.ToString(), RequestAuditContext.None,
                    ("syncRunId", replay.Id.ToString()),
                    ("error", error),
                    ("trigger", "replay")),
                clock.GetUtcNow().UtcDateTime, ct);
            return new SyncExecutionResult(
                SyncExecutionOutcome.Failed, replay.Id, 0, error);
        }
    }


    /// <summary>
    /// Record the failure; if even that throws (DB down), log and
    /// report Failed anyway — the scheduler counts it, other
    /// accounts proceed, and stale reclaim eventually frees the
    /// account. Never let failure-recording escape as an
    /// unlogged count-only swallow (CI sync poisoning).
    /// </summary>
    private async Task TryFailRunAsync(
        SyncRun run, AdAccount account, string error,
        bool markAccountError, AuditEntry auditEntry,
        DateTime finishedUtc, CancellationToken ct)
    {
        try
        {
            await store.FailRunAsync(
                run, account, error, markAccountError, auditEntry,
                finishedUtc, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogError(
                ex,
                "Recording failure of sync run {SyncRunId} for " +
                "account {AdAccountId} itself failed; run left " +
                "for stale reclaim.",
                run.Id, account.Id);
        }
    }

    private (IReadOnlyList<StampedMetric> Rows, int Duplicates)
        NormalizeAndStamp(
            IReadOnlyList<RawDailyMetric> rawRows, string reportingCurrency)
    {
        // Duplicate campaign-day inside one fetch: last wins, counted
        // (design §6).
        var byKey = new Dictionary<(string, DateOnly), CanonicalMetric>();
        var duplicates = 0;
        foreach (var raw in rawRows)
        {
            var metric = MetricNormalizer.Normalize(raw);
            if (!byKey.TryAdd((metric.ExternalCampaignId, metric.Date), metric))
            {
                byKey[(metric.ExternalCampaignId, metric.Date)] = metric;
                duplicates++;
            }
        }

        var stamped = new List<StampedMetric>(byKey.Count);
        foreach (var metric in byKey.Values
                     .OrderBy(m => m.Date)
                     .ThenBy(m => m.ExternalCampaignId, StringComparer.Ordinal))
        {
            if (!fxRates.TryGetRate(
                    metric.Currency, reportingCurrency, metric.Date,
                    out var rate))
            {
                throw new FxRateMissingException(
                    metric.Currency, reportingCurrency);
            }

            stamped.Add(new StampedMetric(metric, rate));
        }

        return (stamped, duplicates);
    }

    private async Task<IReadOnlyList<ChannelCampaign>> FetchAllCampaignsAsync(
        IChannelConnector connector, ChannelCredential credential,
        AdAccount account, RetryBudget budget, CancellationToken ct)
    {
        var campaigns = new List<ChannelCampaign>();
        string? token = null;
        do
        {
            var pageToken = token;
            var page = await CallWithRetryAsync(
                () => connector.ListCampaignsAsync(
                    credential, account.ExternalAccountId,
                    new PageRequest(pageToken, options.PageSize), ct),
                budget, ct);
            campaigns.AddRange(page.Items);
            token = page.NextPageToken;
        }
        while (token is not null);

        return campaigns;
    }

    private async Task<IReadOnlyList<RawDailyMetric>> FetchAllMetricsAsync(
        IChannelConnector connector, ChannelCredential credential,
        AdAccount account, SyncRun run, RetryBudget budget,
        CancellationToken ct)
    {
        var rows = new List<RawDailyMetric>();
        string? token = null;
        do
        {
            var pageToken = token;
            var page = await CallWithRetryAsync(
                () => connector.FetchDailyMetricsAsync(
                    credential, account.ExternalAccountId,
                    run.FromDate, run.ToDate,
                    new PageRequest(pageToken, options.PageSize), ct),
                budget, ct);
            // Raw page persisted before normalization, own transaction
            // (design §1 step 4): a normalizer bug stays replayable.
            await store.SaveRawPageAsync(
                run.Id, page.Items, clock.GetUtcNow().UtcDateTime, ct);
            rows.AddRange(page.Items);
            token = page.NextPageToken;
        }
        while (token is not null);

        return rows;
    }

    /// <summary>
    /// Bounded retry (decision 4): initial attempt + up to MaxRetries
    /// retries across the whole run (shared budget), backoff
    /// 2s/8s/30s, rate-limit RetryAfter honoured up to the 2-minute
    /// cap. Auth failures are never retried. TimeProvider-driven so
    /// tests advance a fake clock instead of sleeping.
    /// </summary>
    private async Task<T> CallWithRetryAsync<T>(
        Func<Task<T>> call, RetryBudget budget, CancellationToken ct)
    {
        while (true)
        {
            try
            {
                return await call();
            }
            catch (ConnectorAuthException)
            {
                throw;
            }
            catch (ConnectorRateLimitedException ex)
            {
                var delay = ex.RetryAfter <= options.RetryAfterCap
                    ? ex.RetryAfter
                    : options.RetryAfterCap;
                if (!budget.TryConsume())
                {
                    throw;
                }

                await Task.Delay(delay, clock, ct);
            }
            catch (ConnectorTransientException)
            {
                if (!budget.TryConsume(out var retryIndex))
                {
                    throw;
                }

                var backoff = options.RetryBackoffs[
                    Math.Min(retryIndex, options.RetryBackoffs.Count - 1)];
                await Task.Delay(backoff, clock, ct);
            }
        }
    }

    private static (string Error, bool MarkAccountError) Classify(Exception ex) =>
        ex switch
        {
            ConnectorAuthException =>
                ("The ad platform rejected the credential.", true),
            SyncFailureException failure =>
                (failure.Message, failure.MarkAccountError),
            FxRateMissingException fx => (fx.Message, false),
            DataQualityException dq => (dq.Message, false),
            ConnectorRateLimitedException =>
                ("The ad platform rate-limited the sync; retries exhausted.", false),
            ConnectorTransientException =>
                ("The ad platform returned a transient error; retries exhausted.", false),
            _ => ($"Sync failed: {ex.GetType().Name}.", false),
        };

    private sealed class SyncFailureException(string message, bool markAccountError)
        : Exception(message)
    {
        public bool MarkAccountError { get; } = markAccountError;
    }

    /// <summary>Shared per-run retry budget (decision 4).</summary>
    private sealed class RetryBudget(SyncOptions options)
    {
        private int _used;

        public bool TryConsume() => TryConsume(out _);

        public bool TryConsume(out int retryIndex)
        {
            retryIndex = _used;
            if (_used >= options.MaxRetries)
            {
                return false;
            }

            _used++;
            return true;
        }
    }
}

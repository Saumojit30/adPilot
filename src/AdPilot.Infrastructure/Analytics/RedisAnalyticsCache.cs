using AdPilot.Application.Analytics;
using AdPilot.Application.Simulations;
using AdPilot.Application.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace AdPilot.Infrastructure.Analytics;

/// <summary>
/// Redis cache-aside for analytics aggregates (design \u00a75, NFR-4,
/// G2). Key = v1:analytics:{orgId}:{generation}:{endpoint}:{hash} \u2014
/// organization id mandatory; invalidation increments the per-org
/// generation counter, orphaning prior entries to TTL expiry (no
/// KEYS/SCAN). Fail-open (decision 3): any Redis failure logs a
/// structured warning and behaves as a miss / no-op write, never
/// failing the read (NFR-6); readiness still reports Redis health
/// separately. Short timeouts so fail-open is fast, not a hang.
///
/// Cancellation contract (2026-12-21 bugfix, CI 50793379846): cache
/// internals never observe the caller's CancellationToken. The
/// original connect gate waited on the request token outside the
/// fail-open try, so concurrent dashboard requests aborted by the
/// frontend surfaced TaskCanceledException as analytics 500s.
/// Connect is now a lock-based single-flight task bounded by its
/// own timeout, immune to waiter cancellation, and every cache
/// operation catches all exceptions and fails open. Genuine caller
/// cancellation surfaces in the compute/store path, never here.
/// </summary>
public sealed class RedisAnalyticsCache(
    IConfiguration configuration,
    AnalyticsCacheOptions options,
    ILogger<RedisAnalyticsCache> logger)
    : IAnalyticsCache, IAnalyticsCacheInvalidator, ISimulationCache
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ConnectCooldown = TimeSpan.FromSeconds(5);
    private readonly object _connectLock = new();
    private Task<IDatabase?>? _connectTask;
    private DateTimeOffset _lastConnectAttempt = DateTimeOffset.MinValue;
    private ConnectionMultiplexer? _multiplexer;
    private bool _unconfigured;

    public async Task<AnalyticsCacheEntry> GetAsync(
        Guid organizationId, string endpoint, string canonicalParams,
        CancellationToken ct)
    {
        try
        {
            var db = await DatabaseAsync();
            if (db is null)
            {
                return new AnalyticsCacheEntry(null, 0);
            }

            var generation = await GenerationAsync(db, organizationId);
            var value = await db.StringGetAsync(AnalyticsCacheKey.Build(
                organizationId, generation, endpoint, canonicalParams));
            return new AnalyticsCacheEntry(
                value.IsNull ? null : value.ToString(), generation);
        }
        catch (Exception ex)
        {
            // Fail open on ANY cache failure, cancellation included:
            // the caller token is never passed into cache internals,
            // so an OperationCanceledException here is cache-internal
            // (connect/command timeout) and must not 500 the read.
            logger.LogWarning(
                ex,
                "Analytics cache read failed for {Endpoint}; serving uncached.",
                endpoint);
            return new AnalyticsCacheEntry(null, 0);
        }
    }

    public async Task SetAsync(
        Guid organizationId, long generation, string endpoint,
        string canonicalParams, string value, CancellationToken ct)
    {
        try
        {
            var db = await DatabaseAsync();
            if (db is null)
            {
                return;
            }

            await db.StringSetAsync(
                AnalyticsCacheKey.Build(
                    organizationId, generation, endpoint, canonicalParams),
                value, options.Ttl);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Analytics cache write failed for {Endpoint}; continuing.",
                endpoint);
        }
    }


    // T16 simulator curve cache (design §6): same Redis, same per-org
    // generation as analytics, so the existing sync invalidation hook
    // orphans simulator curves with aggregates. Key carries the org
    // id first-class; fail-open exactly like analytics reads.
    async Task<AnalyticsCacheEntry> ISimulationCache.GetAsync(
        Guid organizationId, int days, string canonical, CancellationToken ct)
    {
        try
        {
            var db = await DatabaseAsync();
            if (db is null)
            {
                return new AnalyticsCacheEntry(null, 0);
            }

            var generation = await GenerationAsync(db, organizationId);
            var value = await db.StringGetAsync(SimulationCacheKey.Build(
                organizationId, generation, days, canonical));
            return new AnalyticsCacheEntry(
                value.IsNull ? null : value.ToString(), generation);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Simulator cache read failed; refitting.");
            return new AnalyticsCacheEntry(null, 0);
        }
    }

    async Task ISimulationCache.SetAsync(
        Guid organizationId, long generation, int days, string canonical,
        string value, CancellationToken ct)
    {
        try
        {
            var db = await DatabaseAsync();
            if (db is null)
            {
                return;
            }

            await db.StringSetAsync(
                SimulationCacheKey.Build(
                    organizationId, generation, days, canonical),
                value, options.Ttl);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Simulator cache write failed; continuing.");
        }
    }

    public async Task InvalidateAsync(
        Guid organizationId, CancellationToken ct)
    {
        try
        {
            var db = await DatabaseAsync();
            if (db is null)
            {
                return;
            }

            await db.StringIncrementAsync(
                AnalyticsCacheKey.GenerationKey(organizationId));
        }
        catch (Exception ex)
        {
            // TTL backstop bounds the stale window; the failure is
            // visible in logs, never coupled to sync/account success.
            logger.LogWarning(
                ex,
                "Analytics cache invalidation failed for organization " +
                "{OrganizationId}; TTL backstop applies.",
                organizationId);
        }
    }

    private static async Task<long> GenerationAsync(
        IDatabase db, Guid organizationId)
    {
        var value = await db.StringGetAsync(
            AnalyticsCacheKey.GenerationKey(organizationId));
        return value.IsNull ? 0 : (long)value;
    }

    // Single-flight connect, independent of any caller token: the
    // first caller starts the shared connect task under the lock,
    // concurrent callers await the same task, and a caller going
    // away cannot cancel the attempt for the others. A recent
    // failed attempt fails open fast for ConnectCooldown instead of
    // reconnect-storming on every dashboard reload.
    private async Task<IDatabase?> DatabaseAsync()
    {
        Task<IDatabase?> connectTask;
        lock (_connectLock)
        {
            if (_multiplexer is { IsConnected: true })
            {
                return _multiplexer.GetDatabase();
            }

            if (_connectTask is { IsCompleted: false })
            {
                connectTask = _connectTask;
            }
            else if (_connectTask is not null
                && DateTimeOffset.UtcNow - _lastConnectAttempt
                    < ConnectCooldown)
            {
                return null;
            }
            else
            {
                _lastConnectAttempt = DateTimeOffset.UtcNow;
                connectTask = _connectTask = ConnectAsync();
            }
        }

        try
        {
            // Own bounded wait; the shared task itself is never
            // canceled by a waiter timing out.
            return await connectTask.WaitAsync(Timeout + Timeout);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Redis connect did not complete; analytics cache fail-open.");
            return null;
        }
    }

    private async Task<IDatabase?> ConnectAsync()
    {
        try
        {
            var connectionString = configuration.GetConnectionString("Redis");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                if (!_unconfigured)
                {
                    _unconfigured = true;
                    logger.LogWarning(
                        "ConnectionStrings:Redis is not configured; " +
                        "analytics cache is disabled (fail-open).");
                }

                return null;
            }

            var redisOptions = ConfigurationOptions.Parse(connectionString);
            redisOptions.ConnectTimeout = (int)Timeout.TotalMilliseconds;
            redisOptions.SyncTimeout = (int)Timeout.TotalMilliseconds;
            redisOptions.AsyncTimeout = (int)Timeout.TotalMilliseconds;
            redisOptions.AbortOnConnectFail = false;
            redisOptions.ConnectRetry = 0;
            var multiplexer = await ConnectionMultiplexer
                .ConnectAsync(redisOptions);
            ConnectionMultiplexer? replaced;
            lock (_connectLock)
            {
                replaced = _multiplexer;
                _multiplexer = multiplexer;
            }

            replaced?.Dispose();
            return multiplexer.GetDatabase();
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex, "Redis unreachable; analytics cache fail-open.");
            return null;
        }
    }
}

/// <summary>
/// T6 seam wired (design §6): successful sync invalidates the org's
/// cached aggregates by generation increment. Registered in Api and
/// Worker; failure logs inside the cache and never fails the sync —
/// the run already committed, TTL is the backstop.
/// </summary>
public sealed class CacheInvalidationSyncHook(
    IAnalyticsCacheInvalidator invalidator,
    ILogger<CacheInvalidationSyncHook> logger) : ISyncCompletionHook
{
    public async Task OnSyncSucceededAsync(
        Guid organizationId, Guid adAccountId, Guid syncRunId,
        CancellationToken ct)
    {
        try
        {
            await invalidator.InvalidateAsync(organizationId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "Cache invalidation after sync {SyncRunId} failed; " +
                "TTL backstop applies.",
                syncRunId);
        }
    }
}

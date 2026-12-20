using AdPilot.Application.Analytics;
using AdPilot.Application.Ingestion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace AdPilot.Infrastructure.Analytics;

/// <summary>
/// Redis cache-aside for analytics aggregates (design §5, NFR-4,
/// G2). Key = v1:analytics:{orgId}:{generation}:{endpoint}:{hash} —
/// organization id mandatory; invalidation increments the per-org
/// generation counter, orphaning prior entries to TTL expiry (no
/// KEYS/SCAN). Fail-open (decision 3): any Redis failure logs a
/// structured warning and behaves as a miss / no-op write, never
/// failing the read (NFR-6); readiness still reports Redis health
/// separately. Short timeouts so fail-open is fast, not a hang.
/// </summary>
public sealed class RedisAnalyticsCache(
    IConfiguration configuration,
    AnalyticsCacheOptions options,
    ILogger<RedisAnalyticsCache> logger)
    : IAnalyticsCache, IAnalyticsCacheInvalidator
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private ConnectionMultiplexer? _multiplexer;
    private bool _unconfigured;

    public async Task<AnalyticsCacheEntry> GetAsync(
        Guid organizationId, string endpoint, string canonicalParams,
        CancellationToken ct)
    {
        var db = await DatabaseAsync(ct);
        if (db is null)
        {
            return new AnalyticsCacheEntry(null, 0);
        }

        try
        {
            var generation = await GenerationAsync(db, organizationId);
            var value = await db.StringGetAsync(AnalyticsCacheKey.Build(
                organizationId, generation, endpoint, canonicalParams));
            return new AnalyticsCacheEntry(
                value.IsNull ? null : value.ToString(), generation);
        }
        catch (Exception ex) when (IsRedisFailure(ex))
        {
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
        var db = await DatabaseAsync(ct);
        if (db is null)
        {
            return;
        }

        try
        {
            await db.StringSetAsync(
                AnalyticsCacheKey.Build(
                    organizationId, generation, endpoint, canonicalParams),
                value, options.Ttl);
        }
        catch (Exception ex) when (IsRedisFailure(ex))
        {
            logger.LogWarning(
                ex, "Analytics cache write failed for {Endpoint}; continuing.",
                endpoint);
        }
    }

    public async Task InvalidateAsync(
        Guid organizationId, CancellationToken ct)
    {
        var db = await DatabaseAsync(ct);
        if (db is null)
        {
            return;
        }

        try
        {
            await db.StringIncrementAsync(
                AnalyticsCacheKey.GenerationKey(organizationId));
        }
        catch (Exception ex) when (IsRedisFailure(ex))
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

    private async Task<IDatabase?> DatabaseAsync(CancellationToken ct)
    {
        if (_multiplexer is { IsConnected: true })
        {
            return _multiplexer.GetDatabase();
        }

        await _connectGate.WaitAsync(ct);
        try
        {
            if (_multiplexer is { IsConnected: true })
            {
                return _multiplexer.GetDatabase();
            }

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
            _multiplexer?.Dispose();
            _multiplexer = await ConnectionMultiplexer.ConnectAsync(redisOptions);
            return _multiplexer.GetDatabase();
        }
        catch (Exception ex) when (IsRedisFailure(ex))
        {
            logger.LogWarning(
                ex, "Redis unreachable; analytics cache fail-open.");
            return null;
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private static bool IsRedisFailure(Exception ex) =>
        ex is RedisException or InvalidOperationException
            or TimeoutException or ArgumentException;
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

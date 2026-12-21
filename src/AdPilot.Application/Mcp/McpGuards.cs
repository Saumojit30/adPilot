using System.Collections.Concurrent;

namespace AdPilot.Application.Mcp;

// T12 in-memory guards (design §6/§7, decision 6): per-report
// toolCallId sequencing (T13 citations depend on uniqueness) and
// per-organization + per-report rate limiting. Single Mcp instance
// in v1; Redis-backed limiter is the recorded scale-out path.
// Entries expire so a long-lived process cannot grow unboundedly
// (report tokens live 10 minutes; buckets are minute-scoped).

/// <summary>Atomic per-report sequence starting at 1 (design §6).</summary>
public sealed class McpToolCallSequencer(TimeProvider clock)
{
    private static readonly TimeSpan EntryLifetime = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    public long Next(Guid reportId)
    {
        var now = clock.GetUtcNow();
        var entry = _entries.GetOrAdd(reportId, _ => new Entry(now));
        entry.Touch(now);
        Prune(now);
        return entry.Increment();
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (reportId, entry) in _entries)
        {
            if (now - entry.LastSeen > EntryLifetime)
            {
                _entries.TryRemove(reportId, out _);
            }
        }
    }

    private sealed class Entry(DateTimeOffset now)
    {
        private long _sequence;
        private long _lastSeenTicks = now.UtcTicks;

        public DateTimeOffset LastSeen =>
            new(Interlocked.Read(ref _lastSeenTicks), TimeSpan.Zero);

        public void Touch(DateTimeOffset at) =>
            Interlocked.Exchange(ref _lastSeenTicks, at.UtcTicks);

        public long Increment() => Interlocked.Increment(ref _sequence);
    }
}

/// <summary>
/// Fixed-window per-organization limiter (default 60/min) plus a
/// 32-calls-per-report backstop (design §7). The 8-per-report budget
/// itself is T13 orchestration (SEC-9).
/// </summary>
public sealed class McpRateLimiter(McpOptions options, TimeProvider clock)
{
    public const int MaxCallsPerReport = 32;

    private readonly ConcurrentDictionary<Guid, Window> _orgWindows = new();
    private readonly ConcurrentDictionary<Guid, ReportCount> _reports = new();

    /// <summary>True when the call may proceed; counts the attempt.</summary>
    public bool TryAcquire(Guid organizationId, Guid reportId)
    {
        var now = clock.GetUtcNow();
        var limit = options.RateLimitPerMinute > 0
            ? options.RateLimitPerMinute
            : 60;
        var window = _orgWindows.GetOrAdd(
            organizationId, _ => new Window(now));
        if (!window.TryAcquire(now, limit))
        {
            return false;
        }

        var report = _reports.GetOrAdd(reportId, _ => new ReportCount(now));
        if (!report.TryAcquire(now, MaxCallsPerReport))
        {
            return false;
        }

        Prune(now);
        return true;
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (orgId, window) in _orgWindows)
        {
            if (now - window.StartedAt > TimeSpan.FromMinutes(5))
            {
                _orgWindows.TryRemove(orgId, out _);
            }
        }

        foreach (var (reportId, report) in _reports)
        {
            if (now - report.LastSeen > TimeSpan.FromMinutes(30))
            {
                _reports.TryRemove(reportId, out _);
            }
        }
    }

    private sealed class Window(DateTimeOffset now)
    {
        private readonly object _gate = new();
        private DateTimeOffset _startedAt = now;
        private int _count;

        public DateTimeOffset StartedAt
        {
            get { lock (_gate) { return _startedAt; } }
        }

        public bool TryAcquire(DateTimeOffset at, int limit)
        {
            lock (_gate)
            {
                if (at - _startedAt >= TimeSpan.FromMinutes(1))
                {
                    _startedAt = at;
                    _count = 0;
                }

                if (_count >= limit)
                {
                    return false;
                }

                _count++;
                return true;
            }
        }
    }

    private sealed class ReportCount(DateTimeOffset now)
    {
        private int _count;
        private long _lastSeenTicks = now.UtcTicks;

        public DateTimeOffset LastSeen =>
            new(Interlocked.Read(ref _lastSeenTicks), TimeSpan.Zero);

        public bool TryAcquire(DateTimeOffset at, int limit)
        {
            Interlocked.Exchange(ref _lastSeenTicks, at.UtcTicks);
            return Interlocked.Increment(ref _count) <= limit;
        }
    }
}

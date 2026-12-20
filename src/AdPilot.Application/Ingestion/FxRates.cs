namespace AdPilot.Application.Ingestion;

// T6 FX (FR-3.4, design §3, decision 1): spend stored in the
// account's original currency with the applied rate stamped on the
// row. Direction pinned: FxRate = reporting-currency units per 1
// original unit, so reporting spend = Spend × FxRate (T7 computes).
// Missing pair fails the sync visibly before metric writes — never a
// silent rate of 1 for a cross-currency row.

/// <summary>Date-aware rate source; v1 table is date-independent.</summary>
public interface IFxRateProvider
{
    /// <summary>
    /// Rate for converting <paramref name="fromCurrency"/> into
    /// <paramref name="toCurrency"/> on <paramref name="date"/>.
    /// Same-currency is exactly 1. False when the pair is unknown.
    /// </summary>
    bool TryGetRate(
        string fromCurrency, string toCurrency, DateOnly date,
        out decimal rate);
}

/// <summary>
/// Deterministic seeded/config table (no real FX feed in v1; demos
/// and tests must be reproducible). Config overrides merge over the
/// seeded defaults. Rates are stored on each metric row, so later
/// table changes never rewrite history.
/// </summary>
public sealed class StaticFxRateProvider : IFxRateProvider
{
    // Seeded demo rates (INR/USD pair the seed orgs use).
    private static readonly IReadOnlyDictionary<(string, string), decimal>
        Seeded = new Dictionary<(string, string), decimal>
        {
            [("USD", "INR")] = 83.25m,
            [("INR", "USD")] = 0.01201201m,
        };

    private readonly IReadOnlyDictionary<(string, string), decimal> _rates;

    public StaticFxRateProvider(
        IReadOnlyDictionary<(string From, string To), decimal>? overrides = null)
    {
        var rates = new Dictionary<(string, string), decimal>(Seeded);
        if (overrides is not null)
        {
            foreach (var (pair, rate) in overrides)
            {
                rates[(Normalize(pair.From), Normalize(pair.To))] = rate;
            }
        }

        _rates = rates;
    }

    public bool TryGetRate(
        string fromCurrency, string toCurrency, DateOnly date,
        out decimal rate)
    {
        var from = Normalize(fromCurrency);
        var to = Normalize(toCurrency);
        if (from == to)
        {
            rate = 1m;
            return true;
        }

        return _rates.TryGetValue((from, to), out rate);
    }

    private static string Normalize(string currency) =>
        currency.Trim().ToUpperInvariant();
}

/// <summary>Missing FX pair (decision 1: fail visible, before writes).</summary>
public sealed class FxRateMissingException(string from, string to)
    : Exception($"fx rate missing: {from}->{to}")
{
    public string FromCurrency { get; } = from;
    public string ToCurrency { get; } = to;
}

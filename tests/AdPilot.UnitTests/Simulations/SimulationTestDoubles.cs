using System.Globalization;
using AdPilot.Application.Analytics;
using AdPilot.Application.Simulations;
using AdPilot.Domain;
using AdPilot.Infrastructure.Connectors;

namespace AdPilot.UnitTests.Simulations;

/// <summary>
/// History fake: seeded Org A rows from the real deterministic
/// generator (Google + Meta, re-dated to the requested window end),
/// or a scripted channel set. Local tests prove API/service logic;
/// real SQL aggregation is CI-asserted.
/// </summary>
public sealed class FakeSimulationHistoryStore : ISimulationHistoryStore
{
    public bool UseSeededOrgA { get; set; } = true;
    public List<ChannelHistory> Scripted { get; } = [];
    public int Calls { get; private set; }

    public Task<SimulationHistory> GetHistoryAsync(
        DateRange range, CancellationToken ct)
    {
        Calls++;
        if (!UseSeededOrgA)
        {
            return Task.FromResult(new SimulationHistory(Scripted.ToList()));
        }

        var channels = new[]
        {
            (Channel.Google, "seed-org-a-google"),
            (Channel.Meta, "seed-org-a-meta"),
        }.Select(pair =>
        {
            var rows = DeterministicGenerator
                .Generate(pair.Item1, pair.Item2, range.To)
                .Where(day => day.Date >= range.From && day.Date <= range.To)
                .GroupBy(day => day.Date)
                .OrderBy(group => group.Key)
                .Select(group => new SimulationDailyRow(
                    group.Key,
                    group.Sum(day => day.Spend),
                    group.Sum(day => day.ConversionValue),
                    group.Sum(day => day.Conversions)))
                .ToList();
            return new ChannelHistory(pair.Item1, rows);
        }).ToList();
        return Task.FromResult(new SimulationHistory(channels));
    }
}

/// <summary>
/// ai-service math fake mirroring the Python contract semantics the
/// API tests depend on: linear-clamped fit at the window ratio
/// (seeded data is spend-proportional), sparse fallback, bounded
/// bang-bang optimizer by marginal return, extrapolation warnings.
/// The real fit/optimizer invariants are pytest-proven.
/// </summary>
public sealed class FakeAiSimulationClient : IAiSimulationClient
{
    public int FitCalls { get; private set; }
    public int ProjectCalls { get; private set; }
    public bool Unavailable { get; set; }

    /// <summary>
    /// Scales the fitted revenue curve below actuals (fit error) so
    /// tests can prove delta is model-vs-model, not vs actuals.
    /// </summary>
    public decimal FitRevenueScale { get; set; } = 1m;

    public Task<IReadOnlyList<FittedChannel>> FitAsync(
        IReadOnlyList<FitChannelInput> channels, CancellationToken ct)
    {
        FitCalls++;
        if (Unavailable)
        {
            throw new SimulationUnavailableException("unreachable (fake)");
        }

        var result = channels.Select(channel =>
        {
            var usable = channel.Rows.Count(
                row => row.Spend > 0 && row.Revenue > 0);
            var spendSum = channel.Rows.Sum(row => row.Spend);
            var revenueSum = channel.Rows.Sum(row => row.Revenue);
            var conversionsSum = channel.Rows.Sum(row => row.Conversions);
            if (spendSum <= 0 || revenueSum <= 0)
            {
                return new FittedChannel(
                    channel.Channel, NoData(), NoData(), "low", ["no_data"]);
            }

            if (usable < 14)
            {
                return new FittedChannel(
                    channel.Channel,
                    Linear(revenueSum / spendSum, usable),
                    Linear(conversionsSum / spendSum, usable),
                    "low",
                    ["sparse_data", "low_confidence"]);
            }

            return new FittedChannel(
                channel.Channel,
                Power(revenueSum / spendSum * FitRevenueScale, usable),
                Power(conversionsSum / spendSum, usable),
                "medium",
                ["saturation_not_observed"]);
        }).ToList();
        return Task.FromResult<IReadOnlyList<FittedChannel>>(result);
    }

    public Task<AiProjectResult> ProjectAsync(
        string mode,
        decimal totalDailyBudget,
        IReadOnlyList<ProjectChannelInput> channels,
        CancellationToken ct)
    {
        ProjectCalls++;
        if (Unavailable)
        {
            throw new SimulationUnavailableException("unreachable (fake)");
        }

        var allocations = mode == "optimize"
            ? Optimize(totalDailyBudget, channels)
            : channels.Select(c => c.Allocation!.Value).ToList();

        var results = new List<ProjectChannelDto>();
        var warnings = new SortedSet<string>();
        decimal projectedRevenue = 0;
        decimal projectedConversions = 0;
        for (var i = 0; i < channels.Count; i++)
        {
            var channel = channels[i];
            var allocation = allocations[i];
            var revenue = CurveValue(channel.RevenueModel, allocation);
            var conversions = CurveValue(channel.ConversionsModel, allocation);
            projectedRevenue += revenue;
            projectedConversions += conversions;
            var channelWarnings = new SortedSet<string>(channel.Warnings);
            if (channel.HistoricalMaxDailySpend > 0
                && allocation > 2m * channel.HistoricalMaxDailySpend)
            {
                channelWarnings.Add(
                    "extrapolation_beyond_2x_historical_max");
            }
            else if (channel.HistoricalMaxDailySpend > 0
                && allocation > channel.HistoricalMaxDailySpend)
            {
                channelWarnings.Add("extrapolation_beyond_historical_max");
            }

            if (allocation <= channel.RecommendedMinDailySpend + 0.005m
                && channel.RecommendedMinDailySpend > 0)
            {
                channelWarnings.Add("at_recommended_min");
            }

            if (allocation >= channel.RecommendedMaxDailySpend - 0.005m
                && channel.RecommendedMaxDailySpend > 0)
            {
                channelWarnings.Add("at_recommended_max");
            }

            warnings.UnionWith(channelWarnings);
            var reasons = new List<string>();
            if (channelWarnings.Contains("at_recommended_max"))
            {
                reasons.Add("at_recommended_max");
            }

            if (channelWarnings.Contains("at_recommended_min"))
            {
                reasons.Add("at_recommended_min");
            }

            if (channel.Confidence == "low"
                && allocation <= channel.CurrentDailySpend + 0.005m)
            {
                reasons.Add("low_confidence_excluded_from_growth");
            }

            results.Add(new ProjectChannelDto(
                channel.Channel,
                Money(allocation),
                Money(revenue),
                MetricCalculator.FormatTrimmed(
                    Math.Round(conversions, 2, MidpointRounding.AwayFromZero)),
                channel.RevenueModel.A,
                channel.Confidence,
                reasons,
                channelWarnings.ToList()));
        }

        if (Math.Abs(totalDailyBudget
                - channels.Sum(c => c.CurrentDailySpend)) > 0.005m)
        {
            warnings.Add("total_budget_changed");
        }

        var modelBaselineRevenue = channels.Sum(
            c => CurveValue(c.RevenueModel, c.CurrentDailySpend));
        var modelBaselineConversions = channels.Sum(
            c => CurveValue(c.ConversionsModel, c.CurrentDailySpend));
        var currentTotal = channels.Sum(c => c.CurrentDailySpend);
        return Task.FromResult(new AiProjectResult(
            results,
            Money(currentTotal),
            Money(modelBaselineRevenue),
            MetricCalculator.FormatTrimmed(Math.Round(
                modelBaselineConversions, 2,
                MidpointRounding.AwayFromZero)),
            currentTotal <= 0
                ? null
                : MetricCalculator.FormatRatio(
                    modelBaselineRevenue / currentTotal),
            Money(projectedRevenue),
            MetricCalculator.FormatTrimmed(
                Math.Round(projectedConversions, 2,
                    MidpointRounding.AwayFromZero)),
            totalDailyBudget <= 0
                ? null
                : MetricCalculator.FormatRatio(
                    projectedRevenue / totalDailyBudget),
            Money(projectedRevenue * 0.95m),
            Money(projectedRevenue * 1.05m),
            warnings.ToList()));
    }

    private static List<decimal> Optimize(
        decimal total, IReadOnlyList<ProjectChannelInput> channels)
    {
        var allocations = channels
            .Select(c => c.RecommendedMinDailySpend).ToList();
        var remaining = total - allocations.Sum();
        var order = channels
            .Select((channel, index) => (channel, index))
            .OrderByDescending(pair => Parse(pair.channel.RevenueModel.A))
            .ToList();
        foreach (var (channel, index) in order)
        {
            var effectiveMax = channel.Confidence == "low"
                ? Math.Min(
                    channel.RecommendedMaxDailySpend,
                    channel.CurrentDailySpend)
                : channel.RecommendedMaxDailySpend;
            var add = Math.Min(effectiveMax - allocations[index], remaining);
            allocations[index] += add;
            remaining -= add;
        }

        return allocations;
    }

    private static decimal CurveValue(CurveModelDto model, decimal spend)
    {
        if (spend <= 0 || model.ModelType == "no_data")
        {
            return 0m;
        }

        var a = Parse(model.A);
        var b = Parse(model.B);
        return b == 1m
            ? a * spend
            : (decimal)((double)a * Math.Pow((double)spend, (double)b));
    }

    private static CurveModelDto Power(decimal ratio, int usable) => new(
        "power", DecimalString(ratio), "1", "0.9900", usable, 0,
        "0.020000", "medium");

    private static CurveModelDto Linear(decimal ratio, int usable) => new(
        "linear_fallback", DecimalString(ratio), "1", null, usable, 0,
        "0", "low");

    private static CurveModelDto NoData() => new(
        "no_data", "0", "1", null, 0, 0, "0", "low");

    private static decimal Parse(string value) =>
        decimal.Parse(value, CultureInfo.InvariantCulture);

    private static string DecimalString(decimal value) =>
        value.ToString(CultureInfo.InvariantCulture);

    private static string Money(decimal value) =>
        MetricCalculator.FormatMoney(value);
}

/// <summary>
/// In-memory simulator cache with T7 generation semantics; keys are
/// exposed so tests can assert the org id is structurally present.
/// </summary>
public sealed class FakeSimulationCache : ISimulationCache
{
    private readonly Dictionary<string, string> _entries = [];
    private readonly Dictionary<Guid, long> _generations = [];

    public IReadOnlyCollection<string> Keys => _entries.Keys.ToList();

    public void BumpGeneration(Guid organizationId) =>
        _generations[organizationId] = Generation(organizationId) + 1;

    public Task<AnalyticsCacheEntry> GetAsync(
        Guid organizationId, int days, string canonical, CancellationToken ct)
    {
        var generation = Generation(organizationId);
        var key = SimulationCacheKey.Build(
            organizationId, generation, days, canonical);
        return Task.FromResult(new AnalyticsCacheEntry(
            _entries.TryGetValue(key, out var value) ? value : null,
            generation));
    }

    public Task SetAsync(
        Guid organizationId, long generation, int days, string canonical,
        string value, CancellationToken ct)
    {
        _entries[SimulationCacheKey.Build(
            organizationId, generation, days, canonical)] = value;
        return Task.CompletedTask;
    }

    private long Generation(Guid organizationId) =>
        _generations.TryGetValue(organizationId, out var generation)
            ? generation
            : 0;
}

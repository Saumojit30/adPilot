using System.Globalization;
using System.Text.Json;
using AdPilot.Application.Analytics;
using AdPilot.Application.Identity;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Tenancy;
using AdPilot.Domain;
using Microsoft.Extensions.Logging;

namespace AdPilot.Application.Simulations;

// T16 simulator use cases (design §2/§5–§7). .NET owns tenant,
// bounds validation, cache, persistence, audit; Python owns curve
// math. Baseline facts are decimal; money leaves as decimal strings.
// Slider projections write no audit rows; save/accept/reject audit
// in the same transaction as the mutation (fail-closed).

public sealed class SimulationService(
    ITenantContext tenant,
    ISimulationHistoryStore history,
    IAnalyticsStore analyticsStore,
    ISimulationCache cache,
    IAiSimulationClient aiClient,
    ISimulationScenarioStore scenarios,
    TimeProvider clock,
    ILogger<SimulationService> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly string[] ChannelOrder = ["google", "meta", "amazon"];

    // Cached payload: baseline facts + fitted curves. No tenant name,
    // no credentials, no raw daily rows (design §6).
    private sealed record CachedChannel(
        string Channel,
        string CurrentDailySpend,
        string CurrentDailyRevenue,
        string CurrentDailyConversions,
        string? CurrentRoas,
        string RecommendedMinDailySpend,
        string RecommendedMaxDailySpend,
        string HardMaxDailySpend,
        string HistoricalMaxDailySpend,
        int DataDays,
        int NonZeroSpendDays,
        string Coverage,
        string Confidence,
        CurveModelDto RevenueModel,
        CurveModelDto ConversionsModel,
        IReadOnlyList<string> Warnings);

    private sealed record CachedBaseline(
        int WindowDays,
        string From,
        string To,
        IReadOnlyList<CachedChannel> Channels);

    public async Task<BaselineDto> GetBaselineAsync(int days, CancellationToken ct)
    {
        var cached = await GetOrFitBaselineAsync(days, ct);
        var info = await analyticsStore.GetOrgInfoAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var isStale = info.LastSyncUtc is null
            || now - info.LastSyncUtc.Value > TimeSpan.FromHours(36);
        var warnings = OverallWarnings(cached, isStale);
        return new BaselineDto(
            cached.WindowDays,
            cached.From,
            cached.To,
            info.Currency,
            FormatUtc(now),
            info.LastSyncUtc is null ? null : FormatUtc(info.LastSyncUtc.Value),
            isStale,
            SimulationModel.Version,
            MetricCalculator.FormatMoney(
                cached.Channels.Sum(c => Parse(c.CurrentDailySpend))),
            cached.Channels.Select(ToBaselineChannel).ToList(),
            warnings);
    }

    public async Task<ProjectDto> ProjectAsync(ProjectInput input, CancellationToken ct)
    {
        var (project, _) = await ProjectCoreAsync(input, ct);
        return project;
    }

    public async Task<ScenarioDetailDto> SaveScenarioAsync(
        SaveScenarioInput input, RequestAuditContext request, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var actorUserId = tenant.UserId
            ?? throw new InvalidOperationException(
                "Saving a scenario requires an acting user.");
        var (project, baseline) = await ProjectCoreAsync(input.Project, ct);
        var scenario = new BudgetSimulationScenario
        {
            Id = Guid.NewGuid(),
            OrganizationId = organizationId,
            CreatedBy = actorUserId,
            Name = input.Name,
            WindowDays = input.Project.WindowDays,
            FromDate = DateOnly.ParseExact(project.From, "yyyy-MM-dd"),
            ToDate = DateOnly.ParseExact(project.To, "yyyy-MM-dd"),
            Currency = project.Currency,
            TotalDailyBudget = input.Project.TotalDailyBudget,
            Mode = input.Project.Mode == "optimize"
                ? BudgetSimulationMode.Optimize
                : BudgetSimulationMode.Custom,
            ModelVersion = SimulationModel.Version,
            // Immutable server-computed snapshot; client figures are
            // never trusted or stored (design §7).
            AllocationsJson = JsonSerializer.Serialize(
                project.Channels.Select(c => new
                {
                    channel = c.Channel,
                    dailySpend = c.DailySpend,
                }), JsonOptions),
            BaselineJson = JsonSerializer.Serialize(
                new
                {
                    totals = project.Baseline,
                    channels = baseline.Channels,
                }, JsonOptions),
            ProjectedJson = JsonSerializer.Serialize(
                new
                {
                    totals = project.Projected,
                    modelBaseline = project.ModelBaseline,
                    delta = project.Delta,
                    channels = project.Channels,
                }, JsonOptions),
            WarningsJson = JsonSerializer.Serialize(project.Warnings, JsonOptions),
            Status = BudgetSimulationScenarioStatus.Saved,
            CreatedUtc = clock.GetUtcNow().UtcDateTime,
        };
        var audit = AuditEntry.Create(
            organizationId, actorUserId, AuditActions.SimulationScenarioSaved,
            scenario.Id.ToString(), request,
            ("windowDays", scenario.WindowDays),
            ("totalDailyBudget",
                MetricCalculator.FormatMoney(scenario.TotalDailyBudget)),
            ("mode", input.Project.Mode),
            ("status", scenario.Status.ToString()));
        await scenarios.SaveAsync(scenario, audit, ct);
        return await scenarios.FindDetailAsync(scenario.Id, ct)
            ?? throw new InvalidOperationException(
                "Saved scenario could not be re-read.");
    }

    public async Task<PagedResponse<ScenarioListItemDto>> ListScenariosAsync(
        BudgetSimulationScenarioStatus? status, int page, int pageSize,
        CancellationToken ct)
    {
        tenant.RequireOrganizationId();
        var (items, total) = await scenarios.ListAsync(status, page, pageSize, ct);
        return new PagedResponse<ScenarioListItemDto>(items, page, pageSize, total);
    }

    public async Task<IdentityResult<ScenarioDetailDto>> GetScenarioAsync(
        Guid scenarioId, CancellationToken ct)
    {
        tenant.RequireOrganizationId();
        var detail = await scenarios.FindDetailAsync(scenarioId, ct);
        return detail is null
            ? NotFound<ScenarioDetailDto>()
            : IdentityResult<ScenarioDetailDto>.Success(detail);
    }

    public async Task<IdentityResult<ScenarioDetailDto>> DecideScenarioAsync(
        Guid scenarioId,
        BudgetSimulationScenarioStatus decision,
        RequestAuditContext request,
        CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var actorUserId = tenant.UserId
            ?? throw new InvalidOperationException(
                "Deciding a scenario requires an acting user.");
        var audit = AuditEntry.Create(
            organizationId, actorUserId,
            decision == BudgetSimulationScenarioStatus.Accepted
                ? AuditActions.SimulationScenarioAccepted
                : AuditActions.SimulationScenarioRejected,
            scenarioId.ToString(), request,
            ("status", decision.ToString()));
        var (outcome, detail) = await scenarios.DecideAsync(
            scenarioId, decision, actorUserId,
            clock.GetUtcNow().UtcDateTime, audit, ct);
        return outcome switch
        {
            ScenarioDecisionOutcome.Done or ScenarioDecisionOutcome.Idempotent =>
                IdentityResult<ScenarioDetailDto>.Success(detail!),
            ScenarioDecisionOutcome.OppositeDecision =>
                IdentityResult<ScenarioDetailDto>.Failure(
                    409, "simulation.scenario_already_decided",
                    "This scenario already has the opposite decision."),
            _ => NotFound<ScenarioDetailDto>(),
        };
    }

    private async Task<(ProjectDto Project, BaselineDto Baseline)> ProjectCoreAsync(
        ProjectInput input, CancellationToken ct)
    {
        var cached = await GetOrFitBaselineAsync(input.WindowDays, ct);
        var baselineTotal = cached.Channels.Sum(c => Parse(c.CurrentDailySpend));
        ValidateProjectInput(input, cached, baselineTotal);

        var inputs = cached.Channels.Select(channel => new ProjectChannelInput(
            channel.Channel,
            channel.RevenueModel,
            channel.ConversionsModel,
            channel.Confidence,
            channel.Warnings,
            Parse(channel.CurrentDailySpend),
            Parse(channel.RecommendedMinDailySpend),
            Parse(channel.RecommendedMaxDailySpend),
            Parse(channel.HardMaxDailySpend),
            Parse(channel.HistoricalMaxDailySpend),
            input.Mode == "custom"
                ? input.Allocations![channel.Channel]
                : null)).ToList();

        AiProjectResult result;
        try
        {
            result = await aiClient.ProjectAsync(
                input.Mode, input.TotalDailyBudget, inputs, ct);
        }
        catch (SimulationMathException ex)
            when (ex.Code == "simulation.infeasible_bounds")
        {
            throw new SimulationValidationException(
                new Dictionary<string, string[]>
                {
                    ["totalDailyBudget"] = [ex.Message],
                },
                code: "simulation.infeasible_bounds",
                detail: ex.Message);
        }

        var info = await analyticsStore.GetOrgInfoAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var isStale = info.LastSyncUtc is null
            || now - info.LastSyncUtc.Value > TimeSpan.FromHours(36);

        var baselineRevenue =
            cached.Channels.Sum(c => Parse(c.CurrentDailyRevenue));
        var baselineConversions =
            cached.Channels.Sum(c => Parse(c.CurrentDailyConversions));
        var baselineRoas = baselineTotal == 0
            ? (decimal?)null
            : baselineRevenue / baselineTotal;
        // Delta denominator is the curve at the current allocation,
        // not actual baseline revenue: projected is a model output,
        // so comparing it to actuals mixes fit error into the
        // allocation gain (optimal split showed delta -40.53 in CI
        // while shifting toward the higher marginal ROAS).
        var modelBaselineRevenue = Parse(result.ModelBaselineDailyRevenue);
        var modelBaselineRoas = result.ModelBaselineBlendedRoas is null
            ? (decimal?)null
            : Parse(result.ModelBaselineBlendedRoas);
        var projectedRevenue = Parse(result.ProjectedDailyRevenue);
        var projectedRoas = result.BlendedRoas is null
            ? (decimal?)null
            : Parse(result.BlendedRoas);

        var warnings = new SortedSet<string>(result.Warnings);
        if (isStale)
        {
            warnings.Add("stale_data");
        }

        var baseline = new BaselineDto(
            cached.WindowDays, cached.From, cached.To, info.Currency,
            FormatUtc(now),
            info.LastSyncUtc is null ? null : FormatUtc(info.LastSyncUtc.Value),
            isStale, SimulationModel.Version,
            MetricCalculator.FormatMoney(baselineTotal),
            cached.Channels.Select(ToBaselineChannel).ToList(),
            OverallWarnings(cached, isStale));

        var project = new ProjectDto(
            cached.WindowDays,
            cached.From,
            cached.To,
            info.Currency,
            SimulationModel.Version,
            input.Mode,
            MetricCalculator.FormatMoney(input.TotalDailyBudget),
            new SimulationTotalsDto(
                MetricCalculator.FormatMoney(baselineTotal),
                MetricCalculator.FormatMoney(baselineRevenue),
                MetricCalculator.FormatTrimmed(baselineConversions),
                MetricCalculator.FormatRatio(baselineRoas)),
            new SimulationTotalsDto(
                result.ModelBaselineDailySpend,
                result.ModelBaselineDailyRevenue,
                result.ModelBaselineDailyConversions,
                result.ModelBaselineBlendedRoas),
            new ProjectedTotalsDto(
                MetricCalculator.FormatMoney(input.TotalDailyBudget),
                result.ProjectedDailyRevenue,
                result.ProjectedDailyConversions,
                result.BlendedRoas,
                result.ImpactLowDailyRevenue,
                result.ImpactHighDailyRevenue),
            new SimulationDeltaDto(
                MetricCalculator.FormatMoney(
                    projectedRevenue - modelBaselineRevenue),
                MetricCalculator.FormatRatio(MetricCalculator.ChangePct(
                    projectedRevenue, modelBaselineRevenue)),
                modelBaselineRoas is null || projectedRoas is null
                    ? null
                    : MetricCalculator.FormatRatio(
                        projectedRoas - modelBaselineRoas)),
            result.Channels,
            warnings.ToList());
        return (project, baseline);
    }

    private static void ValidateProjectInput(
        ProjectInput input, CachedBaseline cached, decimal baselineTotal)
    {
        var errors = new Dictionary<string, string[]>();
        if (baselineTotal <= 0)
        {
            throw new SimulationValidationException(
                new Dictionary<string, string[]>
                {
                    ["totalDailyBudget"] =
                        ["No baseline spend in the selected window."],
                },
                status: 409,
                code: "simulation.no_baseline_data",
                detail: "No baseline spend in the selected window.");
        }

        if (input.TotalDailyBudget <= 0)
        {
            errors["totalDailyBudget"] =
                ["totalDailyBudget must be greater than zero."];
        }
        else if (input.TotalDailyBudget > 3m * baselineTotal)
        {
            errors["totalDailyBudget"] =
            [
                "totalDailyBudget must not exceed 3x the baseline " +
                $"total ({MetricCalculator.FormatMoney(3m * baselineTotal)}).",
            ];
        }

        if (input.Mode == "custom")
        {
            var allocations = input.Allocations
                ?? throw new SimulationValidationException(
                    new Dictionary<string, string[]>
                    {
                        ["allocations"] =
                            ["allocations are required in custom mode."],
                    });
            var expected = cached.Channels.Select(c => c.Channel).ToHashSet();
            foreach (var channel in allocations.Keys)
            {
                if (!expected.Contains(channel))
                {
                    errors[$"allocations.{channel}"] =
                        [$"Unknown channel '{channel}' for this organization."];
                }
            }

            foreach (var channel in cached.Channels)
            {
                if (!allocations.TryGetValue(channel.Channel, out var spend))
                {
                    errors[$"allocations.{channel.Channel}"] =
                        [$"Allocation for '{channel.Channel}' is required."];
                    continue;
                }

                if (spend < 0)
                {
                    errors[$"allocations.{channel.Channel}"] =
                        ["dailySpend must not be negative."];
                }
                else if (spend > Parse(channel.HardMaxDailySpend))
                {
                    errors[$"allocations.{channel.Channel}"] =
                    [
                        "dailySpend exceeds the hard max " +
                        $"({channel.HardMaxDailySpend}) for '{channel.Channel}'.",
                    ];
                }
            }

            if (errors.Count == 0
                && allocations.Values.Sum() != input.TotalDailyBudget)
            {
                errors["allocations"] =
                [
                    "Allocations must sum to totalDailyBudget exactly " +
                    $"({MetricCalculator.FormatMoney(input.TotalDailyBudget)}).",
                ];
            }
        }
        else if (input.Mode == "optimize" && errors.Count == 0)
        {
            var sumMin = cached.Channels.Sum(
                c => Parse(c.RecommendedMinDailySpend));
            var sumMax = cached.Channels.Sum(c => EffectiveMax(c));
            if (input.TotalDailyBudget < sumMin
                || input.TotalDailyBudget > sumMax)
            {
                throw new SimulationValidationException(
                    new Dictionary<string, string[]>
                    {
                        ["totalDailyBudget"] =
                        [
                            "totalDailyBudget is outside the feasible " +
                            $"range [{MetricCalculator.FormatMoney(sumMin)}, " +
                            $"{MetricCalculator.FormatMoney(sumMax)}].",
                        ],
                    },
                    code: "simulation.infeasible_bounds",
                    detail:
                        "Total is outside the feasible recommended-bounds " +
                        $"range [{MetricCalculator.FormatMoney(sumMin)}, " +
                        $"{MetricCalculator.FormatMoney(sumMax)}].");
            }
        }

        if (errors.Count > 0)
        {
            throw new SimulationValidationException(errors);
        }
    }

    private static decimal EffectiveMax(CachedChannel channel)
    {
        var recMax = Parse(channel.RecommendedMaxDailySpend);
        return channel.Confidence == "low"
            ? Math.Min(recMax, Parse(channel.CurrentDailySpend))
            : recMax;
    }

    private async Task<CachedBaseline> GetOrFitBaselineAsync(
        int days, CancellationToken ct)
    {
        var organizationId = tenant.RequireOrganizationId();
        var to = DateOnly.FromDateTime(
            clock.GetUtcNow().UtcDateTime).AddDays(-1);
        var from = to.AddDays(-(days - 1));
        var canonical =
            $"{days}|{from:yyyy-MM-dd}|{to:yyyy-MM-dd}|{SimulationModel.Version}";

        var entry = await TryCacheGetAsync(organizationId, days, canonical, ct);
        if (entry.Value is not null)
        {
            try
            {
                return JsonSerializer.Deserialize<CachedBaseline>(
                    entry.Value, JsonOptions)!;
            }
            catch (JsonException ex)
            {
                logger.LogWarning(
                    ex, "Simulator cache payload unreadable; refitting.");
            }
        }

        var range = new DateRange(from, to);
        var historyData = await history.GetHistoryAsync(range, ct);
        var ordered = historyData.Channels
            .OrderBy(c => Array.IndexOf(
                ChannelOrder, c.Channel.ToString().ToLowerInvariant()))
            .ToList();

        var fitInputs = ordered.Select(channel =>
        {
            var byDate = channel.Rows.ToDictionary(r => r.Date);
            var rows = new List<SimulationDailyRow>();
            for (var date = from; date <= to; date = date.AddDays(1))
            {
                rows.Add(byDate.TryGetValue(date, out var row)
                    ? row
                    : new SimulationDailyRow(date, 0m, 0m, 0m));
            }

            return new FitChannelInput(
                channel.Channel.ToString().ToLowerInvariant(), rows);
        }).ToList();

        IReadOnlyList<FittedChannel> fitted = [];
        if (fitInputs.Count > 0)
        {
            fitted = await aiClient.FitAsync(fitInputs, ct);
        }

        var fittedByChannel = fitted.ToDictionary(f => f.Channel);
        var channels = ordered.Select(channel =>
        {
            var name = channel.Channel.ToString().ToLowerInvariant();
            var spendSum = channel.Rows.Sum(r => r.Spend);
            var revenueSum = channel.Rows.Sum(r => r.Revenue);
            var conversionsSum = channel.Rows.Sum(r => r.Conversions);
            // Bounds derive from the displayed (cent-rounded) current
            // spend so baseline math is exact on any date; deriving
            // from the unrounded average drifted by a cent when the
            // seeded window shifted (CI 51212262628).
            var currentSpend = RoundCents(spendSum / days);
            var recMin = RoundCents(currentSpend * 0.5m);
            var recMax = RoundCents(currentSpend * 1.5m);
            var hardMax = Math.Max(RoundCents(currentSpend * 3m), recMax);
            var dataDays = channel.Rows.Count;
            var warnings = new SortedSet<string>();
            if (dataDays < days)
            {
                warnings.Add("partial_coverage");
            }

            if (!fittedByChannel.TryGetValue(name, out var fit))
            {
                fit = new FittedChannel(
                    name,
                    NoDataModel(), NoDataModel(), "low", ["no_data"]);
            }

            foreach (var warning in fit.Warnings)
            {
                warnings.Add(warning);
            }

            return new CachedChannel(
                name,
                MetricCalculator.FormatMoney(currentSpend),
                MetricCalculator.FormatMoney(revenueSum / days),
                MetricCalculator.FormatTrimmed(conversionsSum / days),
                MetricCalculator.FormatRatio(
                    spendSum == 0 ? null : revenueSum / spendSum),
                MetricCalculator.FormatMoney(recMin),
                MetricCalculator.FormatMoney(recMax),
                MetricCalculator.FormatMoney(hardMax),
                MetricCalculator.FormatMoney(
                    channel.Rows.Count == 0
                        ? 0m
                        : channel.Rows.Max(r => r.Spend)),
                dataDays,
                channel.Rows.Count(r => r.Spend > 0),
                MetricCalculator.FormatRatio((decimal)dataDays / days) ?? "0",
                fit.Confidence,
                fit.RevenueModel,
                fit.ConversionsModel,
                warnings.ToList());
        }).ToList();

        var baseline = new CachedBaseline(
            days,
            from.ToString("yyyy-MM-dd"),
            to.ToString("yyyy-MM-dd"),
            channels);
        await TryCacheSetAsync(
            organizationId, entry.Generation, days, canonical,
            JsonSerializer.Serialize(baseline, JsonOptions), ct);
        return baseline;
    }

    private static CurveModelDto NoDataModel() =>
        new("no_data", "0", "1", null, 0, 0, "0", "low");

    private async Task<AnalyticsCacheEntry> TryCacheGetAsync(
        Guid organizationId, int days, string canonical, CancellationToken ct)
    {
        try
        {
            return await cache.GetAsync(organizationId, days, canonical, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Simulator cache read failed; refitting.");
            return new AnalyticsCacheEntry(null, 0);
        }
    }

    private async Task TryCacheSetAsync(
        Guid organizationId, long generation, int days, string canonical,
        string value, CancellationToken ct)
    {
        try
        {
            await cache.SetAsync(
                organizationId, generation, days, canonical, value, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Simulator cache write failed; continuing.");
        }
    }

    private static BaselineChannelDto ToBaselineChannel(CachedChannel channel) =>
        new(
            channel.Channel,
            channel.CurrentDailySpend,
            channel.CurrentDailyRevenue,
            channel.CurrentDailyConversions,
            channel.CurrentRoas,
            channel.RecommendedMinDailySpend,
            channel.RecommendedMaxDailySpend,
            channel.HardMaxDailySpend,
            channel.HistoricalMaxDailySpend,
            channel.DataDays,
            channel.NonZeroSpendDays,
            channel.Coverage,
            channel.Confidence,
            new SimulationModelSummaryDto(
                channel.RevenueModel.ModelType,
                channel.RevenueModel.ModelType == "no_data"
                    ? null
                    : channel.RevenueModel.B,
                channel.RevenueModel.R2,
                channel.RevenueModel.UsableDays,
                channel.RevenueModel.ExcludedDays),
            channel.Warnings);

    private static IReadOnlyList<string> OverallWarnings(
        CachedBaseline cached, bool isStale)
    {
        var warnings = new SortedSet<string>(
            cached.Channels.SelectMany(c => c.Warnings));
        if (isStale)
        {
            warnings.Add("stale_data");
        }

        return warnings.ToList();
    }

    private static decimal Parse(string value) =>
        decimal.Parse(value, CultureInfo.InvariantCulture);

    private static decimal RoundCents(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static string FormatUtc(DateTime value) =>
        value.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

    private static IdentityResult<T> NotFound<T>() =>
        IdentityResult<T>.Failure(
            404, "resource.not_found", "Scenario not found.");
}

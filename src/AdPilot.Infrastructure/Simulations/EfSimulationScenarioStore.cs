using System.Text.Json;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Simulations;
using AdPilot.Domain;
using AdPilot.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AdPilot.Infrastructure.Simulations;

// T16 scenario persistence (design §7): ambient tenant scope + EF
// global filter (RLS second barrier in CI). Audit stages in the same
// SaveChanges as its mutation (fail-closed). Snapshots are immutable:
// decisions change status/decider only.

public sealed class EfSimulationScenarioStore(
    AdPilotDbContext db, IAuditWriter audit) : ISimulationScenarioStore
{
    public async Task SaveAsync(
        BudgetSimulationScenario scenario, AuditEntry auditEntry,
        CancellationToken ct)
    {
        db.BudgetSimulationScenarios.Add(scenario);
        audit.Stage(auditEntry);
        await db.SaveChangesAsync(ct);
    }

    public async Task<(IReadOnlyList<ScenarioListItemDto> Items, int Total)>
        ListAsync(
            BudgetSimulationScenarioStatus? status, int page, int pageSize,
            CancellationToken ct)
    {
        var scenarios = db.BudgetSimulationScenarios.AsNoTracking();
        if (status is { } filter)
        {
            scenarios = scenarios.Where(s => s.Status == filter);
        }

        var total = await scenarios.CountAsync(ct);
        var rows = await scenarios
            .OrderByDescending(s => s.CreatedUtc)
            .ThenByDescending(s => s.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Join(
                db.AppUsers.AsNoTracking(),
                s => s.CreatedBy,
                u => u.Id,
                (s, u) => new { Scenario = s, CreatorName = u.DisplayName })
            .ToListAsync(ct);
        var items = rows.Select(row => new ScenarioListItemDto(
            row.Scenario.Id,
            row.Scenario.Name,
            row.Scenario.Status.ToString(),
            ModeName(row.Scenario.Mode),
            row.Scenario.WindowDays,
            row.Scenario.FromDate.ToString("yyyy-MM-dd"),
            row.Scenario.ToDate.ToString("yyyy-MM-dd"),
            row.Scenario.Currency,
            FormatMoney(row.Scenario.TotalDailyBudget),
            row.Scenario.CreatedBy,
            row.CreatorName,
            row.Scenario.CreatedUtc,
            row.Scenario.DecidedBy,
            row.Scenario.DecidedUtc)).ToList();
        return (items, total);
    }

    public async Task<ScenarioDetailDto?> FindDetailAsync(
        Guid scenarioId, CancellationToken ct)
    {
        var row = await db.BudgetSimulationScenarios.AsNoTracking()
            .Where(s => s.Id == scenarioId)
            .Join(
                db.AppUsers.AsNoTracking(),
                s => s.CreatedBy,
                u => u.Id,
                (s, u) => new { Scenario = s, CreatorName = u.DisplayName })
            .FirstOrDefaultAsync(ct);
        if (row is null)
        {
            // Unknown and cross-tenant ids are indistinguishable.
            return null;
        }

        string? deciderName = null;
        if (row.Scenario.DecidedBy is { } deciderId)
        {
            deciderName = await db.AppUsers.AsNoTracking()
                .Where(u => u.Id == deciderId)
                .Select(u => u.DisplayName)
                .FirstOrDefaultAsync(ct);
        }

        return ToDetail(row.Scenario, row.CreatorName, deciderName);
    }

    public async Task<(ScenarioDecisionOutcome Outcome, ScenarioDetailDto? Detail)>
        DecideAsync(
            Guid scenarioId,
            BudgetSimulationScenarioStatus decision,
            Guid deciderUserId,
            DateTime nowUtc,
            AuditEntry auditEntry,
            CancellationToken ct)
    {
        var scenario = await db.BudgetSimulationScenarios
            .FirstOrDefaultAsync(s => s.Id == scenarioId, ct);
        if (scenario is null)
        {
            return (ScenarioDecisionOutcome.NotFound, null);
        }

        if (scenario.Status == decision)
        {
            // Idempotent repeat: no second audit row, decider unchanged.
            return (ScenarioDecisionOutcome.Idempotent,
                await FindDetailAsync(scenarioId, ct));
        }

        if (scenario.Status != BudgetSimulationScenarioStatus.Saved)
        {
            return (ScenarioDecisionOutcome.OppositeDecision, null);
        }

        scenario.Status = decision;
        scenario.DecidedBy = deciderUserId;
        scenario.DecidedUtc = nowUtc;
        audit.Stage(auditEntry);
        await db.SaveChangesAsync(ct);
        return (ScenarioDecisionOutcome.Done,
            await FindDetailAsync(scenarioId, ct));
    }

    private static ScenarioDetailDto ToDetail(
        BudgetSimulationScenario scenario, string creatorName,
        string? deciderName) =>
        new(
            scenario.Id,
            scenario.Name,
            scenario.Status.ToString(),
            ModeName(scenario.Mode),
            scenario.WindowDays,
            scenario.FromDate.ToString("yyyy-MM-dd"),
            scenario.ToDate.ToString("yyyy-MM-dd"),
            scenario.Currency,
            FormatMoney(scenario.TotalDailyBudget),
            scenario.ModelVersion,
            ParseJson(scenario.AllocationsJson),
            ParseJson(scenario.BaselineJson),
            ParseJson(scenario.ProjectedJson),
            ParseWarnings(scenario.WarningsJson),
            scenario.CreatedBy,
            creatorName,
            scenario.CreatedUtc,
            scenario.DecidedBy,
            deciderName,
            scenario.DecidedUtc);

    private static string ModeName(BudgetSimulationMode mode) =>
        mode.ToString().ToLowerInvariant();

    private static string FormatMoney(decimal value) =>
        Math.Round(value, 2, MidpointRounding.AwayFromZero)
            .ToString("F2", System.Globalization.CultureInfo.InvariantCulture);

    private static JsonElement ParseJson(string json)
    {
        try
        {
            return JsonDocument.Parse(json).RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonDocument.Parse("{}").RootElement.Clone();
        }
    }

    private static IReadOnlyList<string> ParseWarnings(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

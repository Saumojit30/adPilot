using AdPilot.Application.Mcp;
using AdPilot.Application.MembershipAccess;
using AdPilot.Application.Reports;
using AdPilot.Domain;

namespace AdPilot.UnitTests.Reports;

/// <summary>
/// Scripted ai-service fake: each GenerateAsync dequeues the next
/// outcome/exception and records the request (token included, so
/// tests can assert it never leaks into audit rows).
/// </summary>
public sealed class FakeAiReportClient : IAiReportClient
{
    private readonly Queue<object> _script = new();

    public List<AiGenerateRequest> Requests { get; } = [];

    public void Enqueue(AiGenerateOutcome outcome) => _script.Enqueue(outcome);

    public void EnqueueUnavailable() =>
        _script.Enqueue(new AiServiceUnavailableException("unreachable (fake)"));

    public Task<AiGenerateOutcome> GenerateAsync(
        AiGenerateRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        var next = _script.Count > 0
            ? _script.Dequeue()
            : CompletedOutcome();
        return next is Exception ex
            ? Task.FromException<AiGenerateOutcome>(ex)
            : Task.FromResult((AiGenerateOutcome)next);
    }

    public static AiGenerateOutcome CompletedOutcome(
        string content = "## Summary\nSpend was 1234.5000 INR [tc:1].") =>
        new(
            Completed: true,
            ContentMarkdown: content,
            CitationsJson:
                "[{\"toolCallId\":\"1\",\"toolName\":\"get_performance_summary\"}]",
            ToolCalls:
            [
                new AiToolCallLog(
                    1, "get_performance_summary",
                    "{\"from\":\"2026-12-01\",\"to\":\"2026-12-07\"}",
                    1, 42, "success"),
            ],
            ModelName: "fake-llm",
            PromptVersion: "report-v1",
            FailureReason: null,
            ViolationsJson: null);

    public static AiGenerateOutcome ValidatorFailedOutcome() =>
        new(
            Completed: false,
            ContentMarkdown: null,
            CitationsJson: null,
            ToolCalls:
            [
                new AiToolCallLog(
                    1, "get_performance_summary",
                    "{\"from\":\"2026-12-01\",\"to\":\"2026-12-07\"}",
                    1, 42, "success"),
            ],
            ModelName: "fake-llm",
            PromptVersion: "report-v1",
            FailureReason: "numeric validation failed after one repair",
            ViolationsJson:
                "[{\"figure\":\"9999\",\"reason\":\"no citation\"}]");
}

/// <summary>Records mints; returns a recognisable fake token.</summary>
public sealed class FakeReportTokenService : IReportTokenService
{
    public List<(Guid UserId, Guid OrganizationId, Role Role, Guid ReportId)>
        Mints { get; } = [];

    public string Mint(
        Guid userId, Guid organizationId, Role role, Guid reportId)
    {
        Mints.Add((userId, organizationId, role, reportId));
        return "fake-report-token-must-never-leak";
    }

    public Task<ReportTokenClaims?> ValidateAsync(
        string token, CancellationToken ct) =>
        Task.FromResult<ReportTokenClaims?>(null);
}

/// <summary>Audit writer that always fails (fail-closed proof).</summary>
public sealed class ThrowingAuditWriter : IAuditWriter
{
    public object Stage(AuditEntry entry) =>
        throw new InvalidOperationException("audit store down (fake)");

    public void Unstage(object staged)
    {
    }

    public Task WriteAsync(AuditEntry entry, CancellationToken ct) =>
        throw new InvalidOperationException("audit store down (fake)");
}

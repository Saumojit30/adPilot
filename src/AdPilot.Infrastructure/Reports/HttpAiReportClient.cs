using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.Reports;

namespace AdPilot.Infrastructure.Reports;

// T14 ai-service client (design §3): the Worker is the sole caller
// of POST /generate. The report token travels in the request body
// (T13 contract) and nowhere else — never logged, never echoed in
// exception messages. Transport failure (connect/timeout/5xx/
// malformed envelope) is AiServiceUnavailableException (retryable);
// a 200 Failed envelope is a terminal validator verdict.

public sealed class HttpAiReportClient(HttpClient http, ReportOptions options)
    : IAiReportClient
{
    public async Task<AiGenerateOutcome> GenerateAsync(
        AiGenerateRequest request, CancellationToken ct)
    {
        var url = options.AiServiceBaseUrl.TrimEnd('/') + "/generate";
        HttpResponseMessage response;
        try
        {
            response = await http.PostAsJsonAsync(
                url,
                new
                {
                    reportId = request.ReportId.ToString(),
                    prompt = request.Prompt,
                    from = request.From.ToString("yyyy-MM-dd"),
                    to = request.To.ToString("yyyy-MM-dd"),
                    reportToken = request.ReportToken,
                    correlationId = request.CorrelationId,
                },
                ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AiServiceUnavailableException(
                "ai-service /generate timed out");
        }
        catch (HttpRequestException ex)
        {
            throw new AiServiceUnavailableException(
                "ai-service /generate unreachable", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new AiServiceUnavailableException(
                    $"ai-service /generate returned {(int)response.StatusCode}");
            }

            JsonDocument document;
            try
            {
                document = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(ct),
                    cancellationToken: ct);
            }
            catch (JsonException ex)
            {
                throw new AiServiceUnavailableException(
                    "ai-service /generate returned malformed JSON", ex);
            }

            using (document)
            {
                return ParseEnvelope(document.RootElement);
            }
        }
    }

    private static AiGenerateOutcome ParseEnvelope(JsonElement root)
    {
        var status = GetString(root, "status");
        if (status is not ("Completed" or "Failed"))
        {
            throw new AiServiceUnavailableException(
                "ai-service /generate returned an unknown status");
        }

        var toolCalls = new List<AiToolCallLog>();
        if (root.TryGetProperty("toolCalls", out var calls)
            && calls.ValueKind == JsonValueKind.Array)
        {
            foreach (var call in calls.EnumerateArray())
            {
                // toolCallId is the per-report sequence (T12/T13);
                // an unparseable id cannot be cited, so it cannot be
                // persisted as a citation row either — skip it rather
                // than invent a sequence.
                if (!int.TryParse(GetString(call, "toolCallId"), out var sequence)
                    || sequence <= 0)
                {
                    continue;
                }

                toolCalls.Add(new AiToolCallLog(
                    sequence,
                    GetString(call, "toolName") ?? string.Empty,
                    call.TryGetProperty("arguments", out var arguments)
                        ? arguments.GetRawText()
                        : "{}",
                    call.TryGetProperty("rowCount", out var rowCount)
                        && rowCount.ValueKind == JsonValueKind.Number
                        && rowCount.TryGetInt32(out var rows)
                        ? rows
                        : 0,
                    call.TryGetProperty("latencyMs", out var latency)
                        && latency.ValueKind == JsonValueKind.Number
                        && latency.TryGetInt64(out var ms)
                        ? ms
                        : 0,
                    GetString(call, "outcome") ?? "success"));
            }
        }

        return new AiGenerateOutcome(
            Completed: status == "Completed",
            ContentMarkdown: GetString(root, "contentMarkdown"),
            CitationsJson: GetRawArray(root, "citations"),
            ToolCalls: toolCalls,
            ModelName: GetString(root, "modelName"),
            PromptVersion: GetString(root, "promptVersion"),
            FailureReason: GetString(root, "failureReason"),
            ViolationsJson: GetRawArray(root, "violations"));
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>Verbatim JSON array text, or null when absent/empty.</summary>
    private static string? GetRawArray(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Array
        && value.GetArrayLength() > 0
            ? value.GetRawText()
            : null;
}

using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using AdPilot.Application.Simulations;

namespace AdPilot.Infrastructure.Simulations;

// T16 ai-service math client (design §9): the Api calls only
// /internal/simulations/fit|project with the dedicated service token
// header. It still never holds Mcp:SigningKey and never calls
// /generate. The token is never logged or echoed in exceptions.
// Transport failure is SimulationUnavailableException (503);
// a structured math error (infeasible bounds) keeps its code.

public sealed class HttpAiSimulationClient(
    HttpClient http, SimulationOptions options) : IAiSimulationClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public async Task<IReadOnlyList<FittedChannel>> FitAsync(
        IReadOnlyList<FitChannelInput> channels, CancellationToken ct)
    {
        var payload = new
        {
            modelVersion = SimulationModel.Version,
            channels = channels.Select(channel => new
            {
                channel = channel.Channel,
                rows = channel.Rows.Select(row => new
                {
                    date = row.Date.ToString("yyyy-MM-dd"),
                    spend = DecimalString(row.Spend),
                    revenue = DecimalString(row.Revenue),
                    conversions = DecimalString(row.Conversions),
                }).ToList(),
            }).ToList(),
        };
        using var document = await PostAsync(
            "/internal/simulations/fit", payload, ct);
        var result = new List<FittedChannel>();
        foreach (var channel in document.RootElement
                     .GetProperty("channels").EnumerateArray())
        {
            result.Add(new FittedChannel(
                GetString(channel, "channel") ?? string.Empty,
                ParseCurve(channel.GetProperty("revenueModel")),
                ParseCurve(channel.GetProperty("conversionsModel")),
                GetString(channel, "confidence") ?? "low",
                GetStringArray(channel, "warnings")));
        }

        return result;
    }

    public async Task<AiProjectResult> ProjectAsync(
        string mode,
        decimal totalDailyBudget,
        IReadOnlyList<ProjectChannelInput> channels,
        CancellationToken ct)
    {
        var payload = new
        {
            modelVersion = SimulationModel.Version,
            mode,
            totalDailyBudget = DecimalString(totalDailyBudget),
            channels = channels.Select(channel => new
            {
                channel = channel.Channel,
                revenueModel = CurvePayload(channel.RevenueModel),
                conversionsModel = CurvePayload(channel.ConversionsModel),
                confidence = channel.Confidence,
                warnings = channel.Warnings,
                currentDailySpend = DecimalString(channel.CurrentDailySpend),
                recommendedMinDailySpend =
                    DecimalString(channel.RecommendedMinDailySpend),
                recommendedMaxDailySpend =
                    DecimalString(channel.RecommendedMaxDailySpend),
                hardMaxDailySpend = DecimalString(channel.HardMaxDailySpend),
                historicalMaxDailySpend =
                    DecimalString(channel.HistoricalMaxDailySpend),
                allocation = channel.Allocation is null
                    ? null
                    : DecimalString(channel.Allocation.Value),
            }).ToList(),
        };
        using var document = await PostAsync(
            "/internal/simulations/project", payload, ct);
        var root = document.RootElement;
        var channelResults = new List<ProjectChannelDto>();
        foreach (var channel in root.GetProperty("channels").EnumerateArray())
        {
            channelResults.Add(new ProjectChannelDto(
                GetString(channel, "channel") ?? string.Empty,
                GetString(channel, "dailySpend") ?? "0.00",
                GetString(channel, "projectedRevenue") ?? "0.00",
                GetString(channel, "projectedConversions") ?? "0",
                GetString(channel, "marginalRoas"),
                GetString(channel, "confidence") ?? "low",
                GetStringArray(channel, "reasons"),
                GetStringArray(channel, "warnings")));
        }

        var projected = root.GetProperty("projected");
        if (!root.TryGetProperty("modelBaseline", out var modelBaseline))
        {
            // Delta is only meaningful against the model-at-current
            // totals; never fabricate it from actuals.
            throw new SimulationUnavailableException(
                "ai-service simulator omitted modelBaseline");
        }

        return new AiProjectResult(
            channelResults,
            GetString(modelBaseline, "dailySpend") ?? "0.00",
            GetString(modelBaseline, "dailyRevenue") ?? "0.00",
            GetString(modelBaseline, "dailyConversions") ?? "0",
            GetString(modelBaseline, "blendedRoas"),
            GetString(projected, "dailyRevenue") ?? "0.00",
            GetString(projected, "dailyConversions") ?? "0",
            GetString(projected, "blendedRoas"),
            GetString(projected, "impactLowDailyRevenue") ?? "0.00",
            GetString(projected, "impactHighDailyRevenue") ?? "0.00",
            GetStringArray(root, "warnings"));
    }

    private async Task<JsonDocument> PostAsync(
        string path, object payload, CancellationToken ct)
    {
        var url = options.AiServiceBaseUrl.TrimEnd('/') + path;
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(payload, options: JsonOptions),
        };
        request.Headers.Add("X-AdPilot-Service-Token", options.ServiceToken);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SimulationUnavailableException(
                "ai-service simulator timed out");
        }
        catch (HttpRequestException ex)
        {
            throw new SimulationUnavailableException(
                "ai-service simulator unreachable", ex);
        }

        using (response)
        {
            JsonDocument document;
            try
            {
                document = await JsonDocument.ParseAsync(
                    await response.Content.ReadAsStreamAsync(ct),
                    cancellationToken: ct);
            }
            catch (JsonException ex)
            {
                throw new SimulationUnavailableException(
                    "ai-service simulator returned malformed JSON", ex);
            }

            if (response.IsSuccessStatusCode)
            {
                return document;
            }

            var code = GetString(document.RootElement, "code");
            var detail = GetString(document.RootElement, "detail");
            document.Dispose();
            if ((int)response.StatusCode == 400 && code is not null
                && code.StartsWith("simulation.", StringComparison.Ordinal))
            {
                throw new SimulationMathException(
                    code, detail ?? "Simulator math error.");
            }

            throw new SimulationUnavailableException(
                $"ai-service simulator returned {(int)response.StatusCode}");
        }
    }

    private static object CurvePayload(CurveModelDto model) => new
    {
        modelType = model.ModelType,
        a = model.A,
        b = model.B,
        r2 = model.R2,
        usableDays = model.UsableDays,
        excludedDays = model.ExcludedDays,
        residualSigma = model.ResidualSigma,
        confidence = model.Confidence,
    };

    private static CurveModelDto ParseCurve(JsonElement element) => new(
        GetString(element, "modelType") ?? "no_data",
        GetString(element, "a") ?? "0",
        GetString(element, "b") ?? "1",
        GetString(element, "r2"),
        element.TryGetProperty("usableDays", out var usable)
            && usable.TryGetInt32(out var usableDays)
            ? usableDays
            : 0,
        element.TryGetProperty("excludedDays", out var excluded)
            && excluded.TryGetInt32(out var excludedDays)
            ? excludedDays
            : 0,
        GetString(element, "residualSigma") ?? "0",
        GetString(element, "confidence") ?? "low");

    private static string DecimalString(decimal value) =>
        value.ToString(CultureInfo.InvariantCulture);

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static IReadOnlyList<string> GetStringArray(
        JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .ToList()
            : [];
}

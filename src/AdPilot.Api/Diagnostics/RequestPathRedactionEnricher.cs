using Serilog.Core;
using Serilog.Events;

namespace AdPilot.Api.Diagnostics;

/// <summary>
/// Serilog enricher rewriting RequestPath/Path properties through
/// LogRedaction, so an invitation accept token in the URL path never
/// reaches a log sink (T4). Runs on every event, after properties are
/// set, unlike diagnostic-context enrichment which Serilog's request
/// logging overwrites with the raw path.
/// </summary>
public sealed class RequestPathRedactionEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var name in new[] { "RequestPath", "Path" })
        {
            if (logEvent.Properties.TryGetValue(name, out var value)
                && value is ScalarValue { Value: string path })
            {
                logEvent.AddOrUpdateProperty(
                    propertyFactory.CreateProperty(name, LogRedaction.RedactPath(path)));
            }
        }
    }
}

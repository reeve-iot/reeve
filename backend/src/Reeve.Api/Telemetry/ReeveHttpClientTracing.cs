using OpenTelemetry.Instrumentation.Http;
using Reeve.Egress;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.Telemetry;

public static class ReeveHttpClientTracing
{
    public static void Configure(HttpClientTraceInstrumentationOptions options) =>
        options.EnrichWithHttpRequestMessage = EgressPathRedaction.ApplyToSpan;
}

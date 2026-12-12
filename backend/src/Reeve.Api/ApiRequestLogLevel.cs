using Microsoft.AspNetCore.Http;
using Serilog.Events;

namespace Reeve.Api;

internal static class ApiRequestLogLevel
{
    private const string DeviceOutcomeKey = "reeve.device-command-outcome";

    internal static void MarkDeviceOutcome(HttpContext context) => context.Items[DeviceOutcomeKey] = true;

    internal static LogEventLevel GetLevel(HttpContext context, double _, Exception? exception) =>
        IsExpectedFailure(context, exception)
            ? LogEventLevel.Warning
            : exception is null && ReadinessResponse.IsExpectedUnready(context)
            ? LogEventLevel.Information
            : context.Request.Path.StartsWithSegments("/health") || context.Request.Path.StartsWithSegments("/metrics")
            ? ProbeLevel(context, exception)
            : exception is not null || context.Response.StatusCode >= 500
                ? LogEventLevel.Error
                : LogEventLevel.Information;

    private static bool IsExpectedFailure(HttpContext context, Exception? exception) =>
        (context.Response.StatusCode == StatusCodes.Status503ServiceUnavailable
            && context.Response.Headers.ContainsKey("Retry-After")
            && exception is null)
        || (context.Response.StatusCode is StatusCodes.Status502BadGateway or StatusCodes.Status504GatewayTimeout
            && context.Items.ContainsKey(DeviceOutcomeKey)
            && exception is null);

    private static LogEventLevel ProbeLevel(HttpContext context, Exception? exception) =>
        exception is not null || context.Response.StatusCode >= 500
            ? LogEventLevel.Error
            : context.Response.StatusCode < 400
                ? LogEventLevel.Debug
                : LogEventLevel.Information;
}

namespace Reeve.Api.Telemetry;

public static class PrometheusScrapeGuard
{
    public const string EmptyScrapeBody =
        "# the OpenTelemetry Prometheus exporter produced no payload for this scrape\n";

    public static bool IsEmptyScrape(HttpResponse response) =>
        !response.HasStarted
        && response.StatusCode == StatusCodes.Status200OK
        && string.IsNullOrEmpty(response.ContentType);
}

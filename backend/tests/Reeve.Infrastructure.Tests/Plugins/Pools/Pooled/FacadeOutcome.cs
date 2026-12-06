using System.Text.Json;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed record FacadeOutcome(bool Failed, string Json)
{
    private const string ResultPrefix = "facade-result:";
    private const string ErrorPrefix = "facade-error:";

    public static IReadOnlyList<FacadeOutcome> Of(ProbeFile probe) =>
        probe.Lines()
            .Where(line => line.StartsWith(ResultPrefix, StringComparison.Ordinal) || line.StartsWith(ErrorPrefix, StringComparison.Ordinal))
            .Select(Parse)
            .ToList();

    public string? Field(string name)
    {
        using var document = JsonDocument.Parse(Json);
        return document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static FacadeOutcome Parse(string line) =>
        line.StartsWith(ResultPrefix, StringComparison.Ordinal)
            ? new FacadeOutcome(false, line[ResultPrefix.Length..])
            : new FacadeOutcome(true, line[ErrorPrefix.Length..]);
}

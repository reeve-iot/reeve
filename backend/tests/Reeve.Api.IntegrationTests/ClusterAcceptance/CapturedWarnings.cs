using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog.Core;
using Serilog.Events;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

public sealed class CapturedWarnings : ILogEventSink
{
    private const int Kept = 20_000;
    private readonly ConcurrentQueue<string> lines = new();

    public static void Install(IServiceCollection services)
    {
        services.TryAddSingleton<CapturedWarnings>();
        services.AddSingleton<ILogEventSink>(provider => provider.GetRequiredService<CapturedWarnings>());
    }

    public IReadOnlyList<string> Containing(params string[] fragments) =>
        [.. lines.Where(line => fragments.All(fragment => line.Contains(fragment, StringComparison.Ordinal)))];

    public void Emit(LogEvent logEvent)
    {
        if (logEvent.Level < LogEventLevel.Warning)
        {
            return;
        }

        lines.Enqueue($"{logEvent.Level}: {logEvent.RenderMessage()}");
        while (lines.Count > Kept && lines.TryDequeue(out _))
        {
        }
    }
}

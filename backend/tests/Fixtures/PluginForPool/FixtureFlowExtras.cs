using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.Configuration;

namespace PluginForPool;

public static class FixtureFlowStatics
{
    private static int _counter;

    public static ISettingsStoreAccess? KeptSettings { get; set; }

    public static int Counter => Volatile.Read(ref _counter);

    public static int Bump() => Interlocked.Increment(ref _counter);
}

internal static class FixtureFlowExtras
{
    private const string ProbeAnswer = "probe";
    private static readonly DateTimeOffset Stamp = new(2026, 5, 6, 7, 8, 9, TimeSpan.Zero);

    public static async Task<ConfigFlowResult?> RunAsync(
        string stepId,
        IReadOnlyDictionary<string, object?> answers,
        IPluginHostServices host,
        FixtureFlowLog log,
        CancellationToken cancellationToken)
    {
        switch (stepId)
        {
            case "bump":
                return new ConfigFlowResult.Retry(FixtureFlowStatics.Bump().ToString());
            case "process":
                return new ConfigFlowResult.Retry(Environment.ProcessId.ToString());
            case "keep-settings":
                FixtureFlowStatics.KeptSettings = host.TryGet<ISettingsStoreAccess>();
                return new ConfigFlowResult.Retry("kept");
            case "write-and-use-kept":
                await WriteAsync(host.TryGet<ISettingsStoreAccess>()!, "second-step", "second", cancellationToken);
                try
                {
                    await WriteAsync(FixtureFlowStatics.KeptSettings!, "kept-facade", "stale", cancellationToken);
                    return new ConfigFlowResult.Retry("kept-facade-worked");
                }
                catch (Exception exception)
                {
                    return new ConfigFlowResult.Retry(exception.GetType().Name);
                }

            case "write":
                await WriteAsync(host.TryGet<ISettingsStoreAccess>()!, (string)answers["key"]!, (string)answers["value"]!, cancellationToken);
                return new ConfigFlowResult.Retry("written");
            case "remember":
                log.Add($"remembered:{answers["value"]}");
                return new ConfigFlowResult.Retry("remembered");
            case "audit":
                await host.AuditSink.WriteAsync("fixture.audit", "fixture", null, null, null, cancellationToken);
                return new ConfigFlowResult.Retry("audited");
            case "audit-later":
                AuditLater(host, (string)answers[ProbeAnswer]!, (string)answers["gate"]!);
                return new ConfigFlowResult.Retry("detached");
            case "lease-and-feed":
                return new ConfigFlowResult.Retry($"ownership:{(host.TryGet<IPluginConnectionOwnership>() is null ? "none" : "present")};feed:{SubscribeFeed(host)}");
            case "park":
                FixtureProbe.Write((string)answers[ProbeAnswer]!, "parked");
                FixtureGates.WaitForFile((string)answers["gate"]!, FixtureGates.Bound, CancellationToken.None);
                return new ConfigFlowResult.Retry("released");
            case "park-then-write":
                var settings = host.TryGet<ISettingsStoreAccess>()!;
                FixtureProbe.Write((string)answers[ProbeAnswer]!, "parked");
                FixtureGates.WaitForFile((string)answers["gate"]!, FixtureGates.Bound, CancellationToken.None);
                try
                {
                    await WriteAsync(settings, "late", "late", CancellationToken.None);
                    FixtureProbe.Write((string)answers[ProbeAnswer]!, "late-write:worked");
                }
                catch (Exception exception)
                {
                    FixtureProbe.Write((string)answers[ProbeAnswer]!, $"late-write:{exception.GetType().Name}");
                }

                return new ConfigFlowResult.Retry("late");
            default:
                return null;
        }
    }

    private static void AuditLater(IPluginHostServices host, string probe, string gate) =>
        _ = Task.Run(
            async () =>
            {
                FixtureGates.WaitForFile(gate, FixtureGates.Bound, CancellationToken.None);
                try
                {
                    await host.AuditSink.WriteAsync("fixture.late-audit", "fixture", null, null, null, CancellationToken.None);
                    FixtureProbe.Write(probe, "late-audit:worked");
                }
                catch (Exception exception)
                {
                    FixtureProbe.Write(probe, $"late-audit:{exception.GetType().Name}");
                }
            },
            CancellationToken.None);

    private static Task WriteAsync(ISettingsStoreAccess settings, string key, string value, CancellationToken cancellationToken) =>
        settings.WithSettingsStoreAsync((store, token) => store.SaveValueAsync("integration", key, value, Stamp, token), cancellationToken);

    private static string SubscribeFeed(IPluginHostServices host)
    {
        if (host.TryGet<IDeviceReadAccess>() is not { } read)
        {
            return "no-read";
        }

        try
        {
            read.StateFeed.Subscribe((_, _) => Task.CompletedTask);
            return "subscribed";
        }
        catch (Exception exception)
        {
            return $"{exception.GetType().Name}:{exception.Message}";
        }
    }
}

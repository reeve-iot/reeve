using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Hosting;
using Reeve.Api.IntegrationTests.ClusterAcceptance;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Cluster.Units;

namespace Reeve.Api.IntegrationTests;

internal static class UnitKinds
{
    public static void Remove(IServiceCollection services, Func<string, bool> which)
    {
        var kinds = services
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<ReeveUnitKind>()
            .Select(kind => kind.Kind)
            .Where(which)
            .ToHashSet(StringComparer.Ordinal);

        var removedFromLibrary = new HashSet<string>(StringComparer.Ordinal);
        foreach (var descriptor in services.ToList())
        {
            var instance = descriptor.ImplementationInstance;
            if (instance is ReeveUnitKind registered && kinds.Contains(registered.Kind))
            {
                services.Remove(descriptor);
            }
            else if (instance is not null
                && instance.GetType().Name == "UnitKind"
                && instance.GetType().GetProperty("Kind")?.GetValue(instance) is string libraryKind
                && kinds.Contains(libraryKind))
            {
                services.Remove(descriptor);
                removedFromLibrary.Add(libraryKind);
            }
        }

        if (!removedFromLibrary.SetEquals(kinds))
        {
            throw new InvalidOperationException(
                "The library's record of these unit kinds was not found: " + string.Join(", ", kinds.Except(removedFromLibrary)));
        }
    }

    public static async Task<IServiceProvider> WaitForHolderAsync(IReadOnlyCollection<IServiceProvider> hosts, string kind)
    {
        IServiceProvider? holder = null;
        try
        {
            await Waits.UntilAsync(
                () =>
                {
                    var holding = hosts.Where(host => host.GetRequiredService<HeldUnitKinds>().Snapshot().Contains(kind)).ToArray();
                    holder = holding.Length == 1 ? holding[0] : null;
                    return holder is not null;
                },
                $"one host holds {kind}");
        }
        catch (TimeoutException timeout)
        {
            var held = hosts.Select((host, index) => $"host {index + 1} of {hosts.Count}: [{string.Join(", ", host.GetRequiredService<HeldUnitKinds>().Snapshot())}]");
            throw new TimeoutException($"{timeout.Message} Held kinds per asked host: {string.Join("; ", held)}", timeout);
        }

        return holder!;
    }

    public static void NeverRebalance(IWebHostBuilder builder) =>
        builder.UseSetting("Cluster:StabilisationWindow", "1.00:00:00");
}

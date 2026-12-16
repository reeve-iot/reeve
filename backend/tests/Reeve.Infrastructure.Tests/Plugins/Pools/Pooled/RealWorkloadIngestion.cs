using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;

namespace Reeve.Infrastructure.Tests.Plugins.Pools.Pooled;

internal sealed class RealWorkloadIngestion : IAsyncDisposable
{
    public RealWorkloadIngestion(Guid workloadInstanceId, Guid pluginInstanceId, string pluginTypeId)
    {
        WorkloadInstanceId = workloadInstanceId;
        var clock = Substitute.For<ISystemClock>();
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.GetByIdAsync(workloadInstanceId, Arg.Any<CancellationToken>())
            .Returns(WorkloadInstance.Create(workloadInstanceId, pluginInstanceId, pluginTypeId, "wl-1", DateTimeOffset.UnixEpoch));
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddSingleton(IngestViewCaching.Standalone(clock));
        services.AddScoped(_ => repository);
        Resolver = new WorkloadDeviceIngestionResolver(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new InfrastructureDeviceStateFeed(NullLogger<InfrastructureDeviceStateFeed>.Instance),
            new InfrastructureTypedDeviceStateFeed(NullLogger<InfrastructureTypedDeviceStateFeed>.Instance),
            new InfrastructureDeviceEventFeed(NullLogger<InfrastructureDeviceEventFeed>.Instance),
            clock,
            NullLoggerFactory.Instance,
            new PluginDeviceOwnershipIndex());
    }

    public Guid WorkloadInstanceId { get; }

    public WorkloadDeviceIngestionResolver Resolver { get; }

    public async ValueTask<bool> ResolvesAsync() => await Resolver.ResolveTargetAsync(WorkloadInstanceId) is not null;

    public ValueTask DisposeAsync() => Resolver.DisposeAsync();
}

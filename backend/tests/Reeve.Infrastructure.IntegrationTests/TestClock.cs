using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class TestClock(DateTimeOffset utcNow) : ISystemClock, IWorkloadClock
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;
}

using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Workloads.Abstractions;
using Xunit;
using Xunit.Sdk;
using Xunit.v3;

[assembly: Parallelization(Mode = ParallelMode.None)]

namespace Reeve.Infrastructure.IntegrationTests;

internal sealed class TestClock(DateTimeOffset utcNow) : ISystemClock, IWorkloadClock
{
    public DateTimeOffset UtcNow { get; set; } = utcNow;
}

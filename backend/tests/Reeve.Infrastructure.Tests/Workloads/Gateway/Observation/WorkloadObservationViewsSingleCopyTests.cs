using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Workloads.Gateway;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Reeve.PluginAbstractions;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workloads.Gateway.Observation;

public sealed class WorkloadObservationViewsSingleCopyTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Instance = Guid.NewGuid();

    private static WorkloadObservationViews ViewsOf(Func<Guid, bool> singleCopy)
    {
        var repository = Substitute.For<IWorkloadInstanceRepository>();
        repository.ListByPluginInstanceAsync(Owner, Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<WorkloadInstance>>(
            [WorkloadInstance.Create(Instance, Owner, "acme/adapter", "wl-1", DateTimeOffset.UnixEpoch)]));
        var services = new ServiceCollection();
        services.AddScoped(_ => repository);
        var sessions = Substitute.For<IWorkloadSessionRegistry>();
        sessions.GetLocalityAsync(Instance, Arg.Any<CancellationToken>()).Returns(WorkloadSessionLocality.Remote);
        return new WorkloadObservationViews(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), ObservationReplicationTestMode.Create(true), sessions,
            () => Substitute.For<IObservationReaderViews>(), Substitute.For<IObservationViewStore>(),
            new ObservationLocalSessions(TimeProvider.System), TimeProvider.System, NullLogger<WorkloadObservationViews>.Instance, singleCopy);
    }

    [Theory]
    [InlineData(true, ObservationAvailability.Local)]
    [InlineData(false, ObservationAvailability.Unavailable)]
    public async Task A_view_of_an_owner_answers_with_the_single_copy_question_it_was_given(bool singleCopy, ObservationAvailability expected)
    {
        var views = ViewsOf(owner => owner == Owner && singleCopy);

        var freshness = await views.For(Owner).GetFreshnessAsync(Instance);

        freshness.Availability.Should().Be(expected);
    }
}

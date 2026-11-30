using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Infrastructure.Devices.ModelChanges;

namespace Reeve.Infrastructure.Tests.Devices.ModelChanges;

public sealed class CollapseWithRehomeTests
{
    private static readonly Guid Source = Guid.NewGuid();
    private static readonly Guid Target = Guid.NewGuid();

    private static CollapseRequest Request() => new(Guid.NewGuid(), "strip",
        [new CollapseReplacement("plug-a", null, null, "strip", 1), new CollapseReplacement("plug-b", "ch-0", 0, "strip", 2)], ["plug-c"]);

    [Fact]
    public async Task A_collapse_that_rides_on_a_re_home_is_queued_once_as_a_job_for_the_reporting_source()
    {
        var jobs = Substitute.For<IDeviceModelJobStore>();
        var request = Request();
        string? options = null;
        jobs.When(store => store.EnqueueCollapseInTransactionAsync(Source, Target, Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => options = call.ArgAt<string>(2));

        var deferred = await CollapseWithRehome.QueueAsync(jobs, request, Source, Target, CancellationToken.None);

        await jobs.Received(1).EnqueueCollapseInTransactionAsync(Source, Target, Arg.Any<string>(), Arg.Any<CancellationToken>());
        CollapseWithRehome.ReadRequest(options!).Should().BeEquivalentTo(request, "the job carries everything the collapse needs");
        deferred.Should().NotBeNull();
        deferred!.ReportingDeviceId.Should().Be(Target);
        deferred.ReplacedSourceIds.Should().BeEquivalentTo("plug-a", "plug-b", "plug-c");
    }

    [Fact]
    public async Task A_re_home_without_a_collapse_queues_nothing()
    {
        var jobs = Substitute.For<IDeviceModelJobStore>();

        var deferred = await CollapseWithRehome.QueueAsync(jobs, null, Source, Target, CancellationToken.None);

        deferred.Should().BeNull();
        await jobs.DidNotReceiveWithAnyArgs().EnqueueCollapseInTransactionAsync(default, default, default!, default);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("not json")]
    public void A_job_whose_options_hold_no_collapse_reads_as_none(string options)
    {
        CollapseWithRehome.ReadRequest(options).Should().BeNull();
    }
}

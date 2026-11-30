using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Helpers;
using Reeve.Cluster;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperDeviceRenameHandlerTests
{
    private readonly HelperGraphTestState _graph = new();
    private readonly IHelperEvaluationQueue _queue = Substitute.For<IHelperEvaluationQueue>();
    private readonly Guid _kitchenHelper = Guid.NewGuid();
    private readonly Guid _counterHelper = Guid.NewGuid();

    public HelperDeviceRenameHandlerTests()
    {
        _graph.SetDependencies(_kitchenHelper, new HashSet<string> { "device:kitchen:temperature" });
        _graph.SetDependencies(_counterHelper, new HashSet<string> { "device:kitchen_counter:power" });
    }

    private HelperDeviceRenameHandler CreateHandler() => new(
        _graph.Scopes,
        _graph.View,
        _queue,
        new TestClock(new DateTimeOffset(2026, 9, 23, 12, 0, 0, TimeSpan.Zero)),
        NullLogger<HelperDeviceRenameHandler>.Instance);

    [Fact]
    public void A_rename_wakes_only_helpers_registered_under_the_old_name()
    {
        CreateHandler().OnDeviceRenamed("kitchen", "kitchen_sensor");

        _queue.Received(1).Enqueue(Arg.Is<HelperEvaluationRequest>(r => r.HelperId == _kitchenHelper));
        _queue.DidNotReceive().Enqueue(Arg.Is<HelperEvaluationRequest>(r => r.HelperId == _counterHelper));
    }

    [Fact]
    public void A_rename_back_to_the_same_name_wakes_nothing()
    {
        CreateHandler().OnDeviceRenamed("kitchen", "kitchen");

        _queue.DidNotReceiveWithAnyArgs().Enqueue(default!);
    }
}

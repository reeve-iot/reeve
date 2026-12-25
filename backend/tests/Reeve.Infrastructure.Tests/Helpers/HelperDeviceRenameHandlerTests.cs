using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Infrastructure.Helpers;
using Xunit;

namespace Reeve.Infrastructure.Tests.Helpers;

public sealed class HelperDeviceRenameHandlerTests
{
    private readonly HelperGraphTestState _graph = new();
    private readonly RecordingHelperRequests _requests = new();
    private readonly Guid _kitchenHelper = Guid.NewGuid();
    private readonly Guid _counterHelper = Guid.NewGuid();

    public HelperDeviceRenameHandlerTests()
    {
        _graph.SetDependencies(_kitchenHelper, new HashSet<string> { "device:kitchen:temperature" });
        _graph.SetDependencies(_counterHelper, new HashSet<string> { "device:kitchen_counter:power" });
    }

    private HelperDeviceRenameHandler CreateHandler() => new(
        _graph.Graphs,
        _requests,
        NullLogger<HelperDeviceRenameHandler>.Instance);

    [Fact]
    public void A_rename_wakes_only_helpers_registered_under_the_old_name()
    {
        CreateHandler().OnDeviceRenamed("kitchen", "kitchen_sensor");

        _requests.Requested.Should().Equal(_kitchenHelper);
    }

    [Fact]
    public void A_rename_back_to_the_same_name_wakes_nothing()
    {
        CreateHandler().OnDeviceRenamed("kitchen", "kitchen");

        _requests.Requested.Should().BeEmpty();
    }
}

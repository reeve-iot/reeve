using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Reeve.Infrastructure.Workflows.Grains;
using Xunit;

namespace Reeve.Infrastructure.Tests.Workflows.Grains;

public sealed class WorkflowRunRefusalSerializationTests
{
    [Fact]
    public void A_caller_on_another_silo_reads_which_block_of_which_version_is_missing()
    {
        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer>();
        var version = Guid.NewGuid();
        Exception refused = new WorkflowBlocksNotRegisteredYetException(Guid.NewGuid(), version, "Block 'lamp.toggle' is unknown.");

        var received = serializer.Deserialize<Exception>(serializer.SerializeToArray(refused));

        received.Should().BeOfType<WorkflowBlocksNotRegisteredYetException>()
            .Which.Message.Should().Contain(version.ToString()).And.Contain("lamp.toggle");
    }
}

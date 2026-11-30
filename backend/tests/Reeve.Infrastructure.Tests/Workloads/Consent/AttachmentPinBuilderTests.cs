using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Infrastructure.Tests.Workloads.Consent;

public sealed class AttachmentPinBuilderTests
{
    [Fact]
    public async Task Pins_name_the_consented_attachments_in_declared_order()
    {
        var pins = await new AttachmentPinBuilder().PinsAsync(
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["controller"] = ["net-b", "net-a"],
                ["sidecar"] = [],
            },
            CancellationToken.None);

        pins.Should().ContainSingle().Which.Key.Should().Be("controller", "a workload with no consented names has nothing to pin");
        pins["controller"].Should().BeEquivalentTo(new
        {
            Mode = WorkloadNetworkMode.OperatorNetwork,
            AttachmentNames = new[] { "net-b", "net-a" },
        }, options => options.WithStrictOrdering());
    }
}

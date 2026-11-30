using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Automations;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Infrastructure.Devices.ModelFindings;
using Reeve.Infrastructure.Tests.Devices.ModelFindings;

namespace Reeve.Infrastructure.Tests.Devices.ModelFindings;

public sealed class DeviceModelRevalidatorPostSaveTests
{
    [Fact]
    public async Task Failed_object_scan_does_not_fail_the_already_saved_operation()
    {
        var source = Substitute.For<IDeviceReferenceSource>();
        source.ObjectType.Returns("automation");
        source.ReadForObjectAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<DeviceReference>>>(_ => throw new InvalidOperationException("scan failed"));
        var revalidator = new DeviceModelRevalidator(Substitute.For<IDeviceModelFindingStore>(), [source], Substitute.For<ISystemClock>(), Substitute.For<IDeviceModelFindingDeltaNotifier>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<DeviceModelRevalidator>.Instance, NSubstitute.Substitute.For<Reeve.Application.Devices.ModelFindings.IDeviceModelAlerts>());

        var act = () => revalidator.RevalidateObjectAsync("automation", Guid.NewGuid(), [], CancellationToken.None);

        await act.Should().NotThrowAsync();
    }
}

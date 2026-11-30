using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Devices;
using Reeve.Application.Workloads;
using Reeve.Contracts.Devices;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class DeviceRemovalNoticesControllerTests
{
    private static readonly Guid Id = Guid.NewGuid();
    private static readonly IReadOnlyList<SourceRemovalNoticeDto> Notices = [new("Matter", "Leaves the Matter fabric.")];

    private readonly ILogicalDeviceService devices = Substitute.For<ILogicalDeviceService>();

    private LogicalDevicesController Logical() => new(devices);

    private PhysicalDevicesController Physical() => new(
        Substitute.For<IPhysicalDeviceService>(), Substitute.For<ISourceTargetedCommandDispatcher>(), devices,
        Substitute.For<IWorkloadObservationDiagnostics>(), Substitute.For<IAuthorizationService>());

    [Fact]
    public async Task A_logical_device_answers_with_the_notices_of_its_sources()
    {
        devices.GetRemovalNoticesAsync(Id, Arg.Any<CancellationToken>()).Returns(Notices);

        var result = await Logical().GetRemovalNotices(Id, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(Notices);
    }

    [Fact]
    public async Task A_physical_source_answers_with_its_own_notices()
    {
        devices.GetSourceRemovalNoticesAsync(Id, Arg.Any<CancellationToken>()).Returns(Notices);

        var result = await Physical().GetRemovalNotices(Id, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(Notices);
    }

    [Fact]
    public async Task A_logical_device_the_caller_may_not_read_or_that_does_not_exist_is_not_found()
    {
        devices.GetRemovalNoticesAsync(Id, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<SourceRemovalNoticeDto>>(_ => throw new LogicalDeviceNotFoundException(Id));

        var result = await Logical().GetRemovalNotices(Id, CancellationToken.None);

        StatusOf(result.Result).Should().Be(StatusCodes.Status404NotFound);
    }

    [Theory]
    [MemberData(nameof(MissingSources))]
    public async Task A_source_that_is_unknown_or_on_a_device_the_caller_may_not_read_is_not_found(Exception refusal)
    {
        devices.GetSourceRemovalNoticesAsync(Id, Arg.Any<CancellationToken>()).Returns<IReadOnlyList<SourceRemovalNoticeDto>>(_ => throw refusal);

        var result = await Physical().GetRemovalNotices(Id, CancellationToken.None);

        StatusOf(result.Result).Should().Be(StatusCodes.Status404NotFound);
    }

    public static TheoryData<Exception> MissingSources => new()
    {
        new DeviceSourceNotFoundException(Guid.Empty, Id),
        new LogicalDeviceNotFoundException(Id),
    };

    private static int? StatusOf(IActionResult? result) => (result as ObjectResult)?.StatusCode;
}

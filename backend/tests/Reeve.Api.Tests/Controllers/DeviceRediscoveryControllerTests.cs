using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelChanges;
using Reeve.Contracts.Devices;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class DeviceRediscoveryControllerTests
{
    private static readonly Guid SourceId = Guid.NewGuid();

    [Fact]
    public async Task Start_answers_202_with_the_job_and_where_to_poll_it()
    {
        var job = Job("queued");
        var (controller, service) = Create();
        service.StartAsync(SourceId, Arg.Any<RediscoverRequest>(), Arg.Any<CancellationToken>()).Returns(job);

        var result = await controller.Start(SourceId, new RediscoverRequest(Interview: true), CancellationToken.None);

        var accepted = result.Result.Should().BeOfType<AcceptedResult>().Subject;
        accepted.Value.Should().Be(job);
        accepted.Location.Should().Be($"/api/devices/sources/{SourceId}/rediscover/{job.Id}");
        await service.Received(1).StartAsync(SourceId, Arg.Is<RediscoverRequest>(r => r.Interview && !r.IncludeHistory), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_without_a_body_uses_default_options()
    {
        var (controller, service) = Create();
        service.StartAsync(SourceId, Arg.Any<RediscoverRequest>(), Arg.Any<CancellationToken>()).Returns(Job("queued"));

        await controller.Start(SourceId, null, CancellationToken.None);

        await service.Received(1).StartAsync(SourceId, new RediscoverRequest(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Start_maps_each_refusal_to_its_status(Exception refusal, int status)
    {
        var (controller, service) = Create();
        service.StartAsync(SourceId, Arg.Any<RediscoverRequest>(), Arg.Any<CancellationToken>())
            .Returns<RediscoveryJobResponse>(_ => throw refusal);

        var result = await controller.Start(SourceId, null, CancellationToken.None);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(status);
    }

    public static TheoryData<Exception, int> Refusals => new()
    {
        { new LogicalDeviceForbiddenException(Guid.Empty, Guid.NewGuid()), StatusCodes.Status403Forbidden },
        { new DeviceSourceNotFoundException(Guid.Empty, SourceId), StatusCodes.Status404NotFound },
        { new RedescribeNotSupportedException(SourceId), StatusCodes.Status422UnprocessableEntity },
    };

    [Fact]
    public async Task Get_returns_the_job()
    {
        var job = Job("applied");
        var (controller, service) = Create();
        service.GetAsync(SourceId, job.Id, Arg.Any<CancellationToken>()).Returns(job);

        var result = await controller.Get(SourceId, job.Id, CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().Be(job);
    }

    [Fact]
    public async Task Get_answers_404_for_a_job_the_service_does_not_find()
    {
        var (controller, service) = Create();
        service.GetAsync(SourceId, Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns((RediscoveryJobResponse?)null);

        var result = await controller.Get(SourceId, Guid.NewGuid(), CancellationToken.None);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task Get_answers_403_for_a_caller_without_the_permission()
    {
        var (controller, service) = Create();
        service.GetAsync(SourceId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns<RediscoveryJobResponse?>(_ => throw new LogicalDeviceForbiddenException(Guid.Empty, Guid.NewGuid()));

        var result = await controller.Get(SourceId, Guid.NewGuid(), CancellationToken.None);

        result.Result.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    private static RediscoveryJobResponse Job(string state) => new(Guid.NewGuid(), SourceId, state, null, null, null,
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddMinutes(2));

    private static (DeviceRediscoveryController Controller, IDeviceRediscoveryService Service) Create()
    {
        var service = Substitute.For<IDeviceRediscoveryService>();
        return (new DeviceRediscoveryController(service) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } }, service);
    }
}

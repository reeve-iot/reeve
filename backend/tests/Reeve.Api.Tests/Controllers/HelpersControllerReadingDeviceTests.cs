using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class HelpersControllerReadingDeviceTests
{
    private static readonly Guid DeviceId = Guid.Parse("33333333-0000-0000-0000-000000000001");
    private readonly IHelperService service = Substitute.For<IHelperService>();

    private HelpersController Controller()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        var accessContexts = new DeviceAccessContextProvider(
            Substitute.For<IConfigView<AccessState>>(),
            authorization,
            Substitute.For<ICurrentUserAccessor>(),
            Substitute.For<IFeatureConfig<HomeConfig>>(),
            NullLogger<DeviceAccessContextProvider>.Instance);
        return new(service, Substitute.For<IHelperExpressionPreviewService>(), authorization, accessContexts, Substitute.For<ISystemClock>());
    }

    [Fact]
    public async Task A_caller_who_cannot_view_the_device_is_told_of_no_helper()
    {
        var controller = Controller();
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };

        var answer = await controller.ListReadingDevice(DeviceId, CancellationToken.None);

        answer.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeAssignableTo<IEnumerable<HelperDto>>()
            .Which.Should().BeEmpty();
        await service.DidNotReceiveWithAnyArgs().ListReadingDeviceAsync(default, default);
    }
}

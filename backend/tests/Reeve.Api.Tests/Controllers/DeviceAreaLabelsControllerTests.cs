using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application;
using Reeve.Application.Devices;
using Reeve.Contracts;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class DeviceAreaLabelsControllerTests
{
    private readonly IDeviceAreaLabelService labels = Substitute.For<IDeviceAreaLabelService>();

    private DeviceAreaLabelsController Controller() => new(labels)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection().BuildServiceProvider(),
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString())], "test")),
            },
        },
    };

    private static readonly SetDeviceAreaLabelRequest Request = new("Area 11001", "Kitchen");

    private async Task<int?> SetRefusedWithAsync(Exception refusal)
    {
        labels.SetAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<SetDeviceAreaLabelRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<DeviceAreaLabelsResponse>(refusal));

        var result = await Controller().Set(Guid.NewGuid(), Request, CancellationToken.None);

        return (result.Result as ObjectResult)?.StatusCode;
    }

    [Fact]
    public async Task A_caller_without_the_manage_permission_is_forbidden()
        => (await SetRefusedWithAsync(new UnauthorizedAccessException("devices.manage"))).Should().Be(StatusCodes.Status403Forbidden);

    [Fact]
    public async Task An_unknown_device_is_not_found()
        => (await SetRefusedWithAsync(new DeviceNotFoundException(Guid.NewGuid()))).Should().Be(StatusCodes.Status404NotFound);

    [Fact]
    public async Task A_name_the_store_refuses_is_a_bad_request()
        => (await SetRefusedWithAsync(new ArgumentException("Value must be 1 to 200 characters."))).Should().Be(StatusCodes.Status400BadRequest);

    [Fact]
    public async Task Two_admins_naming_the_same_area_at_once_is_a_conflict()
        => (await SetRefusedWithAsync(new DuplicateResourceException("again"))).Should().Be(StatusCodes.Status409Conflict);

    [Fact]
    public async Task Reading_a_device_the_caller_may_not_view_is_not_found()
    {
        labels.GetAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<DeviceAreaLabelsResponse>(new DeviceNotFoundException(Guid.NewGuid())));

        var result = await Controller().Get(Guid.NewGuid(), CancellationToken.None);

        (result.Result as ObjectResult)?.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }
}

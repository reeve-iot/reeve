using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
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
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Devices;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class HelpersControllerExpressionReadsTests
{
    private static readonly Guid UserId = Guid.Parse("77777777-0000-0000-0000-000000000000");
    private static readonly Guid HiddenDeviceId = Guid.Parse("77777777-0000-0000-0000-000000000001");
    private const string Body = "${device.abc.light.isOn}";
    private readonly IHelperService service = Substitute.For<IHelperService>();
    private readonly IHelperExpressionPreviewService preview = Substitute.For<IHelperExpressionPreviewService>();

    private HelpersController Controller()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.FilterDevicesWithinPatScopeAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlySet<Guid>>(call.Arg<IReadOnlyCollection<Guid>>().ToHashSet()));
        var access = Substitute.For<IConfigView<AccessState>>();
        access.Current.Returns(AccessState.Build(new AccessRows(
            [(UserId, UserStatus.Active)], [(UserId, PermissionCodes.DevicesView)],
            [(UserId, HiddenDeviceId, DeviceAccessOverrideMode.Hidden)], [], [])));
        var home = Substitute.For<IFeatureConfig<HomeConfig>>();
        home.TryGet().Returns(new HomeConfig("Home", null, null, 100, "UTC", null, null));
        var accessContexts = new DeviceAccessContextProvider(
            access, authorization, Substitute.For<ICurrentUserAccessor>(), home, NullLogger<DeviceAccessContextProvider>.Instance);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test"));
        return new(service, preview, authorization, accessContexts, Substitute.For<ISystemClock>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } },
        };
    }

    private static object? Refusal(IConvertToActionResult answer) => ((ObjectResult)answer.Convert()).Value;

    private static HelperExpressionReads Reads(bool exists) =>
        exists ? new HelperExpressionReads.Devices([HiddenDeviceId]) : new HelperExpressionReads.UnknownId();

    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("preview")]
    public async Task A_hidden_device_and_an_id_that_leads_nowhere_are_refused_alike_on_every_save_path(string path)
    {
        var answers = new List<object?>();
        foreach (var exists in new[] { true, false })
        {
            service.ReadsOfExpressionAsync(Body, Arg.Any<CancellationToken>()).Returns(Reads(exists));
            var controller = Controller();
            answers.Add(path switch
            {
                "create" => Refusal(await controller.Create(
                    new CreateHelperRequest("ExpressionDerived", "a", "A", "", "{}", null, Body, 100, "Boolean"),
                    CancellationToken.None)),
                "update" => Refusal(await controller.Update(
                    Guid.NewGuid(), new UpdateHelperRequest("A", "{}", Body), CancellationToken.None)),
                "preview" => Refusal(await controller.PreviewExpression(
                    new PreviewHelperExpressionRequest(Body), CancellationToken.None)),
                _ => throw new ArgumentOutOfRangeException(nameof(path), path, null),
            });
        }

        answers[0].Should().BeOfType<HelperErrorResponse>().And.Be(answers[1]);
        service.ReceivedCalls().Select(call => call.GetMethodInfo().Name).Distinct().Should().BeSubsetOf(
            [nameof(IHelperService.ReadsOfExpressionAsync), nameof(IHelperService.GetAsync)]);
        preview.ReceivedCalls().Should().BeEmpty();
    }

    private static readonly Guid HelperId = Guid.Parse("77777777-0000-0000-0000-000000000002");

    private void Stored(string body, bool deviceExists)
    {
        service.GetAsync(HelperId, Arg.Any<CancellationToken>()).Returns(new HelperDto(
            HelperId, "ExpressionDerived", "a", "A", "null", "{}", null, default, default, body));
        service.ReadsOfExpressionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Reads(deviceExists));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_helper_whose_stored_expression_is_sent_unchanged_can_be_renamed_and_the_text_is_not_written(bool deviceExists)
    {
        Stored(Body, deviceExists);

        var answer = await Controller().Update(HelperId, new UpdateHelperRequest("Renamed", "{}", $" {Body}\n"), CancellationToken.None);

        answer.Result.Should().BeOfType<OkObjectResult>();
        await service.Received(1).UpdateAsync(
            HelperId,
            Arg.Is<HelperUpdateInput>(input => input.DisplayName == "Renamed" && input.ExpressionBody == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_result_type_sent_with_the_unchanged_expression_is_checked_and_refused_alike()
    {
        var answers = new List<object?>();
        foreach (var exists in new[] { true, false })
        {
            Stored(Body, exists);
            answers.Add(Refusal(await Controller().Update(
                HelperId, new UpdateHelperRequest("A", "{}", Body, ResultType: "Boolean"), CancellationToken.None)));
        }

        answers[0].Should().BeOfType<HelperErrorResponse>().And.Be(answers[1]);
        await service.DidNotReceiveWithAnyArgs().UpdateAsync(default, default!, default);
    }

    [Fact]
    public async Task A_changed_expression_that_reads_an_id_leading_nowhere_is_refused()
    {
        Stored("${device.abc.sensor.temperature}", deviceExists: false);

        var answer = await Controller().Update(HelperId, new UpdateHelperRequest("A", "{}", Body), CancellationToken.None);

        answer.Result.Should().BeOfType<BadRequestObjectResult>();
        await service.DidNotReceiveWithAnyArgs().UpdateAsync(default, default!, default);
    }
}

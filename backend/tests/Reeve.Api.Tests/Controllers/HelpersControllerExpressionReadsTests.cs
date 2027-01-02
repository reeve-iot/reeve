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

    public HelpersControllerExpressionReadsTests()
    {
        service.StoreExpressionAsync(Arg.Any<string>(), Arg.Any<HelperDeviceVisibility>(), Arg.Any<CancellationToken>())
            .Returns(call => new HelperExpressionStorage.Stored(call.Arg<string>()));
    }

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
            [nameof(IHelperService.StoreExpressionAsync), nameof(IHelperService.ReadsOfExpressionAsync), nameof(IHelperService.GetAsync)]);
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

    private void Storing(string sent, HelperExpressionStorage storage) =>
        service.StoreExpressionAsync(sent, Arg.Any<HelperDeviceVisibility>(), Arg.Any<CancellationToken>()).Returns(storage);

    [Fact]
    public async Task The_names_a_caller_may_use_are_those_of_the_devices_they_can_view()
    {
        var other = Guid.NewGuid();
        IReadOnlySet<Guid>? shown = null;
        service.StoreExpressionAsync(Body, Arg.Any<HelperDeviceVisibility>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                shown = await call.Arg<HelperDeviceVisibility>()([HiddenDeviceId, other], CancellationToken.None);
                return (HelperExpressionStorage)new HelperExpressionStorage.Refused(
                    new HelperNamedReference("abc", null), HelperNameFault.None);
            });

        var answer = await Controller().PreviewExpression(new PreviewHelperExpressionRequest(Body), CancellationToken.None);

        shown.Should().BeEquivalentTo([other]);
        var answered = answer.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PreviewHelperExpressionResponse>().Subject;
        answered.Ok.Should().BeFalse();
        answered.Error!.Message.Should().Be("No device is named 'abc'.");
        preview.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task A_preview_gives_positions_in_the_typed_text()
    {
        Storing(Body, new HelperExpressionStorage.Stored("${device.def.light.isOn}", [new HelperReplacedText(9, 1, 3)]));
        service.ReadsOfExpressionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new HelperExpressionReads.Devices([]));
        preview.PreviewAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new HelperExpressionPreviewResult(false, null, null, new("broken", 20, null)));

        var answer = await Controller().PreviewExpression(new PreviewHelperExpressionRequest(Body), CancellationToken.None);

        var answered = answer.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PreviewHelperExpressionResponse>().Subject;
        answered.Error!.Position.Should().Be(18);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(null)]
    public async Task A_preview_of_an_unknown_name_points_where_the_name_starts_if_it_is_known(int? start)
    {
        Storing(Body, new HelperExpressionStorage.Refused(new HelperNamedReference("abc", null), HelperNameFault.None, start));

        var answer = await Controller().PreviewExpression(new PreviewHelperExpressionRequest(Body), CancellationToken.None);

        answer.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<PreviewHelperExpressionResponse>()
            .Which.Error!.Position.Should().Be(start);
    }

    [Fact]
    public async Task An_update_is_saved_and_checked_in_the_stored_form()
    {
        Stored("${device.abc.sensor.temperature}", deviceExists: true);
        Storing(Body, new HelperExpressionStorage.Stored("${device.def.light.isOn}"));
        service.ReadsOfExpressionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new HelperExpressionReads.Devices([]));

        await Controller().Update(HelperId, new UpdateHelperRequest("A", "{}", Body), CancellationToken.None);

        await service.Received(1).ReadsOfExpressionAsync("${device.def.light.isOn}", Arg.Any<CancellationToken>());
        await service.Received(1).UpdateAsync(
            HelperId,
            Arg.Is<HelperUpdateInput>(input => input.ExpressionBody == "${device.def.light.isOn}"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_expression_whose_stored_form_is_the_stored_one_is_not_written()
    {
        Stored("${device.def.light.isOn}", deviceExists: false);
        Storing(Body, new HelperExpressionStorage.Stored("${device.def.light.isOn}"));

        await Controller().Update(HelperId, new UpdateHelperRequest("A", "{}", Body), CancellationToken.None);

        await service.Received(1).UpdateAsync(
            HelperId, Arg.Is<HelperUpdateInput>(input => input.ExpressionBody == null), Arg.Any<CancellationToken>());
    }
}

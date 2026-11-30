using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Helpers;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class HelpersControllerTypeChangeTests
{
    private static readonly Guid HelperId = Guid.Parse("22222222-0000-0000-0000-000000000001");
    private readonly IHelperService service = Substitute.For<IHelperService>();

    private HelpersController Controller()
    {
        var authorization = Substitute.For<IAuthorizationService>();
        var accessContexts = new DeviceAccessContextProvider(
            Substitute.For<IConfigView<AccessState>>(),
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new AuthorizationCacheOptions()),
            new AuthorizationCacheClock(TimeProvider.System),
            authorization,
            Substitute.For<ICurrentUserAccessor>(),
            Substitute.For<IFeatureConfig<HomeConfig>>(),
            NullLogger<DeviceAccessContextProvider>.Instance);
        return new(service, Substitute.For<IHelperExpressionPreviewService>(), authorization, accessContexts, Substitute.For<ISystemClock>());
    }

    [Fact]
    public async Task A_refused_type_change_is_a_conflict_that_lists_every_blocker()
    {
        HelperTypeChangeBlocker[] blockers =
        [
            new(HelperTypeChangeBlocker.UnfinishedRun, "Heating (version 3, current)", "2 unfinished run(s)"),
            new(HelperTypeChangeBlocker.SetHelperValueNode, "Reset (version 1, draft)", "A node names the helper."),
        ];
        service.UpdateAsync(HelperId, Arg.Any<HelperUpdateInput>(), Arg.Any<CancellationToken>())
            .Returns<HelperDto>(_ => throw new HelperTypeChangeRefusedDomainException("held up", blockers));

        var result = await Controller().Update(HelperId, new UpdateHelperRequest("Level", "{}", Type: "Counter", ValueJson: "7"), CancellationToken.None);

        var body = result.Result.Should().BeOfType<ConflictObjectResult>().Subject.Value.Should().BeOfType<HelperTypeChangeRefusedResponse>().Subject;
        body.ErrorCode.Should().Be("helper_type_change_refused");
        body.Blockers.Select(b => b.Code).Should().Equal(HelperTypeChangeBlocker.UnfinishedRun, HelperTypeChangeBlocker.SetHelperValueNode);
        body.Blockers[0].Subject.Should().Be("Heating (version 3, current)");
    }

    [Fact]
    public async Task The_named_type_and_value_reach_the_service()
    {
        service.UpdateAsync(HelperId, Arg.Any<HelperUpdateInput>(), Arg.Any<CancellationToken>())
            .Returns(new HelperDto(HelperId, "Counter", "level", "Level", "7", "{}", null, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));

        var result = await Controller().Update(HelperId, new UpdateHelperRequest("Level", "{}", Type: "Counter", ValueJson: "7"), CancellationToken.None);

        result.Result.Should().BeOfType<OkObjectResult>();
        await service.Received(1).UpdateAsync(
            HelperId, Arg.Is<HelperUpdateInput>(i => i.Type == HelperType.Counter && i.ValueJson == "7"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_type_no_helper_has_is_refused_before_the_service_is_asked()
    {
        var result = await Controller().Update(HelperId, new UpdateHelperRequest("Level", "{}", Type: "Gauge"), CancellationToken.None);

        result.Result.Should().BeOfType<BadRequestObjectResult>().Which.Value.Should().BeOfType<HelperErrorResponse>()
            .Which.ErrorCode.Should().Be("helper_invalid_type");
        await service.DidNotReceiveWithAnyArgs().UpdateAsync(default, default!, default);
    }
}

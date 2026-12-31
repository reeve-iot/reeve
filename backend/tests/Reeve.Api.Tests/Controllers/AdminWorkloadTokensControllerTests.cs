using System.Reflection;
using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Domain.Permissions;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class AdminWorkloadTokensControllerTests
{
    private static readonly Guid InstanceId = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid ActorId = Guid.Parse("22222222-2222-4222-8222-222222222222");

    [Fact]
    public void Controller_is_gated_on_the_workloads_approve_policy()
    {
        var policies = typeof(AdminWorkloadTokensController)
            .GetCustomAttributes<AuthorizeAttribute>(inherit: false)
            .Select(a => a.Policy)
            .ToList();

        policies.Should().ContainSingle().Which.Should().Be(PermissionCodes.WorkloadsApprove);
    }

    [Fact]
    public void No_controller_action_relaxes_the_gate_with_allow_anonymous()
    {
        typeof(AdminWorkloadTokensController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .SelectMany(m => m.GetCustomAttributes<AllowAnonymousAttribute>(inherit: false))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task List_returns_200_with_the_instances_tokens()
    {
        var service = Substitute.For<IWorkloadTokenService>();
        var info = new WorkloadTokenInfo(Guid.NewGuid(), InstanceId, "rwt_ab12", DateTimeOffset.UtcNow, null, null, true);
        service.ListForInstanceAsync(InstanceId, Arg.Any<CancellationToken>()).Returns(new[] { info });
        var controller = CreateController(service);

        var result = await controller.List(InstanceId, CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        ok.Value.Should().BeAssignableTo<IReadOnlyList<WorkloadTokenInfo>>()
            .Which.Should().ContainSingle().Which.Prefix.Should().Be("rwt_ab12");
    }

    [Fact]
    public async Task Rotate_answers_409_with_the_update_id_the_service_reports()
    {
        var service = Substitute.For<IWorkloadTokenService>();
        var intentId = Guid.NewGuid();
        service.RotateAsync(InstanceId, Arg.Any<Guid?>(), Arg.Any<DateTimeOffset?>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new WorkloadTokenRotationResult.UpdateInProgress(intentId));
        var controller = CreateController(service);

        var result = await controller.Rotate(InstanceId, CancellationToken.None);

        var body = result.Result.Should().BeOfType<ConflictObjectResult>().Subject
            .Value.Should().BeOfType<WorkloadCommandConflictResponse>().Subject;
        body.WorkloadInstanceId.Should().Be(InstanceId);
        body.ActiveIntentId.Should().Be(intentId);
    }

    [Fact]
    public async Task Rotate_returns_200_with_the_new_raw_token_and_delegates()
    {
        var service = Substitute.For<IWorkloadTokenService>();
        var info = new WorkloadTokenInfo(Guid.NewGuid(), InstanceId, "rwt_cd34", DateTimeOffset.UtcNow, null, null, true);
        service.RotateAsync(InstanceId, Arg.Any<Guid?>(), Arg.Any<DateTimeOffset?>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new WorkloadTokenRotationResult.Rotated(new WorkloadTokenMintResult("rwt_THE_NEW_RAW_TOKEN_VALUE_SHOWN_ONCE_1234567", info)));
        var controller = CreateController(service);

        var result = await controller.Rotate(InstanceId, CancellationToken.None);

        await service.Received(1).RotateAsync(InstanceId, Arg.Any<Guid?>(), Arg.Any<DateTimeOffset?>(), cancellationToken: Arg.Any<CancellationToken>());
        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var body = ok.Value.Should().BeOfType<WorkloadTokenRotateResponse>().Subject;
        body.RawToken.Should().Be("rwt_THE_NEW_RAW_TOKEN_VALUE_SHOWN_ONCE_1234567");
        body.Token.Prefix.Should().Be("rwt_cd34");
    }

    [Fact]
    public async Task RevokeAll_returns_200_with_the_affected_ids()
    {
        var service = Substitute.For<IWorkloadTokenService>();
        var revokedId = Guid.NewGuid();
        service.RevokeAllForInstanceAsync(InstanceId, Arg.Any<Guid?>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new WorkloadTokenRevocationResult(InstanceId, new[] { revokedId }));
        var controller = CreateController(service);

        var result = await controller.RevokeAll(InstanceId, CancellationToken.None);

        var ok = result.Result.Should().BeOfType<OkObjectResult>().Subject;
        var body = ok.Value.Should().BeOfType<WorkloadTokenRevocationResult>().Subject;
        body.InstanceId.Should().Be(InstanceId);
        body.RevokedTokenIds.Should().ContainSingle().Which.Should().Be(revokedId);
    }

    [Fact]
    public async Task Revoke_single_delegates_with_both_ids_and_returns_200()
    {
        var service = Substitute.For<IWorkloadTokenService>();
        var tokenId = Guid.NewGuid();
        service.RevokeAsync(InstanceId, tokenId, Arg.Any<Guid?>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new WorkloadTokenRevocationResult(InstanceId, new[] { tokenId }));
        var controller = CreateController(service);

        var result = await controller.Revoke(InstanceId, tokenId, CancellationToken.None);

        await service.Received(1).RevokeAsync(InstanceId, tokenId, Arg.Any<Guid?>(), cancellationToken: Arg.Any<CancellationToken>());
        result.Result.Should().BeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task Rotate_threads_the_authenticated_admin_id_to_the_service()
    {
        var service = Substitute.For<IWorkloadTokenService>();
        var info = new WorkloadTokenInfo(Guid.NewGuid(), InstanceId, "rwt_cd34", DateTimeOffset.UtcNow, null, null, true);
        service.RotateAsync(InstanceId, Arg.Any<Guid?>(), Arg.Any<DateTimeOffset?>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new WorkloadTokenRotationResult.Rotated(new WorkloadTokenMintResult("rwt_new", info)));
        var controller = CreateController(service);

        await controller.Rotate(InstanceId, CancellationToken.None);

        await service.Received(1).RotateAsync(InstanceId, ActorId, Arg.Any<DateTimeOffset?>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RevokeAll_threads_the_authenticated_admin_id_to_the_service()
    {
        var service = Substitute.For<IWorkloadTokenService>();
        service.RevokeAllForInstanceAsync(InstanceId, Arg.Any<Guid?>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(WorkloadTokenRevocationResult.Empty(InstanceId));
        var controller = CreateController(service);

        await controller.RevokeAll(InstanceId, CancellationToken.None);

        await service.Received(1).RevokeAllForInstanceAsync(InstanceId, ActorId, cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Revoke_single_threads_the_authenticated_admin_id_to_the_service()
    {
        var service = Substitute.For<IWorkloadTokenService>();
        var tokenId = Guid.NewGuid();
        service.RevokeAsync(InstanceId, tokenId, Arg.Any<Guid?>(), cancellationToken: Arg.Any<CancellationToken>())
            .Returns(WorkloadTokenRevocationResult.Empty(InstanceId));
        var controller = CreateController(service);

        await controller.Revoke(InstanceId, tokenId, CancellationToken.None);

        await service.Received(1).RevokeAsync(InstanceId, tokenId, ActorId, cancellationToken: Arg.Any<CancellationToken>());
    }

    private static AdminWorkloadTokensController CreateController(IWorkloadTokenService service)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, ActorId.ToString()) }, "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
        };

        return new AdminWorkloadTokensController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}

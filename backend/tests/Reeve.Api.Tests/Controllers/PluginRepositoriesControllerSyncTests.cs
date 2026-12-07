using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Plugins;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class PluginRepositoriesControllerSyncTests
{
    private static readonly Guid UserId = Guid.Parse("a1a1a1a1-1111-4111-8111-111111111111");
    private static readonly Guid RepoId = Guid.Parse("b2b2b2b2-2222-4222-8222-222222222222");

    [Fact]
    public async Task Sync_does_not_hand_the_request_abort_token_to_the_service()
    {
        var service = Substitute.For<IPluginRepositoryService>();
        CancellationToken observed = default;
        service.When(s => s.SyncRepositoryAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), cancellationToken: Arg.Any<CancellationToken>()))
            .Do(call => observed = call.Arg<CancellationToken>());

        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();
        var controller = CreateController(service, Substitute.For<IHostApplicationLifetime>(), aborted.Token);

        var result = await controller.Sync(RepoId);

        result.Should().BeOfType<NoContentResult>();
        observed.IsCancellationRequested.Should().BeFalse(
            "an operator navigating away must not discard a sync that is already walking the registry");
    }

    [Fact]
    public async Task The_detached_sync_token_still_cancels_on_application_shutdown()
    {
        using var stopping = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);

        bool? cancelledBeforeShutdown = null;
        bool? cancelledAfterShutdown = null;
        var service = Substitute.For<IPluginRepositoryService>();
        service.When(s => s.SyncRepositoryAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), cancellationToken: Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                var token = call.Arg<CancellationToken>();
                cancelledBeforeShutdown = token.IsCancellationRequested;
                stopping.Cancel();
                cancelledAfterShutdown = token.IsCancellationRequested;
            });

        await CreateController(service, lifetime, CancellationToken.None).Sync(RepoId);

        cancelledBeforeShutdown.Should().BeFalse();
        cancelledAfterShutdown.Should().BeTrue(
            "detaching from the request must not make the sync outlive the process");
    }

    [Fact]
    public async Task Sync_returns_401_without_a_user_claim_and_never_calls_the_service()
    {
        var service = Substitute.For<IPluginRepositoryService>();
        var controller = CreateController(
            service, Substitute.For<IHostApplicationLifetime>(), CancellationToken.None,
            user: new ClaimsPrincipal(new ClaimsIdentity()));

        var result = await controller.Sync(RepoId);

        result.Should().BeOfType<UnauthorizedObjectResult>();
        await service.DidNotReceive().SyncRepositoryAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), cancellationToken: Arg.Any<CancellationToken>());
    }

    private static PluginRepositoriesController CreateController(
        IPluginRepositoryService service,
        IHostApplicationLifetime lifetime,
        CancellationToken requestAborted,
        ClaimsPrincipal? user = null)
    {
        var httpContext = new DefaultHttpContext
        {
            User = user ?? new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, UserId.ToString()) }, "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
            RequestAborted = requestAborted,
        };

        return new PluginRepositoriesController(service, lifetime)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}

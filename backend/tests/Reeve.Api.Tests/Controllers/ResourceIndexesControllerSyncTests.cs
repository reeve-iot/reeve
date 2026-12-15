using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Reeve.Api.Controllers;
using Reeve.Application.Repositories;
using Xunit;

namespace Reeve.Api.Tests.Controllers;

public sealed class ResourceIndexesControllerSyncTests
{
    private static readonly Guid UserId = Guid.Parse("a1a1a1a1-1111-4111-8111-111111111111");
    private static readonly Guid IndexId = Guid.Parse("b2b2b2b2-2222-4222-8222-222222222222");

    [Fact]
    public async Task A_sync_runs_to_completion_when_the_request_is_aborted_while_it_is_running()
    {
        using var aborted = new CancellationTokenSource();
        var childSyncsFinished = false;
        var service = Substitute.For<IResourceIndexService>();
        service.SyncIndexAsync(UserId, IndexId, Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var token = call.Arg<CancellationToken>();
            await aborted.CancelAsync();
            token.ThrowIfCancellationRequested();
            childSyncsFinished = true;
        });
        var controller = CreateController(service, Substitute.For<IHostApplicationLifetime>(), aborted.Token);

        var result = await controller.SyncIndex(IndexId);

        result.Should().BeOfType<AcceptedResult>();
        childSyncsFinished.Should().BeTrue("an operator leaving the page must not cancel the child repository syncs");
    }

    [Fact]
    public async Task The_sync_token_still_cancels_on_application_shutdown()
    {
        using var stopping = new CancellationTokenSource();
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        lifetime.ApplicationStopping.Returns(stopping.Token);
        bool? cancelledBeforeShutdown = null;
        bool? cancelledAfterShutdown = null;
        var service = Substitute.For<IResourceIndexService>();
        service.When(s => s.SyncIndexAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()))
            .Do(call =>
            {
                var token = call.Arg<CancellationToken>();
                cancelledBeforeShutdown = token.IsCancellationRequested;
                stopping.Cancel();
                cancelledAfterShutdown = token.IsCancellationRequested;
            });

        await CreateController(service, lifetime, CancellationToken.None).SyncIndex(IndexId);

        cancelledBeforeShutdown.Should().BeFalse();
        cancelledAfterShutdown.Should().BeTrue();
    }

    private static ResourceIndexesController CreateController(
        IResourceIndexService service, IHostApplicationLifetime lifetime, CancellationToken requestAborted)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], "test")),
            RequestServices = new ServiceCollection().BuildServiceProvider(),
            RequestAborted = requestAborted,
        };
        return new ResourceIndexesController(service, lifetime)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext },
        };
    }
}

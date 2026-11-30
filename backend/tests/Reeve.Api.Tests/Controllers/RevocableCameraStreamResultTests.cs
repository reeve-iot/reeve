using System.Security.Claims;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Time.Testing;
using Reeve.Api.Controllers;
using Reeve.Api.Hubs;
using Reeve.Application.Authentication;
using Reeve.Infrastructure.Authorization;

namespace Reeve.Api.Tests.Controllers;

public sealed class RevocableCameraStreamResultTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task User_hint_ends_the_viewers_stream_and_spares_other_viewers()
    {
        var registry = new CredentialConnectionRegistry();
        var viewer = Guid.NewGuid();
        var bystander = Guid.NewGuid();
        var viewerStream = Open(registry, SessionPrincipal(viewer), viewer, null, new FakeTimeProvider());
        var bystanderStream = Open(registry, SessionPrincipal(bystander), bystander, null, new FakeTimeProvider());
        await Task.WhenAll(viewerStream.Started, bystanderStream.Started).WaitAsync(Wait);

        registry.Apply(new HubRevocationHint(null, null, viewer));

        await viewerStream.Completion.WaitAsync(Wait);
        viewerStream.Aborted.Should().BeTrue();
        bystanderStream.Aborted.Should().BeFalse();
        registry.ConnectionCount.Should().Be(1);
        bystanderStream.Finish();
        await bystanderStream.Completion.WaitAsync(Wait);
        registry.ConnectionCount.Should().Be(0);
    }

    [Fact]
    public async Task Session_stream_is_tracked_by_its_session_credential()
    {
        var registry = new CredentialConnectionRegistry();
        var viewer = Guid.NewGuid();
        var stream = Open(registry, SessionPrincipal(viewer, "session-a"), viewer, null, new FakeTimeProvider());
        await stream.Started.WaitAsync(Wait);

        registry.Apply(new HubRevocationHint(HubCredentialKind.Session, SessionCredentialFingerprint.Create("session-b"), null));
        stream.Aborted.Should().BeFalse();
        registry.Apply(new HubRevocationHint(HubCredentialKind.Session, SessionCredentialFingerprint.Create("session-a"), null));

        await stream.Completion.WaitAsync(Wait);
        stream.Aborted.Should().BeTrue();
    }

    [Fact]
    public async Task Bridge_stream_without_a_session_is_ended_by_a_user_hint_and_not_revalidated()
    {
        var registry = new CredentialConnectionRegistry();
        var bridgeUser = Guid.NewGuid();
        var stream = Open(registry, new ClaimsPrincipal(new ClaimsIdentity()), bridgeUser, null, new FakeTimeProvider());
        await stream.Started.WaitAsync(Wait);

        registry.Snapshot().Should().BeEmpty();
        registry.ConnectionCount.Should().Be(1);
        registry.Apply(new HubRevocationHint(null, null, Guid.NewGuid()));
        stream.Aborted.Should().BeFalse();
        registry.Apply(new HubRevocationHint(null, null, bridgeUser));

        await stream.Completion.WaitAsync(Wait);
        stream.Aborted.Should().BeTrue();
    }

    [Fact]
    public async Task Stream_ends_when_the_viewing_window_closes()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 18, 20, 0, 0, TimeSpan.Zero));
        var registry = new CredentialConnectionRegistry();
        var viewer = Guid.NewGuid();
        var stream = Open(registry, SessionPrincipal(viewer), viewer, clock.GetUtcNow().AddMinutes(30), clock);
        await stream.Started.WaitAsync(Wait);

        clock.Advance(TimeSpan.FromMinutes(29));
        stream.Aborted.Should().BeFalse();
        clock.Advance(TimeSpan.FromMinutes(1));

        await stream.Completion.WaitAsync(Wait);
        stream.Aborted.Should().BeTrue();
        registry.ConnectionCount.Should().Be(0);
    }

    [Fact]
    public async Task An_abort_on_a_context_already_given_back_stays_inside_the_stream()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 18, 20, 0, 0, TimeSpan.Zero));
        var registry = new CredentialConnectionRegistry();
        var viewer = Guid.NewGuid();
        var stream = Open(registry, SessionPrincipal(viewer), viewer, clock.GetUtcNow().AddMinutes(30), clock, disposed: true);
        await stream.Started.WaitAsync(Wait);

        var hint = () => registry.Apply(new HubRevocationHint(null, null, viewer));
        var windowCloses = () => clock.Advance(TimeSpan.FromMinutes(30));

        hint.Should().NotThrow();
        windowCloses.Should().NotThrow();
        stream.Lifetime.AbortCalls.Should().Be(2);
        stream.Finish();
        await stream.Completion.WaitAsync(Wait);
    }

    private static ClaimsPrincipal SessionPrincipal(Guid userId, string session = "session") =>
        new(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(CredentialTrackingHubFilter.SessionIdClaim, session)],
            "test"));

    private static OpenStream Open(CredentialConnectionRegistry registry, ClaimsPrincipal user, Guid viewer, DateTimeOffset? endsAt, TimeProvider clock, bool disposed = false)
    {
        var lifetime = new AbortableLifetime(disposed);
        var http = new DefaultHttpContext { User = user };
        http.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        var inner = new UntilAbortedStream();
        var result = new RevocableCameraStreamResult(inner, registry, viewer, endsAt, clock);
        var completion = result.ExecuteResultAsync(new ActionContext(http, new RouteData(), new ActionDescriptor()));
        return new OpenStream(inner, lifetime, completion);
    }

    private sealed record OpenStream(UntilAbortedStream Inner, AbortableLifetime Lifetime, Task Completion)
    {
        public Task Started => Inner.Started.Task;
        public bool Aborted => Lifetime.RequestAborted.IsCancellationRequested;
        public void Finish() => Inner.Finished.TrySetResult();
    }

    private sealed class UntilAbortedStream : IActionResult
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ExecuteResultAsync(ActionContext context)
        {
            using var _ = context.HttpContext.RequestAborted.Register(() => Finished.TrySetResult());
            Started.TrySetResult();
            await Finished.Task;
        }
    }

    private sealed class AbortableLifetime(bool disposed) : IHttpRequestLifetimeFeature
    {
        private readonly CancellationTokenSource source = new();

        public int AbortCalls { get; private set; }

        public CancellationToken RequestAborted
        {
            get => source.Token;
            set { }
        }

        public void Abort()
        {
            AbortCalls++;
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(HttpContext));
            }

            source.Cancel();
        }
    }
}

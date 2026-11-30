using AwesomeAssertions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Views;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class PluginViewServiceTests
{
    private static readonly Guid UserId = Guid.Parse("b2b2b2b2-2222-4222-8222-222222222222");

    private static IOptions<PluginsOptions> Options(int timeoutSeconds = 3)
    {
        var opts = new PluginsOptions();
        opts.Diagnostics.CollectTimeoutSeconds = timeoutSeconds;
        return Microsoft.Extensions.Options.Options.Create(opts);
    }

    private static PluginViewService CreateService(
        IPluginInstanceManager manager,
        IAuthorizationService? authz = null,
        IOptions<PluginsOptions>? options = null,
        TimeProvider? time = null)
    {
        authz ??= Substitute.For<IAuthorizationService>();
        return new PluginViewService(
            manager,
            authz,
            options ?? Options(),
            NullLogger,
            time);
    }

    private static readonly Microsoft.Extensions.Logging.ILogger<PluginViewService> NullLogger =
        Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginViewService>.Instance;

    [Fact]
    public async Task BuildAsync_enforces_integrations_manage_permission()
    {
        var authz = Substitute.For<IAuthorizationService>();
        authz.EnsurePermissionAsync(UserId, PermissionCodes.IntegrationsManage, Arg.Any<CancellationToken>())
            .Returns(_ => throw new UnauthorizedAccessException("denied"));
        var manager = Substitute.For<IPluginInstanceManager>();
        var sut = CreateService(manager, authz);

        var act = async () => await sut.BuildAsync(UserId, Guid.NewGuid(), "status", CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        manager.DidNotReceive().GetPlugin(Arg.Any<Guid>());
    }

    [Fact]
    public async Task BuildAsync_returns_null_when_instance_not_live()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        manager.GetPlugin(instanceId).Returns((IReevePlugin?)null);
        var sut = CreateService(manager);

        var result = await sut.BuildAsync(UserId, instanceId, "status", CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task BuildAsync_returns_null_when_plugin_is_not_a_view_provider()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        manager.GetPlugin(instanceId).Returns(Substitute.For<IReevePlugin>());
        var sut = CreateService(manager);

        var result = await sut.BuildAsync(UserId, instanceId, "status", CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task BuildAsync_returns_content_and_label_for_known_view()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        var plugin = new FakeViewPlugin
        {
            DeclaredViews = [new PluginViewDescriptor("status", "Status")],
            Content = new PluginViewContent("Markdown", "# Hello"),
        };
        manager.GetPlugin(instanceId).Returns(plugin);
        var sut = CreateService(manager);

        var result = await sut.BuildAsync(UserId, instanceId, "status", CancellationToken.None);

        result.Should().NotBeNull();
        result!.InstanceId.Should().Be(instanceId);
        result.ViewId.Should().Be("status");
        result.Label.Should().Be("Status");
        result.Content.Should().NotBeNull();
        result.Content!.ComponentKind.Should().Be("Markdown");
        result.Content.Payload.Should().Be("# Hello");
        plugin.RequestedViewId.Should().Be("status");
    }

    [Fact]
    public async Task BuildAsync_returns_null_when_plugin_opts_out_with_null_content()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        var plugin = new FakeViewPlugin
        {
            DeclaredViews = [new PluginViewDescriptor("status", "Status")],
            Content = null,
        };
        manager.GetPlugin(instanceId).Returns(plugin);
        var sut = CreateService(manager);

        var result = await sut.BuildAsync(UserId, instanceId, "status", CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task BuildAsync_resolves_label_from_descriptor_even_for_unknown_label()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        var plugin = new FakeViewPlugin
        {
            DeclaredViews = [new PluginViewDescriptor("status", "Live Status")],
            Content = new PluginViewContent("KeyValue", "{\"a\":1}"),
        };
        manager.GetPlugin(instanceId).Returns(plugin);
        var sut = CreateService(manager);

        var result = await sut.BuildAsync(UserId, instanceId, "status", CancellationToken.None);

        result!.Label.Should().Be("Live Status");
    }

    [Fact]
    public async Task BuildAsync_returns_null_when_build_times_out()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        var plugin = new SlowViewPlugin();
        manager.GetPlugin(instanceId).Returns(plugin);
        var clock = new TimerCountingTimeProvider();
        var sut = CreateService(manager, options: Options(timeoutSeconds: 1), time: clock);

        var building = sut.BuildAsync(UserId, instanceId, "status", CancellationToken.None);
        await clock.WaitForTimersAsync(2);
        building.IsCompleted.Should().BeFalse("the budget has not run out yet");
        clock.Advance(TimeSpan.FromSeconds(1));

        (await building.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeNull();
    }

    [Fact]
    public async Task BuildAsync_returns_null_when_build_throws()
    {
        var manager = Substitute.For<IPluginInstanceManager>();
        var instanceId = Guid.NewGuid();
        var plugin = new ThrowingViewPlugin();
        manager.GetPlugin(instanceId).Returns(plugin);
        var sut = CreateService(manager);

        var result = await sut.BuildAsync(UserId, instanceId, "status", CancellationToken.None);

        result.Should().BeNull();
    }

    private sealed class FakeViewPlugin : IReevePlugin, IPluginViewProvider
    {
        public IReadOnlyCollection<PluginViewDescriptor> DeclaredViews { get; init; } = [];
        public PluginViewContent? Content { get; init; }
        public string? RequestedViewId { get; private set; }

        public IReadOnlyCollection<PluginViewDescriptor> Views => DeclaredViews;

        public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct)
        {
            RequestedViewId = viewId;
            return Task.FromResult(Content);
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SlowViewPlugin : IReevePlugin, IPluginViewProvider
    {
        public IReadOnlyCollection<PluginViewDescriptor> Views => [new PluginViewDescriptor("status", "Status")];

        public async Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new PluginViewContent("Markdown", "late");
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ThrowingViewPlugin : IReevePlugin, IPluginViewProvider
    {
        public IReadOnlyCollection<PluginViewDescriptor> Views => [new PluginViewDescriptor("status", "Status")];

        public Task<PluginViewContent?> BuildViewAsync(string viewId, CancellationToken ct)
            => throw new InvalidOperationException("boom");

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public PluginHealthReport GetHealth() => new(PluginHealthStatus.Healthy, null, DateTimeOffset.UtcNow);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

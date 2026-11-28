using System.Text.Json;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public class InfrastructureTypedDeviceStateFeedTests
{
    private readonly ILogger<InfrastructureTypedDeviceStateFeed> logger = Substitute.For<ILogger<InfrastructureTypedDeviceStateFeed>>();
    private readonly InfrastructureTypedDeviceStateFeed feed;

    public InfrastructureTypedDeviceStateFeedTests()
    {
        feed = new InfrastructureTypedDeviceStateFeed(logger);
    }

    [Fact]
    public async Task PublishAsync_CallsSubscribedHandlers()
    {
        var handler1Called = false;
        var handler2Called = false;
        var snapshot = new TypedDeviceSnapshot(
            Guid.NewGuid(),
            "source-1",
            "Light",
            true,
            new Dictionary<string, JsonElement>(),
            DateTimeOffset.UtcNow);

        Func<TypedDeviceSnapshot, CancellationToken, Task> handler1 = (s, ct) =>
        {
            handler1Called = true;
            return Task.CompletedTask;
        };

        Func<TypedDeviceSnapshot, CancellationToken, Task> handler2 = (s, ct) =>
        {
            handler2Called = true;
            return Task.CompletedTask;
        };

        feed.Subscribe(handler1);
        feed.Subscribe(handler2);

        await feed.PublishAsync(snapshot, CancellationToken.None);

        Assert.True(handler1Called);
        Assert.True(handler2Called);
    }

    [Fact]
    public async Task Unsubscribe_RemovesHandler()
    {
        var handlerCalledCount = 0;
        var snapshot = new TypedDeviceSnapshot(
            Guid.NewGuid(),
            "source-1",
            "Light",
            true,
            new Dictionary<string, JsonElement>(),
            DateTimeOffset.UtcNow);

        Func<TypedDeviceSnapshot, CancellationToken, Task> handler = (s, ct) =>
        {
            handlerCalledCount++;
            return Task.CompletedTask;
        };

        feed.Subscribe(handler);
        await feed.PublishAsync(snapshot, CancellationToken.None);

        feed.Unsubscribe(handler);
        await feed.PublishAsync(snapshot, CancellationToken.None);

        Assert.Equal(1, handlerCalledCount);
    }

    [Fact]
    public async Task PublishAsync_ContinuesOnHandlerFailure()
    {
        var handler2Called = false;
        var snapshot = new TypedDeviceSnapshot(
            Guid.NewGuid(),
            "source-1",
            "Light",
            true,
            new Dictionary<string, JsonElement>(),
            DateTimeOffset.UtcNow);

        Func<TypedDeviceSnapshot, CancellationToken, Task> handler1 = (s, ct) => throw new Exception("Boom!");
        Func<TypedDeviceSnapshot, CancellationToken, Task> handler2 = (s, ct) =>
        {
            handler2Called = true;
            return Task.CompletedTask;
        };

        feed.Subscribe(handler1);
        feed.Subscribe(handler2);

        await feed.PublishAsync(snapshot, CancellationToken.None);

        Assert.True(handler2Called);
    }
}

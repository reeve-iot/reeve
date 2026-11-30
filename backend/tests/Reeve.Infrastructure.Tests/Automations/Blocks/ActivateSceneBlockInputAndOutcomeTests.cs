using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations;
using Reeve.PluginAbstractions;
using Reeve.Application.Scenes;
using Reeve.Contracts;
using ReeveWorkflow.Abstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public sealed class ActivateSceneBlockInputAndOutcomeTests
{
    private const string Absent = "<absent>";

    private static WorkflowBlockContext Ctx(IServiceProvider sp, Guid? executionId = null) => new()
    {
        ExecutionId = executionId ?? Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = sp,
    };

    [Fact]
    public async Task ActivateScene_activates_exact_scene_from_Guid_object_input_as_the_workflow_owner()
    {
        var sceneId = Guid.NewGuid();
        var scenes = Delivering(new SceneActivationResult(1, []));
        var sp = new ServiceCollection().AddSingleton(scenes).BuildServiceProvider();
        var context = Ctx(sp);

        var result = await new ActivateSceneBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Scene"] = sceneId }, context, CancellationToken.None);

        await scenes.Received(1).ActivateSceneAsync(context.UserId, sceneId, Arg.Any<CancellationToken>());
        result.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Absent)]
    [InlineData(null)]
    [InlineData("not-a-guid")]
    [InlineData(42)]
    public async Task ActivateScene_throws_and_does_not_activate_when_Scene_is_not_a_scene_id(object? scene)
    {
        var scenes = Substitute.For<ISceneService>();
        var sp = new ServiceCollection().AddSingleton(scenes).BuildServiceProvider();
        var inputs = new Dictionary<string, object?>();
        if (!Equals(scene, Absent))
        {
            inputs["Scene"] = scene;
        }

        var act = () => new ActivateSceneBlock().ExecuteAsync(inputs, Ctx(sp), CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>();
        await scenes.DidNotReceive().ActivateSceneAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ActivateScene_propagates_cancellation_token_to_service()
    {
        var sceneId = Guid.NewGuid();
        var scenes = Delivering(new SceneActivationResult(1, []));
        var sp = new ServiceCollection().AddSingleton(scenes).BuildServiceProvider();
        using var cts = new CancellationTokenSource();

        await new ActivateSceneBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Scene"] = sceneId }, Ctx(sp), cts.Token);

        await scenes.Received(1).ActivateSceneAsync(Arg.Any<Guid>(), sceneId, cts.Token);
    }

    public static TheoryData<SceneActivationResult> DeliveredOrNothingToDeliver() => new()
    {
        new SceneActivationResult(1, [Skip(SkippedSceneActionReason.DeviceOffline)]),
        new SceneActivationResult(0, []),
    };

    [Theory]
    [MemberData(nameof(DeliveredOrNothingToDeliver))]
    public async Task ActivateScene_succeeds_when_an_action_was_delivered_or_the_scene_had_nothing_to_deliver(SceneActivationResult outcome)
    {
        var sp = new ServiceCollection().AddSingleton(Delivering(outcome)).BuildServiceProvider();

        var act = () => new ActivateSceneBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Scene"] = Guid.NewGuid() }, Ctx(sp), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task ActivateScene_fails_with_a_coded_reason_when_no_action_reached_a_device()
    {
        var sceneId = Guid.NewGuid();
        var skipped = new[] { Skip(SkippedSceneActionReason.DeviceOffline), Skip(SkippedSceneActionReason.DeviceTimeout) };
        var sp = new ServiceCollection().AddSingleton(Delivering(new SceneActivationResult(0, skipped))).BuildServiceProvider();

        var act = () => new ActivateSceneBlock().ExecuteAsync(
            new Dictionary<string, object?> { ["Scene"] = sceneId }, Ctx(sp), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<SceneNotDeliveredException>()).Which;
        thrown.Code.Should().Be(SceneNotDeliveredException.NothingDelivered);
        thrown.SceneId.Should().Be(sceneId);
        thrown.Skipped.Should().BeEquivalentTo(skipped);
    }

    private static ISceneService Delivering(SceneActivationResult outcome)
    {
        var scenes = Substitute.For<ISceneService>();
        scenes.ActivateSceneAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(outcome);
        return scenes;
    }

    private static SkippedSceneAction Skip(SkippedSceneActionReason reason) =>
        new(Guid.NewGuid(), "light.isOn", reason, null);

    [Fact]
    public void ActivateScene_factory_declares_required_scene_input_and_no_outputs()
    {
        var f = new ActivateSceneBlockFactory();
        f.BlockTypeId.Should().Be("ActivateScene");
        f.Category.Should().Be("Scenes");
        f.Inputs.Should().ContainSingle(p => p.Name == "Scene" && p.Type == ReevePorts.Scene && p.IsRequired);
        f.Outputs.Should().BeEmpty();
    }
}

using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.PluginAbstractions;
using Reeve.Application.Scenes;
using Reeve.Contracts;
using Xunit;
using ReeveWorkflow.Abstractions;
using Reeve.Infrastructure.Automations;

namespace Reeve.Infrastructure.Tests.Automations.Blocks;

public class ActivateSceneBlockTests
{
    private static WorkflowBlockContext Ctx(IServiceProvider sp) => new()
    {
        ExecutionId = Guid.NewGuid(), UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance, Services = sp,
    };

    [Fact]
    public async Task Throws_when_scene_missing()
    {
        var sp = new ServiceCollection().AddSingleton(Substitute.For<ISceneService>()).BuildServiceProvider();
        var act = () => new ActivateSceneBlock().ExecuteAsync(new Dictionary<string, object?>(), Ctx(sp), default);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public void Factory_declares_scene_input()
    {
        var f = new ActivateSceneBlockFactory();
        f.BlockTypeId.Should().Be("ActivateScene");
        f.Inputs.Should().ContainSingle(p => p.Name == "Scene" && p.Type == ReevePorts.Scene && p.IsRequired);
    }
}

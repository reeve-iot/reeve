using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Plugins;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Api.Tests;

public sealed class CompilationSweepNativeTypesTests
{
    private const string BlockTypeId = "declared.counting";

    [Fact]
    public async Task The_sweep_lists_a_block_that_only_an_installed_plugin_adds()
    {
        var blocks = new WorkflowBlockRegistry([], [], true);
        var types = Substitute.For<IPluginTypeView>();
        types.RefreshAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            blocks.ReplaceOwnedBlocks("declared-owner", [new DeclaredBlock()]);
            return Task.CompletedTask;
        });
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddWorkflows(workflows => workflows.ConfigureDbContext(
            options => options.UseInMemoryDatabase("sweep-" + Guid.NewGuid().ToString("N"))));
        builder.Services.AddSingleton(blocks);
        builder.Services.AddSingleton(types);
        await using var host = builder.Build();
        blocks.Find(BlockTypeId).Should().BeNull();
        using var output = new StringWriter();

        var exit = await CompilationSweepCommand.RunAsync(host, _ => Task.CompletedTask, output);

        exit.Should().Be(0);
        using var report = JsonDocument.Parse(output.ToString());
        report.RootElement.GetProperty("catalogue").EnumerateArray().Select(entry => entry.GetString())
            .Should().Contain(BlockTypeId);
    }

    private sealed class DeclaredBlock : IWorkflowBlockFactory
    {
        public string BlockTypeId => CompilationSweepNativeTypesTests.BlockTypeId;
        public string DisplayName => BlockTypeId;
        public string Description => "Declared block";
        public string Category => "Test";
        public IReadOnlyCollection<BlockPortDefinition> Inputs => [];
        public IReadOnlyCollection<BlockPortDefinition> Outputs => [];
        public IWorkflowBlockPlugin Create() => throw new NotSupportedException("Declared block only.");
    }
}

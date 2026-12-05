using System.Runtime.Loader;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Wasm;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;

namespace Reeve.Api.Tests;

public sealed class CompilationSweepNativeTypesTests
{
    private const string BlockTypeId = "declared.counting";

    [Fact]
    public async Task The_sweep_registers_the_parts_of_the_native_types_the_way_a_running_backend_does()
    {
        var boot = Substitute.For<IPooledPartsBoot>();
        var services = new ServiceCollection();
        services.AddSingleton(boot);
        services.AddSingleton(NewPluginRegistry());
        await using var provider = services.BuildServiceProvider();

        await CompilationSweepCommand.RegisterNativeTypesAsync(provider);

        await boot.Received(1).RegisterBootAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_sweep_lists_a_block_that_only_the_native_registration_adds()
    {
        var blocks = new WorkflowBlockRegistry([], []);
        var boot = Substitute.For<IPooledPartsBoot>();
        boot.RegisterBootAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            blocks.ReplaceOwnedBlocks("declared-owner", [new DeclaredBlock()]);
            return Task.CompletedTask;
        });
        var reconciler = Substitute.For<IWasmRegistryReconciler>();
        reconciler.ReconcileMissingAsync(Arg.Any<CancellationToken>()).Returns(0);
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddWorkflows(workflows => workflows.ConfigureDbContext(
            options => options.UseInMemoryDatabase("sweep-" + Guid.NewGuid().ToString("N"))));
        builder.Services.AddSingleton(blocks);
        builder.Services.AddSingleton(boot);
        builder.Services.AddSingleton(reconciler);
        builder.Services.AddSingleton(NewPluginRegistry());
        await using var host = builder.Build();
        blocks.Find(BlockTypeId).Should().BeNull();
        using var output = new StringWriter();

        var exit = await CompilationSweepCommand.RunAsync(host, _ => Task.CompletedTask, output);

        exit.Should().Be(0);
        await boot.Received(1).RegisterBootAsync(Arg.Any<CancellationToken>());
        using var report = JsonDocument.Parse(output.ToString());
        report.RootElement.GetProperty("catalogue").EnumerateArray().Select(entry => entry.GetString())
            .Should().Contain(BlockTypeId);
    }

    private static PluginRegistry NewPluginRegistry() => new(
        new Dictionary<string, IPluginFactory>(), new DiscoveryMatcherIndex([]), TimeProvider.System, new Dictionary<string, AssemblyLoadContext>());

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

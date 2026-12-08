using System.Net.Http;
using Reeve.Infrastructure.Configuration.Managed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Automations.Scripting;
using Reeve.PluginAbstractions;
using Xunit;
using AwesomeAssertions;
using ReeveWorkflow.Abstractions;
using IDeviceService = Reeve.Application.Devices.IDeviceService;

namespace Reeve.Infrastructure.Tests;

public class CSharpScriptBlockTests
{
    private readonly CSharpScriptCompiler _compiler = new();
    private readonly ILogger _logger = Substitute.For<ILogger>();
    private readonly IServiceProvider _serviceProvider = Substitute.For<IServiceProvider>();
    private readonly IScriptHostServicesFactory _hostFactory;

    public CSharpScriptBlockTests()
    {
        var services = new ServiceCollection();
        services.AddScoped<Reeve.Application.Devices.IDeviceService>(_ => Substitute.For<Reeve.Application.Devices.IDeviceService>());
        services.AddSingleton(Substitute.For<IHttpClientFactory>());
        var provider = services.BuildServiceProvider();
        _hostFactory = new ScriptHostServicesFactory(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<IHttpClientFactory>());

        _serviceProvider.GetService(typeof(CSharpScriptCompiler)).Returns(_compiler);
        _serviceProvider.GetService(typeof(IScriptHostServicesFactory)).Returns(_hostFactory);
    }

    [Fact]
    public async Task ExecuteAsync_WithValidScript_ShouldExecuteAndReturnOutputs()
    {
        var block = new CSharpScriptBlock();
        var inputs = new Dictionary<string, object?>
        {
            ["Code"] = "Output[\"result\"] = (int)Input[\"a\"] + (int)Input[\"b\"];",
            ["a"] = 1,
            ["b"] = 2
        };
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = _logger,
            Services = _serviceProvider
        };

        var outputs = await block.ExecuteAsync(inputs, context, CancellationToken.None);

        outputs.Should().ContainKey("result");
        outputs["result"].Should().Be(3);
    }

    [Fact]
    public async Task ExecuteAsync_WithCompilationError_ShouldThrow()
    {
        var block = new CSharpScriptBlock();
        var inputs = new Dictionary<string, object?>
        {
            ["Code"] = "Invalid C# Code"
        };
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = _logger,
            Services = _serviceProvider
        };

        await block.Awaiting(b => b.ExecuteAsync(inputs, context, CancellationToken.None))
                   .Should().ThrowAsync<CSharpScriptCompilationException>();
    }

    [Fact]
    public async Task ExecuteAsync_WithRuntimeError_ShouldThrow()
    {
        var block = new CSharpScriptBlock();
        var inputs = new Dictionary<string, object?>
        {
            ["Code"] = "throw new System.Exception(\"Runtime error\");"
        };
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = _logger,
            Services = _serviceProvider
        };

        await block.Awaiting(b => b.ExecuteAsync(inputs, context, CancellationToken.None))
                   .Should().ThrowAsync<CSharpScriptExecutionException>();
    }

    [Fact]
    public async Task ExecuteAsync_WithMissingCode_ShouldThrow()
    {
        var block = new CSharpScriptBlock();
        var inputs = new Dictionary<string, object?>();
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = _logger,
            Services = _serviceProvider
        };

        await block.Awaiting(b => b.ExecuteAsync(inputs, context, CancellationToken.None))
                   .Should().ThrowAsync<ArgumentException>()
                   .WithMessage("Code is required and must be a non-empty string.");
    }

    [Fact]
    public void Factory_ShouldReturnCorrectMetadata()
    {
        var factory = new CSharpScriptBlockFactory();

        factory.BlockTypeId.Should().Be("CSharpScript");
        factory.DisplayName.Should().Be("C# Script");
        factory.Category.Should().Be("Scripting");
        factory.HasDynamicPorts.Should().BeTrue();
        factory.Inputs.Should().BeEmpty();
        factory.Outputs.Should().BeEmpty();
        factory.ConfigurationSchema.Should().HaveCount(3);
        factory.ConfigurationSchema.Should().ContainSingle(c => c.Name == "Code" && c.Required && c.Type == ConfigFieldType.Code);
        factory.ConfigurationSchema.Should().ContainSingle(c => c.Name == "InputPorts" && !c.Required && c.Type == ConfigFieldType.String);
        factory.ConfigurationSchema.Should().ContainSingle(c => c.Name == "OutputPorts" && !c.Required && c.Type == ConfigFieldType.String);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldFilterPortConfigurationFromInput()
    {
        var block = new CSharpScriptBlock();
        var inputs = new Dictionary<string, object?>
        {
            ["Code"] = "Output[\"count\"] = Input.Count;",
            ["InputPorts"] = "[{\"name\":\"in1\"}]",
            ["OutputPorts"] = "[{\"name\":\"out1\"}]",
            ["a"] = 1
        };
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Logger = _logger,
            Services = _serviceProvider
        };

        var outputs = await block.ExecuteAsync(inputs, context, CancellationToken.None);

        outputs["count"].Should().Be(1);
    }

    [Fact]
    public async Task ExecuteAsync_ScriptCanReachHostFacade_ExposesOwnerUserId()
    {
        var ownerUserId = Guid.NewGuid();
        var block = new CSharpScriptBlock();
        var inputs = new Dictionary<string, object?>
        {
            ["Code"] = "Output[\"owner\"] = Host.OwnerUserId.ToString();"
        };
        var context = new WorkflowBlockContext
        {
            ExecutionId = Guid.NewGuid(),
            UserId = ownerUserId,
            Logger = _logger,
            Services = _serviceProvider
        };

        var outputs = await block.ExecuteAsync(inputs, context, CancellationToken.None);

        outputs["owner"].Should().Be(ownerUserId.ToString());

        typeof(CSharpScriptContext).GetProperty("Services").Should().BeNull(
            "the raw IServiceProvider must be removed from the script context — scripts only get the curated Host facade");
        typeof(CSharpScriptContext).GetProperty("Host").Should().NotBeNull(
            "the curated Host facade replaces the raw Services container");
    }

    [Fact]
    public void BuiltInWorkflowBlocks_ShouldContainCSharpScriptBlock()
    {
        var factories = new BuiltInWorkflowBlocks(DeploymentCapabilities.All).GetWorkflowBlockFactories();

        factories.Should().Contain(f => f.BlockTypeId == "CSharpScript");
    }
}

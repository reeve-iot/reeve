using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.PluginAbstractions.Automations;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Catalog;
using ReeveWorkflow.Core.Execution;
using Xunit;
using Reeve.Tests.Shared;
using IWorkflowService = Reeve.Application.Automations.IWorkflowService;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class WorkflowBlockSeamRegistrationTests
{
    private static ServiceProvider Container()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = LaneRedis.CompositionConnectionString,
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostApplicationLifetime>(new StubLifetime());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddEmptyDatabaseConfigViews();
        services.AddPermissivePluginGenerationGuard();
        services.WithFixedBackendSilos();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Both_block_seams_read_the_one_registry_Reeve_filled()
    {
        await using var provider = Container();
        var blocks = provider.GetRequiredService<IWorkflowBlocks>();

        blocks.Should().BeOfType<Reeve.Infrastructure.Automations.WorkflowBlockRegistry>(
            "the slot is what Reeve fills, and a library default here is a palette of the library's blocks");
    }

    [Fact]
    public async Task The_catalogue_enumerates_the_blocks_the_lookup_can_find()
    {
        await using var provider = Container();

        var lookup = provider.GetRequiredService<IWorkflowBlocks>();
        var all = lookup.GetAll();

        all.Should().NotBeEmpty("an empty catalogue would make every assertion below vacuous");
        all.Should().NotBeEmpty().And.OnlyContain(f => lookup.Find(f.BlockTypeId) != null,
            "an offered block that resolves to nothing fails the run it starts, on the node the operator "
            + "picked from the palette");
    }

    [Theory]
    [InlineData("http://127.0.0.1/admin")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:pass@example.com/api")]
    public async Task The_HttpRequest_block_this_host_resolves_refuses_a_destination_the_guard_blocks(string url)
    {
        await using var provider = Container();
        var block = provider.GetRequiredService<IWorkflowBlocks>().Find("HttpRequest")!.Create();

        var result = await block.ExecuteAsync(
            new Dictionary<string, object?> { ["Url"] = url, ["Method"] = "GET", ["TimeoutSeconds"] = 2L },
            new WorkflowBlockContext
            {
                ExecutionId = Guid.NewGuid(),
                UserId = Guid.NewGuid(),
                Logger = NullLogger.Instance,
                Services = provider,
            },
            CancellationToken.None);

        result["Success"].Should().Be(false);
        result["StatusCode"].Should().Be(0L, "Int is read and answered as a long");
        ((string?)result["Body"]).Should().Contain("blocked");
    }

    [Fact]
    public async Task The_SubWorkflow_block_this_host_resolves_asks_who_owns_the_child_before_running_it()
    {
        await using var provider = Container();
        var block = provider.GetRequiredService<IWorkflowBlocks>().Find("SubWorkflow")!.Create();
        await using var scope = provider.CreateAsyncScope();
        var watched = new RecordingServices(scope.ServiceProvider, Substitute.For<IWorkflowEngine>());

        await Record.ExceptionAsync(() => block.ExecuteAsync(
            new Dictionary<string, object?> { ["WorkflowId"] = Guid.NewGuid().ToString() },
            new WorkflowBlockContext
            {
                ExecutionId = Guid.NewGuid(),
                UserId = Guid.NewGuid(),
                Logger = NullLogger.Instance,
                Services = watched,
            },
            CancellationToken.None));

        watched.Requested.Should().Contain(typeof(IWorkflowService),
            "a sub-workflow block that never asks who owns the child runs whichever workflow the node names");
    }

    private sealed class RecordingServices(IServiceProvider inner, IWorkflowEngine engine) : IServiceProvider
    {
        public List<Type> Requested { get; } = [];

        public object? GetService(Type serviceType)
        {
            Requested.Add(serviceType);
            return serviceType == typeof(IWorkflowEngine) ? engine : inner.GetService(serviceType);
        }
    }

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
        public string EnvironmentName { get; set; } = Environments.Development;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = System.IO.Directory.GetCurrentDirectory();
    }
}

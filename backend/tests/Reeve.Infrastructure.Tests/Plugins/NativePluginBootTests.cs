using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.Catalogue;
using Reeve.Infrastructure.Plugins.Pools.Pooled;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Cluster.Mutex;
using Reeve.PluginHost.Loading;
using Reeve.PluginHost.Protocol.Plugins;
using Reeve.PluginHost.Protocol.Plugins.Declarations;
using ReeveWorkflow.Core.Hosting;
using StackExchange.Redis;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class NativePluginBootTests : IDisposable
{
    private const string PoolType = "pool-fixture-json";
    private const string BlocksType = "blocks-only";
    private const string EchoBlock = "pool-fixture.echo";
    private const string CountingBlock = "blocks-only.counting";
    private const string TriggerType = "trigger-only";
    private const string FixtureTrigger = "fixture.trigger";

    private readonly string root = Path.Combine(Path.GetTempPath(), "native-boot-" + Guid.NewGuid().ToString("N"));
    private readonly string databaseName = "native_boot_" + Guid.NewGuid().ToString("N");

    public NativePluginBootTests() => Directory.CreateDirectory(root);

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public async Task Boot_registers_a_pooled_factory_from_the_manifest()
    {
        var directory = Install("PluginForPool", PoolType);
        await using var provider = Provider();

        var registry = provider.GetRequiredService<PluginRegistry>();

        var factory = registry.Find(PoolType).Should().BeOfType<PooledPluginFactory>().Subject;
        var declared = PluginDeclarations.Of(new PluginTypeDescriber().Describe(
            new DescribeTypeRequest(PoolFixtureAssemblies.PathOf("PluginForPool"), PoolType)));
        PluginDeclarations.FirstDifference(declared, factory.Declared).Should().BeNull();
        factory.DisplayName.Should().Be(declared.Factory!.DisplayName);
        factory.ConfigurationSchema.Should().BeEquivalentTo(declared.Factory.ConfigurationSchema);
        factory.RequestedPermissions.Should().Equal(declared.Factory.RequestedPermissions);
        factory.RequestedDeviceTypes.Should().Equal(declared.Factory.RequestedDeviceTypes);
        factory.RequestedHosts.Should().Equal(declared.Factory.RequestedHosts);
        factory.DiscoveryMatchers.Should().BeEquivalentTo(declared.Factory.DiscoveryMatchers);
        factory.Version.Should().Be("1.0.0");
        registry.FindRegistered(PoolType)!.Version.Should().Be("1.0.0");
        registry.IsLoadedFromDirectory(PoolType, directory).Should().BeTrue();
        registry.IsLoadedFromDirectory(PoolType, Path.Combine(root, "elsewhere")).Should().BeFalse();
    }

    [Fact]
    public async Task Boot_marks_a_blocks_only_plugin_instanceless()
    {
        Install("PluginWithBlocksOnly", BlocksType);
        await using var provider = Provider();

        var registry = provider.GetRequiredService<PluginRegistry>();

        registry.Find(BlocksType).Should().BeNull();
        registry.IsInstanceless(BlocksType, "1.0.0").Should().BeTrue();
        provider.GetRequiredService<NativePluginBoot>().PartsOwners.Should().ContainSingle(owner => owner.PluginTypeId == BlocksType);
    }

    [Fact]
    public async Task Boot_records_a_refusal_as_the_types_registration_occurrence()
    {
        var directory = Install("PluginForPool", PoolType);
        Edit(directory, manifest => manifest.Remove(PluginDeclarationSchema.Member));
        Install("PluginWithBlocksOnly", BlocksType);
        await using var provider = Provider();

        var registry = provider.GetRequiredService<PluginRegistry>();
        var records = provider.GetRequiredService<PluginRuntimeRecords>();

        registry.Find(PoolType).Should().BeNull();
        var occurrence = records.Read(PoolType).Occurrences.Should().ContainSingle().Subject;
        occurrence.Key.Version.Should().Be("1.0.0");
        occurrence.LatestReason.Should().Be(
            $"{NativePluginRefusals.DeclarationMissing}: {NativePluginRefusals.DeclarationMissingProblem(PoolType, "1.0.0")}");
        registry.IsInstanceless(BlocksType, "1.0.0").Should().BeTrue("the other plugins still boot");
        records.Read(BlocksType).Occurrences.Should().BeEmpty();
    }

    [Fact]
    public async Task Boot_does_not_load_a_plugin_assembly()
    {
        Install("PluginForPool", PoolType);
        Install("PluginWithBlocksOnly", BlocksType);
        await using var provider = Provider();

        _ = provider.GetRequiredService<PluginRegistry>();
        await provider.GetRequiredService<IPooledPartsBoot>().RegisterBootAsync(CancellationToken.None);

        AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => !assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
            .Select(assembly => assembly.Location)
            .Should().NotContain(location => location.StartsWith(root, StringComparison.Ordinal));
        AppDomain.CurrentDomain.GetAssemblies()
            .SelectMany(assembly => System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly)!.Assemblies)
            .Where(assembly => !assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
            .Should().NotContain(assembly => assembly.Location.StartsWith(root, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_registry_and_the_parts_are_there_without_a_pool()
    {
        Install("PluginForPool", PoolType);
        await using var provider = Provider();

        var registry = provider.GetRequiredService<PluginRegistry>();
        await provider.GetRequiredService<IPooledPartsBoot>().RegisterBootAsync(CancellationToken.None);

        registry.GetAll().Select(factory => factory.PluginTypeId).Should().Contain(PoolType);
        provider.GetRequiredService<WorkflowBlockRegistry>().Find(EchoBlock).Should().BeOfType<PooledWorkflowBlockFactory>();
        provider.GetRequiredService<IWorkflowExecutionGate>().IsExecutionSuspended.Should().BeFalse();
    }

    [Fact]
    public async Task Boot_registration_lists_the_declared_block_of_an_instanceless_plugin()
    {
        Install("PluginWithBlocksOnly", BlocksType);
        await using var provider = Provider();

        _ = provider.GetRequiredService<PluginRegistry>();
        await provider.GetRequiredService<IPooledPartsBoot>().RegisterBootAsync(CancellationToken.None);

        provider.GetRequiredService<WorkflowBlockRegistry>().GetAll()
            .Select(block => block.BlockTypeId)
            .Should().Contain(CountingBlock);
    }

    [Fact]
    public async Task Boot_registers_the_triggers_of_a_triggers_only_plugin_without_a_pool()
    {
        Install("PluginWithTrigger", TriggerType);
        await using var provider = Provider();

        var registry = provider.GetRequiredService<PluginRegistry>();
        await provider.GetRequiredService<IPooledPartsBoot>().RegisterBootAsync(CancellationToken.None);

        registry.Find(TriggerType).Should().BeNull();
        registry.IsInstanceless(TriggerType, "1.0.0").Should().BeTrue();
        provider.GetRequiredService<NativePluginBoot>().PartsOwners.Should().ContainSingle(owner => owner.PluginTypeId == TriggerType);
        provider.GetRequiredService<TriggerPluginRegistry>().OwnedBy(TriggerType).Should().Equal(FixtureTrigger);
    }

    [Fact]
    public async Task Boot_audits_the_refusal_of_a_type()
    {
        var directory = Install("PluginForPool", PoolType);
        Edit(directory, manifest => manifest.Remove(PluginDeclarationSchema.Member));
        var audit = Substitute.For<IAuditWriter>();
        await using var provider = Provider(services =>
        {
            services.RemoveAll<IAuditWriter>();
            services.AddSingleton(audit);
        });

        _ = provider.GetRequiredService<PluginRegistry>();

        await Spin.UntilAsync(
            () => audit.ReceivedCalls().Any(call => call.GetArguments()[0] is AuditEntry { Action: "plugin.load.rejected" }),
            because: "the refusal of the type is audited");
        var entry = audit.ReceivedCalls().Select(call => call.GetArguments()[0]).OfType<AuditEntry>()
            .Single(candidate => candidate.Action == "plugin.load.rejected");
        entry.EntityType.Should().Be("PluginType");
        System.Text.Json.JsonSerializer.Serialize(entry.Metadata).Should()
            .Contain(PoolType).And.Contain(NativePluginRefusals.DeclarationMissing);
    }

    [Fact]
    public async Task Boot_records_a_missing_entry_assembly_without_a_version()
    {
        var directory = Install("PluginForPool", PoolType);
        File.Delete(Path.Combine(directory, "PluginForPool.dll"));
        await using var provider = Provider();

        _ = provider.GetRequiredService<PluginRegistry>();

        var occurrence = provider.GetRequiredService<PluginRuntimeRecords>().Read(PoolType).Occurrences.Should().ContainSingle().Subject;
        occurrence.Key.Version.Should().BeNull();
        occurrence.LatestReason.Should().StartWith(NativePluginRefusals.EntryDllMissing);
    }

    [Fact]
    public async Task A_cluster_mutex_with_too_little_validity_fails_the_start_with_no_type_configured()
    {
        await using var provider = Provider(configure: services => services.Configure<ClusterMutexOptions>(options =>
        {
            options.TimeToLive = TimeSpan.FromSeconds(15);
            options.RenewInterval = TimeSpan.FromSeconds(4);
        }));

        var read = () => provider.GetRequiredService<IOptions<ClusterMutexOptions>>().Value;

        read.Should().Throw<OptionsValidationException>().Which.Message.Should().Contain("pooled plugins check their connection leases");
    }

    private string Install(string fixture, string pluginTypeId, string version = "1.0.0")
    {
        var source = PoolFixtureAssemblies.PathOf(fixture);
        var directory = Path.Combine(root, pluginTypeId, version);
        Directory.CreateDirectory(directory);
        File.Copy(source, Path.Combine(directory, Path.GetFileName(source)), overwrite: true);
        DeclaredManifests.Write(directory, source, pluginTypeId, version);
        return directory;
    }

    private static void Edit(string directory, Action<JsonObject> change)
    {
        var path = Path.Combine(directory, InstalledPluginManifest.FileName);
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        change(manifest);
        File.WriteAllText(path, manifest.ToJsonString());
    }

    private ServiceProvider Provider(Action<IServiceCollection>? configure = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1",
            ["Plugins:PluginsDirectory"] = root,
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.RemoveAll<IConnectionMultiplexer>();
        services.AddSingleton(Substitute.For<IConnectionMultiplexer>());
        services.RemoveAll<IHostApplicationLifetime>();
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        services.Replace(ServiceDescriptor.Scoped(_ => new ReeveDbContext(
            new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options)));
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Api";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = Directory.GetCurrentDirectory();

        public string EnvironmentName { get; set; } = Environments.Development;

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = Directory.GetCurrentDirectory();
    }
}

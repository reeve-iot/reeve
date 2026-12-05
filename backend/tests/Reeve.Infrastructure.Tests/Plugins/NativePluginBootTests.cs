using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Bootstrap;
using PluginGrant = Reeve.Domain.Entities.PluginGrant;
using PluginInstallation = Reeve.Domain.Entities.PluginInstallation;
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
    private readonly CapturedLogs logs = new();

    public NativePluginBootTests() => Directory.CreateDirectory(root);

    public void Dispose()
    {
        Directory.Delete(root, recursive: true);
        if (Directory.Exists(root + "-install"))
            Directory.Delete(root + "-install", recursive: true);
    }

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

    [Fact]
    public async Task Boot_refuses_a_reserved_plugin_type_id_and_still_boots_the_others()
    {
        Install("PluginForPool", "instances", describedAs: PoolType);
        Install("PluginWithBlocksOnly", BlocksType);
        await using var provider = Provider();

        var registry = provider.GetRequiredService<PluginRegistry>();
        var records = provider.GetRequiredService<PluginRuntimeRecords>();

        registry.Find("instances").Should().BeNull();
        records.Read("instances").Occurrences.Should().ContainSingle()
            .Which.LatestReason.Should().StartWith("reserved_plugin_type_id: ");
        registry.IsInstanceless(BlocksType, "1.0.0").Should().BeTrue("the scan still registers everything else it finds under the same root");
        logs.Errors.Should().Contain(entry => entry.Contains("instances") && entry.Contains("api/plugins"));
    }

    [Fact]
    public async Task Boot_indexes_the_discovery_matchers_a_manifest_declares_without_recording_a_boot_only_kind()
    {
        Install("PluginWithDiscoveryMatcher", "discovery-matcher-fixture");
        await using var provider = Provider();

        _ = provider.GetRequiredService<PluginRegistry>();

        provider.GetRequiredService<NativePluginBoot>().MatcherIndex.HasMatchersFor("discovery-matcher-fixture").Should().BeTrue();
        provider.GetRequiredService<NativeBootLedger>().BootOnlyPartsOf("discovery-matcher-fixture").Should().BeNull();
    }

    [Fact]
    public async Task Boot_notes_a_plugin_without_a_factory_at_its_version_and_records_no_occurrence()
    {
        Install("PluginWithTrigger", TriggerType);
        await using var provider = Provider();

        _ = provider.GetRequiredService<PluginRegistry>();

        var ledger = provider.GetRequiredService<NativeBootLedger>();
        ledger.TypesWithoutFactory.Should().Contain(TriggerType, "1.0.0");
        ledger.Occurrences.Should().BeEmpty();
    }

    [Fact]
    public async Task A_host_whose_install_records_cannot_be_read_fails_the_boot_and_removes_nothing()
    {
        var directory = Install("PluginForPool", PoolType);
        await using var provider = Provider(services =>
            services.Replace(ServiceDescriptor.Scoped<ReeveDbContext>(_ => throw new TimeoutException("database unreachable"))));

        var act = () => provider.GetRequiredService<PluginRegistry>();

        act.Should().Throw<TimeoutException>("the highest version on disk is a guess about which one was installed");
        provider.GetRequiredService<NativeBootLedger>().FactoryVersions.Should().BeEmpty();
        Directory.Exists(directory).Should().BeTrue("a failed read says nothing about which types are recorded");
        logs.Errors.Should().Contain(entry => entry.Contains("plugin_installations"));
    }

    [Fact]
    public async Task A_padded_installation_row_still_pins_its_type_and_does_not_wipe_the_pin_of_another()
    {
        Install("PluginForPool", PoolType, "1.0.0");
        Install("PluginForPool", PoolType, "2.0.0");
        await using (var db = Database())
        {
            db.PluginInstallations.Add(Padded(new PluginInstallation(RepositoryId, PoolType, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch), PoolType + " "));
            db.PluginInstallations.Add(Padded(new PluginInstallation(RepositoryId, "widget", "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch), " widget "));
            await db.SaveChangesAsync();
        }

        await using var provider = Provider();

        provider.GetRequiredService<PluginRegistry>().FindRegistered(PoolType)!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_padded_and_an_unpadded_row_of_one_type_are_one_type_and_resolve_to_the_newest()
    {
        Install("PluginForPool", PoolType, "1.0.0");
        Install("PluginForPool", PoolType, "2.0.0");
        await using (var db = Database())
        {
            db.PluginInstallations.Add(new PluginInstallation(RepositoryId, PoolType, "2.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch.AddDays(2)));
            db.PluginInstallations.Add(Padded(new PluginInstallation(OtherRepositoryId, PoolType, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch), PoolType + " "));
            await db.SaveChangesAsync();
        }

        await using var provider = Provider();

        provider.GetRequiredService<PluginRegistry>().FindRegistered(PoolType)!.Version.Should().Be("2.0.0");
    }

    [Fact]
    public async Task The_installation_record_wins_over_a_grant_that_disagrees()
    {
        Install("PluginForPool", PoolType, "1.0.0");
        Install("PluginForPool", PoolType, "2.0.0");
        await using (var db = Database())
        {
            db.PluginInstallations.Add(new PluginInstallation(RepositoryId, PoolType, "1.0.0", Guid.NewGuid(), DateTimeOffset.UtcNow));
            db.PluginGrants.Add(new PluginGrant(Guid.NewGuid(), PoolType, [], [], [], DateTimeOffset.UtcNow, installedVersion: "2.0.0"));
            await db.SaveChangesAsync();
        }

        await using var provider = Provider();

        provider.GetRequiredService<PluginRegistry>().FindRegistered(PoolType)!.Version.Should().Be("1.0.0");
    }

    [Fact]
    public async Task A_record_stored_with_padding_still_counts_as_a_record_of_a_type_under_the_install_root()
    {
        var installRoot = root + "-install";
        var directory = Install("PluginForPool", PoolType, under: Path.Combine(installRoot, Guid.NewGuid().ToString("D")));
        await using (var db = Database())
        {
            db.PluginInstallations.Add(Padded(new PluginInstallation(RepositoryId, PoolType, "1.0.0", Guid.NewGuid(), DateTimeOffset.UnixEpoch), PoolType + " "));
            await db.SaveChangesAsync();
        }

        await using var provider = Provider(customRoot: installRoot);

        provider.GetRequiredService<PluginRegistry>().Find(PoolType).Should().BeOfType<PooledPluginFactory>();
        Directory.Exists(directory).Should().BeTrue();
        logs.Warnings.Should().NotContain(entry => entry.Contains("no install record"));
    }

    private static readonly Guid RepositoryId = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherRepositoryId = Guid.Parse("66666666-7777-8888-9999-000000000000");

    private ReeveDbContext Database() =>
        new(new DbContextOptionsBuilder<ReeveDbContext>().UseInMemoryDatabase(databaseName).Options);

    private static PluginInstallation Padded(PluginInstallation installation, string pluginTypeId)
    {
        typeof(PluginInstallation).GetProperty(nameof(PluginInstallation.PluginTypeId))!.SetValue(installation, pluginTypeId);
        return installation;
    }

    private sealed class CapturedLogs : ILoggerProvider
    {
        private readonly List<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<string> Errors => Of(level => level >= LogLevel.Error);

        public IReadOnlyList<string> Warnings => Of(level => level == LogLevel.Warning);

        public ILogger CreateLogger(string categoryName) => new Capture(this);

        public void Dispose()
        {
        }

        private IReadOnlyList<string> Of(Func<LogLevel, bool> level)
        {
            lock (entries)
            {
                return [.. entries.Where(entry => level(entry.Level)).Select(entry => entry.Message)];
            }
        }

        private sealed class Capture(CapturedLogs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.entries)
                {
                    owner.entries.Add((logLevel, formatter(state, exception)));
                }
            }
        }
    }

    private string Install(string fixture, string pluginTypeId, string version = "1.0.0", string? describedAs = null, string? under = null)
    {
        var source = PoolFixtureAssemblies.PathOf(fixture);
        var directory = Path.Combine(under ?? Path.Combine(root, pluginTypeId), version);
        Directory.CreateDirectory(directory);
        File.Copy(source, Path.Combine(directory, Path.GetFileName(source)), overwrite: true);
        DeclaredManifests.Write(directory, source, pluginTypeId, version, describedAs: describedAs);
        return directory;
    }

    private static void Edit(string directory, Action<JsonObject> change)
    {
        var path = Path.Combine(directory, InstalledPluginManifest.FileName);
        var manifest = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        change(manifest);
        File.WriteAllText(path, manifest.ToJsonString());
    }

    private ServiceProvider Provider(Action<IServiceCollection>? configure = null, string? customRoot = null)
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
        if (customRoot is not null)
            settings["Plugins:CustomPluginsDirectory"] = customRoot;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ILoggerProvider>(logs);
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

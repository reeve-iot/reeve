using Reeve.Contracts.Household;
using Reeve.Contracts.Devices;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.BabyMonitor;
using Reeve.Infrastructure.Automations.Seams;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.Infrastructure.Workflows.Reconciling;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Core.Compilation;
using ReeveWorkflow.Core.Execution;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.EntityFrameworkCore;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class WorkflowHostSeamRegistrationTests
{
    private static IServiceCollection Collection(params (string Key, string Value)[] settings)
    {
        var values = new Dictionary<string, string?>
        {
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Workflow:Engine:ReplicaId"] = $"seam-{Guid.NewGuid():N}",
        };
        foreach (var (key, value) in settings)
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostApplicationLifetime>(new StubLifetime());
        services.AddSingleton(Substitute.For<IBabyMonitorMessageSender>());
        services.AddSingleton<Reeve.Application.Automations.IWorkflowExecutionNotifier, StubLiveNotifier>();
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddPoolClusterStore();
        services.AddClusterServices(configuration);
        services.AddSingleton(Substitute.For<Reeve.Application.Authentication.IHubCredentialRevocationNotifier>());
        services.AddSingleton(Substitute.For<Reeve.Application.BabyMonitor.IBabyMonitorMessageSender>());
        return services;
    }

    private static ServiceProvider Container() => Collection().BuildServiceProvider();

    private static ServiceDescriptor Effective(IServiceCollection services, Type seam) =>
        services.LastOrDefault(d => d.ServiceType == seam)
        ?? throw new InvalidOperationException($"Nothing at all is registered for {seam.Name}.");

    [Fact]
    public async Task Every_service_forwarded_to_the_backend_silo_resolves_from_the_host()
    {
        await using var provider = Container();

        var forwards = provider.GetServices<Reeve.Infrastructure.BackendCluster.BackendSiloForward>()
            .Select(forward => forward.ServiceType)
            .ToList();

        forwards.Should().Contain(
        [
            typeof(IMachineRunStore), typeof(Reeve.Infrastructure.Workflows.Grains.WorkflowAdmissionRecorder),
            typeof(Reeve.Infrastructure.Workflows.Grains.IWorkflowRunKernels),
        ]);
        forwards.Select(provider.GetRequiredService).Should().NotContainNulls();
    }

    [Fact]
    public async Task The_run_grain_compiles_its_programs_from_the_stored_versions_of_the_production_composition()
    {
        await using var provider = Container();

        provider.GetRequiredService<ReeveWorkflow.Machine.Kernel.IMachineProgramSource>()
            .Should().BeOfType<Reeve.Infrastructure.Workflows.Grains.WorkflowRunProgramSource>();
        provider.GetRequiredService<Reeve.Infrastructure.Workflows.Grains.WorkflowPrograms>().Should().NotBeNull();
        provider.GetRequiredService<ReeveWorkflow.Machine.MachineLeafRunner>().Should().NotBeNull();
    }

    [Fact]
    public async Task The_front_door_resolves_in_the_production_composition_and_captures_no_scoped_service()
    {
        var services = Collection();
        services.AddSingleton(Substitute.For<Reeve.Infrastructure.BackendCluster.IBackendCluster>());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        provider.GetRequiredService<Reeve.Infrastructure.Workflows.Starts.IWorkflowStarts>().Should().NotBeNull();
    }

    [Theory]
    [InlineData(typeof(IWorkflowMetrics), typeof(ReeveWorkflowMetrics), ServiceLifetime.Singleton)]
    [InlineData(typeof(IWorkflowAuditSink), typeof(ReeveWorkflowAuditSink), ServiceLifetime.Scoped)]
    [InlineData(typeof(IWorkflowAuthorization), typeof(ReeveWorkflowAuthorization), ServiceLifetime.Scoped)]
    [InlineData(typeof(IWorkflowStore), typeof(StateWorkflowStore), ServiceLifetime.Scoped)]
    public void The_registration_a_resolve_would_use_is_Reeves(Type seam, Type expected, ServiceLifetime lifetime)
    {
        var descriptor = Effective(Collection(), seam);

        descriptor.ImplementationType.Should().Be(expected);
        descriptor.Lifetime.Should().Be(lifetime);
    }

    private sealed class StubLiveNotifier : Reeve.Application.Automations.IWorkflowExecutionNotifier
    {
        public Task NotifyNodeStartedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyNodeCompletedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, IReadOnlyDictionary<string, object?> outputs, long durationMs, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task NotifyNodeFailedAsync(Guid workflowId, Guid executionId, string nodeId, IReadOnlyDictionary<string, object?> inputs, string error, long durationMs, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task The_seams_the_library_keeps_are_the_librarys_own()
    {
        await using var provider = Container();
        await using var scope = provider.CreateAsyncScope();

        scope.ServiceProvider.GetRequiredService<IWorkflowRunScopeFactory>()
            .Should().BeOfType<ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunScopeFactory>();
        scope.ServiceProvider.GetRequiredService<IWorkflowRunJournal>()
            .Should().BeOfType<ReeveWorkflow.EntityFrameworkCore.EfWorkflowRunJournal>();
        scope.ServiceProvider.GetRequiredService<ReeveWorkflow.Core.Catalog.IWorkflowCatalog>()
            .Should().BeOfType<ReeveWorkflow.EntityFrameworkCore.WorkflowCatalog>();
    }

    [Fact]
    public void The_read_side_is_registered_once_and_by_the_library()
    {
        Collection().Where(d => d.ServiceType == typeof(ReeveWorkflow.Core.Catalog.IWorkflowCatalog))
            .Should().ContainSingle();
    }

    [Fact]
    public void Each_scope_has_its_own_http_call_recorder_and_the_library_drains_no_contributor()
    {
        using var provider = Container();
        using var scope = provider.CreateScope();
        using var other = provider.CreateScope();

        var recorder = scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder>();

        scope.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder>()
            .Should().BeSameAs(recorder);
        other.ServiceProvider.GetRequiredService<Reeve.Infrastructure.Plugins.IWorkflowHttpCallRecorder>()
            .Should().NotBeSameAs(recorder);
        scope.ServiceProvider.GetServices<IWorkflowRunLogContributor>().Should().BeEmpty();
    }

    [Fact]
    public void No_workflow_seam_Reeve_owns_is_left_on_a_library_default()
    {
        var services = Collection();
        var reeveOwns = new[]
        {
            typeof(IWorkflowMetrics),
            typeof(IWorkflowAuditSink), typeof(IWorkflowAuthorization),
            typeof(ReeveWorkflow.Core.Execution.IWorkflowBlocks),
            typeof(IWorkflowLeaderGate),
        };

        var reeveAssembly = typeof(ReeveWorkflowMetrics).Assembly;
        var notReeves = reeveOwns
            .Select(seam => (Seam: seam, From: DeclaringAssembly(Effective(services, seam))))
            .Where(x => x.From != reeveAssembly)
            .Select(x => $"{x.Seam.Name} <- {x.From?.GetName().Name ?? "unknown"}")
            .ToArray();

        notReeves.Should().BeEmpty(
            "a seam that fell back to the library's own answer stops doing what this host needs, and the "
            + "authorization one stops it by denying every capability without an error anywhere");
    }

    [Fact]
    public void Reeves_record_types_are_in_the_served_port_type_vocabulary()
    {
        using var provider = Container();

        var types = provider.GetRequiredService<CompilationOptions>().Vocabulary.Types
            .Where(t => t.Owner == "host").ToDictionary(t => t.Name);

        string[] subtypes = [.. Enum.GetNames<Reeve.Contracts.Devices.Canonical.DeviceType>().Where(name => name != "Unknown").Select(name => name + "Device")];

        string[] channelAtoms = ["OutletChannel", "SwitchChannel"];

        types.Keys.Should().BeEquivalentTo(["Device", "Room", "Scene", .. subtypes, .. channelAtoms],
            "the editor's port-type registry is seeded from this vocabulary; DeviceCapability is no longer a type");
        types["Device"].ClrType.Should().Be<Reeve.Contracts.Devices.DeviceRef>();
        types["Room"].ClrType.Should().Be<Reeve.Contracts.Household.RoomRef>();
        types["Scene"].ClrType.Should().Be<Guid>();
        foreach (var plain in new[] { "Device", "Room", "Scene" })
        {
            types[plain].Aliases.Should().BeEmpty($"{plain} has no alias");
            types[plain].WidensTo.Should().BeEmpty($"{plain} has no row");
        }

        foreach (var name in subtypes)
        {
            types[name].ClrType.Should().Be<Reeve.Contracts.Devices.DeviceRef>($"{name} has Device's CLR type and so its one JSON form");
            types[name].WidensTo.Should().Equal(["Device"], $"{name} has one row, to Device");
            types[name].Aliases.Should().BeEmpty($"{name} has no alias");
        }

        foreach (var name in channelAtoms)
        {
            types[name].ClrType.Should().Be<Application.Automations.PropertyRef>($"{name} is a Property<Boolean> site and has Property's one JSON form");
            types[name].WidensTo.Should().Equal(["Property<Boolean>"], $"{name} has one row, to Property<Boolean>");
            types[name].Aliases.Should().BeEmpty($"{name} has no alias");
        }
    }

    [Fact]
    public void The_compilation_sweep_timer_stays_off_on_a_serving_replica()
    {
        var services = Collection();

        var sweepTimers = services.Where(d =>
            d.ServiceType == typeof(IHostedService)
            && d.ImplementationFactory is not null
            && d.ImplementationFactory.Method.ReturnType == typeof(WorkflowCompilationSweepService));

        sweepTimers.Should().BeEmpty(
            "CompilationSweep.Enabled must stay false; the --compilation-sweep operator command runs it on demand instead");
    }

    [Fact]
    public async Task Every_hosted_service_the_library_registers_can_actually_be_built()
    {
        var collection = Collection();
        collection.AddSingleton<Reeve.Application.Automations.IWorkflowExecutionNotifier>(new StubNotifier());
        await using var provider = collection.BuildServiceProvider();

        var libraryServices = collection
            .Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationFactory is not null)
            .Where(d => d.ImplementationFactory!.Method.ReturnType.Assembly.GetName().Name
                ?.StartsWith("ReeveWorkflow", StringComparison.Ordinal) == true)
            .ToArray();

        libraryServices.Should().NotBeEmpty("the library still hosts services of its own, and this reads them");

        foreach (var descriptor in libraryServices)
        {
            var build = () => descriptor.ImplementationFactory!(provider);
            build.Should().NotThrow(
                $"{descriptor.ImplementationFactory!.Method.ReturnType.Name} refusing in its factory is a "
                + "top-level boot failure, and the descriptor list says nothing about it");
        }
    }

    private sealed class StubNotifier : Reeve.Application.Automations.IWorkflowExecutionNotifier
    {
        public Task NotifyNodeStartedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task NotifyNodeCompletedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, IReadOnlyDictionary<string, object?> outputs,
            long durationMs, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task NotifyNodeFailedAsync(Guid workflowId, Guid executionId, string nodeId,
            IReadOnlyDictionary<string, object?> inputs, string error, long durationMs,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static System.Reflection.Assembly? DeclaringAssembly(ServiceDescriptor descriptor) =>
        descriptor.ImplementationType?.Assembly
        ?? descriptor.ImplementationInstance?.GetType().Assembly
        ?? descriptor.ImplementationFactory?.Method.DeclaringType?.Assembly;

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

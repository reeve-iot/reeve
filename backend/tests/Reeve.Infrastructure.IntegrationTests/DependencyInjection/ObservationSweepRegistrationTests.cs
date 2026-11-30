using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Cluster.Units;
using Reeve.Infrastructure.DependencyInjection;
using Reeve.Infrastructure.Workloads.Gateway.Observation;
using Xunit;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.DependencyInjection;

public sealed class ObservationSweepRegistrationTests
{
    [Fact]
    public async Task The_sweep_is_a_unit_kind_the_library_places_and_runs()
    {
        var services = Registered(clustered: true);
        await using var provider = services.BuildServiceProvider();

        services.Should().ContainSingle(d => d.ImplementationInstance is ReeveUnitKind
            && ((ReeveUnitKind)d.ImplementationInstance).Kind == ObservationSweepOwnedUnit.Key
            && ((ReeveUnitKind)d.ImplementationInstance).Unit == typeof(ObservationSweepOwnedUnit));
        provider.GetRequiredService<ReeveUnit<ObservationSweepOwnedUnit>>().Should().BeAssignableTo<Reeve.Cluster.IOwnedUnit>();
    }

    [Fact]
    public async Task Explicit_enablement_on_one_replica_reaches_redis_but_unset_does_not()
    {
        await using var enabled = Registered(clustered: false, enabled: true).BuildServiceProvider();
        var enabledUnit = enabled.GetRequiredService<ObservationSweepOwnedUnit>();
        await enabledUnit.StartAsync(CancellationToken.None);
        try
        {
            await EventuallyAsync(() => enabled.GetRequiredService<ObservationRedisConnection>().IsConnectionCreated,
                "explicit enablement runs the sweep against Redis");
        }
        finally { await enabledUnit.StopAsync(CancellationToken.None); }

        await using var unset = Registered(clustered: false).BuildServiceProvider();
        var unsetUnit = unset.GetRequiredService<ObservationSweepOwnedUnit>();
        await unsetUnit.StartAsync(CancellationToken.None);
        await EventuallyAsync(() => unsetUnit.Passes > 0, "the owned unit still runs");
        await unsetUnit.StopAsync(CancellationToken.None);
        unset.GetRequiredService<ObservationRedisConnection>().IsConnectionCreated.Should().BeFalse(
            "without opt-in on an unclustered host, the sweep does not touch Redis");
    }

    [Fact]
    public async Task A_multi_replica_host_with_the_feature_on_does_reach_redis()
    {
        await using var provider = Registered(clustered: true, enabled: true).BuildServiceProvider();
        var unit = provider.GetRequiredService<ObservationSweepOwnedUnit>();
        var connection = provider.GetRequiredService<ObservationRedisConnection>();

        await unit.StartAsync(CancellationToken.None);
        try
        {
            await EventuallyAsync(() => connection.IsConnectionCreated, "the pass asked Redis for the liveness key");
        }
        finally
        {
            await unit.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task The_unit_sweeps_again_when_the_clock_it_was_given_says_the_interval_passed()
    {
        await using var provider = Registered(clustered: false, enabled: true).BuildServiceProvider();
        var clock = new ManualTimers();
        var unit = new ObservationSweepOwnedUnit(provider.GetRequiredService<ObservationSweeper>(),
            provider.GetRequiredService<IOptions<WorkloadObservationReplicationOptions>>(), clock,
            NullLogger<ObservationSweepOwnedUnit>.Instance);

        await unit.StartAsync(CancellationToken.None);
        try
        {
            await EventuallyAsync(() => unit.Passes == 1, "the unit ran its first pass at once");
            clock.Fire();
            await EventuallyAsync(() => unit.Passes == 2, "the injected clock, not the wall clock, drives the next pass");
        }
        finally
        {
            await unit.StopAsync(CancellationToken.None);
        }
    }

    private static async Task EventuallyAsync(Func<bool> condition, string because)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            if (deadline.IsCancellationRequested) throw new TimeoutException($"Expected that {because}.");
            await Task.Delay(10);
        }
    }

    private static ServiceCollection Registered(bool clustered, bool? enabled = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Coordination:Clustered"] = clustered ? "true" : "false",
            ["Workflow:Engine:ReplicaId"] = "registration-test-replica",
            ["BootstrapAdmin:InitialPassword"] = "not-a-real-password-just-long-enough",
            ["ConnectionStrings:PrimaryDatabase"] = "Host=localhost;Database=reeve;Username=u;Password=p",
            ["REPLICA_ID"] = "test-replica",
            ["Authentication:Jwt:SigningKey"] = new string('j', 64),
            ["Authentication:Oidc:StateSigningKey"] = new string('o', 64),
            ["Redis:ConnectionString"] = "127.0.0.1:1,abortConnect=false,connectTimeout=100",
        };
        if (enabled is { } value) settings["Workloads:ObservationReplication:Enabled"] = value.ToString();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<Reeve.Application.Bootstrap.ISafeModeState>(new NotSafeMode());
        services.AddInfrastructure(configuration, new StubEnvironment());
        services.AddPermissivePluginGenerationGuard();
        services.AddClusterCapture(configuration);
        return services;
    }

    private sealed class ManualTimers : TimeProvider
    {
        private readonly List<(TimerCallback Callback, object? State)> _timers = [];

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_timers) _timers.Add((callback, state));
            return new StillTimer();
        }

        public void Fire()
        {
            List<(TimerCallback Callback, object? State)> timers;
            lock (_timers) timers = [.. _timers];
            foreach (var (callback, state) in timers) callback(state);
        }

        private sealed class StillTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class NotSafeMode : Reeve.Application.Bootstrap.ISafeModeState
    {
        public bool IsActive => false;

        public string? Reason => null;

        public bool IsAutoEngaged => false;
    }

    private sealed class StubEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Reeve.Tests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public string EnvironmentName { get; set; } = Environments.Production;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
    }
}

using System.Collections.Concurrent;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.BackendCluster.Link;
using Reeve.Infrastructure.Maintenance;
using Reeve.Infrastructure.Maintenance.Registration;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class SecretReferencesStepTests : IAsyncDisposable
{
    private const string Key = "vault:app/a#k";
    private const string Other = "vault:app/b#k";
    private const string Old = "old-secret-value";
    private const string New = "new-secret-value";

    private readonly Home home = new();

    public ValueTask DisposeAsync() => home.DisposeAsync();

    [Fact]
    public async Task A_value_that_changed_in_the_memory_of_one_replica_restarts_the_plugin_once()
    {
        var plugin = home.AddPlugin("Lamp", Key);
        home.AddReplicas(2);
        await home.Replicas[1].HoldAsync(Key, Old);
        home.Values[Key] = New;

        (await home.RunAsync()).Should().Be(new StepOutcome.Done("1 plugin restarted"));
        (await home.RunAsync()).Should().Be(new StepOutcome.Done());

        home.Restarts.Should().Equal(plugin);
    }

    [Fact]
    public async Task A_value_that_changed_on_every_replica_restarts_each_plugin_once_after_every_replica_read_it_again()
    {
        var first = home.AddPlugin("Lamp", Key);
        var second = home.AddPlugin("Heating", Key, Other);
        home.AddPlugin("Radio", Other);
        home.AddReplicas(3);
        foreach (var replica in home.Replicas)
        {
            await replica.HoldAsync(Key, Old);
            await replica.HoldAsync(Other, "stable");
        }

        home.Values[Key] = New;
        var heldAtRestart = new List<string?>();
        home.OnRestart = _ => heldAtRestart.AddRange(home.Replicas.Select(replica => replica.Held(Key)));

        (await home.RunAsync()).Should().Be(new StepOutcome.Done("2 plugins restarted"));

        home.Restarts.Should().BeEquivalentTo([first, second]);
        heldAtRestart.Should().HaveCount(6).And.AllBe(New);
    }

    [Fact]
    public async Task Replicas_that_never_held_a_value_report_no_change_and_hold_it_afterwards()
    {
        home.AddPlugin("Lamp", Key);
        home.AddReplicas(3);
        home.Values[Key] = New;

        (await home.RunAsync()).Should().Be(new StepOutcome.Done());

        home.Restarts.Should().BeEmpty();
        home.Replicas.Select(replica => replica.Held(Key)).Should().AllBe(New);
    }

    [Fact]
    public async Task A_provider_that_is_down_keeps_the_old_value_and_restarts_nothing_and_is_audited_once()
    {
        home.AddPlugin("Lamp", Key);
        home.AddReplicas(1);
        await home.Replicas[0].HoldAsync(Key, Old);
        home.Values.Clear();

        (await home.RunAsync()).Should().Be(new StepOutcome.Done());
        await home.RunAsync();

        home.Restarts.Should().BeEmpty();
        home.Replicas[0].Held(Key).Should().Be(Old);
        home.Diagnostics.UnresolvedReferenceCount.Should().Be(1);
        await home.Audit.Received(1).TryWriteAsync(
            Arg.Is<AuditEntry>(entry => entry.Action == "secrets.resolve_failed" && JsonSerializer.Serialize(entry.Metadata).Contains(Key)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_replica_without_an_answer_is_named_in_the_log_and_does_not_stop_the_pass()
    {
        var plugin = home.AddPlugin("Lamp", Key);
        home.AddReplicas(3);
        await home.Replicas[0].HoldAsync(Key, Old);
        home.Replicas[1].Silent = true;
        home.Values[Key] = New;

        await home.RunAsync();

        home.Restarts.Should().Equal(plugin);
        home.Log.Lines.Should().ContainSingle(line => line.Contains("did not say which secrets changed")).Which.Should().Contain("replica-1");
    }

    [Fact]
    public async Task A_pass_no_replica_answers_fails()
    {
        home.AddPlugin("Lamp", Key);
        home.AddReplicas(2);
        home.Replicas.ForEach(replica => replica.Silent = true);

        var pass = () => home.RunAsync();

        await pass.Should().ThrowAsync<InvalidOperationException>().WithMessage("No replica answered*");
        home.Diagnostics.UnresolvedReferenceCount.Should().BeNull();
    }

    [Fact]
    public async Task Restarts_that_fail_do_not_stop_the_others_and_are_named_without_a_value()
    {
        var throws = home.AddPlugin("Lamp", Key);
        var refused = home.AddPlugin("Heating", Key);
        var restarts = home.AddPlugin("Radio", Key);
        home.AddReplicas(1);
        await home.Replicas[0].HoldAsync(Key, Old);
        home.Values[Key] = New;
        home.Outcomes[throws] = () => throw new InvalidOperationException($"no sign-in with {New}");
        home.Outcomes[refused] = () => new CallResult.Failed($"no sign-in with {New}", null);

        var pass = () => home.RunAsync();

        var failure = (await pass.Should().ThrowAsync<InvalidOperationException>()).Which;
        failure.Message.Should().Contain("Lamp").And.Contain("Heating").And.NotContain("Radio").And.NotContain(New);
        home.Restarts.Should().BeEquivalentTo([throws, refused, restarts]);
        home.Log.Lines.Should().NotContain(line => line.Contains(New));
    }

    [Fact]
    public async Task A_disabled_plugin_and_one_disabled_during_the_pass_are_not_counted()
    {
        var disabled = home.AddPlugin("Lamp", Key);
        var disabledMeanwhile = home.AddPlugin("Heating", Key);
        home.Enabled.Remove(disabled);
        home.Outcomes[disabledMeanwhile] = () => new CallResult.NotStarted(NotStartedReason.RowDisabled);
        home.AddReplicas(1);
        await home.Replicas[0].HoldAsync(Key, Old);
        home.Values[Key] = New;

        (await home.RunAsync()).Should().Be(new StepOutcome.Done());

        home.Restarts.Should().Equal(disabledMeanwhile);
    }

    [Fact]
    public async Task A_secret_nobody_refers_to_any_more_leaves_the_memory_of_every_replica()
    {
        home.AddPlugin("Lamp", Key);
        home.AddReplicas(2);
        foreach (var replica in home.Replicas)
        {
            await replica.HoldAsync(Key, Old);
            await replica.HoldAsync(Other, Old);
        }

        await home.RunAsync();

        home.Replicas.Select(replica => replica.Held(Other)).Should().AllBe(null);
        home.Replicas.Select(replica => replica.Held(Key)).Should().AllBe(Old);
    }

    [Fact]
    public async Task A_deployment_setting_that_does_not_resolve_is_counted_and_never_kept_in_memory()
    {
        const string setting = "vault:app/setting#k";
        home.AddPlugin("Lamp", Key);
        home.Occurrences.Add(new SecretReferenceOccurrence(setting, "setting", "deployment", "Database:Password"));
        home.AddReplicas(1);
        home.Values[Key] = Old;

        await home.RunAsync();
        home.Diagnostics.UnresolvedReferenceCount.Should().Be(1);
        var firstScan = home.Diagnostics.UnresolvedReferencesAsOf;

        home.Values[setting] = "fixed";
        home.Time.Advance(TimeSpan.FromMinutes(15));
        await home.RunAsync();

        home.Diagnostics.UnresolvedReferenceCount.Should().Be(0);
        home.Diagnostics.UnresolvedReferencesAsOf.Should().BeAfter(firstScan!.Value);
        home.Replicas[0].Held(setting).Should().BeNull();
    }

    [Fact]
    public async Task A_secret_that_cannot_be_read_does_not_hide_the_change_of_another_one()
    {
        var plugin = home.AddPlugin("Lamp", Key);
        home.AddPlugin("Radio", Other);
        home.AddReplicas(1);
        await home.Replicas[0].HoldAsync(Key, Old);
        await home.Replicas[0].HoldAsync(Other, Old);
        home.Values[Key] = New;
        home.Unreadable[Other] = new InvalidOperationException($"unexpected body {New}");

        await home.RunAsync();

        home.Restarts.Should().Equal(plugin);
        home.Replicas[0].Held(Other).Should().Be(Old);
        home.Diagnostics.UnresolvedReferenceCount.Should().Be(1);
        home.Log.Lines.Should().Contain(line => line.Contains(Other)).And.NotContain(line => line.Contains(New));
    }

    [Fact]
    public async Task An_answer_carries_the_names_and_no_value()
    {
        home.AddPlugin("Lamp", Key, Other);
        home.AddReplicas(1);
        await home.Replicas[0].HoldAsync(Key, Old);
        home.Values[Key] = New;

        await home.RunAsync();

        var answer = home.Answers.Should().ContainSingle().Subject;
        answer.Should().Contain(Key).And.Contain(Other).And.NotContain(Old).And.NotContain(New);
    }

    [Theory]
    [InlineData(null, 900)]
    [InlineData("1800", 1800)]
    [InlineData("5", 30)]
    [InlineData("1000000", 86400)]
    public void The_step_runs_at_the_configured_interval_within_half_a_minute_and_a_day(string? configured, int seconds)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SecretReferences:RefreshIntervalSeconds"] = configured })
            .Build();
        using var services = new ServiceCollection().AddSecretSteps(configuration).BuildServiceProvider();

        services.GetRequiredService<MaintenanceStepDefinition>().Should().Be(new MaintenanceStepDefinition(
            "secret-references", TimeSpan.FromSeconds(seconds), TimeSpan.FromMinutes(5), typeof(SecretReferencesStep)));
    }

    private sealed class Home : ISecretReferenceReader, ISecretResolver, IBackendReplicas, IReplicaRequests, IAsyncDisposable
    {
        private readonly IPluginInstanceManager plugins = Substitute.For<IPluginInstanceManager>();

        public Home()
        {
            Audit.TryWriteAsync(Arg.Any<AuditEntry>(), Arg.Any<CancellationToken>()).Returns(true);
            plugins.RestartInstanceWithResultAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                var plugin = call.Arg<Guid>();
                Restarts.Add(plugin);
                OnRestart(plugin);
                return Outcomes.TryGetValue(plugin, out var outcome) ? outcome() : new CallResult.Ok("1.0.0");
            });
        }

        public ConcurrentDictionary<string, string> Values { get; } = new();

        public Dictionary<string, Exception> Unreadable { get; } = [];

        public List<SecretReferenceOccurrence> Occurrences { get; } = [];

        public Dictionary<Guid, string> Enabled { get; } = [];

        public Dictionary<Guid, Func<CallResult>> Outcomes { get; } = [];

        public List<Guid> Restarts { get; } = [];

        public Action<Guid> OnRestart { get; set; } = _ => { };

        public List<Replica> Replicas { get; } = [];

        public ConcurrentQueue<string> Answers { get; } = new();

        public SecretDiagnosticsSnapshot Diagnostics { get; } = new();

        public FakeTimeProvider Time { get; } = new();

        public RecordedLog Log { get; } = new();

        public IAuditWriteConfirmation Audit { get; } = Substitute.For<IAuditWriteConfirmation>();

        public ReplicaInfo Self => Active[0];

        public IReadOnlyList<ReplicaInfo> Active =>
            [.. Replicas.Select(replica => new ReplicaInfo(replica.Id, "1.0.0", "10.0.0.1", DateTimeOffset.UnixEpoch))];

        public event Action Changed
        {
            add { }
            remove { }
        }

        public Guid AddPlugin(string name, params string[] references)
        {
            var id = Guid.NewGuid();
            Enabled[id] = name;
            Occurrences.AddRange(references.Select((reference, index) =>
                new SecretReferenceOccurrence(reference, SecretReferenceOccurrence.PluginInstance, id.ToString(), $"field{index}")));
            return id;
        }

        public void AddReplicas(int count) =>
            Replicas.AddRange(Enumerable.Range(0, count).Select(index => new Replica($"replica-{index}", this)));

        public Task<StepOutcome> RunAsync() =>
            new SecretReferencesStep(this, this, this, plugins, Replicas[0].Memory, Diagnostics, Time, Log.For<SecretReferencesStep>())
                .RunAsync(CancellationToken.None);

        public Task<IReadOnlyList<SecretReferenceOccurrence>> GetSecretReferenceOccurrencesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SecretReferenceOccurrence>>(Occurrences);

        public Task<IReadOnlyDictionary<Guid, string>> GetEnabledPluginNamesAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, string>>(Enabled);

        public Task<SecretValue> ResolveAsync(string reference, CancellationToken cancellationToken = default) =>
            Unreadable.TryGetValue(reference, out var failure) ? throw failure
            : Values.TryGetValue(reference, out var value) ? Task.FromResult(new SecretValue(value))
            : throw new SecretProviderException(SecretProviderFailureKind.Unavailable, "down");

        public Task<SecretValue> ResolveUncachedAsync(string reference, CancellationToken cancellationToken = default) =>
            ResolveAsync(reference, cancellationToken);

        public async Task<ReplicaAnswer<TAnswer>> AskAsync<TRequest, TAnswer>(
            string replicaId, TRequest request, TimeSpan timeout, CancellationToken ct)
        {
            var asked = Replicas.Single(replica => replica.Id == replicaId);
            var answer = asked.Silent
                ? null
                : await asked.Handlers.AnswerAsync(ReplicaRequestRoute.NameOf<TRequest>(), JsonSerializer.Serialize(request, ClusterBus.JsonOptions));
            if (answer is null)
            {
                return new ReplicaAnswer<TAnswer>.NoAnswer();
            }

            Answers.Enqueue(answer);
            return new ReplicaAnswer<TAnswer>.Answered(JsonSerializer.Deserialize<TAnswer>(answer, ClusterBus.JsonOptions)!);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var replica in Replicas)
            {
                await replica.DisposeAsync();
            }
        }
    }

    private sealed class Replica : IAsyncDisposable
    {
        private readonly Home home;
        private readonly ServiceProvider services;

        public Replica(string id, Home home)
        {
            Id = id;
            this.home = home;
            services = new ServiceCollection()
                .AddSingleton(home.Audit)
                .AddSingleton<ILogger<RefreshSecretNamesHandler>>(home.Log.For<RefreshSecretNamesHandler>())
                .AddSingleton<ILogger<ReplicaRequestHandlers>>(home.Log.For<ReplicaRequestHandlers>())
                .AddSingleton<ReplicaRequestHandlers>()
                .AddSingleton(provider => new CachedSecretResolver(
                    home, new KnownSecretRegistry(), new SecretResolutionFailureAuditor(provider.GetRequiredService<IServiceScopeFactory>())))
                .AddReplicaRequestHandler<RefreshSecretNamesHandler, RefreshSecretNames, RefreshedSecretNames>()
                .BuildServiceProvider(validateScopes: true);
        }

        public string Id { get; }

        public bool Silent { get; set; }

        public CachedSecretResolver Memory => services.GetRequiredService<CachedSecretResolver>();

        public ReplicaRequestHandlers Handlers => services.GetRequiredService<ReplicaRequestHandlers>();

        public string? Held(string reference) => Memory.TryGetCachedValue(reference, out var held) ? held.Value : null;

        public Task HoldAsync(string reference, string value)
        {
            home.Values[reference] = value;
            return Memory.ResolveAsync(reference);
        }

        public ValueTask DisposeAsync() => services.DisposeAsync();
    }

    private sealed class RecordedLog
    {
        private readonly ConcurrentQueue<string> lines = new();

        public IReadOnlyCollection<string> Lines => lines;

        public ILogger<T> For<T>() => new Logger<T>(this);

        private sealed class Logger<T>(RecordedLog log) : ILogger<T>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                log.lines.Enqueue($"{formatter(state, exception)} {exception}");
        }
    }
}

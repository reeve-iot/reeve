using System.Collections.Concurrent;
using System.Data.Common;
using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Application.Configuration;
using Reeve.Application.Generations;
using Reeve.Application.Secrets;
using Reeve.Domain.Applications;
using Reeve.Domain.Entities;
using Reeve.Domain.Workloads;
using Reeve.Infrastructure.Auditing;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Changes;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Secrets;
using Reeve.Infrastructure.Workloads.Consent;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Domain.Network;
using Reeve.Workloads.DependencyInjection;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Domain.DesiredSpec;
using Reeve.Workloads.Domain.Network;
using Reeve.Workloads.EntityFrameworkCore.Persistence;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.IntegrationTests.Workloads.Consent;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadParameterEditTransactionTests : IAsyncLifetime
{
    private const string PluginTypeId = "acme.zwave";
    private const string ApplicationTypeId = "matter-bridge";
    private const string WorkloadId = "controller";
    private const string AttachmentName = "iot-macvlan";
    private const string Reference = "ref:vault:apps/device#password";

    private static readonly DateTimeOffset At = new(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Stored Before = new(WorkloadNetworkAttachmentGrammar.OperatorNetworkMode, true, WorkloadNetworkMode.OperatorNetwork);
    private static readonly Stored After = new(WorkloadNetworkAttachmentGrammar.ClusterMode, false, WorkloadNetworkMode.Cluster);

    private readonly Guid instanceId = Guid.NewGuid();
    private readonly Guid groupInstanceId = Guid.NewGuid();
    private readonly RecordedChanges announced = new();
    private readonly Faults faults = new();
    private readonly PeerWrites peer = new();
    private readonly PinClearFault pinClearFault = new();
    private readonly Nudges nudges = new();

    private string connectionString = null!;
    private ServiceProvider services = null!;
    private Owner owner;

    public enum Owner
    {
        Plugin,
        Application,
    }

    public enum CancelledAt
    {
        ParametersWritten,
        PinCleared,
        ConsentBeingStored,
    }

    public async ValueTask InitializeAsync()
    {
        var database = $"parameter_tx_{Guid.NewGuid():N}";
        await using (var db = await TestDbContextFactory.CreateAsync(database))
        {
            await db.Workloads().Database.CanConnectAsync();
        }

        connectionString = TestDbContextFactory.ConnectionStringForTestDatabase(database);
        services = Compose();
        nudges.Read = StoredAsync;
        peer.Write = WriteAsPeerAsync;
    }

    public async ValueTask DisposeAsync() => await services.DisposeAsync();

    [Theory]
    [InlineData(Owner.Plugin)]
    [InlineData(Owner.Application)]
    public async Task An_edit_stores_everything_and_wakes_the_container_after_the_commit(Owner kind)
    {
        await SeedAsync(kind);
        await using var scope = services.CreateAsyncScope();

        var result = await EditAsync(scope, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        (await StoredAsync()).Should().Be(After);
        nudges.Seen.First().Should().Be(Before, "the library wakes the container before the commit");
        nudges.Seen.Last().Should().Be(After);
        await announced.DeploymentsAnnounced.WaitAsync(TimeSpan.FromSeconds(30));
        await ShouldBeBackOnItsOwnConnectionAsync(scope);
        (await AuditCountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(Owner.Plugin)]
    [InlineData(Owner.Application)]
    public async Task A_consent_the_database_refuses_leaves_the_parameters_the_pin_and_the_consent(Owner kind)
    {
        await SeedAsync(kind);
        await RefuseAsync(kind == Owner.Plugin ? typeof(PluginGrant) : typeof(WorkloadApplication), "UPDATE");
        await using var scope = services.CreateAsyncScope();

        var result = await EditAsync(scope, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ConsentNotRecorded);
        (await StoredAsync()).Should().Be(Before);
        nudges.Seen.Should().OnlyContain(seen => seen == Before);
        (await AuditCountAsync()).Should().Be(0);
        scope.ServiceProvider.GetRequiredService<ReeveDbContext>().ChangeTracker.Entries().Should().BeEmpty();
        scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>().ChangeTracker.Entries().Should().BeEmpty();
        await ShouldBeBackOnItsOwnConnectionAsync(scope);
    }

    [Theory]
    [InlineData(Owner.Plugin)]
    [InlineData(Owner.Application)]
    public async Task A_database_outage_while_the_consent_is_stored_propagates_and_stores_nothing(Owner kind)
    {
        await SeedAsync(kind);
        faults.OnSaving = () => throw new NpgsqlException("outage (test)", new IOException());
        await using var scope = services.CreateAsyncScope();

        var act = () => EditAsync(scope, CancellationToken.None);

        await act.Should().ThrowAsync<NpgsqlException>();
        (await StoredAsync()).Should().Be(Before);
        await ShouldBeBackOnItsOwnConnectionAsync(scope);
    }

    [Theory]
    [InlineData(Owner.Plugin)]
    [InlineData(Owner.Application)]
    public async Task A_pin_clear_that_fails_undoes_the_edit(Owner kind)
    {
        await SeedAsync(kind);
        pinClearFault.Armed = true;
        await using var scope = services.CreateAsyncScope();

        var act = () => EditAsync(scope, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("pin clear refused (test)");
        (await StoredAsync()).Should().Be(Before);
        (await AuditCountAsync()).Should().Be(0);
        await ShouldBeBackOnItsOwnConnectionAsync(scope);
    }

    [Theory]
    [InlineData(Owner.Plugin, CancelledAt.ParametersWritten)]
    [InlineData(Owner.Plugin, CancelledAt.PinCleared)]
    [InlineData(Owner.Plugin, CancelledAt.ConsentBeingStored)]
    [InlineData(Owner.Application, CancelledAt.ParametersWritten)]
    [InlineData(Owner.Application, CancelledAt.PinCleared)]
    [InlineData(Owner.Application, CancelledAt.ConsentBeingStored)]
    public async Task A_request_cancelled_between_the_writes_stores_none_of_them(Owner kind, CancelledAt point)
    {
        await SeedAsync(kind);
        using var request = new CancellationTokenSource();
        if (point == CancelledAt.ConsentBeingStored)
        {
            faults.OnSaving = request.Cancel;
        }
        else
        {
            var wake = point == CancelledAt.ParametersWritten ? 1 : 2;
            nudges.OnNudge = count =>
            {
                if (count == wake)
                {
                    request.Cancel();
                }
            };
        }

        await using var scope = services.CreateAsyncScope();

        var act = () => EditAsync(scope, request.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await StoredAsync()).Should().Be(Before);
        await ShouldBeBackOnItsOwnConnectionAsync(scope);
    }

    [Theory]
    [InlineData(Owner.Plugin)]
    [InlineData(Owner.Application)]
    public async Task A_request_cancelled_as_the_commit_starts_stores_all_of_the_writes(Owner kind)
    {
        await SeedAsync(kind);
        using var request = new CancellationTokenSource();
        faults.OnCommitting = request.Cancel;
        await using var scope = services.CreateAsyncScope();

        var result = await EditAsync(scope, request.Token);

        request.IsCancellationRequested.Should().BeTrue();
        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        (await StoredAsync()).Should().Be(After);
        nudges.Seen.Last().Should().Be(After);
    }

    [Theory]
    [InlineData(Owner.Plugin)]
    [InlineData(Owner.Application)]
    public async Task A_parameter_write_that_loses_one_race_is_retried_inside_the_transaction(Owner kind)
    {
        await SeedAsync(kind);
        peer.Races = 1;
        await using var scope = services.CreateAsyncScope();

        var result = await EditAsync(scope, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        peer.Written.Should().Be(1);
        (await StoredAsync()).Should().Be(After);
    }

    [Fact]
    public async Task A_parameter_write_that_loses_every_race_stores_nothing()
    {
        await SeedAsync(Owner.Plugin);
        peer.Races = WorkloadParameterEditGate.WriteAttempts;
        await using var scope = services.CreateAsyncScope();

        var result = await EditAsync(scope, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.ConcurrentWrite);
        (await StoredAsync()).Should().Be(Before);
        await ShouldBeBackOnItsOwnConnectionAsync(scope);
    }

    [Theory]
    [InlineData(Owner.Plugin)]
    [InlineData(Owner.Application)]
    public async Task An_audit_entry_the_database_refuses_does_not_undo_the_edit(Owner kind)
    {
        await SeedAsync(kind);
        await RefuseAsync(typeof(Reeve.Domain.Entities.AuditEntry), "INSERT");
        await using var scope = services.CreateAsyncScope();

        var result = await EditAsync(scope, CancellationToken.None);

        result.Outcome.Should().Be(WorkloadParameterEditGateOutcome.Success);
        (await StoredAsync()).Should().Be(After);
        (await AuditCountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Writes_of_both_contexts_are_announced_only_after_the_commit()
    {
        await SeedAsync(Owner.Plugin);
        await using var scope = services.CreateAsyncScope();

        await WriteBothAsync(scope, keep: true, () => announced.Groups.Should().BeEmpty());

        announced.Groups.Should().Contain(ConfigGroup.Plugins);
        await announced.DeploymentsAnnounced.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Rolled_back_writes_of_both_contexts_are_not_announced_with_the_next_commit()
    {
        await SeedAsync(Owner.Plugin);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();

        await WriteBothAsync(scope, keep: false, () => { });
        await scope.ServiceProvider.GetRequiredService<IWorkloadWriteTransaction>().RunAsync(
            async () =>
            {
                db.Users.Add(new User(Guid.NewGuid(), "after-rollback", "After", null, UserStatus.Active, false));
                await db.SaveChangesAsync();
                return true;
            },
            kept => kept,
            CancellationToken.None);

        announced.Groups.Should().Contain(ConfigGroup.Access).And.NotContain(ConfigGroup.Plugins);
    }

    [Fact]
    public async Task A_group_row_that_another_writer_stored_first_leaves_the_transaction_usable()
    {
        await SeedAsync(Owner.Plugin);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var groups = scope.ServiceProvider.GetRequiredService<IWorkloadGroupRepository>();
        var rivalAdded = false;
        peer.Write = async () =>
        {
            await using var other = services.CreateAsyncScope();
            rivalAdded = await other.ServiceProvider.GetRequiredService<IWorkloadGroupRepository>().TryAddAsync(
                WorkloadGroup.Record("raced-group", "application", "1.0.0", At), CancellationToken.None);
        };
        peer.Races = 1;

        var added = await scope.ServiceProvider.GetRequiredService<IWorkloadWriteTransaction>().RunAsync(
            async () =>
            {
                var lost = await groups.TryAddAsync(
                    WorkloadGroup.Record("raced-group", "application", "1.0.0", At), CancellationToken.None);
                db.Users.Add(new User(Guid.NewGuid(), "after-the-race", "After", null, UserStatus.Active, false));
                await db.SaveChangesAsync();
                return lost;
            },
            _ => true,
            CancellationToken.None);

        rivalAdded.Should().BeTrue("the rival stored the row after this writer had looked for it");
        added.Should().BeFalse();
        (await db.Users.AsNoTracking().CountAsync(user => user.UserName == "after-the-race")).Should().Be(1);
    }

    private async Task WriteBothAsync(AsyncServiceScope scope, bool keep, Action beforeTheEnd)
    {
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();
        await scope.ServiceProvider.GetRequiredService<IWorkloadWriteTransaction>().RunAsync(
            async () =>
            {
                var row = await workloads.WorkloadInstances.SingleAsync(candidate => candidate.Id == instanceId);
                row.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, "written twice", At.AddMinutes(1));
                await workloads.SaveChangesAsync();
                db.PluginInstances.Add(new PluginInstance(Guid.NewGuid(), PluginTypeId, "Second stick", isEnabled: true, At));
                await db.SaveChangesAsync();
                beforeTheEnd();
                return keep;
            },
            kept => kept,
            CancellationToken.None);
    }

    private Task<WorkloadParameterEditGateResult> EditAsync(AsyncServiceScope scope, CancellationToken cancellationToken)
        => scope.ServiceProvider.GetRequiredService<IWorkloadParameterEditGate>().UpdateParametersAsync(
            instanceId,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.ClusterMode,
                ["apiPassword"] = Reference,
            },
            Guid.NewGuid(),
            () => Task.FromResult(true),
            cancellationToken);

    private static async Task ShouldBeBackOnItsOwnConnectionAsync(AsyncServiceScope scope)
    {
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var workloads = scope.ServiceProvider.GetRequiredService<WorkloadsDbContext>();

        workloads.Database.CurrentTransaction.Should().BeNull();
        db.Database.CurrentTransaction.Should().BeNull();
        workloads.Database.GetDbConnection().Should().NotBeSameAs(db.Database.GetDbConnection());
        (await workloads.WorkloadInstances.AsNoTracking().CountAsync()).Should().Be(1);
    }

    private ServiceProvider Compose()
    {
        var configuration = new ConfigurationBuilder().Build();
        var collection = new ServiceCollection();
        collection.AddLogging();
        collection.AddMetrics();
        collection.AddSingleton<IConfiguration>(configuration);
        collection.AddSingleton<IDataProtectionProvider>(TestDbContextFactory.DataProtectionProvider);
        collection.AddSingleton<IChangeChannel>(announced);
        collection.AddChangeWatch();
        collection.AddScoped(provider => new ReeveDbContext(TestContextOptions.Watched(connectionString, provider.GetRequiredService<ChangeInterceptor>())
            .AddInterceptors(faults)
            .Options));

        var engine = collection
            .AddReeveWorkloads(configuration)
            .AddEngine()
            .AddEntityFrameworkStores(options => options.UseNpgsql(connectionString).AddInterceptors(peer, pinClearFault))
            .AddManualProvider();
        foreach (var missing in engine.FindMissingHostPorts())
        {
            collection.AddSingleton(missing.Port, Substitute.For([missing.Port], []));
        }

        collection.AddSingleton<IWorkloadReconcileNudge>(nudges);
        collection.AddScoped(_ => DeclaredInputs());
        AddGate(collection);
        return collection.BuildServiceProvider();
    }

    private static void AddGate(ServiceCollection collection)
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(At);
        collection.AddSingleton(clock);
        collection.AddSingleton(Substitute.For<IAuthorizationService>());
        collection.AddSingleton(SecretProviders());
        collection.AddOptions<SecretReferenceOptions>();
        collection.AddSingleton<IDeploymentCapabilities>(DeploymentCapabilities.All);
        collection.AddSingleton(Substitute.For<IPinnedNetworkDriftReader>());
        collection.AddSingleton<IAttachmentPinBuilder, AttachmentPinBuilder>();
        collection.AddScoped<IAuditWriter, AuditWriter>();
        collection.AddScoped<IDeploymentConsentStore, GrantDeploymentConsentStore>();
        collection.AddScoped<IWorkloadWriteTransaction, WorkloadWriteTransaction>();
        collection.AddScoped<IWorkloadParameterEditGate, WorkloadParameterEditGate>();
    }

    private static ISecretProviderRegistry SecretProviders()
    {
        var vault = Substitute.For<ISecretProvider>();
        vault.Id.Returns("vault");
        vault.AllowedPrefixes.Returns(["apps/device"]);
        var registry = Substitute.For<ISecretProviderRegistry>();
        registry.Providers.Returns((IReadOnlyCollection<ISecretProvider>)[vault]);
        registry.TryGet("vault", out Arg.Any<ISecretProvider>())
            .Returns(call =>
            {
                call[1] = vault;
                return true;
            });
        return registry;
    }

    private static IWorkloadReconcileInputsProvider DeclaredInputs()
    {
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var row = call.Arg<WorkloadInstance>();
                return WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
                {
                    WorkloadManifest = Manifest(),
                    ResolvedParameters = row.GetResolvedParameters(),
                    Settings = new WorkloadOrchestratorSettings(),
                    Bootstrap = new WorkloadBootstrapContext { InstanceId = row.GroupInstanceId, SecretName = "reeve-wl-secret" },
                    EffectiveProvider = KubernetesProvider.Descriptor,
                    Namer = DefaultWorkloadResourceNamer.Instance,
                });
            });
        return inputs;
    }

    private static WorkloadManifest Manifest() => new()
    {
        Id = WorkloadId,
        DisplayName = "Controller",
        Image = new WorkloadImage { Ref = "ghcr.io/reeve-iot/zwave", Digest = "sha256:" + new string('a', 64) },
        Kind = WorkloadKind.SingleNode,
        Network = new WorkloadNetwork
        {
            Attachments = [new WorkloadNetworkAttachmentSlot { Parameter = "net.iot", Description = "The operator's IoT segment." }],
        },
        Parameters =
        [
            new WorkloadParameter { Name = "net.iot", Type = WorkloadParameterType.NetworkAttachment },
            new WorkloadParameter { Name = "apiPassword", Type = WorkloadParameterType.Password },
        ],
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
    };

    private async Task SeedAsync(Owner kind)
    {
        owner = kind;
        var groupId = kind == Owner.Plugin ? PluginTypeId : ApplicationTypeId;
        var parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [WorkloadNetworkAttachmentGrammar.NetworkModeParameter] = WorkloadNetworkAttachmentGrammar.OperatorNetworkMode,
            [WorkloadNetworkAttachmentGrammar.NetworkAttachmentsParameter] = AttachmentName,
        };
        var resolved = WorkloadParameterResolver.Resolve(Manifest(), parameters, KubernetesProvider.Descriptor);
        var consented = new ConsentedDeploymentProfile(new Dictionary<string, WorkloadPrivilegeRequirements>(StringComparer.Ordinal)
        {
            [WorkloadId] = WorkloadPrivilegeRequirements.FromWorkload(
                Manifest(),
                resolved.Where(entry => entry.Value is not null).ToDictionary(entry => entry.Key, entry => entry.Value!, StringComparer.Ordinal)),
        })
        {
            AttachmentNames = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal) { [WorkloadId] = [AttachmentName] },
        };

        await using var db = Plain();
        if (kind == Owner.Plugin)
        {
            var grant = new PluginGrant(
                Guid.NewGuid(), PluginTypeId, [PluginPermissions.WorkloadsDeploy], [], [], At.AddDays(-1), installedVersion: "1.0.0");
            grant.SetConsentedProfile(consented, At.AddDays(-1));
            db.PluginGrants.Add(grant);
        }
        else
        {
            db.WorkloadApplications.Add(new WorkloadApplication(
                groupInstanceId, ApplicationTypeId, "Matter bridge", consented, deployedByUserId: null, At.AddDays(-1)));
        }

        await db.SaveChangesAsync();

        var row = WorkloadInstance.Create(instanceId, groupInstanceId, groupId, WorkloadId, At);
        row.SetProvider(KubernetesProvider.Id, At);
        row.SetResolvedParameters(parameters, At);
        row.PinAttachment(
            new WorkloadAttachmentPin { Mode = WorkloadNetworkMode.OperatorNetwork, AttachmentNames = [AttachmentName] }, At);
        row.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Redeploying, null, At);
        var workloads = db.Workloads();
        workloads.WorkloadInstances.Add(row);
        await workloads.SaveChangesAsync();
        announced.Reset();
    }

    private ReeveDbContext Plain() => new(TestContextOptions.Plain(connectionString).Options);

    private async Task<Stored> StoredAsync()
    {
        await using var db = Plain();
        var row = await db.Workloads().WorkloadInstances.AsNoTracking().SingleAsync(candidate => candidate.Id == instanceId);
        var profile = owner == Owner.Plugin
            ? (await db.PluginGrants.AsNoTracking().SingleAsync()).ConsentedProfile!
            : (await db.WorkloadApplications.AsNoTracking().SingleAsync()).ConsentedProfile;
        return new Stored(
            row.GetResolvedParameters()[WorkloadNetworkAttachmentGrammar.NetworkModeParameter]!,
            row.ReadAttachmentPin().Value is not null,
            profile.Workloads[WorkloadId].NetworkMode);
    }

    private async Task<int> AuditCountAsync()
    {
        await using var db = Plain();
        return await db.AuditEntries.CountAsync();
    }

    private async Task WriteAsPeerAsync()
    {
        await using var db = Plain();
        var workloads = db.Workloads();
        var row = await workloads.WorkloadInstances.SingleAsync(candidate => candidate.Id == instanceId);
        row.SetAppliedSpecHash($"peer-{Guid.NewGuid():N}", At.AddMinutes(1));
        await workloads.SaveChangesAsync();
    }

    private async Task RefuseAsync(Type entity, string verb)
    {
        await using var db = Plain();
        var mapped = db.Model.FindEntityType(entity)!;
        var table = $"\"{mapped.GetSchema()}\".\"{mapped.GetTableName()}\"";
        var statement =
            "CREATE FUNCTION public.refuse_write() RETURNS trigger AS $$ BEGIN RAISE EXCEPTION 'refused by the test'; END $$ LANGUAGE plpgsql; "
            + $"CREATE TRIGGER refuse_write BEFORE {verb} ON {table} FOR EACH ROW EXECUTE FUNCTION public.refuse_write();";
        await db.Database.ExecuteSqlRawAsync(statement);
    }

    private sealed record Stored(string Mode, bool Pinned, WorkloadNetworkMode Consented);

    private sealed class Nudges : IWorkloadReconcileNudge
    {
        private int count;

        public Func<Task<Stored>> Read { get; set; } = null!;

        public Action<int>? OnNudge { get; set; }

        public List<Stored> Seen { get; } = [];

        public async Task NudgeInstanceAsync(Guid instanceId, string reason, CancellationToken cancellationToken = default)
        {
            OnNudge?.Invoke(++count);
            cancellationToken.ThrowIfCancellationRequested();
            Seen.Add(await Read());
        }

        public Task NudgeAllAsync(string reason, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Faults : SaveChangesInterceptor, IDbTransactionInterceptor
    {
        public Action? OnSaving { get; set; }

        public Action? OnCommitting { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            OnSaving?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(result);
        }

        public ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction,
            TransactionEventData eventData,
            InterceptionResult result,
            CancellationToken cancellationToken = default)
        {
            OnCommitting?.Invoke();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class PeerWrites : SaveChangesInterceptor
    {
        public int Races { get; set; }

        public int Written { get; private set; }

        public Func<Task> Write { get; set; } = null!;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Written < Races)
            {
                Written++;
                await Write();
            }

            return result;
        }
    }

    private sealed class PinClearFault : SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context!.ChangeTracker.Entries<WorkloadInstance>()
                    .Any(entry => entry.State == EntityState.Modified && entry.Entity.ReadAttachmentPin().Value is null))
            {
                throw new InvalidOperationException("pin clear refused (test)");
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class RecordedChanges : IChangeChannel
    {
        private readonly ConcurrentQueue<ConfigGroup> published = new();
        private TaskCompletionSource deployments = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<ConfigGroup> Groups => [.. published];

        public Task DeploymentsAnnounced => deployments.Task;

        public void Reset()
        {
            published.Clear();
            deployments = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Task PublishAsync(ChangeSet changes, CancellationToken ct)
        {
            foreach (var group in changes.Groups)
            {
                published.Enqueue(group);
                if (group == ConfigGroup.Deployments)
                {
                    deployments.TrySetResult();
                }
            }

            return Task.CompletedTask;
        }
    }
}

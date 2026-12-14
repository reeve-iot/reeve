using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Secrets;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Providers;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Testing;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class WorkloadStoredSecretBinderTests
{
    [Fact]
    public async Task A_write_time_repository_conflict_from_the_real_library_is_reported_as_concurrent_change()
    {
        const string reference = "ref:test-vault:app/worker#password";
        const string storedValue = "same-deployed-password";
        const string changedValue = "concurrent-password-write";
        var instanceId = Guid.NewGuid();
        var instance = WorkloadInstance.Create(instanceId, Guid.NewGuid(), "test.module", "worker", DateTimeOffset.UtcNow);
        instance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, DateTimeOffset.UtcNow);
        instance.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, DateTimeOffset.UtcNow);
        var manifest = new WorkloadManifest
        {
            Id = "worker", DisplayName = "Worker", Image = default!, Kind = default!, Health = default!,
            Parameters = [new WorkloadParameter { Name = "password", Type = WorkloadParameterType.Password }],
        };
        var protection = new EphemeralDataProtectionProvider();
        var codec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(protection);
        instance.SetResolvedParameters(codec.Protect(manifest, new Dictionary<string, string?> { ["password"] = storedValue })
            .ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
        instance.SetAppliedSpecHash("sha256:applied", DateTimeOffset.UtcNow);

        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.GetByIdAsync(instanceId, Arg.Any<CancellationToken>()).Returns(instance);
        rows.UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>()).Returns<Task>(_ =>
        {
            instance.SetResolvedParameters(codec.Protect(manifest, new Dictionary<string, string?> { ["password"] = changedValue })
                .ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
            throw new WorkloadConcurrencyConflictException("A concurrent writer won the conditional update.");
        });
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>())
            .Returns(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
            {
                WorkloadManifest = manifest,
                ResolvedParameters = new Dictionary<string, string?> { ["password"] = storedValue },
                Settings = new WorkloadOrchestratorSettings(),
                Bootstrap = new WorkloadBootstrapContext { InstanceId = instance.GroupInstanceId, SecretName = "reeve-wl-secret" },
                EffectiveProvider = KubernetesProvider.Descriptor,
                Namer = DefaultWorkloadResourceNamer.Instance,
            }));
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("test-vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        provider.ReadAsync("app/worker", "password", null, Arg.Any<CancellationToken>())
            .Returns(new SecretValue(storedValue));
        var providers = new SecretProviderRegistry([provider]);
        var workloadAudit = Substitute.For<IWorkloadAuditSink>();
        var reconcileNudge = Substitute.For<IWorkloadReconcileNudge>();
        var clock = Substitute.For<IWorkloadClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var hostAudit = Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWorkloadEngineForTest(new ConfigurationBuilder().Build());
        services.AddSingleton<IWorkloadInstanceRepository>(rows);
        services.AddSingleton<IWorkloadReconcileInputsProvider>(inputs);
        services.AddSingleton<IWorkloadClock>(clock);
        services.AddSingleton<IWorkloadAuditSink>(workloadAudit);
        services.AddSingleton<IWorkloadReconcileNudge>(reconcileNudge);
        services.AddSingleton(codec);
        services.AddSingleton<Reeve.Application.Auditing.IAuditWriter>(hostAudit);

        using var serviceProvider = services.BuildServiceProvider();
        using var scope = serviceProvider.CreateScope();
        var binder = new WorkloadStoredSecretBinder(rows, inputs, new SecretResolver(providers), providers,
            new KnownSecretRegistry(), codec, scope.ServiceProvider.GetRequiredService<IWorkloadParameterEditService>(),
            hostAudit,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadStoredSecretBinder>.Instance);

        var outcome = await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid());

        outcome.Should().Be(WorkloadStoredSecretBindOutcome.ConcurrentChange);
        codec.Unprotect(manifest, instance.GetResolvedParameters())["password"].Should().Be(changedValue);
        instance.AppliedSpecHash.Should().Be("sha256:applied");
        await rows.Received(1).UpdateAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>());
        await workloadAudit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        await hostAudit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
        await reconcileNudge.DidNotReceiveWithAnyArgs().NudgeInstanceAsync(default, default!, default);
    }

    [Fact]
    public async Task A_throw_after_persisting_is_confirmed_and_host_audit_failure_does_not_reverse_success()
    {
        var actor = Guid.NewGuid();
        var scenario = CreateReloadScenario(confirmed: true);
        scenario.Audit.WriteAsync(Arg.Any<Reeve.Application.Auditing.AuditEntry>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("audit unavailable"));

        var outcome = await scenario.Binder.BindAsync(scenario.InstanceId, "password", scenario.Reference, actor);

        outcome.Should().Be(WorkloadStoredSecretBindOutcome.Match);
        await scenario.Audit.Received(1).WriteAsync(Arg.Any<Reeve.Application.Auditing.AuditEntry>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_throw_without_a_confirmed_reload_value_is_propagated_without_host_audit()
    {
        var scenario = CreateReloadScenario(confirmed: false);

        var act = () => scenario.Binder.BindAsync(scenario.InstanceId, "password", scenario.Reference, Guid.NewGuid());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("library failed");
        await scenario.Audit.DidNotReceiveWithAnyArgs().WriteAsync(default!, default);
    }

    [Fact]
    public async Task An_equal_password_is_freshly_resolved_and_passed_as_the_library_compare_and_set_precondition()
    {
        const string reference = "ref:test-vault:app/worker#password";
        const string value = "same-deployed-password";
        var instanceId = Guid.NewGuid();
        var instance = WorkloadInstance.Create(instanceId, Guid.NewGuid(), "test.module", "worker", DateTimeOffset.UtcNow);
        var manifest = new WorkloadManifest
        {
            Id = "worker",
            DisplayName = "Worker",
            Image = default!,
            Kind = default,
            Health = default!,
            Parameters = [new WorkloadParameter { Name = "password", Type = WorkloadParameterType.Password }],
        };
        var codec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(new EphemeralDataProtectionProvider());
        var protectedValues = codec.Protect(manifest, new Dictionary<string, string?> { ["password"] = value });
        instance.SetResolvedParameters(protectedValues.ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);

        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.GetByIdAsync(instanceId, Arg.Any<CancellationToken>()).Returns(instance);
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
        {
            WorkloadManifest = manifest,
            ResolvedParameters = new Dictionary<string, string?> { ["password"] = value },
            Settings = new WorkloadOrchestratorSettings(),
            Bootstrap = new WorkloadBootstrapContext { InstanceId = instance.GroupInstanceId, SecretName = "reeve-wl-secret" },
            EffectiveProvider = KubernetesProvider.Descriptor,
            Namer = DefaultWorkloadResourceNamer.Instance,
        }));
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("test-vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        var providers = new SecretProviderRegistry([provider]);
        provider.ReadAsync("app/worker", "password", null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SecretValue(value)));
        var knownSecrets = new KnownSecretRegistry();
        var edits = Substitute.For<Reeve.Workloads.Abstractions.IWorkloadParameterEditService>();
        edits.RebindPasswordReferenceAsync(instanceId, "password", value, reference, Arg.Any<Guid>(), false, Arg.Any<CancellationToken>())
            .Returns(Reeve.Workloads.Abstractions.WorkloadParameterEditResult.Success(),
                Reeve.Workloads.Abstractions.WorkloadParameterEditResult.PreconditionFailed("literal changed"),
                Reeve.Workloads.Abstractions.WorkloadParameterEditResult.PreconditionFailed("already bound",
                    Reeve.Workloads.Abstractions.WorkloadParameterEditFailureCode.AlreadyReference),
                Reeve.Workloads.Abstractions.WorkloadParameterEditResult.Conflict(Guid.NewGuid()),
                Reeve.Workloads.Abstractions.WorkloadParameterEditResult.ValidationFailed("frozen"),
                Reeve.Workloads.Abstractions.WorkloadParameterEditResult.HostRefused("bootstrap refused"),
                Reeve.Workloads.Abstractions.WorkloadParameterEditResult.NotFound());
        var binder = new WorkloadStoredSecretBinder(rows, inputs, new SecretResolver(providers), providers, knownSecrets, codec, edits,
            Substitute.For<Reeve.Application.Auditing.IAuditWriter>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadStoredSecretBinder>.Instance);

        var outcome = await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid());

        outcome.Should().Be(WorkloadStoredSecretBindOutcome.Match);
        await edits.Received(1).RebindPasswordReferenceAsync(instanceId, "password", value, reference, Arg.Any<Guid>(), false, Arg.Any<CancellationToken>());
        (await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid()))
            .Should().Be(WorkloadStoredSecretBindOutcome.ConcurrentChange);
        (await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid()))
            .Should().Be(WorkloadStoredSecretBindOutcome.AlreadyReference);
        (await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid()))
            .Should().Be(WorkloadStoredSecretBindOutcome.ActiveUpdate);
        (await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid()))
            .Should().Be(WorkloadStoredSecretBindOutcome.ValidationRefused);
        (await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid()))
            .Should().Be(WorkloadStoredSecretBindOutcome.HostRefused);
        (await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid()))
            .Should().Be(WorkloadStoredSecretBindOutcome.NotStoredValue);
        await provider.Received(7).ReadAsync("app/worker", "password", null, Arg.Any<CancellationToken>());

        (await binder.BindAsync(instanceId, "password", "ref:missing-vault:app/worker#password", Guid.NewGuid()))
            .Should().Be(WorkloadStoredSecretBindOutcome.PolicyRefused);
        instance.SetResolvedParameters(new Dictionary<string, string?> { ["password"] = reference }, DateTimeOffset.UtcNow);
        (await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid())).Should().Be(WorkloadStoredSecretBindOutcome.AlreadyReference);
        var wrongKeyCodec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(new EphemeralDataProtectionProvider());
        instance.SetResolvedParameters(wrongKeyCodec.Protect(manifest, new Dictionary<string, string?> { ["password"] = value }), DateTimeOffset.UtcNow);
        (await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid())).Should().Be(WorkloadStoredSecretBindOutcome.Unreadable);

    }

    private static (WorkloadStoredSecretBinder Binder, Guid InstanceId, string Reference,
        Reeve.Application.Auditing.IAuditWriter Audit) CreateReloadScenario(bool confirmed)
    {
        const string reference = "ref:test-vault:app/worker#password";
        const string value = "same-deployed-password";
        var instanceId = Guid.NewGuid();
        var instance = WorkloadInstance.Create(instanceId, Guid.NewGuid(), "test.module", "worker", DateTimeOffset.UtcNow);
        var manifest = new WorkloadManifest
        {
            Id = "worker", DisplayName = "Worker", Image = default!, Kind = default!, Health = default!,
            Parameters = [new WorkloadParameter { Name = "password", Type = WorkloadParameterType.Password }],
        };
        var codec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(new EphemeralDataProtectionProvider());
        var original = codec.Protect(manifest, new Dictionary<string, string?> { ["password"] = value });
        instance.SetResolvedParameters(original.ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
        var persisted = WorkloadInstance.Create(instanceId, instance.GroupInstanceId, "test.module", "worker", DateTimeOffset.UtcNow);
        var persistedValue = confirmed ? reference : value;
        persisted.SetResolvedParameters(codec.Protect(manifest, new Dictionary<string, string?> { ["password"] = persistedValue })
            .ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.GetByIdAsync(instanceId, Arg.Any<CancellationToken>()).Returns(instance);
        rows.ReloadAsync(instanceId, Arg.Any<CancellationToken>()).Returns(persisted);
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
        {
            WorkloadManifest = manifest, ResolvedParameters = new Dictionary<string, string?> { ["password"] = value },
            Settings = new WorkloadOrchestratorSettings(), Bootstrap = new WorkloadBootstrapContext { InstanceId = instance.GroupInstanceId, SecretName = "reeve-wl-secret" },
            EffectiveProvider = KubernetesProvider.Descriptor, Namer = DefaultWorkloadResourceNamer.Instance,
        }));
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("test-vault"); provider.AllowedPrefixes.Returns(["app/"]);
        provider.ReadAsync("app/worker", "password", null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SecretValue(value)));
        var providers = new SecretProviderRegistry([provider]);
        var edits = Substitute.For<Reeve.Workloads.Abstractions.IWorkloadParameterEditService>();
        edits.RebindPasswordReferenceAsync(instanceId, "password", value, reference, Arg.Any<Guid>(), false, Arg.Any<CancellationToken>())
            .Returns<Task<Reeve.Workloads.Abstractions.WorkloadParameterEditResult>>(_ => throw new InvalidOperationException("library failed"));
        var audit = Substitute.For<Reeve.Application.Auditing.IAuditWriter>();
        var binder = new WorkloadStoredSecretBinder(rows, inputs, new SecretResolver(providers), providers, new KnownSecretRegistry(),
            codec, edits, audit, Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadStoredSecretBinder>.Instance);
        return (binder, instanceId, reference, audit);
    }

    [Fact]
    public async Task A_comparison_does_not_consume_a_rotation_from_the_shared_cache()
    {
        const string reference = "ref:test-vault:app/worker#password";
        const string oldValue = "old-provider-password";
        const string newValue = "new-provider-password";
        var instanceId = Guid.NewGuid();
        var instance = WorkloadInstance.Create(instanceId, Guid.NewGuid(), "test.module", "worker", DateTimeOffset.UtcNow);
        var manifest = new WorkloadManifest
        {
            Id = "worker", DisplayName = "Worker", Image = default!, Kind = default!, Health = default!,
            Parameters = [new WorkloadParameter { Name = "password", Type = WorkloadParameterType.Password }],
        };
        var codec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(new EphemeralDataProtectionProvider());
        instance.SetResolvedParameters(codec.Protect(manifest, new Dictionary<string, string?> { ["password"] = "stored-literal-password" })
            .ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.GetByIdAsync(instanceId, Arg.Any<CancellationToken>()).Returns(instance);
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
        {
            WorkloadManifest = manifest, ResolvedParameters = new Dictionary<string, string?> { ["password"] = "stored-literal-password" },
            Settings = new WorkloadOrchestratorSettings(), Bootstrap = new WorkloadBootstrapContext { InstanceId = instance.GroupInstanceId, SecretName = "reeve-wl-secret" },
            EffectiveProvider = KubernetesProvider.Descriptor, Namer = DefaultWorkloadResourceNamer.Instance,
        }));
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("test-vault"); provider.AllowedPrefixes.Returns(["app/"]);
        var providers = new SecretProviderRegistry([provider]);
        provider.ReadAsync("app/worker", "password", null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SecretValue(oldValue)), Task.FromResult(new SecretValue(newValue)), Task.FromResult(new SecretValue(newValue)));
        var known = new KnownSecretRegistry();
        var cache = new CachedSecretResolver(new SecretResolver(providers), known, new NullSecretResolutionFailureAuditor());
        await cache.RefreshAsync([reference[4..]]);
        var binder = new WorkloadStoredSecretBinder(rows, inputs, new SecretResolver(providers), providers, known, codec,
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadParameterEditService>(), NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadStoredSecretBinder>.Instance);

        var outcome = await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid());
        var nextRefresh = await cache.RefreshAsync([reference[4..]]);

        outcome.Should().Be(WorkloadStoredSecretBindOutcome.Mismatch);
        nextRefresh.ChangedReferences.Should().Contain(reference[4..]);
    }

    [Fact]
    public async Task A_failed_fresh_resolution_does_not_compare_against_the_old_cached_value()
    {
        const string reference = "ref:test-vault:app/worker#password";
        const string priorCached = "cached-provider-password";
        var instanceId = Guid.NewGuid();
        var instance = WorkloadInstance.Create(instanceId, Guid.NewGuid(), "test.module", "worker", DateTimeOffset.UtcNow);
        var manifest = new WorkloadManifest
        {
            Id = "worker", DisplayName = "Worker", Image = default!, Kind = default!, Health = default!,
            Parameters = [new WorkloadParameter { Name = "password", Type = WorkloadParameterType.Password }],
        };
        var codec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(new EphemeralDataProtectionProvider());
        instance.SetResolvedParameters(codec.Protect(manifest, new Dictionary<string, string?> { ["password"] = priorCached })
            .ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.GetByIdAsync(instanceId, Arg.Any<CancellationToken>()).Returns(instance);
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
        {
            WorkloadManifest = manifest, ResolvedParameters = new Dictionary<string, string?> { ["password"] = priorCached },
            Settings = new WorkloadOrchestratorSettings(), Bootstrap = new WorkloadBootstrapContext { InstanceId = instance.GroupInstanceId, SecretName = "reeve-wl-secret" },
            EffectiveProvider = KubernetesProvider.Descriptor, Namer = DefaultWorkloadResourceNamer.Instance,
        }));
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("test-vault"); provider.AllowedPrefixes.Returns(["app/"]);
        var providers = new SecretProviderRegistry([provider]);
        provider.ReadAsync("app/worker", "password", null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SecretValue(priorCached)),
                Task.FromException<SecretValue>(new SecretProviderException(SecretProviderFailureKind.Unavailable, "provider unavailable")));
        var known = new KnownSecretRegistry();
        var cache = new CachedSecretResolver(new SecretResolver(providers), known, new NullSecretResolutionFailureAuditor());
        await cache.RefreshAsync([reference[4..]]);
        var binder = new WorkloadStoredSecretBinder(rows, inputs, new SecretResolver(providers), providers, known, codec,
            Substitute.For<Reeve.Workloads.Abstractions.IWorkloadParameterEditService>(), NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadStoredSecretBinder>.Instance);

        var outcome = await binder.BindAsync(instanceId, "password", reference, Guid.NewGuid());

        outcome.Should().Be(WorkloadStoredSecretBindOutcome.Unresolved);
        cache.TryGetCachedValue(reference[4..], out var cached).Should().BeTrue();
        cached.Value.Should().Be(priorCached);
    }

    [Fact]
    public async Task An_unreadable_password_does_not_affect_comparison_of_another_password()
    {
        const string reference = "ref:test-vault:app/worker#second";
        const string secondValue = "second-password";
        var instanceId = Guid.NewGuid();
        var instance = WorkloadInstance.Create(instanceId, Guid.NewGuid(), "test.module", "worker", DateTimeOffset.UtcNow);
        var manifest = new WorkloadManifest
        {
            Id = "worker", DisplayName = "Worker", Image = default!, Kind = default!, Health = default!,
            Parameters =
            [
                new WorkloadParameter { Name = "first", Type = WorkloadParameterType.Password },
                new WorkloadParameter { Name = "second", Type = WorkloadParameterType.Password },
            ],
        };
        var codec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(new EphemeralDataProtectionProvider());
        var protectedValues = new Dictionary<string, string?>(codec.Protect(manifest, new Dictionary<string, string?>
            { ["first"] = "first-password", ["second"] = secondValue }));
        var invalidCodec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(new EphemeralDataProtectionProvider());
        protectedValues["first"] = invalidCodec.Protect(manifest, new Dictionary<string, string?>
            { ["first"] = "first-password" })["first"];
        instance.SetResolvedParameters(protectedValues.ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.GetByIdAsync(instanceId, Arg.Any<CancellationToken>()).Returns(instance);
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
        {
            WorkloadManifest = manifest,
            ResolvedParameters = new Dictionary<string, string?> { ["first"] = "first-password", ["second"] = secondValue },
            Settings = new WorkloadOrchestratorSettings(),
            Bootstrap = new WorkloadBootstrapContext { InstanceId = instance.GroupInstanceId, SecretName = "reeve-wl-secret" },
            EffectiveProvider = KubernetesProvider.Descriptor,
            Namer = DefaultWorkloadResourceNamer.Instance,
        }));
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("test-vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        provider.ReadAsync("app/worker", "second", null, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new SecretValue(secondValue)));
        var providers = new SecretProviderRegistry([provider]);
        var edits = Substitute.For<Reeve.Workloads.Abstractions.IWorkloadParameterEditService>();
        edits.RebindPasswordReferenceAsync(instanceId, "second", secondValue, reference, Arg.Any<Guid>(), false, Arg.Any<CancellationToken>())
            .Returns(Reeve.Workloads.Abstractions.WorkloadParameterEditResult.Success());
        var binder = new WorkloadStoredSecretBinder(rows, inputs, new SecretResolver(providers), providers,
            new KnownSecretRegistry(), codec, edits, NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadStoredSecretBinder>.Instance);

        (await binder.BindAsync(instanceId, "first", "ref:test-vault:app/worker#first", Guid.NewGuid()))
            .Should().Be(WorkloadStoredSecretBindOutcome.Unreadable);
        (await binder.BindAsync(instanceId, "second", reference, Guid.NewGuid()))
            .Should().Be(WorkloadStoredSecretBindOutcome.Match);
        await provider.Received(1).ReadAsync("app/worker", "second", null, Arg.Any<CancellationToken>());
    }
}

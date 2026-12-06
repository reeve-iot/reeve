using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Application.Plugins;
using Reeve.Application.Secrets;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Secrets;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.DesiredSpec;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Providers.Kubernetes;
using static Reeve.Api.IntegrationTests.Authentication.StepUpTestHelpers;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class StoredSecretsApiTests : IDisposable
{
    private const string Password = "StepUpShared!123";
    private readonly ReeveApiFactory factory;
    private readonly Guid originalUserId = TestAuthHandler.UserId;

    public StoredSecretsApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task Reveal_requires_its_own_one_use_step_up_and_audits_without_the_value()
    {
        const string secret = "stored-secret-reveal-value";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"stored-secret-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, Password);
        TestAuthHandler.UserId = userId;
        var client = factory.CreateClient();
        Guid instanceId;
        using (var scope = factory.Services.CreateScope())
        {
            var management = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();
            var instance = await management.CreateInstanceAsync(userId, new CreatePluginInstanceRequest(
                "stub-config-flow", "Stored secret reveal", false,
                new Dictionary<string, string> { ["apiToken"] = secret }), CancellationToken.None, ["apiToken"]);
            instanceId = instance.Id;
        }

        var inventoryResponse = await client.GetAsync("/api/secrets/stored-values");
        inventoryResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var inventoryJson = await inventoryResponse.Content.ReadAsStringAsync();
        var inventory = System.Text.Json.JsonSerializer.Deserialize<StoredSecretInventoryItemDto[]>(
            inventoryJson, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        inventory.Should().NotBeNull();
        inventory!.Should().ContainSingle(item => item != null && item.Location != null && item.Location.InstanceId == instanceId && item.Location.FieldName == "apiToken");
        inventoryJson.Should().NotContain(secret);

        var otherPurpose = await client.MintStepUpTokenWithPasswordAsync("create_password", Password);
        var location = new StoredSecretLocationDto("plugin", instanceId, "apiToken");
        var wrongPurpose = await client.PostAsJsonAsync("/api/secrets/stored-values/reveal",
            new StoredSecretRevealRequestDto(location, otherPurpose));
        wrongPurpose.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await wrongPurpose.Content.ReadAsStringAsync()).Should().Contain("step_up_required");

        var token = await client.MintStepUpTokenWithPasswordAsync("reveal_secret", Password);
        var first = await client.PostAsJsonAsync("/api/secrets/stored-values/reveal",
            new StoredSecretRevealRequestDto(location, token));
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        (await first.Content.ReadFromJsonAsync<StoredSecretRevealResponseDto>())!.Value.Should().Be(secret);

        var replay = await client.PostAsJsonAsync("/api/secrets/stored-values/reveal",
            new StoredSecretRevealRequestDto(location, token));
        replay.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var verifyScope = factory.Services.CreateScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var audit = await db.AuditEntries.AsNoTracking().SingleAsync(entry => entry.EventType == "secrets.reveal");
        audit.UserId.Should().Be(userId);
        audit.Scope.Should().Be("PluginInstance");
        audit.MetadataJson.Should().Contain("apiToken").And.NotContain(secret);
    }

    [Fact]
    public async Task Reveal_does_not_return_a_value_when_audit_persistence_fails()
    {
        const string secret = "must-not-escape-without-audit";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"stored-reveal-audit-failure-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, Password);
        TestAuthHandler.UserId = userId;
        Guid instanceId;
        using (var createScope = factory.Services.CreateScope())
        {
            var management = createScope.ServiceProvider.GetRequiredService<IPluginManagementService>();
            instanceId = (await management.CreateInstanceAsync(userId, new CreatePluginInstanceRequest(
                "stub-config-flow", "Audit failure secret", false,
                new Dictionary<string, string> { ["apiToken"] = secret }), CancellationToken.None, ["apiToken"])).Id;
        }
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IInterceptor>(new RevealAuditFailureInterceptor())));
        var client = host.CreateClient();
        var token = await client.MintStepUpTokenWithPasswordAsync("reveal_secret", Password);

        var response = await client.PostAsJsonAsync("/api/secrets/stored-values/reveal", new
        {
            location = new { kind = "plugin", instanceId, fieldName = "apiToken" },
            stepUpToken = token,
        });

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(secret);
    }

    [Fact]
    public async Task Plugin_bind_leaves_cached_rotation_for_the_next_refresh_to_observe()
    {
        const string oldProviderValue = "provider-value-before-rotation";
        const string currentValue = "provider-value-after-rotation";
        const string reference = "ref:test-vault:app/plugin#token";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"stored-plugin-bind-rotation-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, Password);
        TestAuthHandler.UserId = userId;
        Guid instanceId;
        using (var instanceScope = factory.Services.CreateScope())
        {
            var management = instanceScope.ServiceProvider.GetRequiredService<IPluginManagementService>();
            instanceId = (await management.CreateInstanceAsync(userId, new CreatePluginInstanceRequest(
                "stub-config-flow", "Rotated provider secret", false,
                new Dictionary<string, string> { ["apiToken"] = currentValue }), CancellationToken.None, ["apiToken"])).Id;
        }
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("test-vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        var readCount = 0;
        provider.ReadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new SecretValue(Interlocked.Increment(ref readCount) == 1 ? oldProviderValue : currentValue)));
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISecretProvider>();
            services.AddSingleton(provider);
            services.RemoveAll<ISecretProviderRegistry>();
            services.AddSingleton<ISecretProviderRegistry>(new SecretProviderRegistry([provider]));
            services.RemoveAll<SecretResolver>();
            services.AddSingleton<SecretResolver>();
        }));
        using var scope = host.Services.CreateScope();
        var cache = scope.ServiceProvider.GetRequiredService<CachedSecretResolver>();
        (await cache.RefreshAsync([reference[4..]])).UnverifiedReferences.Should().Contain(reference[4..]);

        var response = await host.CreateClient().PostAsJsonAsync("/api/secrets/stored-values/bind",
            new StoredSecretBindRequestDto(new StoredSecretLocationDto("plugin", instanceId, "apiToken"), reference));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<StoredSecretBindResponseDto>())!.Outcome.Should().Be("match");
        var subsequentRefresh = await cache.RefreshAsync([reference[4..]]);
        subsequentRefresh.ChangedReferences.Should().Contain(reference[4..]);
    }

    [Fact]
    public async Task Inventory_omits_blank_optional_plugin_secret_values()
    {
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"stored-blank-plugin-secret-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, Password);
        TestAuthHandler.UserId = userId;
        Guid instanceId;
        using (var scope = factory.Services.CreateScope())
        {
            var management = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();
            instanceId = (await management.CreateInstanceAsync(userId, new CreatePluginInstanceRequest(
                "stub-config-flow", "Blank optional secret", false,
                new Dictionary<string, string> { ["apiToken"] = "seed-value" }), CancellationToken.None, ["apiToken"])).Id;
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var row = await db.IntegrationSettings.SingleAsync(setting =>
                setting.IntegrationKey == instanceId.ToString("N") && setting.SettingKey == "settings");
            row.UpdateValue(System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["apiToken"] = "  \t" }), DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }

        var response = await factory.CreateClient().GetAsync("/api/secrets/stored-values");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = await response.Content.ReadFromJsonAsync<StoredSecretInventoryItemDto[]>();
        items.Should().NotContain(item => item.Location.InstanceId == instanceId && item.Location.FieldName == "apiToken");
    }

    [Fact]
    public async Task Bind_accepts_the_SPA_workload_location_shape_and_returns_a_bound_outcome()
    {
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"stored-bind-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, Password);
        TestAuthHandler.UserId = userId;
        var client = factory.CreateClient();
        var workloadId = Guid.NewGuid();
        var request = new
        {
            location = new { kind = "workload", workloadId, groupName = "ha", parameterName = "password" },
            reference = "ref:vault:home/worker#password",
        };

        var response = await client.PostAsJsonAsync("/api/secrets/stored-values/bind", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<StoredSecretBindResponseDto>())!.Outcome.Should().Be("notStoredValue");
    }

    [Fact]
    public async Task Workload_bind_compares_fresh_value_and_persists_the_plugin_shaped_audit_on_postgres()
    {
        const string secret = "workload-bind-current-literal";
        const string reference = "ref:test-vault:app/worker#password";
        const string concurrentReference = "ref:test-vault:app/worker-race#password";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"stored-workload-bind-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, Password);
        TestAuthHandler.UserId = userId;
        Guid groupId;
        using (var scope = factory.Services.CreateScope())
        {
            var management = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();
            groupId = (await management.CreateInstanceAsync(userId, new CreatePluginInstanceRequest(
                "stub-config-flow", "Workload owner", false,
                new Dictionary<string, string> { ["apiToken"] = "inventory-only" }), CancellationToken.None)).Id;
        }
        var workloadId = Guid.NewGuid();
        var concurrentWorkloadId = Guid.NewGuid();
        var mismatchWorkloadId = Guid.NewGuid();
        var workloadKey = $"worker-{workloadId:N}";
        var concurrentWorkloadKey = $"worker-race-{concurrentWorkloadId:N}";
        var mismatchWorkloadKey = $"worker-mismatch-{mismatchWorkloadId:N}";
        const string concurrentSecret = "workload-bind-concurrent-literal";
        const string mismatchSecret = "workload-bind-pre-request-literal";
        var instance = WorkloadInstance.Create(workloadId, groupId, "test.module", workloadKey, DateTimeOffset.UtcNow);
        var concurrentInstance = WorkloadInstance.Create(concurrentWorkloadId, groupId, "test.module", concurrentWorkloadKey, DateTimeOffset.UtcNow);
        var mismatchInstance = WorkloadInstance.Create(mismatchWorkloadId, groupId, "test.module", mismatchWorkloadKey, DateTimeOffset.UtcNow);
        var manifest = new WorkloadManifest
        {
            Id = "worker", DisplayName = "Worker", Image = default!, Kind = default!, Health = default!,
            Parameters = [new WorkloadParameter { Name = "password", Type = WorkloadParameterType.Password }],
        };
        instance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, DateTimeOffset.UtcNow);
        instance.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, DateTimeOffset.UtcNow);
        concurrentInstance.TransitionTo(WorkloadInstanceState.Deploying, WorkloadStateReason.Provisioning, null, DateTimeOffset.UtcNow);
        concurrentInstance.TransitionTo(WorkloadInstanceState.Healthy, WorkloadStateReason.HealthObserved, null, DateTimeOffset.UtcNow);
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(Arg.Any<WorkloadInstance>(), Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
        {
            WorkloadManifest = manifest,
            ResolvedParameters = new Dictionary<string, string?> { ["password"] = secret },
            Settings = new WorkloadOrchestratorSettings(),
            Bootstrap = new WorkloadBootstrapContext { InstanceId = groupId, SecretName = "reeve-wl-secret" },
            EffectiveProvider = KubernetesProvider.Descriptor,
            Namer = DefaultWorkloadResourceNamer.Instance,
        }));
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("test-vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        provider.ReadAsync("app/worker", "password", null, Arg.Any<CancellationToken>())
            .Returns(new SecretValue(secret));
        provider.ReadAsync("app/worker-race", "password", null, Arg.Any<CancellationToken>())
            .Returns(new SecretValue(concurrentSecret));
        var nudge = Substitute.For<IWorkloadReconcileNudge>();
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IWorkloadReconcileInputsProvider>();
            services.AddSingleton(inputs);
            services.RemoveAll<IWorkloadReconcileNudge>();
            services.AddSingleton(nudge);
            services.RemoveAll<ISecretProvider>();
            services.AddSingleton(provider);
            services.RemoveAll<ISecretProviderRegistry>();
            services.AddSingleton<ISecretProviderRegistry>(new SecretProviderRegistry([provider]));
            services.RemoveAll<SecretResolver>();
            services.AddSingleton<SecretResolver>();
            var originalEditService = services.Last(descriptor => descriptor.ServiceType == typeof(IWorkloadParameterEditService));
            services.Remove(originalEditService);
            services.AddScoped<IWorkloadParameterEditService>(serviceProvider => new RacingWorkloadParameterEditService(
                CreateService(serviceProvider, originalEditService),
                serviceProvider.GetRequiredService<IWorkloadInstanceRepository>(),
                serviceProvider.GetRequiredService<Reeve.Workloads.Core.WorkloadParameterSecretCodec>(),
                manifest,
                concurrentWorkloadId));
        }));
        using (var scope = host.Services.CreateScope())
        {
            var codec = scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Core.WorkloadParameterSecretCodec>();
            instance.SetResolvedParameters(codec.Protect(manifest, new Dictionary<string, string?> { ["password"] = secret })
                .ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
            concurrentInstance.SetResolvedParameters(codec.Protect(manifest, new Dictionary<string, string?> { ["password"] = concurrentSecret })
                .ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
            mismatchInstance.SetResolvedParameters(codec.Protect(manifest, new Dictionary<string, string?> { ["password"] = mismatchSecret })
                .ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
            instance.SetAppliedSpecHash("sha256:applied", DateTimeOffset.UtcNow);
            concurrentInstance.SetAppliedSpecHash("sha256:concurrent", DateTimeOffset.UtcNow);
            mismatchInstance.SetAppliedSpecHash("sha256:mismatch", DateTimeOffset.UtcNow);
            var repository = scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>();
            await repository.AddAsync(instance);
            await repository.AddAsync(concurrentInstance);
            await repository.AddAsync(mismatchInstance);
        }

        var response = await host.CreateClient().PostAsJsonAsync("/api/secrets/stored-values/bind", new
        {
            location = new { kind = "workload", workloadId, groupName = "ha", parameterName = "password" }, reference,
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<StoredSecretBindResponseDto>())!.Outcome.Should().Be("match");
        await nudge.DidNotReceiveWithAnyArgs().NudgeInstanceAsync(default, default!, default);

        var concurrentResponse = await host.CreateClient().PostAsJsonAsync("/api/secrets/stored-values/bind", new
        {
            location = new { kind = "workload", workloadId = concurrentWorkloadId, groupName = "ha", parameterName = "password" }, reference = concurrentReference,
        });
        concurrentResponse.StatusCode.Should().Be(HttpStatusCode.OK, await concurrentResponse.Content.ReadAsStringAsync());
        (await concurrentResponse.Content.ReadFromJsonAsync<StoredSecretBindResponseDto>())!.Outcome.Should().Be("concurrentChange");
        var mismatchResponse = await host.CreateClient().PostAsJsonAsync("/api/secrets/stored-values/bind", new
        {
            location = new { kind = "workload", workloadId = mismatchWorkloadId, groupName = "ha", parameterName = "password" }, reference,
        });
        mismatchResponse.StatusCode.Should().Be(HttpStatusCode.OK, await mismatchResponse.Content.ReadAsStringAsync());
        (await mismatchResponse.Content.ReadFromJsonAsync<StoredSecretBindResponseDto>())!.Outcome.Should().Be("mismatch");
        using var verifyScope = host.Services.CreateScope();
        var persisted = await verifyScope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>().GetByIdAsync(workloadId);
        persisted.Should().NotBeNull();
        var persistedCodec = verifyScope.ServiceProvider.GetRequiredService<Reeve.Workloads.Core.WorkloadParameterSecretCodec>();
        persistedCodec.Unprotect(manifest, persisted!.GetResolvedParameters())["password"].Should().Be(reference);
        persisted.AppliedSpecHash.Should().Be("sha256:applied");
        var raced = await verifyScope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>().GetByIdAsync(concurrentWorkloadId);
        persistedCodec.Unprotect(manifest, raced!.GetResolvedParameters())["password"].Should().Be("changed-before-conditional-write");
        raced.AppliedSpecHash.Should().Be("sha256:concurrent");
        var mismatched = await verifyScope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>().GetByIdAsync(mismatchWorkloadId);
        persistedCodec.Unprotect(manifest, mismatched!.GetResolvedParameters())["password"].Should().Be(mismatchSecret);
        mismatched.AppliedSpecHash.Should().Be("sha256:mismatch");
        var db = verifyScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var audits = await db.AuditEntries.AsNoTracking()
            .Where(entry => (entry.EventType == "secrets.bind" && entry.Description.Contains(groupId.ToString()))
                || (entry.EventType == "workload.password_reference_rebound" && entry.Description.Contains(workloadId.ToString())))
            .ToListAsync();
        var hostAudit = audits.Should().ContainSingle(entry => entry.EventType == "secrets.bind").Which;
        hostAudit.UserId.Should().Be(userId);
        hostAudit.Scope.Should().Be("PluginInstance");
        hostAudit.Description.Should().Contain(groupId.ToString());
        hostAudit.MetadataJson.Should().Contain("workload").And.Contain("password").And.Contain(reference).And.NotContain(secret);
        audits.Should().ContainSingle(entry => entry.EventType == "workload.password_reference_rebound");
    }

    private static IWorkloadParameterEditService CreateService(IServiceProvider services, ServiceDescriptor descriptor)
    {
        if (descriptor.ImplementationInstance is IWorkloadParameterEditService instance) return instance;
        if (descriptor.ImplementationFactory is { } factory) return (IWorkloadParameterEditService)factory(services);
        return (IWorkloadParameterEditService)ActivatorUtilities.CreateInstance(services, descriptor.ImplementationType!);
    }

    private sealed class RacingWorkloadParameterEditService(
        IWorkloadParameterEditService inner,
        IWorkloadInstanceRepository repository,
        Reeve.Workloads.Core.WorkloadParameterSecretCodec codec,
        WorkloadManifest manifest,
        Guid racedWorkloadId) : IWorkloadParameterEditService
    {
        private int hasRaced;

        public async Task<WorkloadParameterEditResult> RebindPasswordReferenceAsync(
            Guid workloadInstanceId, string parameterName, string expectedStoredLiteral, string reference,
            Guid? actorUserId, bool isVersionPinned, CancellationToken cancellationToken = default)
        {
            if (workloadInstanceId == racedWorkloadId && Interlocked.Exchange(ref hasRaced, 1) == 0)
            {
                var row = (await repository.GetByIdAsync(workloadInstanceId, cancellationToken))!;
                var current = codec.Unprotect(manifest, row.GetResolvedParameters())
                    .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
                current[parameterName] = "changed-before-conditional-write";
                row.SetResolvedParameters(codec.Protect(manifest, current)
                    .ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
                await repository.UpdateAsync(row, cancellationToken);
            }

            return await inner.RebindPasswordReferenceAsync(workloadInstanceId, parameterName, expectedStoredLiteral,
                reference, actorUserId, isVersionPinned, cancellationToken);
        }

        public Task<WorkloadParameterEditResult> UpdateParametersAsync(
            Guid workloadInstanceId, IReadOnlyDictionary<string, string?> newValues, Guid? actorUserId,
            WorkloadWritePrecondition precondition, CancellationToken cancellationToken = default)
            => inner.UpdateParametersAsync(workloadInstanceId, newValues, actorUserId, precondition, cancellationToken);
    }

    [Fact]
    public async Task Plugin_bind_uses_fresh_resolution_and_audits_a_resolution_failure()
    {
        const string storedValue = "provider-value-that-was-cached";
        const string reference = "ref:test-vault:app/plugin#token";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"stored-plugin-bind-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, Password);
        TestAuthHandler.UserId = userId;
        Guid instanceId;
        using (var scope = factory.Services.CreateScope())
        {
            var management = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();
            var instance = await management.CreateInstanceAsync(userId, new CreatePluginInstanceRequest(
                "stub-config-flow", "Stored plugin bind", false,
                new Dictionary<string, string> { ["apiToken"] = storedValue }), CancellationToken.None, ["apiToken"]);
            instanceId = instance.Id;
        }

        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns("test-vault");
        provider.AllowedPrefixes.Returns(["app/"]);
        var readCount = 0;
        provider.ReadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref readCount) == 1
                ? Task.FromResult(new SecretValue(storedValue))
                : Task.FromException<SecretValue>(new SecretProviderException(SecretProviderFailureKind.Unavailable, "provider unavailable")));
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISecretProvider>();
            services.AddSingleton(provider);
            services.RemoveAll<ISecretProviderRegistry>();
            services.AddSingleton<ISecretProviderRegistry>(new SecretProviderRegistry([provider]));
            services.RemoveAll<SecretResolver>();
            services.AddSingleton<SecretResolver>();
        }));
        using var serviceScope = host.Services.CreateScope();
        var cache = serviceScope.ServiceProvider.GetRequiredService<CachedSecretResolver>();
        await cache.RefreshAsync([reference[4..]]);

        var response = await host.CreateClient().PostAsJsonAsync("/api/secrets/stored-values/bind",
            new StoredSecretBindRequestDto(new StoredSecretLocationDto("plugin", instanceId, "apiToken"), reference));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<StoredSecretBindResponseDto>())!.Outcome.Should().Be("unresolved");
        cache.TryGetCachedValue(reference[4..], out var cached).Should().BeTrue();
        cached.Value.Should().Be(storedValue);
        using var auditScope = host.Services.CreateScope();
        var db = auditScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var audit = await db.AuditEntries.AsNoTracking().SingleAsync(entry => entry.EventType == "secrets.resolve_failed");
        audit.UserId.Should().Be(userId);
        audit.Scope.Should().Be("PluginInstance");
        audit.MetadataJson.Should().Contain(reference).And.NotContain(storedValue);
    }

    [Fact]
    public async Task Workload_reveal_accepts_the_SPA_shape_and_decodes_an_encrypted_parameter()
    {
        const string secret = "encrypted-workload-reveal-secret";
        const string siblingSecret = "encrypted-workload-sibling-secret";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"stored-workload-reveal-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, Password);
        TestAuthHandler.UserId = userId;
        Guid pluginInstanceId;
        using (var scope = factory.Services.CreateScope())
        {
            var management = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();
            pluginInstanceId = (await management.CreateInstanceAsync(userId, new CreatePluginInstanceRequest(
                "stub-config-flow", "Workload owner", false,
                new Dictionary<string, string> { ["apiToken"] = "plugin-inventory-value" }), CancellationToken.None, ["apiToken"])).Id;
        }
        var workloadId = Guid.NewGuid();
        var groupId = pluginInstanceId;
        var instance = WorkloadInstance.Create(workloadId, groupId, "test.module", "worker", DateTimeOffset.UtcNow);
        var manifest = new WorkloadManifest
        {
            Id = "worker", DisplayName = "Worker", Image = default!, Kind = default!, Health = default!,
            Parameters =
            [
                new WorkloadParameter { Name = "password", Type = WorkloadParameterType.Password },
                new WorkloadParameter { Name = "siblingPassword", Type = WorkloadParameterType.Password },
            ],
        };
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.GetByIdAsync(workloadId, Arg.Any<CancellationToken>()).Returns(instance);
        rows.ListAllAsync(Arg.Any<CancellationToken>()).Returns([instance]);
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
        {
            WorkloadManifest = manifest,
            ResolvedParameters = new Dictionary<string, string?> { ["password"] = secret, ["siblingPassword"] = siblingSecret },
            Settings = new WorkloadOrchestratorSettings(),
            Bootstrap = new WorkloadBootstrapContext { InstanceId = groupId, SecretName = "reeve-wl-secret" },
            EffectiveProvider = KubernetesProvider.Descriptor,
            Namer = DefaultWorkloadResourceNamer.Instance,
        }));
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IWorkloadInstanceRepository>();
            services.AddSingleton(rows);
            services.RemoveAll<IWorkloadReconcileInputsProvider>();
            services.AddSingleton(inputs);
        }));
        using (var scope = host.Services.CreateScope())
        {
            var codec = scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Core.WorkloadParameterSecretCodec>();
            instance.SetResolvedParameters(codec.Protect(manifest, new Dictionary<string, string?>
                { ["password"] = secret, ["siblingPassword"] = siblingSecret })
                .ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
        }
        var client = host.CreateClient();
        var token = await client.MintStepUpTokenWithPasswordAsync("reveal_secret", Password);
        var request = new
        {
            location = new { kind = "workload", workloadId, groupName = "ha", parameterName = "password" },
            stepUpToken = token,
        };

        var response = await client.PostAsJsonAsync("/api/secrets/stored-values/reveal", request);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<StoredSecretRevealResponseDto>())!.Value.Should().Be(secret);

        var inventory = await client.GetAsync("/api/secrets/stored-values");
        inventory.StatusCode.Should().Be(HttpStatusCode.OK);
        var inventoryBody = await inventory.Content.ReadAsStringAsync();
        inventoryBody.Should().NotContain("plugin-inventory-value");
        var inventoryItems = await inventory.Content.ReadFromJsonAsync<StoredSecretInventoryItemDto[]>();
        inventoryItems.Should().Contain(item => item.Location.InstanceId == pluginInstanceId && item.Location.FieldName == "apiToken");

        var wrongKeyCodec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(new EphemeralDataProtectionProvider());
        var mixedParameters = new Dictionary<string, string?>(instance.GetResolvedParameters());
        mixedParameters["password"] = wrongKeyCodec.Protect(manifest,
            new Dictionary<string, string?> { ["password"] = secret })["password"];
        instance.SetResolvedParameters(mixedParameters, DateTimeOffset.UtcNow);
        var corrupt = await client.GetAsync("/api/secrets/stored-values");
        corrupt.StatusCode.Should().Be(HttpStatusCode.OK);
        var corruptItems = await corrupt.Content.ReadFromJsonAsync<StoredSecretInventoryItemDto[]>();
        corruptItems.Should().Contain(item => item.Location.InstanceId == pluginInstanceId && item.Location.FieldName == "apiToken");
        corruptItems.Should().Contain(item => item.Location.WorkloadId == workloadId && item.Location.ParameterName == "password" && item.Status == "unreadable");
        corruptItems.Should().Contain(item => item.Location.WorkloadId == workloadId && item.Location.ParameterName == "siblingPassword" && item.Status == "stored_value");
        var corruptToken = await client.MintStepUpTokenWithPasswordAsync("reveal_secret", Password);
        var corruptReveal = await client.PostAsJsonAsync("/api/secrets/stored-values/reveal", new
        {
            location = new { kind = "workload", workloadId, groupName = "ha", parameterName = "password" },
            stepUpToken = corruptToken,
        });
        corruptReveal.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await corruptReveal.Content.ReadAsStringAsync()).Should().Contain("unreadable").And.NotContain(secret);
        var corruptBind = await client.PostAsJsonAsync("/api/secrets/stored-values/bind", new
        {
            location = new { kind = "workload", workloadId, groupName = "ha", parameterName = "password" },
            reference = "ref:vault:home/worker#password",
        });
        corruptBind.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await corruptBind.Content.ReadFromJsonAsync<StoredSecretBindResponseDto>())!.Outcome.Should().Be("unreadable");
        using var auditScope = host.Services.CreateScope();
        var db = auditScope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.AuditEntries.AsNoTracking().CountAsync(entry => entry.EventType == "secrets.reveal"
            && entry.UserId == userId && entry.Description.Contains(workloadId.ToString()))).Should().Be(1);
        var refusalAudit = await db.AuditEntries.AsNoTracking().SingleAsync(entry => entry.EventType == "secrets.resolve_failed"
            && entry.UserId == userId && entry.Description.Contains(workloadId.ToString()));
        refusalAudit.MetadataJson.Should().Contain("unreadable").And.NotContain(secret).And.NotContain("ref:vault");
    }

    [Fact]
    public async Task Workload_reveal_does_not_return_a_value_when_audit_persistence_fails()
    {
        const string secret = "workload-secret-must-not-escape-without-audit";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"stored-workload-reveal-audit-failure-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, Password);
        TestAuthHandler.UserId = userId;
        Guid pluginInstanceId;
        using (var scope = factory.Services.CreateScope())
        {
            var management = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();
            pluginInstanceId = (await management.CreateInstanceAsync(userId, new CreatePluginInstanceRequest(
                "stub-config-flow", "Workload audit owner", false,
                new Dictionary<string, string> { ["apiToken"] = "plugin-inventory-value" }), CancellationToken.None, ["apiToken"])).Id;
        }
        var workloadId = Guid.NewGuid();
        var instance = WorkloadInstance.Create(workloadId, pluginInstanceId, "test.module", "worker", DateTimeOffset.UtcNow);
        var manifest = new WorkloadManifest
        {
            Id = "worker", DisplayName = "Worker", Image = default!, Kind = default!, Health = default!,
            Parameters = [new WorkloadParameter { Name = "password", Type = WorkloadParameterType.Password }],
        };
        var rows = Substitute.For<IWorkloadInstanceRepository>();
        rows.GetByIdAsync(workloadId, Arg.Any<CancellationToken>()).Returns(instance);
        var inputs = Substitute.For<IWorkloadReconcileInputsProvider>();
        inputs.GetInputsAsync(instance, Arg.Any<CancellationToken>()).Returns(WorkloadReconcileInputsResult.Declared(new WorkloadReconcileInputs
        {
            WorkloadManifest = manifest,
            ResolvedParameters = new Dictionary<string, string?> { ["password"] = secret },
            Settings = new WorkloadOrchestratorSettings(),
            Bootstrap = new WorkloadBootstrapContext { InstanceId = pluginInstanceId, SecretName = "reeve-wl-secret" },
            EffectiveProvider = KubernetesProvider.Descriptor,
            Namer = DefaultWorkloadResourceNamer.Instance,
        }));
        using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IWorkloadInstanceRepository>();
            services.AddSingleton(rows);
            services.RemoveAll<IWorkloadReconcileInputsProvider>();
            services.AddSingleton(inputs);
            services.AddSingleton<IInterceptor>(new RevealAuditFailureInterceptor());
        }));
        using (var scope = host.Services.CreateScope())
        {
            var codec = scope.ServiceProvider.GetRequiredService<Reeve.Workloads.Core.WorkloadParameterSecretCodec>();
            instance.SetResolvedParameters(codec.Protect(manifest, new Dictionary<string, string?> { ["password"] = secret })
                .ToDictionary(pair => pair.Key, pair => (string?)pair.Value), DateTimeOffset.UtcNow);
        }
        var client = host.CreateClient();
        var token = await client.MintStepUpTokenWithPasswordAsync("reveal_secret", Password);

        var response = await client.PostAsJsonAsync("/api/secrets/stored-values/reveal", new
        {
            location = new { kind = "workload", workloadId, groupName = "ha", parameterName = "password" },
            stepUpToken = token,
        });

        response.StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(secret);
    }

    [Fact]
    public async Task Unprivileged_caller_is_refused_for_inventory_reveal_and_bind()
    {
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"stored-no-permission-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId, Password);
        TestAuthHandler.UserId = userId;
        var alreadyExcluded = TestAuthHandler.ExcludedPermissions.Contains(Reeve.Domain.Permissions.PermissionCodes.SecretsBind);
        TestAuthHandler.ExcludedPermissions.Add(Reeve.Domain.Permissions.PermissionCodes.SecretsBind);
        try
        {
            var client = factory.CreateClient();
            var revealToken = await client.MintStepUpTokenWithPasswordAsync("reveal_secret", Password);
            var location = new StoredSecretLocationDto("workload")
            {
                WorkloadId = Guid.NewGuid(), GroupName = "ha", ParameterName = "password",
            };
            (await client.GetAsync("/api/secrets/stored-values")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            var reveal = await client.PostAsJsonAsync("/api/secrets/stored-values/reveal",
                new StoredSecretRevealRequestDto(location, revealToken));
            reveal.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await reveal.Content.ReadAsStringAsync()).Should().NotContain("step_up_required");
            (await client.PostAsJsonAsync("/api/secrets/stored-values/bind",
                new StoredSecretBindRequestDto(location, "ref:vault:home/worker#password"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            if (!alreadyExcluded)
                TestAuthHandler.ExcludedPermissions.Remove(Reeve.Domain.Permissions.PermissionCodes.SecretsBind);
        }
    }

    [Fact]
    public async Task Encrypted_reference_is_absent_from_inventory_and_reveal_refuses_it()
    {
        const string reference = "ref:vault:home/plugin#token";
        var (userId, _, _) = await factory.CreateUserWithPasswordAsync(
            $"stored-reference-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, Password);
        TestAuthHandler.UserId = userId;
        var client = factory.CreateClient();
        Guid instanceId;
        using (var scope = factory.Services.CreateScope())
        {
            var management = scope.ServiceProvider.GetRequiredService<IPluginManagementService>();
            var instance = await management.CreateInstanceAsync(userId, new CreatePluginInstanceRequest(
                "stub-config-flow", "Stored reference", false,
                new Dictionary<string, string> { ["apiToken"] = "initial-literal" }), CancellationToken.None, ["apiToken"]);
            instanceId = instance.Id;
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            var row = await db.IntegrationSettings.SingleAsync(setting =>
                setting.IntegrationKey == instanceId.ToString("N") && setting.SettingKey == "settings");
            var provider = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
            var protector = provider.CreateProtector("Reeve.Integrations.Settings");
            row.UpdateValue(System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["apiToken"] = $"enc:{protector.Protect(reference)}"
            }), DateTimeOffset.UtcNow);
            await db.SaveChangesAsync();
        }

        var inventoryResponse = await client.GetAsync("/api/secrets/stored-values");
        inventoryResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var inventory = await inventoryResponse.Content.ReadFromJsonAsync<StoredSecretInventoryItemDto[]>();
        inventory.Should().NotContain(item => item.Location.InstanceId == instanceId && item.Location.FieldName == "apiToken");

        var token = await client.MintStepUpTokenWithPasswordAsync("reveal_secret", Password);
        var reveal = await client.PostAsJsonAsync("/api/secrets/stored-values/reveal",
            new StoredSecretRevealRequestDto(new StoredSecretLocationDto("plugin", instanceId, "apiToken"), token));
        reveal.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await reveal.Content.ReadAsStringAsync();
        body.Should().NotContain(reference);
    }

    public void Dispose() => TestAuthHandler.UserId = originalUserId;

    private sealed class RevealAuditFailureInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var hasReveal = eventData.Context?.ChangeTracker
                .Entries<Reeve.Domain.Entities.AuditEntry>()
                .Any(entry => entry.State == EntityState.Added && entry.Entity.EventType == "secrets.reveal") == true;
            if (hasReveal) throw new InvalidOperationException("Reveal audit storage is unavailable.");
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}

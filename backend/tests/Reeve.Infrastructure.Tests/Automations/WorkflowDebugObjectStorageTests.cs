using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Application.Telemetry;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.ObjectStorage;

using Reeve.Infrastructure.Automations.Seams;
using ReeveWorkflow.Core.Hosting;
using ReeveWorkflow.Core.Model;
using ReeveWorkflow.Debug;

namespace Reeve.Infrastructure.Tests.Automations;

public sealed class WorkflowDebugObjectStorageTests
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static string NewDbName() => Guid.NewGuid().ToString("N");

    private static (ObjectStorageProvider provider, InMemoryObjectStorageBackend backend) CreateStoragePair()
    {
        var backend = new InMemoryObjectStorageBackend();
        var provider = TestObjectStorageHelpers.CreateProvider(backend);
        return (provider, backend);
    }

    private static (IServiceScopeFactory scopeFactory, string dbName) CreateScopeFactory(
        IObjectStorageProvider provider)
    {
        var dbName = NewDbName();
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(opts =>
            opts.UseInMemoryDatabase(dbName));
        services.AddWorkflowContextOver(dbName);
        services.AddScoped(_ => provider);
        var auditWriter = Substitute.For<IAuditWriter>();
        services.AddScoped(_ => auditWriter);
        var sp = services.BuildServiceProvider();
        return (sp.GetRequiredService<IServiceScopeFactory>(), dbName);
    }

    private static IWorkflowMetrics CreateMetrics()
    {
        var factory = new NoOpMeterFactory();
        return new ReeveWorkflowMetrics(new DomainMetrics(factory));
    }

    private static (WorkflowDebugSessionService service, string dbName) CreateService(
        IObjectStorageProvider provider)
    {
        var (scopeFactory, dbName) = CreateScopeFactory(provider);
        var notifier = Substitute.For<ReeveWorkflow.Debug.IWorkflowDebugNotifier>();
        var metrics = CreateMetrics();
        var debugOptions = Options.Create(new ReeveWorkflow.Debug.WorkflowDebugOptions());
        var svc = new WorkflowDebugSessionService(
            scopeFactory,
            notifier,
            metrics,
            Substitute.For<IWorkflowAuditSink>(),
            new ProviderBlobStore(provider),
            debugOptions,
            NullLogger<WorkflowDebugSessionService>.Instance);
        return (svc, dbName);
    }

    private static (Guid userId, Guid workflowId) SeedRequiredEntities(string dbName)
    {
        var opts = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        using var db = new ReeveDbContext(opts);
        var now = DateTimeOffset.UtcNow;
        var userId = Guid.NewGuid();
        var workflowId = Guid.NewGuid();

        var user = new User(userId, $"user-{userId:N}", "Test", null, UserStatus.Active, false);
        db.Users.Add(user);

        var wf = SeededWorkflow.New(workflowId, "Test Workflow", null, "{}", null, null, true, userId, now, null);
        db.WorkflowStore().Workflows.Add(wf);
        db.SaveBoth();

        return (userId, workflowId);
    }

    private static ReeveDbContext OpenDb(string dbName)
    {
        var opts = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        return new ReeveDbContext(opts);
    }

    private static T? Deserialize<T>(byte[]? bytes)
    {
        if (bytes is null) return default;
        return JsonSerializer.Deserialize<T>(bytes, JsonOptions);
    }

    [Fact]
    public void WorkflowDebugSession_ObjectStorageKey_is_sessionId()
    {
        var sessionId = Guid.NewGuid();
        var session = new WorkflowDebugSession(sessionId, Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        session.ObjectStorageKey.Should().Be(sessionId.ToString());
    }

    [Fact]
    public void WorkflowDebugSnapshot_ObjectStorageKey_is_sessionId_snapshots_snapshotId()
    {
        var sessionId = Guid.NewGuid();
        var snapshotId = Guid.NewGuid();
        var snap = new WorkflowDebugSnapshot(snapshotId, sessionId, "n1", DateTimeOffset.UtcNow);
        snap.ObjectStorageKey.Should().Be($"{sessionId}/snapshots/{snapshotId}");
    }

    [Fact]
    public async Task CreateAsync_WritesSessionBlob_ToCoreWorkflowDebug()
    {
        var (provider, backend) = CreateStoragePair();
        var (svc, dbName) = CreateService(provider);
        var (userId, workflowId) = SeedRequiredEntities(dbName);

        var response = await svc.CreateAsync(workflowId, userId);

        var rawPayload = backend.GetRawPayload("core:workflow-debug", response.Id.ToString());
        rawPayload.Should().NotBeNull("CreateAsync must write a session blob to core:workflow-debug");

        var blob = Deserialize<WorkflowDebugSessionBlob>(rawPayload);
        blob.Should().NotBeNull();
        blob!.BreakpointsJson.Should().Be("[]", "initial session has empty breakpoints");
        blob.CurrentPauseNodeId.Should().BeNull();
    }

    [Fact]
    public async Task CreateAsync_SessionBlob_IsNotSensitive()
    {
        var (provider, backend) = CreateStoragePair();
        var (svc, dbName) = CreateService(provider);
        var (userId, workflowId) = SeedRequiredEntities(dbName);

        var response = await svc.CreateAsync(workflowId, userId);

        var isSensitive = backend.GetSensitiveFlag("core:workflow-debug", response.Id.ToString());
        isSensitive.Should().Be(false, "debug session blobs are not sensitive (non-sensitive constraint)");
    }

    [Fact]
    public async Task PersistSnapshotAsync_WritesSnapshotBlob_ToCoreWorkflowDebug()
    {
        var (provider, backend) = CreateStoragePair();
        var (svc, dbName) = CreateService(provider);
        var (userId, workflowId) = SeedRequiredEntities(dbName);

        var response = await svc.CreateAsync(workflowId, userId);
        var sessionId = response.Id;

        var snapshotId = Guid.NewGuid();
        var snapshot = new WorkflowDebugSnapshot(snapshotId, sessionId, "node-1", DateTimeOffset.UtcNow);

        await svc.PersistSnapshotAsync(snapshot, "{\"x\":1}", "{\"y\":2}", "{\"z\":3}", "{\"e\":4}");

        var expectedKey = $"{sessionId}/snapshots/{snapshotId}";
        var rawPayload = backend.GetRawPayload("core:workflow-debug", expectedKey);
        rawPayload.Should().NotBeNull("PersistSnapshotAsync must write a snapshot blob to core:workflow-debug");

        var blob = Deserialize<WorkflowDebugSnapshotBlob>(rawPayload);
        blob.Should().NotBeNull();
        blob!.InputsJson.Should().Be("{\"x\":1}");
        blob.OutputsJson.Should().Be("{\"y\":2}");
        blob.VariablesJson.Should().Be("{\"z\":3}");
        blob.ExpressionEvalsJson.Should().Be("{\"e\":4}");
    }

    [Fact]
    public async Task PersistSnapshotAsync_SnapshotBlob_IsNotSensitive()
    {
        var (provider, backend) = CreateStoragePair();
        var (svc, dbName) = CreateService(provider);
        var (userId, workflowId) = SeedRequiredEntities(dbName);

        var response = await svc.CreateAsync(workflowId, userId);
        var sessionId = response.Id;

        var snapshotId = Guid.NewGuid();
        var snapshot = new WorkflowDebugSnapshot(snapshotId, sessionId, "node-1", DateTimeOffset.UtcNow);
        await svc.PersistSnapshotAsync(snapshot, "{}", null, "{}", "{}");

        var key = $"{sessionId}/snapshots/{snapshotId}";
        var isSensitive = backend.GetSensitiveFlag("core:workflow-debug", key);
        isSensitive.Should().Be(false, "debug snapshot blobs are not sensitive");
    }

    [Fact]
    public async Task SetBreakpointsAsync_UpdatesSessionBlob_BreakpointsJson()
    {
        var (provider, backend) = CreateStoragePair();
        var (svc, dbName) = CreateService(provider);
        var (userId, workflowId) = SeedRequiredEntities(dbName);

        var response = await svc.CreateAsync(workflowId, userId);

        await svc.SetBreakpointsAsync(response.Id, ["n1", "n2"]);

        var rawPayload = backend.GetRawPayload("core:workflow-debug", response.Id.ToString());
        rawPayload.Should().NotBeNull();

        var blob = Deserialize<WorkflowDebugSessionBlob>(rawPayload);
        blob.Should().NotBeNull();
        blob!.BreakpointsJson.Should().Contain("n1");
        blob.BreakpointsJson.Should().Contain("n2");
    }

    [Fact]
    public async Task UpdateSessionStateAsync_UpdatesSessionBlob_CurrentPauseNodeId()
    {
        var (provider, backend) = CreateStoragePair();
        var (svc, dbName) = CreateService(provider);
        var (userId, workflowId) = SeedRequiredEntities(dbName);

        var response = await svc.CreateAsync(workflowId, userId);
        var sessionId = response.Id;

        using (var db = OpenDb(dbName))
        {
            var dbSession = await db.WorkflowStore().WorkflowDebugSessions.FirstAsync(s => s.Id == sessionId);
            dbSession.Transition(WorkflowDebugSessionStatus.Bound, DateTimeOffset.UtcNow);
            dbSession.Transition(WorkflowDebugSessionStatus.Running, DateTimeOffset.UtcNow);
            await db.WorkflowStore().SaveChangesAsync();
        }

        await svc.UpdateSessionStateAsync(sessionId, WorkflowDebugSessionStatus.Paused, "node-42");

        var rawPayload = backend.GetRawPayload("core:workflow-debug", sessionId.ToString());
        rawPayload.Should().NotBeNull();

        var blob = Deserialize<WorkflowDebugSessionBlob>(rawPayload);
        blob.Should().NotBeNull();
        blob!.CurrentPauseNodeId.Should().Be("node-42");
    }

    [Fact]
    public async Task DeleteAsync_DeletesBothSessionBlobAndSnapshotBlobs()
    {
        var (provider, backend) = CreateStoragePair();
        var (svc, dbName) = CreateService(provider);
        var (userId, workflowId) = SeedRequiredEntities(dbName);

        var response = await svc.CreateAsync(workflowId, userId);
        var sessionId = response.Id;

        var snapshotId = Guid.NewGuid();
        using (var db = OpenDb(dbName))
        {
            var snapshot = new WorkflowDebugSnapshot(snapshotId, sessionId, "n1", DateTimeOffset.UtcNow);
            db.WorkflowStore().WorkflowDebugSnapshots.Add(snapshot);
            await db.SaveBothAsync();
        }

        var storage = provider.ForCore("workflow-debug");
        await storage.PutBytesAsync($"{sessionId}/snapshots/{snapshotId}",
            Encoding.UTF8.GetBytes(
                "{\"inputsJson\":\"{}\",\"outputsJson\":null,\"variablesJson\":\"{}\",\"expressionEvalsJson\":\"{}\"}"));

        backend.GetRawPayload("core:workflow-debug", sessionId.ToString()).Should().NotBeNull();
        backend.GetRawPayload("core:workflow-debug", $"{sessionId}/snapshots/{snapshotId}").Should().NotBeNull();

        await svc.DeleteAsync(sessionId);

        backend.GetRawPayload("core:workflow-debug", sessionId.ToString())
            .Should().BeNull("session blob must be deleted from ObjectStorage");
        backend.GetRawPayload("core:workflow-debug", $"{sessionId}/snapshots/{snapshotId}")
            .Should().BeNull("snapshot blob must be deleted from ObjectStorage");
    }

    private sealed class NoOpMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var m = new Meter(options.Name, options.Version);
            _meters.Add(m);
            return m;
        }

        public void Dispose()
        {
            foreach (var m in _meters) m.Dispose();
        }
    }

    private sealed class ProviderBlobStore(IObjectStorageProvider provider) : ReeveWorkflow.Debug.IWorkflowDebugBlobStore
    {
        private Reeve.PluginAbstractions.ObjectStorage.IObjectStorage Storage => provider.ForCore("workflow-debug");

        public Task PutBytesAsync(string key, byte[] content, CancellationToken cancellationToken = default)
            => Storage.PutBytesAsync(key, content, options: null, cancellationToken);

        public Task<byte[]?> GetBytesAsync(string key, CancellationToken cancellationToken = default)
            => Storage.GetBytesAsync(key, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
            => Storage.DeleteAsync(key, cancellationToken);
    }
}

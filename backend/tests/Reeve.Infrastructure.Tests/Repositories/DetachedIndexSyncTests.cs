using System.Net;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using AuditEntry = Reeve.Application.Auditing.AuditEntry;
using Reeve.Application.Repositories;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class DetachedIndexSyncTests
{
    private sealed class FixedClock : ISystemClock { public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch; }

    private sealed class GatedHandler : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken SeenToken { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SeenToken = cancellationToken;
            Started.TrySetResult();
            await Release.Task;
            cancellationToken.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{ "schemaVersion": 1, "entries": [] }"""),
            };
        }
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private static DbContextOptions<ReeveDbContext> Options(string databaseName) =>
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(databaseName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

    [Fact]
    public async Task A_sync_whose_request_is_cancelled_after_it_started_completes_and_is_audited()
    {
        var databaseName = Guid.NewGuid().ToString();
        var handler = new GatedHandler();
        var audited = new TaskCompletionSource<AuditEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
        var auditWriter = Substitute.For<IAuditWriter>();
        auditWriter.WriteAsync(Arg.Do<AuditEntry>(e => audited.TrySetResult(e)), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var services = new ServiceCollection();
        services.AddScoped(_ => new ReeveDbContext(Options(databaseName)));
        var hostPolicy = new RepositoryHostPolicy(Microsoft.Extensions.Options.Options.Create(new RepositoryHostPolicyOptions()));
        var clock = new FixedClock();
        services.AddScoped(sp =>
        {
            var db = sp.GetRequiredService<ReeveDbContext>();
            var materialization = new ResourceIndexMaterializationService(db, hostPolicy, clock,
                Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance,
                Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend()));
            return new ResourceIndexSyncService(db, new SingleClientFactory(new HttpClient(handler)),
                Substitute.For<IRepositoryCredentialStore>(), hostPolicy, materialization,
                Substitute.For<Reeve.Application.Plugins.IPluginRepositoryService>(),
                Substitute.For<Reeve.Application.Blueprints.IBlueprintRepositoryService>(),
                Substitute.For<Reeve.Application.Widgets.IWidgetRepositoryService>(),
                clock, NullLogger<ResourceIndexSyncService>.Instance);
        });
        services.AddSingleton(auditWriter);
        await using var provider = services.BuildServiceProvider();

        var indexId = Guid.NewGuid();
        await using (var seed = new ReeveDbContext(Options(databaseName)))
        {
            seed.ResourceIndexes.Add(new ResourceIndex(indexId, "Acme", "https://github.com/acme/index/raw/master/index.json",
                "master", priority: 0, credentialId: null, createdByUserId: Guid.NewGuid(), createdAtUtc: DateTimeOffset.UnixEpoch));
            await seed.SaveChangesAsync();
        }

        var userId = Guid.NewGuid();
        var sync = new DetachedIndexSync(provider.GetRequiredService<IServiceScopeFactory>(), new Lifetime(),
            NullLogger<DetachedIndexSync>.Instance);
        using var request = new CancellationTokenSource();

        var running = sync.RunAsync(userId, indexId, request.Token);
        await handler.Started.Task;
        await request.CancelAsync();
        await running.Invoking(t => t).Should().ThrowAsync<OperationCanceledException>();
        handler.Release.SetResult();

        var entry = await audited.Task;
        entry.Action.Should().Be("resource_index.synced");
        entry.ActorUserId.Should().Be(userId);
        entry.EntityId.Should().Be(indexId);
        handler.SeenToken.IsCancellationRequested.Should().BeFalse();
    }
}

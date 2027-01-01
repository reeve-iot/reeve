using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Operations;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.Operations;

public sealed class PluginOperationsEndingTests : IDisposable
{
    private const string TypeId = "acme.agent";

    private readonly ServiceProvider services;

    public PluginOperationsEndingTests()
    {
        var name = Guid.NewGuid().ToString();
        services = new ServiceCollection()
            .AddDbContext<ReeveDbContext>(options => options.UseInMemoryDatabase(name))
            .BuildServiceProvider();
    }

    public void Dispose() => services.Dispose();

    [Fact]
    public async Task An_abandon_of_an_operation_that_ended_meanwhile_records_nothing()
    {
        var intent = Guid.NewGuid();
        var operation = await SeedRolloutAsync(intent);
        var closing = new ClosesBeforeScope(services.GetRequiredService<IServiceScopeFactory>(), operation.Id, 2);

        var act = () => Operations(closing).RequestAbandonAsync(intent, TestContext.Current.CancellationToken);

        await act.Should().NotThrowAsync();
        (await StoredAsync()).AbandonRequestedUtc.Should().BeNull();
    }

    [Fact]
    public async Task Marking_an_operation_done_that_ended_meanwhile_keeps_how_it_ended()
    {
        var operation = await SeedRolloutAsync(Guid.NewGuid());
        var closing = new ClosesBeforeScope(services.GetRequiredService<IServiceScopeFactory>(), operation.Id, 1);

        var act = () => Operations(closing).DoneAsync(operation.Id, TestContext.Current.CancellationToken);

        await act.Should().NotThrowAsync();
        (await StoredAsync()).Outcome.Should().Be(PluginOperationOutcome.Failed);
    }

    [Fact]
    public async Task A_fault_after_the_commit_closes_the_operation_as_completed()
    {
        var operation = new PluginOperation(
            PluginOperationKind.Install, TypeId, Guid.NewGuid(), null, "1.0.0", Guid.NewGuid(), "replica-1", DateTimeOffset.UnixEpoch);
        operation.EnterPool(DateTimeOffset.UnixEpoch);
        operation.Commit(DateTimeOffset.UnixEpoch);
        await SeedAsync(operation);

        var failed = await Operations(services.GetRequiredService<IServiceScopeFactory>())
            .FailAsync(operation.Id, "install_failed", "The audit store does not answer.", TestContext.Current.CancellationToken);

        failed.Should().BeFalse();
        var stored = await StoredAsync();
        stored.Phase.Should().Be(PluginOperationPhase.Done);
        stored.Outcome.Should().Be(PluginOperationOutcome.Completed);
    }

    private static PluginOperations Operations(IServiceScopeFactory scopes) => new(
        scopes, new FakeBackendReplicas(), TimeProvider.System, new SystemClock(), Options.Create(new PluginsOptions()),
        NullLogger<PluginOperations>.Instance);

    private async Task<PluginOperation> SeedRolloutAsync(Guid intent)
    {
        var operation = new PluginOperation(
            PluginOperationKind.Update, TypeId, Guid.NewGuid(), "1.0.0", "2.0.0", Guid.NewGuid(), "replica-1", DateTimeOffset.UnixEpoch);
        operation.EnterPool(DateTimeOffset.UnixEpoch);
        operation.StartContainerUpdate(
            new PluginOperationCandidate("2.0.0", default, null, null, null, [], [], [], null), [intent], DateTimeOffset.UnixEpoch);
        await SeedAsync(operation);
        return operation;
    }

    private async Task SeedAsync(PluginOperation operation)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginOperations.Add(operation);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    private async Task<PluginOperation> StoredAsync()
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReeveDbContext>().PluginOperations.AsNoTracking()
            .SingleAsync(TestContext.Current.CancellationToken);
    }

    private sealed class ClosesBeforeScope(IServiceScopeFactory inner, Guid operationId, int before) : IServiceScopeFactory
    {
        private int created;

        public IServiceScope CreateScope()
        {
            if (++created == before)
            {
                using var closing = inner.CreateScope();
                var db = closing.ServiceProvider.GetRequiredService<ReeveDbContext>();
                var operation = db.PluginOperations.Single(row => row.Id == operationId);
                operation.Conclude(PluginOperationOutcome.Failed, "interrupted", "Interrupted.", DateTimeOffset.UnixEpoch);
                db.SaveChanges();
            }

            return inner.CreateScope();
        }
    }
}

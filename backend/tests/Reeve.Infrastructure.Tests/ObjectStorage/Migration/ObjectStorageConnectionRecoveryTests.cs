using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Migration;

public sealed class ObjectStorageConnectionRecoveryTests
{
    [Fact]
    public async Task Ordinary_storage_refusal_does_not_touch_the_connection_pool()
    {
        var recovery = Substitute.For<IObjectStorageConnectionRecovery>();
        using var context = ModelOnlyContext();
        var gate = CreateGate(context, recovery);

        await gate.RecoverSuspectConnectionAsync(context, new ObjectStorageMigrationInProgressException());

        await recovery.DidNotReceive().UnlockAdvisoryLocksAsync(Arg.Any<DbContext>());
        recovery.DidNotReceive().ClearPool(Arg.Any<DbContext>());
    }

    [Fact]
    public async Task Recovery_does_not_open_a_connection_that_already_closed()
    {
        using var context = ModelOnlyContext();
        var recovery = new PostgresObjectStorageConnectionRecovery();

        await recovery.UnlockAdvisoryLocksAsync(context);

        context.Database.GetDbConnection().State.Should().Be(System.Data.ConnectionState.Closed);
    }

    [Fact]
    public async Task Failed_unlock_of_a_gate_statement_connection_clears_its_pool()
    {
        var recovery = Substitute.For<IObjectStorageConnectionRecovery>();
        recovery.UnlockAdvisoryLocksAsync(Arg.Any<DbContext>()).Returns<Task>(_ =>
            throw new InvalidOperationException("connection is broken"));
        using var context = ModelOnlyContext();
        var gate = CreateGate(context, recovery);
        var failure = new InvalidOperationException("gate statement failed");
        ObjectStorageAuthority.MarkAdmissionCommandFailure(failure);

        await gate.RecoverSuspectConnectionAsync(context, failure);

        await recovery.Received(1).UnlockAdvisoryLocksAsync(context);
        recovery.Received(1).ClearPool(context);
    }

    private static ObjectStorageGate CreateGate(ReeveDbContext context, IObjectStorageConnectionRecovery recovery) => new(
        context, Substitute.For<IDbContextFactory<ObjectStorageGateDbContext>>(),
        Substitute.For<IObjectStorageBackendResolver>(),
        new MigrationStatusCache(Substitute.For<IServiceScopeFactory>()),
        new BackendCapReader(scopeFactory: null, logger: null, defaults: new Dictionary<string, long>()),
        Options.Create(new ObjectStorageGateOptions()), recovery);

    private static ReeveDbContext ModelOnlyContext() => new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql("Host=model-only;Database=model-only;Username=model-only;Password=model-only")
            .Options);
}

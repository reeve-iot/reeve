using System.Data.Common;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage.Migration;

public sealed class ObjectStorageGatePoolExhaustionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_connection_pool_timeout_surfaces_as_storage_unavailable(bool wrappedByEf10)
    {
        Exception exhausted = new NpgsqlException("The connection pool has been exhausted", new TimeoutException());
        if (wrappedByEf10)
        {
            exhausted = new InvalidOperationException(
                "An exception has been raised that is likely due to a transient failure.", exhausted);
        }

        var contexts = Substitute.For<IDbContextFactory<ObjectStorageGateDbContext>>();
        contexts.CreateDbContextAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ObjectStorageGateDbContext>(exhausted));

        var act = () => Gate(contexts).EnterAsync(mutating: false, CancellationToken.None);

        await act.Should().ThrowAsync<ObjectStorageUnavailableException>();
    }

    [Fact]
    public async Task A_pool_timeout_from_the_contexts_own_open_surfaces_as_storage_unavailable()
    {
        var context = new ObjectStorageGateDbContext(new DbContextOptionsBuilder<ObjectStorageGateDbContext>()
            .UseNpgsql("Host=model-only;Database=model-only;Username=model-only;Password=model-only")
            .AddInterceptors(new ExhaustedPool())
            .Options);
        var contexts = Substitute.For<IDbContextFactory<ObjectStorageGateDbContext>>();
        contexts.CreateDbContextAsync(Arg.Any<CancellationToken>()).Returns(context);

        var act = () => Gate(contexts).EnterAsync(mutating: false, CancellationToken.None);

        await act.Should().ThrowAsync<ObjectStorageUnavailableException>();
        context.Invoking(c => c.Model).Should().Throw<ObjectDisposedException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Another_connection_timeout_is_not_storage_unavailable(bool wrappedByEf10)
    {
        Exception timedOut = new NpgsqlException("Exception while reading from stream", new TimeoutException());
        if (wrappedByEf10)
        {
            timedOut = new InvalidOperationException(
                "An exception has been raised that is likely due to a transient failure.", timedOut);
        }

        var contexts = Substitute.For<IDbContextFactory<ObjectStorageGateDbContext>>();
        contexts.CreateDbContextAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<ObjectStorageGateDbContext>(timedOut));

        var act = () => Gate(contexts).EnterAsync(mutating: false, CancellationToken.None);

        (await act.Should().ThrowAsync<Exception>()).Which.Should().BeSameAs(timedOut);
    }

    private static ObjectStorageGate Gate(IDbContextFactory<ObjectStorageGateDbContext> contexts) => new(
        db: ModelOnlyContext(),
        contexts: contexts,
        resolver: Substitute.For<IObjectStorageBackendResolver>(),
        cache: new MigrationStatusCache(Substitute.For<IServiceScopeFactory>()),
        capReader: new BackendCapReader(scopeFactory: null, logger: null, defaults: new Dictionary<string, long>()),
        options: Options.Create(new ObjectStorageGateOptions()));

    private sealed class ExhaustedPool : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
            => throw new NpgsqlException("The connection pool has been exhausted", new TimeoutException());
    }

    private static ReeveDbContext ModelOnlyContext() => new(
        new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql("Host=model-only;Database=model-only;Username=model-only;Password=model-only")
            .Options);
}

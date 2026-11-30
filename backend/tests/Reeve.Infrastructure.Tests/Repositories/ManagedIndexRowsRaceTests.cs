using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Npgsql;
using Reeve.Application.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Repositories;
using Xunit;

namespace Reeve.Infrastructure.Tests.Repositories;

public sealed class ManagedIndexRowsRaceTests : IDisposable
{
    private static readonly Guid Creator = Guid.NewGuid();

    private sealed class FixedClock : ISystemClock
    {
        public DateTimeOffset UtcNow => DateTimeOffset.UnixEpoch;
    }

    private sealed class RivalInsert(Func<Task> rival, string sqlState) : SaveChangesInterceptor
    {
        private bool armed = true;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!armed || eventData.Context!.ChangeTracker.Entries<ResourceIndex>().All(entry => entry.State != EntityState.Added))
                return result;

            armed = false;
            await rival();
            throw new DbUpdateException("save", new PostgresException("failed", "ERROR", "ERROR", sqlState));
        }
    }

    private sealed class FailWhen(Func<DbContext, bool> condition) : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            condition(eventData.Context!) ? throw new InvalidOperationException("save refused") : ValueTask.FromResult(result);
    }

    private readonly InMemoryDatabaseRoot root = new();
    private readonly string name = Guid.NewGuid().ToString();
    private readonly List<ReeveDbContext> contexts = [];

    public void Dispose() => contexts.ForEach(context => context.Dispose());

    private ReeveDbContext Context(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(name, root)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning));
        if (interceptors.Length > 0) builder.AddInterceptors(interceptors);
        var context = new ReeveDbContext(builder.Options);
        contexts.Add(context);
        return context;
    }

    private static ManagedIndexRows Rows(ReeveDbContext db, IndexConfig declared) => new(
        db, new DeclaredIndexes(declared),
        new ResourceIndexMaterializationService(
            db, new RepositoryHostPolicy(Microsoft.Extensions.Options.Options.Create(new RepositoryHostPolicyOptions())), new FixedClock(),
            Substitute.For<Reeve.Infrastructure.Plugins.IActivePluginUpdates>(), NullLogger<ResourceIndexMaterializationService>.Instance, Reeve.Infrastructure.Tests.ObjectStorage.TestObjectStorageHelpers.CreateProvider(new Reeve.Infrastructure.Tests.ObjectStorage.InMemoryObjectStorageBackend())),
        new FixedClock());

    [Fact]
    public async Task A_row_another_replica_created_first_is_adopted_and_brought_to_the_declared_state()
    {
        var declared = DeclaredIndexes.Index("acme") with { Name = "Declared name" };
        var rival = Context();
        var interceptor = new RivalInsert(async () =>
        {
            rival.ResourceIndexes.Add(new ResourceIndex(declared.Id, "Created by the other replica", declared.Url, "main", 0, null, Creator, DateTimeOffset.UnixEpoch));
            await rival.SaveChangesAsync();
        }, PostgresErrorCodes.UniqueViolation);

        await Rows(Context(interceptor), declared).EnsureAsync(Creator, default);

        var stored = await Context().ResourceIndexes.AsNoTracking().SingleAsync();
        stored.Id.Should().Be(declared.Id);
        stored.Name.Should().Be("Declared name");
    }

    [Fact]
    public async Task A_unique_violation_without_a_row_behind_it_is_not_swallowed()
    {
        var declared = DeclaredIndexes.Index("acme");
        var interceptor = new RivalInsert(() => Task.CompletedTask, PostgresErrorCodes.UniqueViolation);

        var pass = () => Rows(Context(interceptor), declared).EnsureAsync(Creator, default);

        await pass.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task A_failure_that_is_not_a_unique_violation_is_not_taken_for_a_lost_race()
    {
        var declared = DeclaredIndexes.Index("acme");
        var rival = Context();
        var interceptor = new RivalInsert(async () =>
        {
            rival.ResourceIndexes.Add(new ResourceIndex(declared.Id, "Other", declared.Url, "main", 0, null, Creator, DateTimeOffset.UnixEpoch));
            await rival.SaveChangesAsync();
        }, PostgresErrorCodes.SerializationFailure);

        var pass = () => Rows(Context(interceptor), declared).EnsureAsync(Creator, default);

        await pass.Should().ThrowAsync<DbUpdateException>();
    }

    [Fact]
    public async Task Repositories_handed_to_the_declared_index_are_never_left_disabled_when_the_pass_stops_before_the_settings_are_applied()
    {
        var declared = DeclaredIndexes.Index("official");
        var seed = Context();
        var replaced = new ResourceIndex(Guid.NewGuid(), "Reeve Official Index", declared.Url, "main", 0, null, Creator, DateTimeOffset.UnixEpoch);
        var owned = new PluginRepository(Guid.NewGuid(), "registry.example.org/reeve/p", "Plugin", null, true,
            PluginRepositoryProvider.Oci, Creator, DateTimeOffset.UnixEpoch, null, replaced.Id);
        seed.ResourceIndexes.Add(replaced);
        seed.PluginRepositories.Add(owned);
        await seed.SaveChangesAsync();
        var reEnabling = new FailWhen(context => context.ChangeTracker.Entries<PluginRepository>()
            .Any(entry => entry.State == EntityState.Modified && entry.Entity.IsEnabled && !(bool)entry.OriginalValues[nameof(PluginRepository.IsEnabled)]!));

        try
        {
            await Rows(Context(reEnabling), declared).EnsureAsync(Creator, default);
        }
        catch (InvalidOperationException)
        {
        }

        var stored = await Context().PluginRepositories.AsNoTracking().SingleAsync(r => r.Id == owned.Id);
        stored.OwnerIndexId.Should().Be(declared.Id);
        stored.IsEnabled.Should().BeTrue();
    }
}

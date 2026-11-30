using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Infrastructure.ObjectStorage;
using Reeve.Infrastructure.ObjectStorage.Migration;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.Tests.ObjectStorage;

public sealed class ObjectStorageMigrationOwnerChecksTests
{
    [Theory]
    [InlineData(ObjectStorageMigrationStatus.Pending)]
    [InlineData(ObjectStorageMigrationStatus.Cutover)]
    public async Task A_stopped_owner_takes_neither_the_claims_nor_the_cutovers_drain(string status)
    {
        await using var provider = BuildProvider(Substitute.For<IObjectStorageBackend>());
        Seed(provider, status);
        var drains = 0;
        var engine = BuildEngine(provider);
        engine.DrainForTests = (_, _) =>
        {
            drains++;
            return Task.FromResult(false);
        };
        var owner = new TestOwnedContext();
        owner.Revoke();

        var outcome = await engine.RunAsync(MigrationId, owner, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        drains.Should().Be(0, "the drain holds the admission locks for up to 30 seconds");
    }

    [Fact]
    public async Task A_stopped_owner_copies_no_further_object_into_the_target()
    {
        var backend = Substitute.For<IObjectStorageBackend>();
        backend.OpenReadAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream?>(new MemoryStream([1, 2, 3])));
        await using var provider = BuildProvider(backend);
        Seed(provider, ObjectStorageMigrationStatus.Copying);
        using (var scope = provider.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.ObjectStorageMigrationObjects.Add(new ObjectStorageMigrationObjectEntity
            {
                MigrationId = MigrationId,
                Namespace = "plugin",
                Key = "k",
                Size = 3,
            });
            db.SaveChanges();
        }

        var owner = new TestOwnedContext();
        owner.Revoke();

        var outcome = await BuildEngine(provider).RunAsync(MigrationId, owner, CancellationToken.None);

        outcome.Should().Be(ObjectStorageMigrationRunOutcome.OwnershipLost);
        _ = backend.DidNotReceiveWithAnyArgs().WriteAsync(default!, default!, default!, default, default, default);
    }

    private static readonly Guid MigrationId = Guid.NewGuid();

    private static ObjectStorageMigrationEngine BuildEngine(ServiceProvider provider) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            TestObjectStorageHelpers.CreateInactiveCache(),
            Substitute.For<IObjectStorageBackendCapProvider>(),
            Substitute.For<IMigrationFence>(),
            NullLogger<ObjectStorageMigrationEngine>.Instance);

    private static ServiceProvider BuildProvider(IObjectStorageBackend backend)
    {
        var name = $"osmigration-owner-checks-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseInMemoryDatabase(name)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddScoped<IObjectStorageBackendResolver>(_ => new TestObjectStorageHelpers.FixedBackendResolver(backend));
        return services.BuildServiceProvider();
    }

    private static void Seed(ServiceProvider provider, string status)
    {
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.ObjectStorageMigrations.Add(new ObjectStorageMigrationEntity
        {
            Id = MigrationId,
            SourceBackend = "db",
            TargetBackend = "db",
            Status = status,
            StartedUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
        });
        db.SaveChanges();
    }
}

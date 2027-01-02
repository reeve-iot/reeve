using Reeve.Tests.Shared.Fakes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Npgsql;
using Reeve.Application;
using Reeve.Application.Auditing;
using Reeve.Application.Authorization;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Household;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Users;
using Reeve.Tests.Shared;

namespace Reeve.Infrastructure.IntegrationTests.Household;

[Collection("InfrastructureIntegration")]
public sealed class RoomNamesIgnoreCaseTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Creating_a_room_whose_name_differs_only_in_case_is_refused_as_a_duplicate()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Creating_a_room_whose_name_differs_only_in_case_is_refused_as_a_duplicate));
        var service = CreateService(db);
        await service.CreateRoomAsync(Guid.NewGuid(), new CreateRoomRequest("Salon", 0, null));

        var act = () => service.CreateRoomAsync(Guid.NewGuid(), new CreateRoomRequest("salon", 1, null));

        await act.Should().ThrowAsync<DuplicateResourceException>();
        (await db.Rooms.AsNoTracking().Select(room => room.Name).ToListAsync()).Should().Equal("Salon");
    }

    [Fact]
    public async Task Renaming_onto_another_rooms_name_in_other_case_is_refused_but_recasing_its_own_name_is_not()
    {
        await using var db = await TestDbContextFactory.CreateAsync(nameof(Renaming_onto_another_rooms_name_in_other_case_is_refused_but_recasing_its_own_name_is_not));
        var service = CreateService(db);
        var kitchen = await service.CreateRoomAsync(Guid.NewGuid(), new CreateRoomRequest("Kitchen", 0, null));
        var office = await service.CreateRoomAsync(Guid.NewGuid(), new CreateRoomRequest("Office", 1, null));

        var onto = () => service.UpdateRoomAsync(Guid.NewGuid(), office.Id, new UpdateRoomRequest("KITCHEN", 1, null));
        await onto.Should().ThrowAsync<DuplicateResourceException>();
        db.ChangeTracker.Clear();

        var recased = await service.UpdateRoomAsync(Guid.NewGuid(), kitchen.Id, new UpdateRoomRequest("kitchen", 0, null));

        recased.Name.Should().Be("kitchen");
    }

    [Fact]
    public async Task On_a_C_locale_database_a_non_ascii_case_variant_is_still_the_same_room()
    {
        await using var c = await CLocaleDatabase.CreateAsync("rooms_c_service");
        await TestDbContextFactory.MigrateEveryChainAsync(c.Db);
        var service = CreateService(c.Db);
        await service.CreateRoomAsync(Guid.NewGuid(), new CreateRoomRequest("Łazienka", 0, null));
        var office = await service.CreateRoomAsync(Guid.NewGuid(), new CreateRoomRequest("Office", 1, null));

        var create = () => service.CreateRoomAsync(Guid.NewGuid(), new CreateRoomRequest("łazienka", 2, null));
        await create.Should().ThrowAsync<DuplicateResourceException>();
        c.Db.ChangeTracker.Clear();
        var rename = () => service.UpdateRoomAsync(Guid.NewGuid(), office.Id, new UpdateRoomRequest("ŁAZIENKA", 1, null));
        await rename.Should().ThrowAsync<DuplicateResourceException>();
        c.Db.ChangeTracker.Clear();

        (await c.Db.Rooms.AsNoTracking().OrderBy(room => room.SortOrder).Select(room => room.Name).ToListAsync())
            .Should().Equal("Łazienka", "Office");
    }

    [Fact]
    public async Task On_a_C_locale_database_onboarding_finds_the_first_room_in_another_case_instead_of_failing()
    {
        await using var c = await CLocaleDatabase.CreateAsync("rooms_c_onboarding");
        await TestDbContextFactory.MigrateEveryChainAsync(c.Db);
        var userId = Guid.NewGuid();
        c.Db.SeedUser(userId);
        c.Db.Rooms.Add(new Room(Guid.NewGuid(), SeedIds.HomeId, "Łazienka", 0, null, Now));
        await c.Db.SaveChangesAsync();
        var onboarding = new OnboardingService(c.Db, Substitute.For<IDemoContentSeedRuns>(), Substitute.For<IDemoContentPreflight>(),
            Substitute.For<IAuditWriter>(), HomeConfigs.Default, new TestClock(Now), NullLogger<OnboardingService>.Instance);

        await onboarding.CompleteAsync(userId, new CompleteOnboardingRequest(null, "Europe/Warsaw", "pl-PL", "PLN", "ŁAZIENKA", false));

        (await c.Db.Rooms.AsNoTracking().Select(room => room.Name).ToListAsync()).Should().Equal("Łazienka");
    }

    private static HouseholdService CreateService(ReeveDbContext db) =>
        new(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), Substitute.For<IAuthorizationService>(), new TestClock(Now), Options.Create(new BabyMonitorOptions()), HomeConfigs.Over(db), TestDeviceAccess.SessionCaller(), new RecordingDefinitionAnnouncer(), StoredViews.Devices(db));

    private sealed class CLocaleDatabase : IAsyncDisposable
    {
        private readonly string adminConnectionString;
        private readonly string name;

        private CLocaleDatabase(string adminConnectionString, string name, string connectionString)
        {
            this.adminConnectionString = adminConnectionString;
            this.name = name;
            ConnectionString = connectionString;
            Db = new ReeveDbContext(TestContextOptions.Plain(connectionString).Options);
        }

        public string ConnectionString { get; }

        public ReeveDbContext Db { get; }

        public static async Task<CLocaleDatabase> CreateAsync(string suffix)
        {
            var name = $"infra_test_{suffix}";
            await using (await TestDbContextFactory.CreateAsync($"{suffix}_host", ensureCreated: false))
            {
            }

            var admin = TestDbContextFactory.ConnectionStringForTestDatabase($"{suffix}_host");
            await using (var connection = new NpgsqlConnection(admin))
            {
                await connection.OpenAsync();
                await new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE);", connection).ExecuteNonQueryAsync();
                await new NpgsqlCommand($"CREATE DATABASE \"{name}\" TEMPLATE template0 ENCODING 'UTF8' LOCALE 'C';", connection).ExecuteNonQueryAsync();
            }

            var target = new NpgsqlConnectionStringBuilder(admin) { Database = name }.ConnectionString;
            await using (var connection = new NpgsqlConnection(target))
            {
                await connection.OpenAsync();
                var folded = (string?)await new NpgsqlCommand("SELECT lower('Ł');", connection).ExecuteScalarAsync();
                folded.Should().Be("Ł", "a database whose default lower() folds 'Ł' cannot show the locale gap");
            }

            return new CLocaleDatabase(admin, name, target);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            NpgsqlConnection.ClearAllPools();
            await using var connection = new NpgsqlConnection(adminConnectionString);
            await connection.OpenAsync();
            await new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE);", connection).ExecuteNonQueryAsync();
        }
    }
}

using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Application.Authorization;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Xunit;

namespace Reeve.Infrastructure.Tests.Authorization;

public sealed class AdministratorCeilingTests
{
    [Fact]
    public async Task An_administrator_may_not_administer_another_administrator()
    {
        await using var fixture = await CeilingFixture.CreateAsync();
        var actor = await fixture.SeedAdministratorAsync();
        var peer = await fixture.SeedAdministratorAsync();

        var act = async () => await fixture.Service.EnsureCanManageTargetUserAsync(actor, peer);

        await act.Should().ThrowAsync<UserManagementForbiddenException>();
    }

    [Fact]
    public async Task The_built_in_administrator_may_administer_an_administrator()
    {
        await using var fixture = await CeilingFixture.CreateAsync();
        var builtIn = await fixture.SeedBuiltInAdministratorAsync();
        var peer = await fixture.SeedAdministratorAsync();

        var act = async () => await fixture.Service.EnsureCanManageTargetUserAsync(builtIn, peer);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task The_built_in_administrator_may_administer_the_built_in_administrator_slot()
    {
        await using var fixture = await CeilingFixture.CreateAsync();
        var builtIn = await fixture.SeedBuiltInAdministratorAsync();
        var otherBuiltIn = await fixture.SeedBuiltInAdministratorAsync();

        var act = async () => await fixture.Service.EnsureCanManageTargetUserAsync(builtIn, otherBuiltIn);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task An_administrator_may_still_administer_an_ordinary_user()
    {
        await using var fixture = await CeilingFixture.CreateAsync();
        var actor = await fixture.SeedAdministratorAsync();
        var ordinary = await fixture.SeedOrdinaryUserAsync();

        var act = async () => await fixture.Service.EnsureCanManageTargetUserAsync(actor, ordinary);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task An_administrator_may_still_administer_their_own_account()
    {
        await using var fixture = await CeilingFixture.CreateAsync();
        var actor = await fixture.SeedAdministratorAsync();

        var act = async () => await fixture.Service.EnsureCanManageTargetUserAsync(actor, actor);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_non_administrator_still_may_not_administer_an_administrator()
    {
        await using var fixture = await CeilingFixture.CreateAsync();
        var actor = await fixture.SeedOrdinaryUserAsync();
        var admin = await fixture.SeedAdministratorAsync();

        var act = async () => await fixture.Service.EnsureCanManageTargetUserAsync(actor, admin);

        await act.Should().ThrowAsync<UserManagementForbiddenException>();
    }

    private sealed class CeilingFixture : IAsyncDisposable
    {
        private readonly ReeveDbContext dbContext;

        private CeilingFixture(ReeveDbContext dbContext, AuthorizationService service)
        {
            this.dbContext = dbContext;
            Service = service;
        }

        public AuthorizationService Service { get; }

        public static async Task<CeilingFixture> CreateAsync()
        {
            var options = new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
                .Options;
            var dbContext = new ReeveDbContext(options);

            dbContext.Roles.Add(new Role(SeedIds.AdministratorRoleId, "Administrator", "System administrator", true));
            dbContext.Roles.Add(new Role(SeedIds.HouseholdMemberRoleId, "Household Member", "Baseline role", false));
            await dbContext.SaveChangesAsync();

            var clock = new TestClock(DateTimeOffset.UtcNow);
            return new CeilingFixture(dbContext, new AuthorizationService(dbContext, AccessViews.Over(dbContext), HomeConfigs.Over(dbContext), clock));
        }

        public Task<Guid> SeedAdministratorAsync() =>
            SeedAsync(SeedIds.AdministratorRoleId, builtIn: false);

        public Task<Guid> SeedBuiltInAdministratorAsync() =>
            SeedAsync(SeedIds.AdministratorRoleId, builtIn: true);

        public Task<Guid> SeedOrdinaryUserAsync() =>
            SeedAsync(SeedIds.HouseholdMemberRoleId, builtIn: false);

        private async Task<Guid> SeedAsync(Guid roleId, bool builtIn)
        {
            var id = Guid.NewGuid();
            var name = $"user_{id:n}";
            dbContext.Users.Add(new User(id, name, name, $"{name}@test.local", UserStatus.Active, builtIn));
            dbContext.UserRoles.Add(new UserRole(id, roleId, DateTimeOffset.UtcNow));
            await dbContext.SaveChangesAsync();
            return id;
        }

        public async ValueTask DisposeAsync() => await dbContext.DisposeAsync();
    }
}

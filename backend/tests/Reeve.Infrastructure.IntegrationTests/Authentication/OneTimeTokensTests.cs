using System.Text;
using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Authentication.OneTime;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests.Authentication;

[Collection("InfrastructureIntegration")]
public sealed class OneTimeTokensTests
{
    private const string Purpose = "test-purpose";
    private const string Token = "raw-token";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("""{"secret":"value"}""");

    private readonly TestClock clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly string database = $"one-time-{Guid.NewGuid():N}";

    [Fact]
    public async Task A_value_taken_by_many_requests_at_once_goes_to_one_of_them()
    {
        await using var db = await FreshDatabaseAsync();
        await TokensOver(db).PutAsync(Purpose, Token, Payload, Lifetime, TestContext.Current.CancellationToken);

        var taken = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            await using var replica = Replica();
            return await TokensOver(replica).TakeAsync(Purpose, Token, TestContext.Current.CancellationToken);
        }));

        taken.Where(value => value is not null).Should().ContainSingle().Which.Should().Equal(Payload);
    }

    [Fact]
    public async Task An_expired_value_is_neither_returned_nor_counted()
    {
        await using var db = await FreshDatabaseAsync();
        var tokens = TokensOver(db);
        await tokens.PutAsync(Purpose, Token, Payload, Lifetime, TestContext.Current.CancellationToken);

        clock.UtcNow += Lifetime;

        (await tokens.PeekAsync(Purpose, Token, TestContext.Current.CancellationToken)).Should().BeNull();
        (await tokens.AttemptAsync(Purpose, Token, TestContext.Current.CancellationToken)).Should().BeNull();
        (await tokens.TakeAsync(Purpose, Token, TestContext.Current.CancellationToken)).Should().BeNull();
        (await db.OneTimeTokens.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken)).Attempts.Should().Be(0);
    }

    [Fact]
    public async Task A_value_taken_in_a_transaction_that_rolls_back_can_be_taken_again()
    {
        await using var db = await FreshDatabaseAsync();
        var tokens = TokensOver(db);
        await tokens.PutAsync(Purpose, Token, Payload, Lifetime, TestContext.Current.CancellationToken);

        await using (var transaction = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken))
        {
            (await tokens.TakeAsync(Purpose, Token, TestContext.Current.CancellationToken)).Should().Equal(Payload);
            await transaction.RollbackAsync(TestContext.Current.CancellationToken);
        }

        (await tokens.TakeAsync(Purpose, Token, TestContext.Current.CancellationToken)).Should().Equal(Payload);
        (await tokens.TakeAsync(Purpose, Token, TestContext.Current.CancellationToken)).Should().BeNull();
    }

    [Fact]
    public async Task Attempts_count_up_across_replicas_and_leave_the_value_in_place()
    {
        await using var db = await FreshDatabaseAsync();
        await using var other = Replica();
        await TokensOver(db).PutAsync(Purpose, Token, Payload, Lifetime, TestContext.Current.CancellationToken);

        var first = await TokensOver(db).AttemptAsync(Purpose, Token, TestContext.Current.CancellationToken);
        var second = await TokensOver(other).AttemptAsync(Purpose, Token, TestContext.Current.CancellationToken);

        first!.Attempts.Should().Be(1);
        second!.Attempts.Should().Be(2);
        second.Payload.Should().Equal(Payload);
        (await TokensOver(db).PeekAsync(Purpose, Token, TestContext.Current.CancellationToken)).Should().Equal(Payload);
    }

    [Fact]
    public async Task Putting_a_token_again_replaces_its_value_and_starts_its_attempts_over()
    {
        await using var db = await FreshDatabaseAsync();
        var tokens = TokensOver(db);
        await tokens.PutAsync(Purpose, Token, Payload, Lifetime, TestContext.Current.CancellationToken);
        await tokens.AttemptAsync(Purpose, Token, TestContext.Current.CancellationToken);
        clock.UtcNow += Lifetime;
        byte[] replacement = [1, 2, 3];

        await tokens.PutAsync(Purpose, Token, replacement, Lifetime, TestContext.Current.CancellationToken);

        var attempt = await tokens.AttemptAsync(Purpose, Token, TestContext.Current.CancellationToken);
        attempt!.Attempts.Should().Be(1);
        attempt.Payload.Should().Equal(replacement);
    }

    [Fact]
    public async Task A_token_of_one_purpose_is_unknown_to_another()
    {
        await using var db = await FreshDatabaseAsync();
        var tokens = TokensOver(db);
        await tokens.PutAsync(Purpose, Token, Payload, Lifetime, TestContext.Current.CancellationToken);

        (await tokens.TakeAsync("another-purpose", Token, TestContext.Current.CancellationToken)).Should().BeNull();
        (await tokens.TakeAsync(Purpose, Token, TestContext.Current.CancellationToken)).Should().Equal(Payload);
    }

    [Fact]
    public async Task Putting_a_value_deletes_the_expired_ones_and_keeps_the_others()
    {
        await using var db = await FreshDatabaseAsync();
        var tokens = TokensOver(db);
        await tokens.PutAsync(Purpose, "short", Payload, Lifetime, TestContext.Current.CancellationToken);
        await tokens.PutAsync(Purpose, "long", Payload, 3 * Lifetime, TestContext.Current.CancellationToken);
        clock.UtcNow += 2 * Lifetime;

        await tokens.PutAsync(Purpose, "new", Payload, Lifetime, TestContext.Current.CancellationToken);

        (await db.OneTimeTokens.CountAsync(TestContext.Current.CancellationToken)).Should().Be(2);
        (await tokens.PeekAsync(Purpose, "long", TestContext.Current.CancellationToken)).Should().Equal(Payload);
        (await tokens.PeekAsync(Purpose, "new", TestContext.Current.CancellationToken)).Should().Equal(Payload);
    }

    [Fact]
    public async Task The_stored_row_shows_neither_the_token_nor_the_value()
    {
        await using var db = await FreshDatabaseAsync();
        await TokensOver(db).PutAsync(Purpose, Token, Payload, Lifetime, TestContext.Current.CancellationToken);

        var row = await db.OneTimeTokens.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);

        row.KeyHash.Should().NotContain(Token);
        Encoding.UTF8.GetString(row.Payload).Should().NotContain("secret");
    }

    [Fact]
    public async Task A_value_put_by_one_service_provider_is_readable_by_another()
    {
        await using var db = await FreshDatabaseAsync();
        await using var writer = ServiceProviderOver(db.Database.GetConnectionString()!);
        await using var reader = ServiceProviderOver(db.Database.GetConnectionString()!);

        await using (var scope = writer.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IOneTimeTokens>()
                .PutAsync(Purpose, Token, Payload, Lifetime, TestContext.Current.CancellationToken);
        }

        await using (var scope = reader.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IOneTimeTokens>()
                .TakeAsync(Purpose, Token, TestContext.Current.CancellationToken)).Should().Equal(Payload);
        }
    }

    private Task<ReeveDbContext> FreshDatabaseAsync() => TestDbContextFactory.CreateAsync(database);

    private ReeveDbContext Replica() => TestDbContextFactory.Create(database, ensureFresh: false);

    private PostgresOneTimeTokens TokensOver(ReeveDbContext db) => new(db, TestDbContextFactory.DataProtectionProvider, clock);

    private ServiceProvider ServiceProviderOver(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options => options.UseNpgsql(connectionString).UseTimescaleDb());
        services.AddDataProtection().PersistKeysToDbContext<ReeveDbContext>();
        services.AddSingleton<ISystemClock>(clock);
        services.AddScoped<IOneTimeTokens, PostgresOneTimeTokens>();
        return services.BuildServiceProvider();
    }
}

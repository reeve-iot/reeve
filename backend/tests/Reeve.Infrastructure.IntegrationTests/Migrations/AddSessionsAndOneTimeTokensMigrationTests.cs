using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication.Sessions;

namespace Reeve.Infrastructure.IntegrationTests.Migrations;

[Collection("InfrastructureIntegration")]
public sealed class AddSessionsAndOneTimeTokensMigrationTests
{
    private const string BeforeMigration = "20261222112235_DropBootStateAndRetireSafeMode";

    [Fact]
    public async Task A_user_that_existed_gets_sessions_that_go_when_the_user_is_deleted()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(A_user_that_existed_gets_sessions_that_go_when_the_user_is_deleted), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);
        await db.GetService<IMigrator>().MigrateAsync(BeforeMigration, TestContext.Current.CancellationToken);
        var userId = Guid.NewGuid();
        await db.SeedUserAsync(userId);

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);
        var now = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        db.UserSessions.Add(new UserSession
        {
            Key = SessionKeys.Of("raw-session-id"),
            UserId = userId,
            UserName = "someone",
            CreatedAt = now,
            ExpiresAt = now.AddDays(30),
        });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await db.Users.Where(user => user.Id == userId).ExecuteDeleteAsync(TestContext.Current.CancellationToken);

        (await db.UserSessions.AnyAsync(TestContext.Current.CancellationToken)).Should().BeFalse();
    }

    [Fact]
    public async Task Only_the_one_time_tokens_are_unlogged()
    {
        await using var db = await TestDbContextFactory.CreateAsync(
            nameof(Only_the_one_time_tokens_are_unlogged), ensureCreated: false);
        await TestDbContextFactory.MigrateWorkflowSchemaAsync(db.Database.GetConnectionString()!);

        await db.Database.MigrateAsync(TestContext.Current.CancellationToken);

        var unlogged = await db.Database.SqlQuery<string>($"""
            SELECT n.nspname || '.' || c.relname AS "Value" FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind = 'r' AND c.relpersistence = 'u'
              AND c.relname IN ('one_time_tokens', 'user_sessions')
            """).ToListAsync(TestContext.Current.CancellationToken);
        unlogged.Should().Equal("auth.one_time_tokens");
    }
}

using Reeve.Infrastructure.Configuration.Managed;
using System.Data.Common;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authentication;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Infrastructure.IntegrationTests;

[Collection("InfrastructureIntegration")]
public sealed class PersonalAccessTokenServiceIntegrationTests
{
    [Fact]
    public async Task RevokeAsync_publishes_the_pat_id_after_the_revocation_is_durable()
    {
        var db = await CreateDbContextWithInterceptorAsync(new SelectCountInterceptor("unused"));
        await using (db)
        {
            var userId = Guid.NewGuid();
            db.Users.Add(new User(userId, $"pat-owner-{userId:N}", "PAT owner", null, UserStatus.Active, false));
            db.UserRoles.Add(new UserRole(userId, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            var notifier = Substitute.For<IHubCredentialRevocationNotifier>();
            var clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(DateTimeOffset.UtcNow);
            var service = new PersonalAccessTokenService(db, clock, NullLogger<PersonalAccessTokenService>.Instance, notifier, DeploymentCapabilities.All);
            var issued = await service.IssueAsync(userId, "revoke", null);
            notifier.ClearReceivedCalls();
            var connectionString = db.Database.GetConnectionString()!;
            notifier.RevokeCredentialAsync(Arg.Any<HubCredentialKind>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    await using var observer = CreateObserverDbContext(connectionString);
                    (await observer.PersonalAccessTokens.SingleAsync(token => token.Id == issued.Token.Id))
                        .RevokedAtUtc.Should().NotBeNull();
                });

            (await service.RevokeAsync(userId, issued.Token.Id, new PatAudit(userId, "auth.pat.revoked"))).Should().BeTrue();

            await notifier.Received(1).RevokeCredentialAsync(HubCredentialKind.PersonalAccessToken, issued.Token.Id.ToString(), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task RevokeAllForUserAsync_publishes_each_pat_id_after_the_revocations_are_durable()
    {
        var db = await CreateDbContextWithInterceptorAsync(new SelectCountInterceptor("unused"));
        await using (db)
        {
            var userId = Guid.NewGuid();
            db.Users.Add(new User(userId, $"pat-owner-{userId:N}", "PAT owner", null, UserStatus.Active, false));
            db.UserRoles.Add(new UserRole(userId, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            var notifier = Substitute.For<IHubCredentialRevocationNotifier>();
            var clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(DateTimeOffset.UtcNow);
            var service = new PersonalAccessTokenService(db, clock, NullLogger<PersonalAccessTokenService>.Instance, notifier, DeploymentCapabilities.All);
            var first = await service.IssueAsync(userId, "first", null);
            var second = await service.IssueAsync(userId, "second", null);
            notifier.ClearReceivedCalls();
            var connectionString = db.Database.GetConnectionString()!;
            notifier.RevokeCredentialAsync(Arg.Any<HubCredentialKind>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    var tokenId = Guid.Parse(call.ArgAt<string>(1));
                    await using var observer = CreateObserverDbContext(connectionString);
                    (await observer.PersonalAccessTokens.SingleAsync(token => token.Id == tokenId))
                        .RevokedAtUtc.Should().NotBeNull();
                });

            var revoked = await service.RevokeAllForUserAsync(userId, new PatAudit(userId, "auth.pat.admin_revoked"));

            revoked.Should().BeEquivalentTo(new[] { first.Token.Id, second.Token.Id });
            await notifier.Received(1).RevokeCredentialAsync(HubCredentialKind.PersonalAccessToken, first.Token.Id.ToString(), Arg.Any<CancellationToken>());
            await notifier.Received(1).RevokeCredentialAsync(HubCredentialKind.PersonalAccessToken, second.Token.Id.ToString(), Arg.Any<CancellationToken>());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pat_commit_failure_publishes_no_revocation_hint(bool revokeAll)
    {
        var interceptor = new FailNextSaveInterceptor();
        var db = await CreateDbContextWithInterceptorAsync(new SelectCountInterceptor("unused"), interceptor);
        await using (db)
        {
            var userId = Guid.NewGuid();
            db.Users.Add(new User(userId, $"fail-{userId:N}", "PAT owner", null, UserStatus.Active, false));
            db.UserRoles.Add(new UserRole(userId, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
            var notifier = Substitute.For<IHubCredentialRevocationNotifier>();
            var clock = Substitute.For<ISystemClock>();
            clock.UtcNow.Returns(DateTimeOffset.UtcNow);
            var service = new PersonalAccessTokenService(db, clock, NullLogger<PersonalAccessTokenService>.Instance, notifier, DeploymentCapabilities.All);
            var issued = await service.IssueAsync(userId, "failure", null);
            notifier.ClearReceivedCalls();
            interceptor.FailNext = true;

            var act = async () =>
            {
                if (revokeAll) await service.RevokeAllForUserAsync(userId, new PatAudit(userId, "auth.pat.admin_revoked"));
                else await service.RevokeAsync(userId, issued.Token.Id, new PatAudit(userId, "auth.pat.revoked"));
            };
            await act.Should().ThrowAsync<InvalidOperationException>();

            await notifier.DidNotReceive().RevokeCredentialAsync(Arg.Any<HubCredentialKind>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task ResolveAsync_issues_a_single_SELECT_per_call()
    {
        var interceptor = new SelectCountInterceptor("personal_access_tokens");
        await using var dbContext = await CreateDbContextWithInterceptorAsync(interceptor);

        var userId = Guid.NewGuid();
        dbContext.Users.Add(new User(userId, "queryuser", "Query User", "queryuser@example.com", UserStatus.Active, false));
        dbContext.UserRoles.Add(new UserRole(userId, SeedIds.HouseholdMemberRoleId, DateTimeOffset.UtcNow));
        await dbContext.SaveChangesAsync();

        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(DateTimeOffset.UtcNow);
        var service = new PersonalAccessTokenService(dbContext, clock, NullLogger<PersonalAccessTokenService>.Instance, Substitute.For<IHubCredentialRevocationNotifier>(), DeploymentCapabilities.All);
        var issued = await service.IssueAsync(userId, "ac-token", null);

        interceptor.Reset();
        var result = await service.ResolveAsync(issued.RawToken, "Pat");

        result.Succeeded.Should().BeTrue();
        interceptor.SelectsAgainstTrackedTable.Should().Be(
            1,
            "ResolveAsync must materialise the token + owner + roles + permissions graph in a single SELECT. Observed commands: " +
            string.Join("\n---\n", interceptor.CapturedCommands));
    }

    private sealed class SelectCountInterceptor(string trackedTable) : DbCommandInterceptor
    {
        private readonly string trackedTable = trackedTable;
        private int count;
        private readonly List<string> captured = new();

        public int SelectsAgainstTrackedTable => count;

        public IReadOnlyList<string> CapturedCommands => captured;

        public void Reset()
        {
            count = 0;
            captured.Clear();
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            CountIfRelevant(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            CountIfRelevant(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void CountIfRelevant(DbCommand command)
        {
            var text = command.CommandText ?? string.Empty;
            if (text.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && text.Contains(trackedTable, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref count);
                lock (captured)
                {
                    captured.Add(text);
                }
            }
        }
    }

    private static async Task<ReeveDbContext> CreateDbContextWithInterceptorAsync(DbCommandInterceptor interceptor, ISaveChangesInterceptor? saveChangesInterceptor = null)
    {
        var databaseName = $"pat_qcount_{Guid.NewGuid():N}";
        var dbName = $"infra_test_{databaseName.ToLowerInvariant().Replace("-", "_")}";
        if (dbName.Length > 63)
        {
            dbName = dbName[..63];
        }

        var connectionString = $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database={dbName};Username=reeve;Password=reeve;Include Error Detail=true;Pooling=false;Command Timeout=120";
        var adminConnectionString = $"Host={TestDbContextFactory.PostgresHost};Port={TestDbContextFactory.PostgresPort};Database=reeve;Username=reeve;Password=reeve;Pooling=false";

        await using (var adminConnection = new Npgsql.NpgsqlConnection(adminConnectionString))
        {
            await adminConnection.OpenAsync();
            await using var drop = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE);", adminConnection);
            await drop.ExecuteNonQueryAsync();
            await using var create = new Npgsql.NpgsqlCommand($"CREATE DATABASE \"{dbName}\";", adminConnection);
            await create.ExecuteNonQueryAsync();
        }

        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString)
            .UseTimescaleDb()
            .AddInterceptors(interceptor)
            .Options;

        if (saveChangesInterceptor is not null)
            options = new DbContextOptionsBuilder<ReeveDbContext>(options).AddInterceptors(saveChangesInterceptor).Options;
        var dbContext = new ReeveDbContext(options);
        await TestDbContextFactory.MigrateEveryChainAsync(dbContext);
        return dbContext;
    }

    private static ReeveDbContext CreateObserverDbContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseNpgsql(connectionString)
            .UseTimescaleDb()
            .Options;
        return new ReeveDbContext(options);
    }

    private sealed class FailNextSaveInterceptor : SaveChangesInterceptor
    {
        public bool FailNext { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("simulated save failure");
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}

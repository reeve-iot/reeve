using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Workloads;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Workloads;

[Collection("InfrastructureIntegration")]
public sealed class WorkloadTokenRetentionStepTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 15, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Tokens_that_stopped_working_past_the_retention_are_deleted_and_the_others_stay()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var instanceId = Guid.NewGuid();
        var revokedLongAgo = Token(instanceId, revokedAtUtc: Now.AddDays(-91));
        var expiredLongAgo = Token(instanceId, expiresAtUtc: Now.AddDays(-91));
        var revokedRecently = Token(instanceId, revokedAtUtc: Now.AddDays(-89));
        var expiredRecently = Token(instanceId, expiresAtUtc: Now.AddDays(-89));
        var oldButWorking = Token(instanceId);
        db.WorkloadTokens.AddRange(revokedLongAgo, expiredLongAgo, revokedRecently, expiredRecently, oldButWorking);
        await db.SaveChangesAsync();

        await new WorkloadTokenRetentionStep(
            db, new FakeTimeProvider(Now), NullLogger<WorkloadTokenRetentionStep>.Instance).RunAsync(CancellationToken.None);

        (await db.WorkloadTokens.AsNoTracking().Where(token => token.InstanceId == instanceId).Select(token => token.Id).ToListAsync())
            .Should().BeEquivalentTo([revokedRecently.Id, expiredRecently.Id, oldButWorking.Id]);
    }

    private static WorkloadToken Token(Guid instanceId, DateTimeOffset? expiresAtUtc = null, DateTimeOffset? revokedAtUtc = null) =>
        WorkloadToken.Create(
            Guid.NewGuid(),
            instanceId,
            $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
            "rwt_test",
            Now.AddDays(-365),
            expiresAtUtc,
            revokedAtUtc);
}

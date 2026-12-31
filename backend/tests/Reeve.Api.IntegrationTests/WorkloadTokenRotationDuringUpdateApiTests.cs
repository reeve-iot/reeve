using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Abstractions;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Persistence;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Domain;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Testing;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class WorkloadTokenRotationDuringUpdateApiTests(ReeveApiFactory factory) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Theory]
    [InlineData("/api/workloads/{0}/rotate-token")]
    [InlineData("/api/admin/workloads/instances/{0}/tokens/rotate")]
    public async Task Rotating_during_an_update_answers_409_with_the_update_and_changes_nothing(string route)
    {
        var (instanceId, intentId) = await SeedInstanceWithActiveUpdateAsync();
        var before = await ReadAsync(instanceId);
        using var client = factory.CreateClient();

        var response = await client.PostAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, route, instanceId), null);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        var body = await response.Content.ReadFromJsonAsync<WorkloadCommandConflictResponse>();
        body!.ActiveIntentId.Should().Be(intentId);
        body.WorkloadInstanceId.Should().Be(instanceId);
        (await ReadAsync(instanceId)).Should().BeEquivalentTo(before);
    }

    private async Task<(Guid InstanceId, Guid IntentId)> SeedInstanceWithActiveUpdateAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = scope.ServiceProvider.GetRequiredService<ISystemClock>().UtcNow;
        var instance = WorkloadInstance.Create(Guid.NewGuid(), Guid.NewGuid(), "acme.zwave", "controller", now);
        instance.SetProvider(KubernetesProvider.Id, now);
        instance.SetAppliedSpecHash("sha256:applied", now);
        db.Workloads().WorkloadInstances.Add(instance);
        var intent = WorkloadUpdateIntent.Create(Guid.NewGuid(), instance.GroupInstanceId, "1.0.0", "2.0.0", now);
        db.Workloads().Set<WorkloadUpdateIntent>().Add(intent);
        await db.SaveAllAsync();
        await scope.ServiceProvider.GetRequiredService<IWorkloadTokenService>().MintAsync(instance.Id);
        return (instance.Id, intent.Id);
    }

    private async Task<(string? AppliedSpecHash, IReadOnlyList<(Guid Id, DateTimeOffset? RevokedAtUtc)> Tokens)> ReadAsync(Guid instanceId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var instance = await db.Workloads().WorkloadInstances.AsNoTracking().SingleAsync(i => i.Id == instanceId);
        var tokens = await db.WorkloadTokens.AsNoTracking().Where(t => t.InstanceId == instanceId)
            .Select(t => new { t.Id, t.RevokedAtUtc }).ToListAsync();
        return (instance.AppliedSpecHash, tokens.Select(t => (t.Id, t.RevokedAtUtc)).ToList());
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Workloads.ModuleSwap;
using Reeve.Infrastructure.Workloads.PluginRoll;
using Reeve.Workloads.Abstractions;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Domain.Entities;
using Reeve.Workloads.Abstractions.Update;
using Xunit;

namespace Reeve.Api.IntegrationTests.Workloads;

[Collection("IntegrationTests")]
public sealed class PluginRollApiTests : IAsyncLifetime
{
    private const string Target = "2.0.0";

    private readonly ReeveApiFactory factory;
    private readonly IWorkloadUpdateReadService updates = Substitute.For<IWorkloadUpdateReadService>();
    private readonly Guid intentId = Guid.NewGuid();
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly string type = $"com.example.roll-{Guid.NewGuid():N}";
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private WebApplicationFactory<Program> host = null!;
    private HttpClient client = null!;

    public PluginRollApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        await factory.SeedHouseholdMemberAsync();
        host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IWorkloadUpdateReadService>();
            services.AddScoped(_ => updates);
        }));
        client = host.CreateClient();
        updates.GetIntentAsync(intentId, Arg.Any<CancellationToken>()).Returns(new WorkloadUpdateIntentResponse
        {
            Id = intentId,
            GroupInstanceId = instanceId,
            ToVersion = Target,
            Phase = "Swapping",
            CurrentStage = PluginRollStage.StageId,
            Direction = "Forward",
            Outcome = "InProgress",
            IsTerminal = false,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            PhaseEnteredAtUtc = DateTimeOffset.UtcNow,
        });

        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkloadInstanceRepository>()
            .AddAsync(WorkloadInstance.Create(Guid.NewGuid(), instanceId, type, "adapter", factory.Clock.UtcNow));
    }

    public async ValueTask DisposeAsync()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.ExcludedPermissions.Clear();
        client.Dispose();
        await host.DisposeAsync();
    }

    [Fact]
    public async Task All_three_sit_under_the_workloads_approve_policy()
    {
        var haltId = await HaltedAsync();
        TestAuthHandler.ExcludedPermissions.Add(PermissionCodes.WorkloadsApprove);

        (await client.GetAsync(Roll())).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync(Roll("/retry"), new PluginRollRetryRequest { HaltId = haltId }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsync(Roll("/give-up"), null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var row = await RowAsync();
        row.Halted.Should().BeTrue();
        row.GivenUp.Should().BeFalse();
    }

    [Fact]
    public async Task Get_roll_returns_the_row_with_its_halt_id()
    {
        var haltId = await HaltedAsync();

        var response = await client.GetAsync(Roll());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var roll = (await response.Content.ReadFromJsonAsync<PluginRollResponse>())!;
        roll.HaltId.Should().Be(haltId);
        roll.Halted.Should().BeTrue();
        roll.HaltedReplicaId.Should().Be("replica-a");
    }

    [Fact]
    public async Task Retry_with_the_shown_halt_id_clears_the_halt_and_is_audited_with_the_actor()
    {
        var haltId = await HaltedAsync();

        var response = await client.PostAsJsonAsync(Roll("/retry"), new PluginRollRetryRequest { HaltId = haltId });

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await RowAsync()).Halted.Should().BeFalse();
        var entry = (await AuditAsync(PluginRollActions.RetriedAction)).Should().ContainSingle().Subject;
        entry.UserId.Should().Be(TestAuthHandler.UserId);
        entry.MetadataJson.Should().Contain(haltId.ToString());
    }

    [Fact]
    public async Task Retry_with_a_stale_halt_id_is_409_with_the_current_one()
    {
        var haltId = await HaltedAsync();

        var response = await client.PostAsJsonAsync(Roll("/retry"), new PluginRollRetryRequest { HaltId = Guid.NewGuid() });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        problem.RootElement.GetProperty("currentHaltId").GetGuid().Should().Be(haltId);
        (await RowAsync()).Halted.Should().BeTrue();
        (await AuditAsync(PluginRollActions.RetriedAction)).Should().BeEmpty();
    }

    [Fact]
    public async Task Give_up_is_audited_and_answers_unless_the_update_completes_first()
    {
        await HaltedAsync();

        var response = await client.PostAsync(Roll("/give-up"), null);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = (await response.Content.ReadFromJsonAsync<PluginRollActionResponse>())!;
        body.Message.Should().Contain("unless the update completes first");
        var row = await RowAsync();
        row.GivenUp.Should().BeTrue();
        row.GivenUpBy.Should().Be(TestAuthHandler.UserId.ToString());
        (await AuditAsync(PluginRollActions.GivenUpAction)).Should().ContainSingle()
            .Which.UserId.Should().Be(TestAuthHandler.UserId);
    }

    private string Roll(string action = "") => $"api/workloads/updates/{intentId}/roll{action}";

    private async Task<Guid> HaltedAsync()
    {
        var turns = factory.Services.GetRequiredService<IPluginRollTurns>();
        var turn = Guid.NewGuid();
        var haltId = Guid.NewGuid();
        (await turns.AdoptAsync(type, intentId, Target, null, default)).Should().BeTrue();
        (await turns.ClaimAsync(type, intentId, Target, "replica-a", turn, default)).Should().BeTrue();
        (await turns.ReleaseAsync(type, intentId, turn, "replica-a", TurnOutcome.Failed, "the adapter did not start", haltId, default))
            .Should().BeTrue();
        return haltId;
    }

    private async Task<PluginRollRow> RowAsync() =>
        (await factory.Services.GetRequiredService<IPluginRollTurns>().ReadAsync(type, default))!;

    private async Task<List<Reeve.Domain.Entities.AuditEntry>> AuditAsync(string action)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var entries = await db.AuditEntries.AsNoTracking().Where(e => e.EventType == action).ToListAsync();
        return entries.Where(e => e.MetadataJson?.Contains(type, StringComparison.Ordinal) == true).ToList();
    }
}

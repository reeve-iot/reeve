using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Persistence;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Automations.Webhooks;

[Collection("InfrastructureIntegration")]
public sealed class WebhookTriggerStartTests
{
    private const string WebhookId = "door";

    private readonly IAutomationFires _fires = Substitute.For<IAutomationFires>();

    private async Task<(Guid OwnerId, ReeveDbContext Db)> SeedAsync(string databaseName)
    {
        var db = TestDbContextFactory.Create(databaseName);
        var ownerId = Guid.NewGuid();
        await db.SeedUserAsync(ownerId);
        var now = DateTimeOffset.UtcNow;
        var workflow = SeededWorkflow.New(Guid.NewGuid(), "wf", null, "{}", null, null, true, ownerId, now, null);
        await db.SeedWorkflowAsync(workflow);
        var automation = new Automation(Guid.NewGuid(), "auto", null, workflow.Id, null, true, false, ownerId, now, null);
        db.Automations.Add(automation);
        db.AutomationTriggers.Add(new AutomationTrigger(
            Guid.NewGuid(), automation.Id, "Webhook", $$"""{"webhookId":"{{WebhookId}}"}""", true, now));
        await db.SaveChangesAsync();
        return (ownerId, db);
    }

    private WebhookTriggerService Service(string databaseName, params IInterceptor[] interceptors)
    {
        var services = new ServiceCollection()
            .AddScoped(_ => TestDbContextFactory.Create(databaseName, ensureFresh: false, ensureCreated: false, interceptors))
            .BuildServiceProvider();
        return new WebhookTriggerService(
            NullLogger<WebhookTriggerService>.Instance, services.GetRequiredService<IServiceScopeFactory>(),
            WebhookForTests.NothingProjected(), WebhookForTests.Protector(), _fires);
    }

    private static Task<List<int>> StatusCodesAsync(ReeveDbContext db) =>
        db.WebhookInvocations.AsNoTracking()
            .Where(invocation => invocation.WebhookId == WebhookId)
            .Select(invocation => invocation.StatusCode)
            .ToListAsync();

    [Fact]
    public async Task A_failed_start_is_reported_as_unavailable_and_the_stored_call_says_503()
    {
        const string database = nameof(A_failed_start_is_reported_as_unavailable_and_the_stored_call_says_503);
        var (_, db) = await SeedAsync(database);
        await using var _ = db;
        var failure = new InvalidOperationException("no start");
        _fires.FireAsync(Arg.Any<AutomationFire>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<AutomationFireResult>(failure));
        var service = Service(database);

        var call = () => service.TriggerWebhookAsync(WebhookId, null, null, null, null);

        (await call.Should().ThrowAsync<WebhookUnavailableException>()).WithInnerException<InvalidOperationException>();
        (await StatusCodesAsync(db)).Should().Equal(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task A_call_for_a_held_automation_is_not_found_and_starts_nothing()
    {
        const string database = nameof(A_call_for_a_held_automation_is_not_found_and_starts_nothing);
        var (_, db) = await SeedAsync(database);
        await using var _ = db;
        var automationId = await db.Automations.Select(automation => automation.Id).SingleAsync();
        db.AutomationHolds.Add(new AutomationHold(automationId, AutomationDisabledReasons.DeviceModel, null, DateTimeOffset.UtcNow));
        await db.SaveChangesAsync();

        var call = await Service(database).TriggerWebhookAsync(WebhookId, null, null, null, null);

        call.Should().BeNull();
        await _fires.DidNotReceiveWithAnyArgs().FireAsync(default!, default);
    }

    [Fact]
    public async Task A_call_that_cannot_be_stored_is_reported_as_unavailable_and_starts_nothing()
    {
        const string database = nameof(A_call_that_cannot_be_stored_is_reported_as_unavailable_and_starts_nothing);
        var (_, db) = await SeedAsync(database);
        await using var _ = db;
        var service = Service(database, new FailingSave());

        var call = () => service.TriggerWebhookAsync(WebhookId, null, null, null, null);

        await call.Should().ThrowAsync<WebhookUnavailableException>();
        (await StatusCodesAsync(db)).Should().BeEmpty();
        await _fires.DidNotReceiveWithAnyArgs().FireAsync(default!, default);
    }

    private sealed class FailingSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new DbUpdateException("the write failed");
    }
}

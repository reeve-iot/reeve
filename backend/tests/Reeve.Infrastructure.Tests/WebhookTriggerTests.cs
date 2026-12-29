using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Automations;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Fires;
using Reeve.Infrastructure.Automations.Matching;
using Reeve.Infrastructure.Automations.Reconciling;
using Reeve.Infrastructure.Automations.Triggers;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Observability;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Automations.Matching;
using Reeve.Infrastructure.Tests.Plugins;
using Xunit;

namespace Reeve.Infrastructure.Tests;

public sealed class WebhookTriggerTests : IDisposable
{
    private readonly DbContextOptions<ReeveDbContext> _dbOptions;
    private readonly ReeveDbContext _dbContext;
    private readonly ServiceProvider _services;
    private readonly RecordingFires _fires = new();
    private readonly WebhookTriggerService _sut;
    private readonly TriggerConfigProtector _protector = Protector();
    private readonly AutomationView _view = new();
    private bool _databaseDown;

    public WebhookTriggerTests()
    {
        _dbOptions = new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _dbContext = new ReeveDbContext(_dbOptions);
        _services = new ServiceCollection()
            .AddScoped(_ => _databaseDown ? throw new InvalidOperationException("the database is down") : new ReeveDbContext(_dbOptions))
            .BuildServiceProvider();
        _sut = new WebhookTriggerService(
            NullLogger<WebhookTriggerService>.Instance, _services.GetRequiredService<IServiceScopeFactory>(),
            new AutomationTriggerIndexes(_view, NullLogger<AutomationTriggerIndex>.Instance), _protector, _fires);
    }

    private sealed record SeededWebhook(Guid AutomationId, Guid TriggerId, Guid OwnerId, string ConfigurationJson);

    private async Task<SeededWebhook> SeedAsync(
        string webhookId, string? secret = null, bool automationEnabled = true, bool triggerEnabled = true)
    {
        var automationId = Guid.NewGuid();
        var triggerId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var configJson = secret is null
            ? $$"""{"webhookId":"{{webhookId}}"}"""
            : $$"""{"webhookId":"{{webhookId}}","secret":"{{secret}}"}""";

        _dbContext.Automations.Add(new Automation(
            automationId, "auto", null, Guid.NewGuid(), inputParametersJson: null,
            isEnabled: automationEnabled, isDebugMode: false, ownerId, now));
        _dbContext.AutomationTriggers.Add(new AutomationTrigger(
            triggerId, automationId, "Webhook", configJson, triggerEnabled, now));
        await _dbContext.SaveChangesAsync();

        return new SeededWebhook(automationId, triggerId, ownerId, configJson);
    }

    private async Task<List<WebhookInvocation>> InvocationsAsync(string webhookId) =>
        await _dbContext.WebhookInvocations.AsNoTracking()
            .Where(invocation => invocation.WebhookId == webhookId)
            .OrderBy(invocation => invocation.Timestamp)
            .ToListAsync();

    [Fact]
    public async Task A_call_stores_the_invocation_and_starts_the_stored_trigger()
    {
        var webhook = await SeedAsync("door");

        var invocationId = await _sut.TriggerWebhookAsync(
            "door", null, """{"key":"value"}""", new Dictionary<string, string> { ["User-Agent"] = "probe" }, "127.0.0.1");

        var invocation = (await InvocationsAsync("door")).Should().ContainSingle().Subject;
        invocation.Id.Should().Be(invocationId!.Value);
        invocation.OwnerUserId.Should().Be(webhook.OwnerId);
        invocation.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        invocation.SourceIp.Should().Be("127.0.0.1");
        invocation.BodyJson.Should().Be("""{"key":"value"}""");
        invocation.HeadersJson.Should().Contain("probe");
        _fires.Fired.Should().ContainSingle().Which.Should().Be(new AutomationFire(
            webhook.AutomationId, webhook.TriggerId, "Webhook", webhook.ConfigurationJson, invocation.Timestamp,
            Payload: null, FiringDeviceId: null, Interval: null));
    }

    [Fact]
    public async Task A_call_is_answered_only_after_the_start_was_decided()
    {
        await SeedAsync("door");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decided = new TaskCompletionSource<AutomationFireResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _fires.Start = (_, _) =>
        {
            entered.TrySetResult();
            return decided.Task;
        };

        var call = _sut.TriggerWebhookAsync("door", null, null, null, null);
        await entered.Task;

        call.IsCompleted.Should().BeFalse("the start has not been decided yet");
        decided.SetResult(AutomationFireResult.Started);
        (await call).Should().NotBeNull();
    }

    [Theory]
    [InlineData(AutomationFireResult.Queued)]
    [InlineData(AutomationFireResult.NotStarted)]
    public async Task A_start_that_is_queued_or_refused_still_accepts_the_call(AutomationFireResult result)
    {
        await SeedAsync("door");
        _fires.Start = (_, _) => Task.FromResult(result);

        var invocationId = await _sut.TriggerWebhookAsync("door", null, null, null, null);

        invocationId.Should().NotBeNull();
        (await InvocationsAsync("door")).Should().ContainSingle().Which.StatusCode.Should().Be(StatusCodes.Status202Accepted);
    }

    [Fact]
    public async Task A_caller_that_gives_up_after_the_call_was_stored_does_not_stop_the_start()
    {
        await SeedAsync("door");
        using var caller = new CancellationTokenSource();
        var startCancelled = true;
        _fires.Start = async (_, token) =>
        {
            await caller.CancelAsync();
            startCancelled = token.IsCancellationRequested;
            return AutomationFireResult.Started;
        };

        var invocationId = await _sut.TriggerWebhookAsync("door", null, null, null, null, caller.Token);

        invocationId.Should().NotBeNull();
        startCancelled.Should().BeFalse();
    }

    [Fact]
    public async Task A_caller_that_gave_up_before_the_call_was_stored_starts_nothing()
    {
        await SeedAsync("door");
        using var caller = new CancellationTokenSource();
        await caller.CancelAsync();

        var call = () => _sut.TriggerWebhookAsync("door", null, null, null, null, caller.Token);

        await call.Should().ThrowAsync<OperationCanceledException>();
        _fires.Fired.Should().BeEmpty();
    }

    [Fact]
    public async Task A_failed_lookup_is_reported_as_unavailable_and_starts_nothing()
    {
        await SeedAsync("door");
        _databaseDown = true;

        var call = () => _sut.TriggerWebhookAsync("door", null, null, null, null);

        await call.Should().ThrowAsync<WebhookUnavailableException>();
        _fires.Fired.Should().BeEmpty();
    }

    [Theory]
    [InlineData("wrong-secret")]
    [InlineData(null)]
    public async Task A_call_without_the_secret_is_refused_and_neither_stored_nor_started(string? provided)
    {
        await SeedAsync("door", secret: "correct-secret");

        var invocationId = await _sut.TriggerWebhookAsync("door", provided, """{"filler":"x"}""", null, "203.0.113.9");

        invocationId.Should().BeNull();
        (await InvocationsAsync("door")).Should().BeEmpty("a caller without the secret must not be able to write into the database");
        _fires.Fired.Should().BeEmpty();
        (await _sut.TriggerWebhookAsync("door", "correct-secret", null, null, null)).Should().NotBeNull();
        _fires.Fired.Should().ContainSingle();
    }

    [Theory]
    [InlineData("unknown", true, true)]
    [InlineData("door", false, true)]
    [InlineData("door", true, false)]
    public async Task An_unknown_or_disabled_webhook_is_not_found(string calledId, bool automationEnabled, bool triggerEnabled)
    {
        await SeedAsync("door", automationEnabled: automationEnabled, triggerEnabled: triggerEnabled);

        var invocationId = await _sut.TriggerWebhookAsync(calledId, null, null, null, null);

        invocationId.Should().BeNull();
        (await InvocationsAsync(calledId)).Should().BeEmpty();
        _fires.Fired.Should().BeEmpty();
    }

    [Fact]
    public async Task The_secret_of_an_encrypted_trigger_is_accepted_and_another_is_refused()
    {
        var webhook = await SeedAsync("door");
        var stored = await ProtectAsync(webhook.TriggerId, _protector, "correct-secret");

        var refused = await _sut.TriggerWebhookAsync("door", "wrong-secret", null, null, null);
        var accepted = await _sut.TriggerWebhookAsync("door", "correct-secret", null, null, null);

        refused.Should().BeNull();
        accepted.Should().NotBeNull("the stored ciphertext must verify against the plaintext the caller sends");
        _fires.Fired.Should().ContainSingle().Which.ConfigurationJson.Should().Be(stored);
    }

    [Fact]
    public async Task Ciphertext_from_a_lost_key_does_not_authenticate()
    {
        var webhook = await SeedAsync("door");
        var stored = await ProtectAsync(webhook.TriggerId, Protector(), "real-secret");
        using var document = JsonDocument.Parse(stored);
        var ciphertext = document.RootElement.GetProperty("secret").GetString();

        var invocationId = await _sut.TriggerWebhookAsync("door", ciphertext, null, null, null);

        invocationId.Should().BeNull();
        (await InvocationsAsync("door")).Should().BeEmpty();
        _fires.Fired.Should().BeEmpty();
    }

    [Fact]
    public async Task The_history_lists_every_accepted_call()
    {
        var webhook = await SeedAsync("door");
        await _sut.TriggerWebhookAsync("door", null, null, null, "10.0.0.1");
        await _sut.TriggerWebhookAsync("door", null, null, null, "10.0.0.2");

        var invocations = await _sut.GetInvocationsAsync(webhook.OwnerId, "door");

        invocations.Select(invocation => invocation.SourceIp).Should().BeEquivalentTo(["10.0.0.1", "10.0.0.2"]);
    }

    [Fact]
    public async Task A_replay_starts_once_without_the_secret_and_stores_the_call_again()
    {
        var webhook = await SeedAsync("door", secret: "s3cret");
        var originalId = await _sut.TriggerWebhookAsync("door", "s3cret", """{"event":"opened"}""", null, "192.168.1.1");
        _fires.Fired.Clear();

        var replayed = await _sut.ReplayInvocationAsync(webhook.OwnerId, "door", originalId!.Value);

        replayed.Should().BeTrue();
        _fires.Fired.Should().ContainSingle().Which.TriggerId.Should().Be(webhook.TriggerId);
        var invocations = await InvocationsAsync("door");
        invocations.Should().HaveCount(2);
        invocations.Should().OnlyContain(invocation =>
            invocation.BodyJson == """{"event":"opened"}""" && invocation.StatusCode == StatusCodes.Status202Accepted);
    }

    [Fact]
    public async Task A_replay_starts_only_for_the_owner_who_holds_the_webhook_now()
    {
        var webhook = await SeedAsync("door");
        var formerOwner = Guid.NewGuid();
        var formerOwnersCall = new WebhookInvocation(
            Guid.NewGuid(), formerOwner, "door", DateTimeOffset.UtcNow, null, null, null, StatusCodes.Status202Accepted, null);
        var ownCall = new WebhookInvocation(
            Guid.NewGuid(), webhook.OwnerId, "door", DateTimeOffset.UtcNow, null, null, null, StatusCodes.Status202Accepted, null);
        _dbContext.WebhookInvocations.AddRange(formerOwnersCall, ownCall);
        await _dbContext.SaveChangesAsync();

        (await _sut.ReplayInvocationAsync(formerOwner, "door", formerOwnersCall.Id)).Should().BeFalse();
        (await _sut.ReplayInvocationAsync(formerOwner, "door", ownCall.Id)).Should().BeFalse();
        _fires.Fired.Should().BeEmpty();

        (await _sut.ReplayInvocationAsync(webhook.OwnerId, "door", ownCall.Id)).Should().BeTrue();
        _fires.Fired.Should().ContainSingle();
    }

    [Fact]
    public async Task A_management_replay_of_the_owners_protected_webhook_starts_the_stored_trigger()
    {
        var webhook = await SeedAsync("door", secret: "s3cret");
        var originalId = await _sut.TriggerWebhookAsync("door", "s3cret", "{}", null, null);
        var management = new WebhookManagementService(
            _dbContext, _sut, Substitute.For<IHttpContextAccessor>(),
            Options.Create(new ApplicationOptions()), NullLogger<WebhookManagementService>.Instance);

        var replayed = await management.ReplayInvocationAsync(webhook.OwnerId, "door", originalId!.Value);

        replayed.Should().BeTrue();
        _fires.Fired.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_replay_of_an_unknown_invocation_starts_nothing()
    {
        var webhook = await SeedAsync("door");

        var replayed = await _sut.ReplayInvocationAsync(webhook.OwnerId, "door", Guid.NewGuid());

        replayed.Should().BeFalse();
        _fires.Fired.Should().BeEmpty();
    }

    private async Task ProjectAsync()
    {
        var (automations, triggers) = await AutomationStateLoader.LoadAsync(_dbContext, CancellationToken.None);
        _view.State = AutomationState.Build(automations, triggers);
    }

    [Fact]
    public async Task A_known_webhook_with_the_right_secret_is_found_without_reading_the_triggers()
    {
        var webhook = await SeedAsync("door", secret: "s3cret");
        await ProjectAsync();
        (await _dbContext.AutomationTriggers.SingleAsync(row => row.Id == webhook.TriggerId)).Update("Webhook", "{}");
        await _dbContext.SaveChangesAsync();

        var invocationId = await _sut.TriggerWebhookAsync("door", "s3cret", null, null, null);

        invocationId.Should().NotBeNull();
        _fires.Fired.Should().ContainSingle().Which.ConfigurationJson.Should().Be(webhook.ConfigurationJson);
    }

    [Fact]
    public async Task A_webhook_the_projection_does_not_know_is_found_in_the_database()
    {
        await ProjectAsync();
        await SeedAsync("door");

        (await _sut.TriggerWebhookAsync("door", null, null, null, null)).Should().NotBeNull();

        _fires.Fired.Should().ContainSingle();
    }

    [Fact]
    public async Task A_secret_replaced_since_the_projection_is_found_in_the_database_and_a_wrong_one_is_refused()
    {
        var webhook = await SeedAsync("door", secret: "old-secret");
        await ProjectAsync();
        var stored = await ProtectAsync(webhook.TriggerId, _protector, "new-secret");

        var wrong = await _sut.TriggerWebhookAsync("door", "guess", null, null, null);
        var replaced = await _sut.TriggerWebhookAsync("door", "new-secret", null, null, null);

        wrong.Should().BeNull();
        replaced.Should().NotBeNull();
        _fires.Fired.Should().ContainSingle().Which.ConfigurationJson.Should().Be(stored);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_broken_configuration_does_not_stop_the_other_webhooks(bool projected)
    {
        var broken = await SeedAsync("broken");
        (await _dbContext.AutomationTriggers.SingleAsync(row => row.Id == broken.TriggerId)).Update("Webhook", "not json");
        await _dbContext.SaveChangesAsync();
        await SeedAsync("door");
        if (projected) await ProjectAsync();

        (await _sut.TriggerWebhookAsync("door", null, null, null, null)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_webhook_whose_secret_is_stored_as_null_refuses_every_caller(bool projected)
    {
        var webhook = await SeedAsync("door");
        (await _dbContext.AutomationTriggers.SingleAsync(row => row.Id == webhook.TriggerId))
            .Update("Webhook", """{"webhookId":"door","secret":null}""");
        await _dbContext.SaveChangesAsync();
        if (projected) await ProjectAsync();

        (await _sut.TriggerWebhookAsync("door", null, null, null, null)).Should().BeNull();
        (await _sut.TriggerWebhookAsync("door", "guess", null, null, null)).Should().BeNull();

        _fires.Fired.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_trigger_whose_type_is_not_spelled_as_the_id_claim_checks_it_answers_no_call(bool projected)
    {
        var webhook = await SeedAsync("door");
        (await _dbContext.AutomationTriggers.SingleAsync(row => row.Id == webhook.TriggerId)).Update("webhook", webhook.ConfigurationJson);
        await _dbContext.SaveChangesAsync();
        if (projected) await ProjectAsync();

        (await _sut.TriggerWebhookAsync("door", null, null, null, null)).Should().BeNull();

        _fires.Fired.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Of_two_triggers_with_one_webhook_id_the_lower_trigger_id_answers(bool projected)
    {
        var first = await SeedAsync("door");
        var second = await SeedAsync("door");
        if (projected) await ProjectAsync();

        await _sut.TriggerWebhookAsync("door", null, null, null, null);

        _fires.Fired.Should().ContainSingle().Which.TriggerId.Should().Be(
            first.TriggerId.CompareTo(second.TriggerId) < 0 ? first.TriggerId : second.TriggerId);
    }

    private static TriggerConfigProtector Protector() =>
        new(
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            NullLogger<TriggerConfigProtector>.Instance, new KnownSecretRegistry());

    private async Task<string> ProtectAsync(Guid triggerId, TriggerConfigProtector protector, string secret)
    {
        var trigger = await _dbContext.AutomationTriggers.SingleAsync(row => row.Id == triggerId);
        var ciphertext = protector.ProtectNew("Webhook", $$"""{"webhookId":"door","secret":"{{secret}}"}""");
        trigger.Update("Webhook", ciphertext);
        await _dbContext.SaveChangesAsync();
        return ciphertext;
    }

    private sealed class RecordingFires : IAutomationFires
    {
        public List<AutomationFire> Fired { get; } = [];

        public Func<AutomationFire, CancellationToken, Task<AutomationFireResult>> Start { get; set; } =
            (_, _) => Task.FromResult(AutomationFireResult.Started);

        public void Enqueue(AutomationFire fire) =>
            throw new NotSupportedException("A webhook call waits for the start.");

        public Task<AutomationFireResult> FireAsync(AutomationFire fire, CancellationToken cancellationToken)
        {
            Fired.Add(fire);
            return Start(fire, cancellationToken);
        }
    }

    public void Dispose()
    {
        _services.Dispose();
        _dbContext.Dispose();
    }
}

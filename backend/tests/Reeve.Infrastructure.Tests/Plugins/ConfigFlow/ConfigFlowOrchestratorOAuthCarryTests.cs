using AwesomeAssertions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Contracts;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using StackExchange.Redis;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestratorTests
{
    public enum OAuthStepAnswer { NextStep, RetryThenNextStep, SignInAgain }

    [Theory]
    [InlineData(OAuthStepAnswer.NextStep)]
    [InlineData(OAuthStepAnswer.RetryThenNextStep)]
    public async Task Tokens_taken_by_the_oauth_step_are_saved_by_a_later_finish(OAuthStepAnswer answer)
    {
        var harness = await OAuthCarryHarness.StartAsync(answer);

        await harness.SubmitAsync("oauth-step");
        if (answer == OAuthStepAnswer.RetryThenNextStep)
            (await harness.SubmitAsync("oauth-step")).Should().BeOfType<ConfigFlowSubmitResult.NextStep>(
                "the tokens of the first submit are still the flow's");
        harness.Store.RoundTrip(harness.FlowId);
        var done = await harness.SubmitAsync("pick");

        done.Should().BeOfType<ConfigFlowSubmitResult.Done>();
        harness.Factory.OAuthSeenOnPick.Should().BeNull("only the OAuth2 step's submit receives the tokens");
        var saved = await harness.Database.OAuthClientTokens.SingleAsync(t => t.PluginInstanceId == harness.InstanceId);
        harness.Protector.Unprotect(saved.AccessTokenEncrypted).Should().Be("access");
        await harness.Audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.oauth.token_persisted" && e.EntityId == harness.InstanceId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_options_flow_that_signs_in_again_clears_the_reauthentication_flag_and_alert()
    {
        var harness = await OAuthCarryHarness.StartAsync(OAuthStepAnswer.NextStep, optionsFlowOfFlaggedInstance: true);

        await harness.SubmitAsync("oauth-step");
        var done = await harness.SubmitAsync("pick");

        done.Should().BeOfType<ConfigFlowSubmitResult.Done>();
        (await harness.Database.PluginInstances.SingleAsync(p => p.Id == harness.InstanceId)).RequiresReauth.Should().BeFalse();
        await harness.IssueRegistry.Received(1).ClearIssueAsync(OAuthReauthAlert.Code, Arg.Any<CancellationToken>());
        await harness.Audit.Received(1).WriteAsync(
            Arg.Is<AuditEntry>(e => e.Action == "plugin.oauth.reauth_cleared" && e.EntityId == harness.InstanceId && e.ActorUserId == TestUserId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task An_oauth_step_that_asks_for_a_fresh_sign_in_does_not_reuse_the_earlier_tokens()
    {
        var harness = await OAuthCarryHarness.StartAsync(OAuthStepAnswer.SignInAgain);

        (await harness.SubmitAsync("oauth-step")).Should().BeOfType<ConfigFlowSubmitResult.NextStep>();
        var again = await harness.SubmitAsync("oauth-step");

        (await harness.Store.GetAsync(harness.FlowId, CancellationToken.None))!.OAuthTokens.Should().BeNull();
        again.Should().BeOfType<ConfigFlowSubmitResult.Poll>("the new sign-in has not been completed yet");
    }

    [Fact]
    public async Task Going_back_before_the_oauth_step_drops_its_tokens()
    {
        var harness = await OAuthCarryHarness.StartAsync(OAuthStepAnswer.NextStep);
        await harness.SubmitAsync("oauth-step");
        var atPick = await harness.Store.GetAsync(harness.FlowId, CancellationToken.None);
        atPick!.OAuthTokens.Should().NotBeNull();

        var backAtOAuthStep = ConfigFlowOrchestrator.EnforceStepNavigation(atPick, "oauth-step");
        var backAtStart = ConfigFlowOrchestrator.EnforceStepNavigation(atPick, "step1");

        backAtOAuthStep.OAuthTokens.Should().NotBeNull("the step that obtained them is still in the history");
        backAtStart.OAuthTokens.Should().BeNull();
        backAtStart.OAuthTokensStepId.Should().BeNull();
    }

    private sealed class OAuthCarryHarness
    {
        public required InMemoryConfigFlowStore Store { get; init; }
        public required ConfigFlowOrchestrator Orchestrator { get; init; }
        public required OAuthThenPickPluginFactory Factory { get; init; }
        public required ReeveDbContext Database { get; init; }
        public required IAuditWriter Audit { get; init; }
        public required IDataProtector Protector { get; init; }
        public required Guid InstanceId { get; init; }
        public required Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry IssueRegistry { get; init; }
        public required string FlowId { get; init; }

        public Task<ConfigFlowSubmitResult> SubmitAsync(string stepId) =>
            Orchestrator.SubmitAsync(TestUserId, FlowId, stepId, new Dictionary<string, object?>(), CancellationToken.None);

        public static async Task<OAuthCarryHarness> StartAsync(OAuthStepAnswer answer, bool optionsFlowOfFlaggedInstance = false)
        {
            var dataProtection = new ServiceCollection().AddDataProtection().Services.BuildServiceProvider()
                .GetRequiredService<IDataProtectionProvider>();
            var protector = dataProtection.CreateProtector(PluginOAuthClientTokenStore.DataProtectorPurpose);
            var claims = new FlowEndClaims();
            var parked = new Dictionary<string, RedisValue>(StringComparer.Ordinal);
            claims.Multiplexer.GetDatabase().StringGetDeleteAsync(Arg.Any<RedisKey>(), Arg.Any<CommandFlags>())
                .Returns(ci => parked.Remove((string)ci.Arg<RedisKey>()!, out var value) ? value : RedisValue.Null);
            var factory = new OAuthThenPickPluginFactory(answer);
            var instanceId = Guid.NewGuid();
            var instance = new PluginInstanceResponse(instanceId, factory.PluginTypeId, factory.DisplayName,
                "OAuth then pick", true, "Healthy", null, null, DateTimeOffset.UtcNow, new Dictionary<string, string>());
            var management = Substitute.For<IPluginManagementService>();
            management.CreateInstanceAsync(TestUserId, Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                    Arg.Any<IReadOnlyCollection<string>?>())
                .Returns(instance);
            management.GetInstanceAsync(TestUserId, instanceId, Arg.Any<CancellationToken>()).Returns(instance);
            management.UpdateInstanceAsync(TestUserId, instanceId, Arg.Any<UpdatePluginInstanceRequest>(),
                    Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>?>())
                .Returns(instance);
            var database = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            if (optionsFlowOfFlaggedInstance)
            {
                var flagged = new Reeve.Domain.Entities.PluginInstance(instanceId, factory.PluginTypeId, factory.DisplayName, true, DateTimeOffset.UtcNow);
                flagged.SetRequiresReauth(true, DateTimeOffset.UtcNow);
                database.PluginInstances.Add(flagged);
                await database.SaveChangesAsync();
            }
            var issueRegistry = Substitute.For<Reeve.PluginAbstractions.Repairs.IPluginIssueRegistry>();
            var issueRegistries = Substitute.For<Reeve.Infrastructure.Plugins.Repairs.IPluginIssueRegistryFactory>();
            issueRegistries.Create(instanceId).Returns(issueRegistry);
            var audit = Substitute.For<IAuditWriter>();
            var store = new InMemoryConfigFlowStore();
            var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), management, auditWriter: audit,
                redis: claims.Multiplexer, dataProtection: dataProtection, database: database, issueRegistries: issueRegistries);
            var (flowId, _) = optionsFlowOfFlaggedInstance
                ? await orchestrator.StartOptionsFlowAsync(TestUserId, instanceId, CancellationToken.None)
                : await orchestrator.StartAsync(TestUserId, factory.PluginTypeId, CancellationToken.None);
            await orchestrator.SubmitAsync(TestUserId, flowId, "step1", new Dictionary<string, object?>(), CancellationToken.None);
            parked[OAuthStepHandler.BuildPendingTokensKey(flowId, "oauth-step")] = System.Text.Json.JsonSerializer.Serialize(
                new PendingOAuthTokens(protector.Protect("access"), protector.Protect("refresh"), DateTimeOffset.UtcNow.AddHours(1), "read"),
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            return new OAuthCarryHarness
            {
                Store = store, Orchestrator = orchestrator, Factory = factory, Database = database, Audit = audit,
                Protector = protector, InstanceId = instanceId, FlowId = flowId, IssueRegistry = issueRegistry,
            };
        }
    }

    private sealed class OAuthThenPickPluginFactory(OAuthStepAnswer answer) : IPluginFactory, IConfigFlowFactory
    {
        private int oauthSubmits;

        public OAuthCallbackResult? OAuthSeenOnPick { get; private set; }

        public string PluginTypeId => "test-oauth2-then-pick";
        public string DisplayName => "OAuth2 Then Pick";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();

        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("step1", "Step 1", []);

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId, IReadOnlyDictionary<string, object?> answers, ConfigFlowContext context, CancellationToken ct)
        {
            switch (stepId)
            {
                case "step1":
                    var definition = new OAuth2StepDefinition(
                        new Uri("https://provider.example/authorize"), new Uri("https://provider.example/token"),
                        "client-id", "client-secret", ["read"]);
                    return Task.FromResult<ConfigFlowResult>(
                        new ConfigFlowResult.NextStep(ConfigFlowStep.OAuth2("oauth-step", "Connect", definition, allowBack: true)));
                case "oauth-step":
                    context.OAuth.Should().NotBeNull();
                    if (answer == OAuthStepAnswer.SignInAgain && oauthSubmits++ == 0)
                        return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.OAuth2("oauth-step", "Connect again",
                            new OAuth2StepDefinition(new Uri("https://provider.example/authorize"), new Uri("https://provider.example/token"),
                                "client-id", "client-secret", ["read"]), allowBack: true)));
                    if (answer == OAuthStepAnswer.RetryThenNextStep && oauthSubmits++ == 0)
                        return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Retry("Pick an account first."));
                    return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(
                        ConfigFlowStep.Form("pick", "Pick a device", [], allowBack: true)));
                default:
                    OAuthSeenOnPick = context.OAuth;
                    return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(new Dictionary<string, object?>()));
            }
        }
    }
}

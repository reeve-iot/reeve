using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Reeve.Contracts;
using Reeve.Infrastructure.Discovery.Matchers;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginConfigFlowValidateApiTests : IAsyncLifetime
{
    private const string ValidatePluginTypeId = "stub-validate-plugin";

    private readonly ReeveApiFactory factory;
    private HttpClient client = null!;
    private WebApplicationFactory<Program> derivedFactory = null!;

    public PluginConfigFlowValidateApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
    }

    public async ValueTask InitializeAsync()
    {
        await factory.ResetDatabaseAsync();
        StubValidatePluginFactory.ResetAll();

        derivedFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<PluginRegistry>();
                services.AddSingleton<PluginRegistry>(_ =>
                {
                    var factories = new Dictionary<string, IPluginFactory>(StringComparer.OrdinalIgnoreCase)
                    {
                        [ValidatePluginTypeId] = new StubValidatePluginFactory(),
                    };
                    return new PluginRegistry(factories, new DiscoveryMatcherIndex([]), timeProvider: TimeProvider.System, bootOnlyPartContexts: new Dictionary<string, System.Runtime.Loader.AssemblyLoadContext>());
                });
            });
        });

        client = derivedFactory.CreateClient();
    }

    public ValueTask DisposeAsync()
    {
        client.Dispose();
        derivedFactory?.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Validate_step_is_returned_with_correct_mode_and_auto_submit_advances_flow()
    {
        var adminId = await factory.CreateUserAsync(
            "validate-admin-a", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var startResp = await client.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest(ValidatePluginTypeId));
        startResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var start = await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>();
        start.Should().NotBeNull();
        var flowId = start!.FlowId;

        start.Step.Id.Should().Be("probe");
        start.Step.Mode.Should().Be("Validate",
            "server must return mode=Validate for ConfigFlowStep.Validate steps");

        var submitResp = await client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("probe", new Dictionary<string, object?>()));
        submitResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var submit = await submitResp.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        submit.Should().NotBeNull();

        submit!.Done.Should().BeTrue("the stub plugin returns Finish on the first Validate submit");
        submit.PluginInstanceId.Should().NotBeNull().And.NotBe(Guid.Empty);
    }

    [Fact]
    public async Task Validate_step_that_returns_Retry_surfaces_message_and_keeps_flow_open()
    {
        var adminId = await factory.CreateUserAsync(
            "validate-admin-b", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        StubValidatePluginFactory.RetryOnFirstSubmit = true;

        var startResp = await client.PostAsJsonAsync(
            "/api/plugins/config-flow/start",
            new ConfigFlowStartRequest(ValidatePluginTypeId));
        var flowId = (await startResp.Content.ReadFromJsonAsync<ConfigFlowStartResponse>())!.FlowId;

        var submit1 = await client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("probe", new Dictionary<string, object?>()));
        var body1 = await submit1.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        body1.Should().NotBeNull();
        body1!.Retry.Should().BeTrue("Retry from Validate step must surface as retry=true");
        body1.Message.Should().Contain("probe failed",
            "the Retry message from the plugin must be forwarded to the client");
        body1.Done.Should().BeFalse();

        StubValidatePluginFactory.RetryOnFirstSubmit = false;
        var submit2 = await client.PostAsJsonAsync(
            $"/api/plugins/config-flow/{flowId}/submit",
            new ConfigFlowSubmitRequest("probe", new Dictionary<string, object?>()));
        var body2 = await submit2.Content.ReadFromJsonAsync<ConfigFlowSubmitResponse>();
        body2!.Done.Should().BeTrue("second submit after Retry must complete the flow");
    }

    private sealed class StubValidatePluginFactory : IPluginFactory, IConfigFlowFactory
    {
        public static bool RetryOnFirstSubmit { get; set; }
        public static void ResetAll() => RetryOnFirstSubmit = false;

        public string PluginTypeId => ValidatePluginTypeId;
        public string DisplayName => "Stub Validate Plugin";
        public string Description => "Integration test stub for the Validate step kind.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

        public ConfigFlowStep? StartStep =>
            ConfigFlowStep.Validate("probe", "Running probe…", "Contacting the service…");

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException("Stub plugin does not run.");

        public Task<ConfigFlowResult> SubmitAsync(
            string stepId,
            IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context,
            CancellationToken ct)
        {
            if (stepId != "probe")
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Error("Unknown step."));

            if (RetryOnFirstSubmit)
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Retry("probe failed — please retry"));

            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(
                new Dictionary<string, object?> { ["validated"] = true }));
        }
    }
}

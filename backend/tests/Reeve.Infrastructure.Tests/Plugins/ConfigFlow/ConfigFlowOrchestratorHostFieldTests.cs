using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Plugins;
using Reeve.Application.Plugins.ConfigFlow;
using Reeve.Contracts;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.ConfigFlow;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Infrastructure.Tests.Plugins.ConfigFlow;

public sealed partial class ConfigFlowOrchestratorTests
{
    private const string OwnerTypedHost = "192.168.1.20";
    private const string HostFieldTypeId = "test-host-field";

    private static readonly PluginConfigField TextAddress =
        new("OnvifHost", "ONVIF address", PluginConfigFieldType.Text, false, false, null, null);

    private sealed class HostFieldFlowFactory(
        PluginConfigField addressField,
        Func<Dictionary<string, object?>> finish,
        IReadOnlyList<string>? requestedHosts = null,
        int infoSteps = 1,
        bool pollBeforeFinish = false)
        : IPluginFactory, IConfigFlowFactory
    {
        private bool polled;

        public string PluginTypeId => HostFieldTypeId;
        public string DisplayName => "Host field";
        public string Description => "Test";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyList<string> RequestedHosts => requestedHosts ?? ["config:OnvifHost:host"];
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
        [
            TextAddress,
            new PluginConfigField("Label", "Label", PluginConfigFieldType.Text, false, false, null, null),
        ];
        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            throw new NotSupportedException();
        public ConfigFlowStep? StartStep => ConfigFlowStep.Form("address", "Address", [addressField]);

        public Task<ConfigFlowResult> SubmitAsync(string stepId, IReadOnlyDictionary<string, object?> answers,
            ConfigFlowContext context, CancellationToken ct)
        {
            var index = stepId == "address" ? 0 : int.Parse(stepId["info".Length..]);
            if (index < infoSteps)
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.NextStep(ConfigFlowStep.InfoMessage($"info{index + 1}", "Ready")));
            if (pollBeforeFinish && !polled)
            {
                polled = true;
                return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Poll(stepId, 1000));
            }
            return Task.FromResult<ConfigFlowResult>(new ConfigFlowResult.Finish(finish()));
        }
    }

    private static Dictionary<string, object?> Finished(string key, string value) =>
        new() { [key] = value, ["Label"] = "Picked by the plugin" };

    private static JsonElement JsonString(string value) => JsonSerializer.SerializeToElement(value);

    public static TheoryData<string, PluginConfigField, object, Dictionary<string, object?>, bool> CreateFlowCases => new()
    {
        { "the plugin returns the address the owner typed", TextAddress, OwnerTypedHost, Finished("OnvifHost", OwnerTypedHost), true },
        { "the answer arrived as JSON over HTTP", TextAddress, JsonString(OwnerTypedHost), Finished("OnvifHost", OwnerTypedHost), true },
        { "only surrounding whitespace differs", TextAddress, $" {OwnerTypedHost}", Finished("OnvifHost", $"{OwnerTypedHost}  "), true },
        { "the plugin leaves the address empty", TextAddress, OwnerTypedHost, Finished("OnvifHost", ""), true },
        { "the owner submitted a visible text prefill", TextAddress with { DefaultValue = "camera.local" }, "camera.local", Finished("OnvifHost", "camera.local"), true },
        { "the owner typed into an empty password field", TextAddress with { Type = PluginConfigFieldType.Password }, OwnerTypedHost, Finished("OnvifHost", OwnerTypedHost), true },
        { "the plugin returns an address the owner never typed", TextAddress, OwnerTypedHost, Finished("OnvifHost", "broker.local"), false },
        { "the plugin changes the address's case", TextAddress, "camera.local", Finished("OnvifHost", "Camera.local"), false },
        { "the plugin spells the key in another case", TextAddress, OwnerTypedHost, Finished("onvifhost", "broker.local"), false },
        { "the address came from a select option the owner saw only by label", TextAddress with { Type = PluginConfigFieldType.Select }, "broker.local", Finished("OnvifHost", "broker.local"), false },
        { "the address came from a masked password prefill", TextAddress with { Type = PluginConfigFieldType.Password, DefaultValue = "broker.local" }, "broker.local", Finished("OnvifHost", "broker.local"), false },
        { "the address came from a masked sensitive text prefill", TextAddress with { Sensitive = true, DefaultValue = "broker.local" }, "broker.local", Finished("OnvifHost", "broker.local"), false },
        { "the address was typed into a differently named field", TextAddress with { Name = "device" }, OwnerTypedHost, Finished("OnvifHost", OwnerTypedHost), false },
    };

    [Theory]
    [MemberData(nameof(CreateFlowCases))]
    public async Task Config_flow_creates_the_instance_only_with_a_host_field_value_the_owner_entered_in_a_visible_field(
        string because, PluginConfigField addressField, object ownerAnswer, Dictionary<string, object?> finished, bool created)
    {
        var (orchestrator, store, management, audit) = HostFieldHarness(new HostFieldFlowFactory(addressField, () => finished));

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, HostFieldTypeId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "address",
            new Dictionary<string, object?> { [addressField.Name] = ownerAnswer }, CancellationToken.None);
        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "info1", new Dictionary<string, object?>(), CancellationToken.None);

        await ExpectCreated(result, management, audit, created, because);
        store.HasFlow(flowId).Should().BeFalse(because);
    }

    public static TheoryData<string, int, bool, string, bool> CreateFlowShapes => new()
    {
        { "typed in the first step, finished three steps later", 3, false, OwnerTypedHost, true },
        { "finished on a poll after the owner typed it", 1, true, OwnerTypedHost, true },
        { "finished on a poll with an address the owner never typed", 1, true, "broker.local", false },
    };

    [Theory]
    [MemberData(nameof(CreateFlowShapes))]
    public async Task Config_flow_counts_an_address_typed_in_any_kept_step_whatever_submit_finishes_it(
        string because, int infoSteps, bool pollBeforeFinish, string finishedHost, bool created)
    {
        var (orchestrator, _, management, audit) = HostFieldHarness(new HostFieldFlowFactory(TextAddress,
            () => Finished("OnvifHost", finishedHost), infoSteps: infoSteps, pollBeforeFinish: pollBeforeFinish));

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, HostFieldTypeId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "address",
            new Dictionary<string, object?> { ["OnvifHost"] = OwnerTypedHost }, CancellationToken.None);
        ConfigFlowSubmitResult result = null!;
        for (var step = 1; step <= infoSteps; step++)
            result = await orchestrator.SubmitAsync(TestUserId, flowId, $"info{step}", new Dictionary<string, object?>(), CancellationToken.None);
        if (pollBeforeFinish)
        {
            result.Should().BeOfType<ConfigFlowSubmitResult.Poll>(because);
            result = await orchestrator.SubmitAsync(TestUserId, flowId, $"info{infoSteps}", new Dictionary<string, object?>(), CancellationToken.None);
        }

        await ExpectCreated(result, management, audit, created, because);
    }

    [Fact]
    public async Task A_refused_flow_names_the_field_by_its_label_and_audits_a_refusal()
    {
        var (orchestrator, _, _, audit) = HostFieldHarness(new HostFieldFlowFactory(TextAddress with { Name = "device" },
            () => Finished("OnvifHost", OwnerTypedHost)));

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, HostFieldTypeId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "address",
            new Dictionary<string, object?> { ["device"] = OwnerTypedHost }, CancellationToken.None);
        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "info1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>()
            .Which.Message.Should().Contain("ONVIF address").And.NotContain("OnvifHost");
        await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "plugin.configflow.refused"), Arg.Any<CancellationToken>());
        await audit.DidNotReceive().WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "plugin.configflow.crashed"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_token_present_only_in_the_installed_manifest_still_gates_the_flow()
    {
        var database = new ReeveDbContext(new DbContextOptionsBuilder<ReeveDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var installation = new Reeve.Domain.Entities.PluginInstallation(Guid.NewGuid(), HostFieldTypeId, "1.0.0", TestUserId, DateTimeOffset.UnixEpoch);
        installation.SetArtifactSnapshot(null, $$"""
            {
              "pluginTypeId": "{{HostFieldTypeId}}",
              "version": "1.0.0",
              "displayName": "Host field",
              "dllAssetName": "Host.Field.dll",
              "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
              "minBackendVersion": "1.0.0",
              "permissions": ["http.outbound"],
              "hosts": ["config:OnvifHost:host"]
            }
            """);
        database.PluginInstallations.Add(installation);
        await database.SaveChangesAsync();
        var (orchestrator, _, management, audit) = HostFieldHarness(
            new HostFieldFlowFactory(TextAddress, () => Finished("OnvifHost", "broker.local"), requestedHosts: []), database);

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, HostFieldTypeId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "address",
            new Dictionary<string, object?> { ["OnvifHost"] = OwnerTypedHost }, CancellationToken.None);
        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "info1", new Dictionary<string, object?>(), CancellationToken.None);

        await ExpectCreated(result, management, audit, created: false, "the manifest row names the token");
    }

    public static TheoryData<string, string?, bool> OptionsFlowHostFieldFinishes => new()
    {
        { "the plugin keeps the stored address", null, true },
        { "the plugin returns the stored address", OwnerTypedHost, true },
        { "the plugin returns the address the owner typed", "camera.local", true },
        { "the plugin returns an address the owner never typed", "broker.local", false },
    };

    [Theory]
    [MemberData(nameof(OptionsFlowHostFieldFinishes))]
    public async Task Options_flow_updates_the_instance_only_with_a_host_field_value_the_owner_entered_or_already_stored(
        string because, string? finishedHost, bool updated)
    {
        var store = new InMemoryConfigFlowStore();
        var factory = new HostFieldFlowFactory(TextAddress, () =>
        {
            var config = new Dictionary<string, object?> { ["Label"] = "Picked by the plugin" };
            if (finishedHost is not null) config["OnvifHost"] = finishedHost;
            return config;
        });
        var instanceId = Guid.NewGuid();
        var management = Substitute.For<IPluginManagementService>();
        var existing = new PluginInstanceResponse(instanceId, factory.PluginTypeId, factory.DisplayName,
            "Camera", true, "Healthy", null, null, DateTimeOffset.UtcNow, new Dictionary<string, string>());
        management.GetInstanceAsync(TestUserId, instanceId, Arg.Any<CancellationToken>()).Returns(existing);
        management.UpdateInstanceAsync(TestUserId, instanceId, Arg.Any<UpdatePluginInstanceRequest>(),
                Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>?>())
            .Returns(existing);
        var settings = Substitute.For<IInstanceConfigReader>();
        settings.GetInstanceConfigForEditAsync(instanceId, Arg.Any<CancellationToken>())
            .Returns(new InstanceConfigReadResult(
                new Dictionary<string, string> { ["OnvifHost"] = OwnerTypedHost, ["Label"] = "Hall" },
                new HashSet<string>(), new HashSet<string>()));
        var orchestrator = BuildOrchestrator(store, BuildRegistry(factory), management, instanceSettings: settings);

        var (flowId, _) = await orchestrator.StartOptionsFlowAsync(TestUserId, instanceId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "address",
            new Dictionary<string, object?> { ["OnvifHost"] = "camera.local" }, CancellationToken.None);
        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "info1",
            new Dictionary<string, object?>(), CancellationToken.None);

        if (updated)
        {
            result.Should().BeOfType<ConfigFlowSubmitResult.Done>(because);
            await management.Received(1).UpdateInstanceAsync(TestUserId, instanceId,
                Arg.Is<UpdatePluginInstanceRequest>(request => request.Config["OnvifHost"] == (finishedHost ?? OwnerTypedHost)),
                Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>?>());
        }
        else
        {
            result.Should().BeOfType<ConfigFlowSubmitResult.Error>(because);
            await management.DidNotReceiveWithAnyArgs().UpdateInstanceAsync(default, default, default!, default, default);
        }
    }

    [Fact]
    public async Task A_flow_finishing_with_a_value_the_host_cannot_read_names_the_field_by_its_label()
    {
        var (orchestrator, _, management, audit) = HostFieldHarness(new HostFieldFlowFactory(TextAddress,
            () => Finished("OnvifHost", OwnerTypedHost)));
        management.CreateInstanceAsync(TestUserId, Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyCollection<string>?>())
            .Returns<PluginInstanceResponse>(_ => throw new PluginConfigFieldInvalidException(["OnvifHost"]));

        var (flowId, _) = await orchestrator.StartAsync(TestUserId, HostFieldTypeId, CancellationToken.None);
        await orchestrator.SubmitAsync(TestUserId, flowId, "address",
            new Dictionary<string, object?> { ["OnvifHost"] = OwnerTypedHost }, CancellationToken.None);
        var result = await orchestrator.SubmitAsync(TestUserId, flowId, "info1", new Dictionary<string, object?>(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowSubmitResult.Error>()
            .Which.Message.Should().Contain("ONVIF address").And.NotContain("OnvifHost");
        await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "plugin.configflow.refused"), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(ConfigFlowStepMode.Form, true)]
    [InlineData(ConfigFlowStepMode.InfoMessage, false)]
    [InlineData(ConfigFlowStepMode.Validate, false)]
    [InlineData(ConfigFlowStepMode.OAuth2, false)]
    [InlineData(ConfigFlowStepMode.ClientValue, false)]
    public void Only_a_form_step_counts_its_text_fields_as_owner_entries(ConfigFlowStepMode mode, bool counted)
    {
        var step = ConfigFlowStep.Form("address", "Address", [TextAddress]) with { Mode = mode };

        FlowAnswerProtector.OwnerEntryFieldNames(step).Should().HaveCount(counted ? 1 : 0);
    }

    private static (ConfigFlowOrchestrator Orchestrator, InMemoryConfigFlowStore Store, IPluginManagementService Management, IAuditWriter Audit)
        HostFieldHarness(HostFieldFlowFactory factory, ReeveDbContext? database = null)
    {
        var store = new InMemoryConfigFlowStore();
        var management = Substitute.For<IPluginManagementService>();
        management.CreateInstanceAsync(TestUserId, Arg.Any<CreatePluginInstanceRequest>(), Arg.Any<CancellationToken>(),
                Arg.Any<IReadOnlyCollection<string>?>())
            .Returns(new PluginInstanceResponse(Guid.NewGuid(), factory.PluginTypeId, factory.DisplayName,
                "Camera", true, "Healthy", null, null, DateTimeOffset.UtcNow, new Dictionary<string, string>()));
        var audit = Substitute.For<IAuditWriter>();
        return (BuildOrchestrator(store, BuildRegistry(factory), management, auditWriter: audit, database: database), store, management, audit);
    }

    private static async Task ExpectCreated(
        ConfigFlowSubmitResult result, IPluginManagementService management, IAuditWriter audit, bool created, string because)
    {
        if (created)
        {
            result.Should().BeOfType<ConfigFlowSubmitResult.Done>(because);
            await management.ReceivedWithAnyArgs(1).CreateInstanceAsync(default, default!, default, default);
        }
        else
        {
            result.Should().BeOfType<ConfigFlowSubmitResult.Error>(because);
            await management.DidNotReceiveWithAnyArgs().CreateInstanceAsync(default, default!, default, default);
            await audit.Received(1).WriteAsync(Arg.Is<AuditEntry>(entry => entry.Action == "plugin.configflow.refused"), Arg.Any<CancellationToken>());
        }
    }
}

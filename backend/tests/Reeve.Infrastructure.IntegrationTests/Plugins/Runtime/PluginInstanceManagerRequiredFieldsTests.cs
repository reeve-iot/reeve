using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Reeve.Application.Abstractions;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Plugins;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceManagerRequiredFieldsTests : PluginInstanceManagerExitTestBase
{
    private static readonly PluginConfigField RequiredField =
        new("webhookUrl", "Webhook URL", PluginConfigFieldType.Text, true, false, null, null);

    private static readonly PluginConfigField RequiredFieldWithDefault =
        new("webhookUrl", "Webhook URL", PluginConfigFieldType.Text, true, false, "https://default.test/hook", null);

    private static readonly PluginConfigField RequiredApiKey =
        new("apiKey", "API key", PluginConfigFieldType.Text, true, false, null, null);

    private IReadOnlyDictionary<string, string>? _receivedConfig;

    private CapturingFactory Factory(params PluginConfigField[] schema) =>
        new(schema.Length == 0 ? [RequiredField] : schema, config => _receivedConfig = config);

    private async Task SaveConfig(params (string Key, string Value)[] pairs)
    {
        var config = pairs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            _db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        await store.SaveInstanceConfigAsync(_instanceId, config, null, DateTimeOffset.UtcNow);
    }

    private async Task<IReadOnlyDictionary<string, string>> StoredConfigAsync()
    {
        _db.ChangeTracker.Clear();
        return await Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
                _db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance)
            .GetInstanceConfigAsync(_instanceId);
    }

    [Fact]
    public async Task A_start_migrates_sensitive_plaintext_before_the_factory_receives_it()
    {
        const string secret = "manager-boundary-sensitive-value";
        var apiKey = new PluginConfigField("apiKey", "API key", PluginConfigFieldType.Password,
            false, true, null, null);
        await SaveConfig(("apiKey", secret));
        var manager = NewManager(Factory(RequiredFieldWithDefault, apiKey));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        _db.ChangeTracker.Clear();
        var row = await _db.IntegrationSettings.AsNoTracking()
            .SingleAsync(setting => setting.IntegrationKey == _instanceId.ToString("N"));
        row.ValueJson.Should().NotContain(secret).And.Contain("enc:");
        (await StoredConfigAsync())["apiKey"].Should().Be(secret);
        _receivedConfig.Should().ContainKey("apiKey").WhoseValue.Should().Be(secret);
    }

    [Fact]
    public async Task A_start_with_an_unreadable_secret_raises_a_field_specific_repair_issue_and_refuses()
    {
        const string unreadableValue = "diagnostic-must-not-contain-this-value";
        var foreignStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            _db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);
        await foreignStore.SaveInstanceConfigAsync(_instanceId,
            new Dictionary<string, string> { ["apiKey"] = unreadableValue }, ["apiKey"], DateTimeOffset.UtcNow);
        var apiKey = new PluginConfigField("apiKey", "API key", PluginConfigFieldType.Password,
            false, true, null, null);
        var manager = NewManager(Factory(RequiredFieldWithDefault, apiKey));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failure = result.Should().BeOfType<CallResult.Failed>().Which;
        failure.Reason.Should().Contain(_instanceId.ToString()).And.Contain("apiKey").And.NotContain(unreadableValue);
        var issue = await _db.AlertRows.AsNoTracking().SingleAsync(row => row.PluginInstanceId == _instanceId
            && row.Kind == "plugin.secret_unreadable");
        issue.Message.Should().Contain(_instanceId.ToString()).And.Contain("apiKey").And.NotContain(unreadableValue);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task A_native_start_without_its_required_field_still_starts()
    {
        var manager = NewManager(Factory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
    }

    private sealed class CapturingFactory(
        IReadOnlyCollection<PluginConfigField> schema, Action<IReadOnlyDictionary<string, string>> onCreate) : IPluginFactory
    {
        public string PluginTypeId => TypeId;

        public string DisplayName => "Native required-field fixture";

        public string Description => "Fixture";

        public PluginCategory Category => PluginCategory.Input;

        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => schema;

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        {
            onCreate(config);
            return new StubPlugin();
        }
    }
}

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
using Reeve.Infrastructure.Plugins.Wasm;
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

    private WasmModuleOptions? _guestOptions;

    private WasmPluginFactoryProxy WasmFactory(params PluginConfigField[] schema)
    {
        var runtime = Substitute.For<IWasmRuntime>();
        runtime.LoadModule(Arg.Any<string>(), Arg.Do<WasmModuleOptions>(options => _guestOptions = options))
            .Returns(Substitute.For<IWasmModule>());
        runtime.CallAsync(Arg.Any<IWasmModule>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult("{}"));
        return new WasmPluginFactoryProxy(
            TypeId,
            "/installed/lazy-dependency/3.0.0/m.wasm",
            new WasmPluginDescriptor(
                SchemaVersion: "1.0.0",
                WorkflowBlocks: [],
                Kind: WasmPluginKind.NotificationSink,
                ConfigSchema: schema.Length == 0 ? new PluginConfigField[] { RequiredField } : schema),
            PluginManifestPermissions.Empty,
            runtime);
    }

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
    public async Task A_wasm_start_missing_a_required_field_is_refused_at_its_version_naming_the_field()
    {
        var manager = NewManager(WasmFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Version.Should().Be(Registered);
        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Contain("webhookUrl");
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
        manager.GetHealth(_instanceId).Status.Should().Be(PluginHealthStatus.Faulted);
        manager.GetHealth(_instanceId).Message.Should().Contain("webhookUrl");
        Occurrences().Should().ContainSingle().Which.Key.Version.Should().Be(Registered);
        await _hostServices.DidNotReceive().CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_wasm_start_with_a_blank_required_field_is_refused()
    {
        await SaveConfig(("webhookUrl", "  "));
        var manager = NewManager(WasmFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Version.Should().Be(Registered);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task A_wasm_start_with_its_required_fields_set_starts()
    {
        await SaveConfig(("webhookUrl", "https://example.test/hook"));
        var manager = NewManager(WasmFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
    }

    [Fact]
    public async Task A_wasm_start_with_an_import_recorded_sensitive_name_withholds_that_field_from_the_guest()
    {
        _db.PluginInstances.Single(pi => pi.Id == _instanceId)
            .SetSensitiveFieldNamesJson("[\"archivedSecret\"]", DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync();
        await SaveConfig(("archivedSecret", "must-not-reach-guest"));
        var manager = NewManager(WasmFactory(RequiredFieldWithDefault));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        _guestOptions!.SensitiveConfigKeys.Should().Contain("archivedSecret");
        ExtismWasmRuntime.BuildGuestConfig(_guestOptions.Config, _guestOptions.SensitiveConfigKeys)
            .Should().NotContainKey("archivedSecret").And.ContainKey("webhookUrl");
    }

    [Fact]
    public async Task A_start_migrates_sensitive_plaintext_before_the_factory_receives_it()
    {
        const string secret = "manager-boundary-sensitive-value";
        var apiKey = new PluginConfigField("apiKey", "API key", PluginConfigFieldType.Password,
            false, true, null, null);
        await SaveConfig(("apiKey", secret));
        var manager = NewManager(WasmFactory(RequiredFieldWithDefault, apiKey));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        _db.ChangeTracker.Clear();
        var row = await _db.IntegrationSettings.AsNoTracking()
            .SingleAsync(setting => setting.IntegrationKey == _instanceId.ToString("N"));
        row.ValueJson.Should().NotContain(secret).And.Contain("enc:");
        (await StoredConfigAsync())["apiKey"].Should().Be(secret);
        ExtismWasmRuntime.BuildGuestConfig(_guestOptions!.Config, _guestOptions.SensitiveConfigKeys)
            .Should().NotContainKey("apiKey");
    }

    [Fact]
    public async Task A_wasm_start_withholds_a_stored_encrypted_field_the_schema_and_the_record_do_not_name()
    {
        var store = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            _db, TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
        await store.SaveInstanceConfigAsync(_instanceId,
            new Dictionary<string, string> { ["storedSecret"] = "must-not-reach-guest" }, ["storedSecret"], DateTimeOffset.UtcNow);
        var manager = NewManager(WasmFactory(RequiredFieldWithDefault));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        ExtismWasmRuntime.BuildGuestConfig(_guestOptions!.Config, _guestOptions.SensitiveConfigKeys)
            .Should().NotContainKey("storedSecret").And.ContainKey("webhookUrl");
    }

    [Fact]
    public async Task A_wasm_start_with_an_unreadable_secret_raises_a_field_specific_repair_issue_and_refuses()
    {
        const string unreadableValue = "diagnostic-must-not-contain-this-value";
        var foreignStore = Reeve.Infrastructure.IntegrationTests.IntegrationSettingsStoreTestFactory.Create(
            _db, new EphemeralDataProtectionProvider(), NullLogger<IntegrationSettingsStore>.Instance);
        await foreignStore.SaveInstanceConfigAsync(_instanceId,
            new Dictionary<string, string> { ["apiKey"] = unreadableValue }, ["apiKey"], DateTimeOffset.UtcNow);
        var apiKey = new PluginConfigField("apiKey", "API key", PluginConfigFieldType.Password,
            false, true, null, null);
        var manager = NewManager(WasmFactory(RequiredFieldWithDefault, apiKey));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failure = result.Should().BeOfType<CallResult.Failed>().Which;
        failure.Reason.Should().Contain(_instanceId.ToString()).And.Contain("apiKey").And.NotContain(unreadableValue);
        var issue = await _db.AlertRows.AsNoTracking().SingleAsync(row => row.PluginInstanceId == _instanceId
            && row.Kind == "plugin.secret_unreadable");
        issue.Message.Should().Contain(_instanceId.ToString()).And.Contain("apiKey").And.NotContain(unreadableValue);
        manager.IsInstanceRunning(_instanceId).Should().BeFalse();
    }

    [Fact]
    public async Task A_native_start_is_not_checked_for_required_fields()
    {
        var manager = NewManager(new RequiredFieldNativeFactory());

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
    }

    [Fact]
    public async Task A_wasm_start_fills_a_missing_required_field_from_its_declared_default_and_starts()
    {
        var manager = NewManager(WasmFactory(RequiredFieldWithDefault));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        manager.IsInstanceRunning(_instanceId).Should().BeTrue();
        manager.GetHealth(_instanceId).Status.Should().NotBe(PluginHealthStatus.Faulted);
        (await StoredConfigAsync()).Should().NotContainKey("webhookUrl");
        _guestOptions!.Config!["webhookUrl"].Should().Be(
            "https://default.test/hook", "the guest is handed the filled config, not only the check");
    }

    [Fact]
    public async Task A_wasm_start_fills_a_blank_required_field_from_its_declared_default_and_starts()
    {
        await SaveConfig(("webhookUrl", "  "));
        var manager = NewManager(WasmFactory(RequiredFieldWithDefault));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().Be(new CallResult.Ok(Registered));
        _guestOptions!.Config!["webhookUrl"].Should().Be(
            "https://default.test/hook", "the guest is handed the filled config, not only the check");
        (await StoredConfigAsync()).GetValueOrDefault("webhookUrl").Should().NotBe(
            "https://default.test/hook", "the fill reaches the guest only, never the store");
    }

    [Fact]
    public async Task A_required_field_without_a_default_still_refuses_beside_one_that_has_a_default()
    {
        var manager = NewManager(WasmFactory(RequiredFieldWithDefault, RequiredApiKey));

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        var failed = result.Should().BeOfType<CallResult.Failed>().Which;
        failed.Version.Should().Be(Registered);
        failed.Reason.Should().Contain("apiKey");
        failed.Reason.Should().NotContain("webhookUrl");
    }

    [Fact]
    public async Task A_repeated_refusal_logs_one_warning_and_coalesces_into_one_occurrence()
    {
        var logger = new CapturingLogger();
        var manager = NewManager(WasmFactory(), logger: logger);

        var first = await manager.StartInstanceWithResultAsync(_instanceId, default);
        var second = await manager.StartInstanceWithResultAsync(_instanceId, default);

        first.Should().BeOfType<CallResult.Failed>();
        second.Should().BeOfType<CallResult.Failed>();
        logger.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("webhookUrl"))
            .Should().HaveCount(1, "the second refusal of the same message is a debug repeat");
        logger.Entries.Where(e => e.Level == LogLevel.Debug && e.Message.Contains("webhookUrl"))
            .Should().NotBeEmpty();
        Occurrences().Should().ContainSingle().Which.Count.Should().Be(2);
    }

    [Fact]
    public async Task A_refusal_after_a_different_fault_logs_a_warning_again()
    {
        await SaveConfig(("webhookUrl", "https://example.test/hook"));
        _hostServices.CreateAsync(Arg.Any<PluginHostServicesContext>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("host services broke"));
        var logger = new CapturingLogger();
        var manager = NewManager(WasmFactory(), logger: logger);
        await manager.StartInstanceWithResultAsync(_instanceId, default);

        await SaveConfig();
        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Failed>().Which.Reason.Should().Contain("webhookUrl");
        logger.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("webhookUrl"))
            .Should().NotBeEmpty("the previous fault said something else");
    }

    private sealed class CapturingLogger : ILogger<PluginInstanceManager>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class RequiredFieldNativeFactory : IPluginFactory
    {
        public string PluginTypeId => TypeId;

        public string DisplayName => "Native required-field fixture";

        public string Description => "Fixture";

        public PluginCategory Category => PluginCategory.Input;

        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [RequiredField];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host) =>
            new StubPlugin();
    }
}

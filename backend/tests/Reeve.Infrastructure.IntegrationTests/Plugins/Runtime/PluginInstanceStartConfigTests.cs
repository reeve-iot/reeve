using AwesomeAssertions;
using CmdScale.EntityFrameworkCore.TimescaleDB;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Auditing;
using Reeve.Application.Secrets;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Reeve.Tests.Shared;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceStartConfigTests : IDisposable
{
    private const string TypeId = "acme.driver";
    private const string Reference = "ref:vault:app/key#value";

    private readonly string _databaseName = "plugin_start_config_" + Guid.NewGuid().ToString("N");
    private readonly Guid _instanceId = Guid.NewGuid();
    private readonly ISecretResolver _resolver = Substitute.For<ISecretResolver>();
    private readonly ReeveDbContext _db;
    private readonly ServiceProvider _services;
    private readonly PluginInstanceManager _manager;

    public PluginInstanceStartConfigTests()
    {
        _db = TestDbContextFactory.Create(_databaseName);
        _db.PluginInstances.Add(new PluginInstance(_instanceId, TypeId, "Instance", true, DateTimeOffset.UtcNow));
        _db.SaveChanges();
        _resolver.ResolveAsync("vault:app/key#value", Arg.Any<CancellationToken>()).Returns(new SecretValue("resolved"));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<ReeveDbContext>(options => options
            .UseNpgsql(TestDbContextFactory.ConnectionStringForTestDatabase(_databaseName))
            .UseTimescaleDb());
        services.AddSingleton(TestDbContextFactory.DataProtectionProvider);
        services.AddSingleton(_resolver);
        services.AddAlertStore();
        services.AddScoped<PluginSensitiveConfigMigrator>();
        services.AddScoped(_ => Substitute.For<IAuditWriter>());
        services.AddScoped(provider => Store(provider.GetRequiredService<ReeveDbContext>(), TestDbContextFactory.DataProtectionProvider));
        _services = services.BuildServiceProvider();
        _manager = TestPluginInstanceManagers.Build(scopes: _services.GetRequiredService<IServiceScopeFactory>());
    }

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }

    [Fact]
    public async Task Sensitive_plaintext_is_encrypted_in_the_database_and_reaches_the_plugin_readable()
    {
        const string secret = "manager-boundary-sensitive-value";
        await Store(_db).SaveInstanceConfigAsync(
            _instanceId, new Dictionary<string, string> { ["apiKey"] = secret }, null, DateTimeOffset.UtcNow);

        var read = await ReadAsync(Field("apiKey", sensitive: true));

        read.Config.Should().ContainKey("apiKey").WhoseValue.Should().Be(secret);
        var row = await _db.IntegrationSettings.AsNoTracking()
            .SingleAsync(setting => setting.IntegrationKey == _instanceId.ToString("N"));
        row.ValueJson.Should().NotContain(secret).And.Contain("enc:");
    }

    [Fact]
    public async Task An_unreadable_secret_refuses_the_start_and_raises_a_repair_issue_that_names_the_field_and_not_the_value()
    {
        const string unreadableValue = "diagnostic-must-not-contain-this-value";
        await Store(_db, new EphemeralDataProtectionProvider()).SaveInstanceConfigAsync(
            _instanceId, new Dictionary<string, string> { ["apiKey"] = unreadableValue }, ["apiKey"], DateTimeOffset.UtcNow);
        var read = await ReadAsync(Field("apiKey", sensitive: true));

        var refusal = await PluginInstanceStartInputs.RefuseUnreadableSecretsAsync(
            _instanceId, read.Read.UnreadableFields, _manager.CreateIssueRegistry(_instanceId, TypeId), CancellationToken.None);

        refusal.Should().Contain(_instanceId.ToString()).And.Contain("apiKey").And.NotContain(unreadableValue);
        var issue = await _db.AlertRows.AsNoTracking().SingleAsync(row => row.PluginInstanceId == _instanceId
            && row.Kind == "plugin.secret_unreadable");
        issue.Message.Should().Contain(_instanceId.ToString()).And.Contain("apiKey").And.NotContain(unreadableValue);
    }

    [Fact]
    public async Task A_reference_in_a_field_only_the_schema_marks_sensitive_is_resolved()
    {
        await Store(_db).SaveRawInstanceConfigAsync(
            _instanceId, new Dictionary<string, string> { ["token"] = Reference }, [], DateTimeOffset.UtcNow);

        var read = await ReadAsync(Field("token", sensitive: true));

        read.Config["token"].Should().Be("resolved");
    }

    [Fact]
    public async Task A_reference_in_a_recorded_field_the_schema_marks_ordinary_is_refused_and_never_resolved()
    {
        _db.PluginInstances.Single(instance => instance.Id == _instanceId)
            .SetSensitiveFieldNamesJson("[\"host\"]", DateTimeOffset.UtcNow);
        await _db.SaveChangesAsync();
        await Store(_db).SaveRawInstanceConfigAsync(
            _instanceId, new Dictionary<string, string> { ["host"] = Reference }, [], DateTimeOffset.UtcNow);

        var read = () => ReadAsync(Field("host", sensitive: false));

        await read.Should().ThrowAsync<SecretProviderException>();
        await _resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!, default);
    }

    private static PluginConfigField Field(string name, bool sensitive) =>
        new(name, name, PluginConfigFieldType.Text, false, sensitive, null, null);

    private Task<PluginInstanceConfig> ReadAsync(PluginConfigField field)
    {
        var factory = Substitute.For<IPluginFactory>();
        factory.ConfigurationSchema.Returns([field]);
        return new PluginInstanceConfigReader(_manager, _instanceId, TypeId)
            .ReadAsync(factory, field.Sensitive ? [field.Name] : [], CancellationToken.None);
    }

    private static IntegrationSettingsStore Store(ReeveDbContext db, IDataProtectionProvider? protection = null) =>
        IntegrationSettingsStoreTestFactory.Create(
            db, protection ?? TestDbContextFactory.DataProtectionProvider, NullLogger<IntegrationSettingsStore>.Instance);
}

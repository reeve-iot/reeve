using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Integrations;
using Reeve.Infrastructure.Plugins.Runtime;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.Runtime;

[Collection("InfrastructureIntegration")]
public sealed class PluginInstanceSecretReferenceStartTests : PluginInstanceManagerExitTestBase
{
    private const string Reference = "ref:vault:app/key#value";
    private readonly ISecretResolver _resolver = Substitute.For<ISecretResolver>();

    public PluginInstanceSecretReferenceStartTests() =>
        _resolver.ResolveAsync("vault:app/key#value", Arg.Any<CancellationToken>()).Returns(new SecretValue("resolved"));

    protected override IServiceScopeFactory ScopeFactory(IServiceCollection services)
    {
        services.AddSingleton(_resolver);
        return base.ScopeFactory(services);
    }

    private sealed class SchemaFactory(params PluginConfigField[] schema) : IPluginFactory
    {
        public IReadOnlyDictionary<string, string>? Created { get; private set; }
        public string PluginTypeId => TypeId;
        public string DisplayName => "Schema";
        public string Description => "Declares a schema and records the config it was created with.";
        public PluginCategory Category => PluginCategory.Input;
        public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => schema;
        public IReadOnlyList<string> RequestedPermissions => [];

        public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices host)
        {
            Created = config;
            return new StubPlugin();
        }
    }

    private async Task SeedConfigAsync(Dictionary<string, string> config, string? recordedNamesJson = null)
    {
        if (recordedNamesJson is not null)
        {
            _db.PluginInstances.Single(instance => instance.Id == _instanceId).SetSensitiveFieldNamesJson(recordedNamesJson, DateTimeOffset.UtcNow);
            await _db.SaveChangesAsync();
        }
        var store = IntegrationSettingsStoreTestFactory.Create(_db, TestDbContextFactory.DataProtectionProvider,
            NullLogger<IntegrationSettingsStore>.Instance);
        await store.SaveRawInstanceConfigAsync(_instanceId, config, [], DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task A_reference_in_a_field_only_the_schema_marks_sensitive_is_resolved_before_create()
    {
        var factory = new SchemaFactory(new PluginConfigField("token", "Token", PluginConfigFieldType.Text, false, true, null, null));
        await SeedConfigAsync(new() { ["token"] = Reference });
        var manager = NewManager(factory);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().BeOfType<CallResult.Ok>();
        factory.Created!["token"].Should().Be("resolved");
    }

    [Fact]
    public async Task A_reference_in_a_recorded_field_the_schema_marks_ordinary_is_refused_and_nothing_is_created()
    {
        var factory = new SchemaFactory(new PluginConfigField("host", "Host", PluginConfigFieldType.Text, false, false, null, null));
        await SeedConfigAsync(new() { ["host"] = Reference }, recordedNamesJson: "[\"host\"]");
        var manager = NewManager(factory);

        var result = await manager.StartInstanceWithResultAsync(_instanceId, default);

        result.Should().NotBeOfType<CallResult.Ok>();
        factory.Created.Should().BeNull("a loaded schema overrides the record, so the reference is never resolved");
        await _resolver.DidNotReceiveWithAnyArgs().ResolveAsync(default!, default);
    }
}

using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Repairs;

namespace PluginWithHostSerializedTypes;

public sealed record PairingAttempt(string Transport, int Retries);

public sealed record PairingAudit(string Vendor, PairingAttempt Attempt, IReadOnlyList<string> Tags);

public sealed record PairingFault(string Reason, int Code);

public sealed class HostSerializedTypesRegistration : IPluginRegistration
{
    public IReadOnlyCollection<IPluginFactory> GetPluginFactories() => [new HostSerializedTypesFactory()];
}

public sealed class HostSerializedTypesFactory : IPluginFactory
{
    public string PluginTypeId => "lazy-dependency";
    public string DisplayName => "Host Serialized Types";
    public string Description => "Fixture";
    public PluginCategory Category => PluginCategory.Output;
    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema => [];

    public IReevePlugin Create(Guid instanceId, IReadOnlyDictionary<string, string> config, IPluginHostServices hostServices) =>
        new HostSerializedTypesPlugin(hostServices);
}

public sealed class HostSerializedTypesPlugin(IPluginHostServices hostServices) : IReevePlugin
{
    public const string AuditVendor = "fixture-vendor";
    public const string FaultReason = "fixture-reason";
    public const string FailsStartWhenGranted = "fixture.fail-start";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await hostServices.AuditSink.WriteAsync(
            "paired",
            "FixtureDevice",
            metadata: new PairingAudit(AuditVendor, new PairingAttempt("ble", 2), ["x", "y"]),
            cancellationToken: cancellationToken);
        await hostServices.AuditSink.WriteAsync(
            "paired-anonymous",
            "FixtureDevice",
            metadata: new { vendor = AuditVendor, attempt = new { transport = "ble" } },
            cancellationToken: cancellationToken);
        await hostServices.IssueRegistry.RaiseIssueAsync(
            "pairing-failed",
            IssueSeverity.Warning,
            "Pairing failed.",
            metadata: new Dictionary<string, object?> { ["fault"] = new PairingFault(FaultReason, 7) },
            cancellationToken: cancellationToken);
        if (hostServices.GrantedPermissions.Contains(FailsStartWhenGranted))
            throw new InvalidOperationException("The fixture was told to fail its start.");
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public PluginHealthReport GetHealth() => throw new NotSupportedException("Fixture only.");
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

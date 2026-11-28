using Reeve.Domain.Entities;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Tests.Shared.Fakes;

internal sealed class FakePluginInstallationRecords : IPluginInstallationRecords
{
    private readonly List<PluginInstallation> rows = [];
    private readonly Lock gate = new();

    public Func<Exception>? Fault { get; set; }

    public int Reads { get; private set; }

    public PluginInstallation Add(string pluginTypeId, string installedVersion = "1.0.0", Guid? repositoryId = null)
    {
        var installation = new PluginInstallation(
            repositoryId ?? Guid.NewGuid(), pluginTypeId, installedVersion, Guid.Empty, DateTimeOffset.UnixEpoch);
        lock (gate)
        {
            rows.Add(installation);
        }

        return installation;
    }

    public void Clear()
    {
        lock (gate)
            rows.Clear();
    }

    public PluginInstallation AddStoredAs(string storedPluginTypeId, string installedVersion = "1.0.0")
    {
        var installation = Add(storedPluginTypeId.Trim(), installedVersion);
        typeof(PluginInstallation).GetProperty(nameof(PluginInstallation.PluginTypeId))!
            .SetValue(installation, storedPluginTypeId);
        return installation;
    }

    public Task<IReadOnlyList<PluginInstallation>> ReadAllAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            Reads++;
        }

        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<IReadOnlyList<PluginInstallation>>(cancellationToken);
        if (Fault is { } fault)
            return Task.FromException<IReadOnlyList<PluginInstallation>>(fault());

        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<PluginInstallation>>([.. rows]);
        }
    }
}

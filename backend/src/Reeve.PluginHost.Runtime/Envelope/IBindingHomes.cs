namespace Reeve.PluginHost.Envelope;

internal interface IBindingHomes
{
    IDisposable Lend(Guid bindingId, string homeReplicaId, string? incarnation);

    Task<BindingHome?> HomeAsync(Guid bindingId, CancellationToken cancellationToken);
}

internal sealed record BindingHome(string ReplicaId, string? Incarnation);

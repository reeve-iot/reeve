namespace Reeve.PluginHost.Facade;

internal sealed record HostCallIdentity(Guid SubjectId, Guid BindingId, string Owner, bool ForInstance);

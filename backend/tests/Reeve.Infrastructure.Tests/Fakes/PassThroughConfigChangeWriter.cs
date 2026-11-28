using Reeve.Cluster;
using Reeve.Infrastructure.Cluster;

namespace Reeve.Infrastructure.Tests.Fakes;

internal sealed class PassThroughConfigChangeWriter : IConfigChangeWriter
{
    public Task WriteAsync(IReadOnlyCollection<ChangeEntry> entries, Func<Task> write, CancellationToken cancellationToken) => write();
}

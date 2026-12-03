namespace Reeve.Infrastructure.Devices;

internal interface IAsyncSourceRemovalDescriber
{
    Task<string?> DescribeAsync(string sourceId, CancellationToken cancellationToken);
}

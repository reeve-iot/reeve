using Reeve.Application.Generations;

namespace Reeve.Infrastructure.Configuration.Live;

public interface IConfigSnapshot
{
    ConfigGroup Group { get; }

    ConfigSnapshotStatus Status { get; }

    Task ReloadAsync(CancellationToken cancellationToken);

    Task ReloadAsync(IReadOnlySet<Type>? changed, CancellationToken cancellationToken);
}

public sealed record ConfigSnapshotStatus(bool IsLoaded, int FailedLoads, DateTimeOffset? FailingSinceUtc, string? Error)
{
    public bool IsFailing => FailedLoads >= 2;

    public bool IsUndecided => FailedLoads == 1;
}

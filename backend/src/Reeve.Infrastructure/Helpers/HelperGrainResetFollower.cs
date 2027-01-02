using Reeve.Api.Contracts.Changes;
using Reeve.Infrastructure.Changes;

namespace Reeve.Infrastructure.Helpers;

internal sealed class HelperGrainResetFollower(Func<ILiveHelperValues> values) : IWriterChangeFollower
{
    public IReadOnlySet<ChangeKind> Kinds { get; } = new HashSet<ChangeKind> { ChangeKind.LiveHelper };

    public Task ApplyAsync(IReadOnlyList<Change> changes, CancellationToken ct)
    {
        var helpers = changes.Select(change => change.Id).OfType<Guid>().Distinct().ToArray();
        return helpers.Length == 0 ? Task.CompletedTask : values().ResetAsync(helpers);
    }
}

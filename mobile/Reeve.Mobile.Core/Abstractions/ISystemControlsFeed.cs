using System.Diagnostics.CodeAnalysis;
using Reeve.Mobile.Core.Android;

namespace Reeve.Mobile.Core.Abstractions;

public interface ISystemControlsFeed
{
    Task<IReadOnlyList<SystemControlDescriptor>> LoadAllAsync(CancellationToken cancellationToken = default);

    IDisposable Subscribe(
        IReadOnlyCollection<string> controlIds,
        Action<IReadOnlyList<SystemControlDescriptor>> onNext,
        Action<Exception> onError);

    void RereadAfterCommand();

    bool TryGetPublished(string controlId, [MaybeNullWhen(false)] out SystemControlDescriptor descriptor);

    Task<bool> IsCriticalAsync(string controlId, string capabilityKey, CancellationToken cancellationToken = default);
}

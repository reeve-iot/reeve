using System.Security.Cryptography;
using System.Text;

namespace Reeve.Application.Authentication;

public enum HubCredentialKind { Session, PersonalAccessToken }
public sealed record HubCredential(Guid UserId, HubCredentialKind Kind, string Id);
public sealed record HubRevocationHint(HubCredentialKind? Kind, string? CredentialId, Guid? UserId, IReadOnlyList<string>? CredentialIds = null)
{
    public static HubRevocationHint ForCredential(HubCredentialKind kind, string credentialId) =>
        new(kind, kind == HubCredentialKind.Session ? SessionCredentialFingerprint.Create(credentialId) : credentialId, null);

    public static HubRevocationHint ForCredentials(HubCredentialKind kind, IReadOnlyCollection<string> credentialIds) =>
        new(kind, null, null, credentialIds.Select(id => kind == HubCredentialKind.Session ? SessionCredentialFingerprint.Create(id) : id).ToArray());
}

public static class SessionCredentialFingerprint
{
    public static string Create(string sessionId) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sessionId))).ToLowerInvariant();
}

public interface IHubCredentialRevocationNotifier
{
    Task RevokeCredentialAsync(HubCredentialKind kind, string credentialIdOrRawSessionId, CancellationToken cancellationToken = default);
    Task RevokeCredentialsAsync(HubCredentialKind kind, IReadOnlyCollection<string> credentialIdsOrRawSessionIds, CancellationToken cancellationToken = default);
    Task RevokeSessionAsync(string sessionKey, CancellationToken cancellationToken = default);
    Task RevokeUserAsync(Guid userId, CancellationToken cancellationToken = default);
}

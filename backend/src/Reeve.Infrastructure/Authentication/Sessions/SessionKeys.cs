using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication.Sessions;

public static class SessionKeys
{
    public static string Of(string rawSessionId) => SessionCredentialFingerprint.Create(rawSessionId);
}

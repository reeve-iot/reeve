namespace Reeve.Mobile.Core.Abstractions;

public sealed record SessionIdentity(string BaseUrl, Guid UserId);

public static class SessionIdentities
{
    public static SessionIdentity? Identity(this ISessionService session) =>
        session.CurrentUser is { } user ? new SessionIdentity(session.BaseUrl, user.Id) : null;

    public static bool MayShowCopyOf(this ISessionService session, SessionIdentity owner) => session.Standing switch
    {
        SessionStanding.SignedIn => session.Identity() == owner,
        SessionStanding.Unconfirmed => session.BaseUrl == owner.BaseUrl,
        _ => false,
    };
}

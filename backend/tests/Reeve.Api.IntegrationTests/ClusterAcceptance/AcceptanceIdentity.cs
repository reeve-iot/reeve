namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal static class AcceptanceIdentity
{
    public static void Set(Guid user) => TestAuthHandler.UserId = user;
}

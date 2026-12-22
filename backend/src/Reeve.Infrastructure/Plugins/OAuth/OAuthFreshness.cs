using Orleans;

namespace Reeve.Infrastructure.Plugins.OAuth;

[GenerateSerializer, Immutable, Alias("reeve.oauth.OAuthFreshness")]
public abstract record OAuthFreshness
{
    private OAuthFreshness()
    {
    }

    [GenerateSerializer, Immutable, Alias("reeve.oauth.OAuthFreshness.Fresh")]
    public sealed record Fresh : OAuthFreshness;

    [GenerateSerializer, Immutable, Alias("reeve.oauth.OAuthFreshness.ProviderUnreachable")]
    public sealed record ProviderUnreachable : OAuthFreshness;

    [GenerateSerializer, Immutable, Alias("reeve.oauth.OAuthFreshness.Refused")]
    public sealed record Refused([property: Id(0)] string Reason) : OAuthFreshness;

    [GenerateSerializer, Immutable, Alias("reeve.oauth.OAuthFreshness.SignInRequired")]
    public sealed record SignInRequired : OAuthFreshness;

    [GenerateSerializer, Immutable, Alias("reeve.oauth.OAuthFreshness.InstanceNotRunning")]
    public sealed record InstanceNotRunning : OAuthFreshness;
}

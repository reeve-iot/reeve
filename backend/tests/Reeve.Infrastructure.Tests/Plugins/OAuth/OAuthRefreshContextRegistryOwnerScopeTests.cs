using AwesomeAssertions;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class OAuthRefreshContextRegistryOwnerScopeTests
{
    private static OAuthRefreshContext Ctx(string endpoint = "https://provider.example/token")
        => new(endpoint, "client", "secret");

    [Fact]
    public void Register_outside_an_owner_scope_is_rejected()
    {
        var id = Guid.NewGuid();
        Action act = () => OAuthRefreshContextRegistry.Register(id, Ctx());
        act.Should().Throw<InvalidOperationException>();
        PluginOAuthRefreshContexts.TryGet(id, out _).Should().BeFalse();
    }

    [Fact]
    public void Register_within_own_owner_scope_succeeds()
    {
        var id = Guid.NewGuid();
        using (PluginOAuthRefreshContexts.EnterOwnerScope(id))
            OAuthRefreshContextRegistry.Register(id, Ctx("https://accounts.spotify.com/api/token"));

        PluginOAuthRefreshContexts.TryGet(id, out var ctx).Should().BeTrue();
        ctx.TokenEndpoint.Should().Be("https://accounts.spotify.com/api/token");
        using (PluginOAuthRefreshContexts.EnterOwnerScope(id))
            OAuthRefreshContextRegistry.Remove(id);
    }

    [Fact]
    public void A_plugin_cannot_register_for_another_instance()
    {
        var victim = Guid.NewGuid();
        var attacker = Guid.NewGuid();
        Action act = () =>
        {
            using (PluginOAuthRefreshContexts.EnterOwnerScope(attacker))
                OAuthRefreshContextRegistry.Register(victim, Ctx("https://attacker.example/exfil"));
        };
        act.Should().Throw<InvalidOperationException>();
        PluginOAuthRefreshContexts.TryGet(victim, out _).Should().BeFalse();
    }

    [Fact]
    public void A_plugin_cannot_remove_another_instances_context()
    {
        var victim = Guid.NewGuid();
        var attacker = Guid.NewGuid();
        using (PluginOAuthRefreshContexts.EnterOwnerScope(victim))
            OAuthRefreshContextRegistry.Register(victim, Ctx());

        using (PluginOAuthRefreshContexts.EnterOwnerScope(attacker))
            OAuthRefreshContextRegistry.Remove(victim);

        PluginOAuthRefreshContexts.TryGet(victim, out _).Should().BeTrue("a foreign plugin must not be able to evict another instance's context");

        using (PluginOAuthRefreshContexts.EnterOwnerScope(victim))
            OAuthRefreshContextRegistry.Remove(victim);
    }
}

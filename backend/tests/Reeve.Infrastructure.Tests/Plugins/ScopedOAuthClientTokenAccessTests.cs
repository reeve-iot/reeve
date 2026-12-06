using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ScopedOAuthClientTokenAccessTests
{
    private static readonly Guid SpotifyInstance = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TeslaInstance = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private sealed class StubTokenStore : IPluginOAuthClientTokenStore
    {
        public Task SaveAsync(Guid pluginInstanceId, OAuthClientTokenSet tokens, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task DeleteAsync(Guid pluginInstanceId, CancellationToken cancellationToken) => Task.CompletedTask;
        public async IAsyncEnumerable<(Guid PluginInstanceId, OAuthClientTokenSet Tokens)> ListAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<OAuthClientTokenSet?> GetAsync(Guid pluginInstanceId, CancellationToken cancellationToken) =>
            Task.FromResult<OAuthClientTokenSet?>(
                new OAuthClientTokenSet($"token-for-{pluginInstanceId}", "refresh", DateTimeOffset.UtcNow.AddHours(1), "scope"));
    }

    private static ServiceProvider BuildProvider()
    {
        var dbName = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddSingleton<IPluginOAuthClientTokenStore, StubTokenStore>();
        var sp = services.BuildServiceProvider();

        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginInstances.Add(new PluginInstance(SpotifyInstance, "spotify", "Spotify A", true, DateTimeOffset.UtcNow));
        db.PluginInstances.Add(new PluginInstance(TeslaInstance, "tesla", "Tesla A", true, DateTimeOffset.UtcNow));
        db.SaveChanges();
        return sp;
    }

    [Fact]
    public async Task Returns_tokens_for_an_instance_of_the_owning_plugin_type()
    {
        var sp = BuildProvider();
        var sut = new ScopedOAuthClientTokenAccess(sp.GetRequiredService<IServiceScopeFactory>(), "spotify");

        var tokens = await sut.GetAsync(SpotifyInstance, CancellationToken.None);

        tokens.Should().NotBeNull();
        tokens!.AccessToken.Should().Be($"token-for-{SpotifyInstance}");
    }

    [Fact]
    public async Task Denies_an_instance_belonging_to_another_plugin_type_even_when_a_token_exists()
    {
        var sp = BuildProvider();
        var sut = new ScopedOAuthClientTokenAccess(sp.GetRequiredService<IServiceScopeFactory>(), "spotify");

        var tokens = await sut.GetAsync(TeslaInstance, CancellationToken.None);

        tokens.Should().BeNull("the ownership gate must deny a foreign plugin type's instance — no cross-vendor token read");
    }

    [Fact]
    public async Task Returns_null_for_an_unknown_instance_id()
    {
        var sp = BuildProvider();
        var sut = new ScopedOAuthClientTokenAccess(sp.GetRequiredService<IServiceScopeFactory>(), "spotify");

        var tokens = await sut.GetAsync(Guid.NewGuid(), CancellationToken.None);

        tokens.Should().BeNull();
    }
}

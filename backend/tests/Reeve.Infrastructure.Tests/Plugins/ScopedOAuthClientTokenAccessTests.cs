using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Infrastructure.Tests.Plugins;

public sealed class ScopedOAuthClientTokenAccessTests
{
    private static readonly Guid SpotifyInstance = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid TeslaInstance = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly IPluginOAuthGrain grain = Substitute.For<IPluginOAuthGrain>();

    private sealed class StubTokenStore(TimeSpan lifetime) : IPluginOAuthClientTokenStore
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
                new OAuthClientTokenSet($"token-for-{pluginInstanceId}", "refresh", Now + lifetime, "scope"));
    }

    private ServiceProvider BuildProvider(TimeSpan? lifetime = null)
    {
        var dbName = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddDbContext<ReeveDbContext>(o => o
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddSingleton<IPluginOAuthClientTokenStore>(new StubTokenStore(lifetime ?? TimeSpan.FromHours(1)));
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(Now));
        services.AddSingleton(Options.Create(new PluginOAuthOptions()));
        var cluster = Substitute.For<IBackendCluster>();
        cluster.Grains.GetGrain<IPluginOAuthGrain>(SpotifyInstance).Returns(grain);
        services.AddSingleton(cluster);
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
        await grain.DidNotReceiveWithAnyArgs().EnsureFreshAsync();
    }

    public static TheoryData<OAuthFreshness> Unrefreshed =>
    [
        new OAuthFreshness.ProviderUnreachable(),
        new OAuthFreshness.Refused("invalid_client"),
        new OAuthFreshness.InstanceNotRunning(),
    ];

    [Theory]
    [MemberData(nameof(Unrefreshed))]
    public async Task A_token_that_was_not_refreshed_is_returned_until_it_expires_and_refused_after(OAuthFreshness freshness)
    {
        grain.EnsureFreshAsync().Returns(freshness);
        var valid = new ScopedOAuthClientTokenAccess(BuildProvider(TimeSpan.FromSeconds(1)).GetRequiredService<IServiceScopeFactory>(), "spotify");
        var expired = new ScopedOAuthClientTokenAccess(BuildProvider(TimeSpan.Zero).GetRequiredService<IServiceScopeFactory>(), "spotify");

        var tokens = await valid.GetAsync(SpotifyInstance, CancellationToken.None);
        var refused = () => expired.GetAsync(SpotifyInstance, CancellationToken.None);

        tokens.Should().NotBeNull();
        await refused.Should().ThrowExactlyAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_grain_that_does_not_answer_in_time_counts_as_an_unreachable_provider()
    {
        grain.EnsureFreshAsync().Returns(Task.FromException<OAuthFreshness>(new TimeoutException()));
        var valid = new ScopedOAuthClientTokenAccess(BuildProvider(TimeSpan.FromSeconds(1)).GetRequiredService<IServiceScopeFactory>(), "spotify");
        var expired = new ScopedOAuthClientTokenAccess(BuildProvider(TimeSpan.Zero).GetRequiredService<IServiceScopeFactory>(), "spotify");

        var tokens = await valid.GetAsync(SpotifyInstance, CancellationToken.None);
        var refused = () => expired.GetAsync(SpotifyInstance, CancellationToken.None);

        tokens.Should().NotBeNull();
        (await refused.Should().ThrowExactlyAsync<InvalidOperationException>()).WithMessage("The provider cannot be reached*");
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

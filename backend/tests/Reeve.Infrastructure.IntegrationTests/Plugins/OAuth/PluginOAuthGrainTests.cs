using System.Net;
using AwesomeAssertions;
using Reeve.Infrastructure.IntegrationTests.BackendCluster;
using Reeve.Infrastructure.Plugins.OAuth;

namespace Reeve.Infrastructure.IntegrationTests.Plugins.OAuth;

[Collection("InfrastructureIntegration")]
public sealed class PluginOAuthGrainTests : IAsyncLifetime
{
    private PluginSignInRig rig = null!;
    private BackendTestCluster cluster = null!;

    public async ValueTask InitializeAsync()
    {
        rig = await PluginSignInRig.CreateAsync();
        cluster = await BackendTestCluster.StartAsync(2, new SiloSetup { Services = rig.Register, GrainAssemblies = [typeof(PluginOAuthGrain).Assembly] });
    }

    public async ValueTask DisposeAsync()
    {
        await cluster.DisposeAsync();
        await rig.DisposeAsync();
    }

    [Fact]
    public async Task A_plugin_that_asks_at_two_replicas_at_once_spends_the_refresh_token_once_and_gets_the_new_token_at_both()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(-1));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Answer = async () =>
        {
            asked.TrySetResult();
            await release.Task;
            return ScriptedTokenEndpoint.Json(HttpStatusCode.OK, """{"access_token":"access-2","refresh_token":"refresh-2","expires_in":3600}""");
        };

        var first = rig.TokenForThePluginAsync(cluster.Silos[0].Main);
        await asked.Task;
        var second = rig.TokenForThePluginAsync(cluster.Silos[1].Main);
        release.SetResult();
        var tokens = await Task.WhenAll(first, second);

        tokens.Should().OnlyContain(token => token!.AccessToken == "access-2");
        rig.Provider.Requests.Should().Be(1);
    }

    [Fact]
    public async Task The_provider_s_refusal_crosses_the_replicas_with_its_reason_and_no_token()
    {
        await rig.SignInAsync("access-1", "refresh-1", TimeSpan.FromMinutes(-1));
        rig.Provider.Answers(HttpStatusCode.Unauthorized, """{"error":"invalid_client","error_description":"refresh-1 access-1"}""");

        var answers = await Task.WhenAll(cluster.Silos.Select(silo => silo.Grains.GetGrain<IPluginOAuthGrain>(rig.InstanceId).EnsureFreshAsync()));

        answers.Should().AllBeEquivalentTo(new OAuthFreshness.Refused("invalid_client"));
        answers.Select(answer => answer.ToString()).Should().NotContainMatch("*access-1*").And.NotContainMatch("*refresh-1*").And.NotContainMatch($"*{PluginSignInRig.ClientSecret}*");
    }
}

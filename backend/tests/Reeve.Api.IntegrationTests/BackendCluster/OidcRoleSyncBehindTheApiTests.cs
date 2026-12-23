using System.Net.Http.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Reeve.Application.Authentication;
using Reeve.Application.Generations;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authentication.OidcRefresh;
using Reeve.Infrastructure.Authentication.Sessions;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.BackendCluster;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Xunit;

namespace Reeve.Api.IntegrationTests.BackendCluster;

[Collection("IntegrationTests")]
public sealed class OidcRoleSyncBehindTheApiTests(ReeveApiFactory factory) : IDisposable
{
    private static readonly TimeSpan Generous = TimeSpan.FromMinutes(1);

    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    [Fact]
    public async Task A_role_withdrawn_at_the_provider_leaves_the_access_state_every_replica_answers_from()
    {
        await factory.ResetDatabaseAsync();
        TestAuthHandler.UserId = await factory.CreateUserAsync($"admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        var providerId = await SaveProviderAsync();
        var userId = await factory.CreateUserAsync($"federated-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        var sessionKey = await SeedSessionAsync(userId, providerId);
        await using var second = ReplicaWithAProviderThatAssertsNoRole();
        var before = CodesOf(second.Services, userId);

        RequestOn(second, sessionKey);
        await ended.Task.WaitAsync(Generous);
        await factory.AwaitAppliedAsync(second.Services);

        CodesOf(second.Services, userId).Should().NotBeEmpty().And.HaveCountLessThan(before.Count);
        CodesOf(factory.Services, userId).Should().BeEquivalentTo(CodesOf(second.Services, userId));
    }

    private static IReadOnlyCollection<string> CodesOf(IServiceProvider services, Guid userId) =>
        services.GetRequiredService<IConfigView<AccessState>>().TryGet()!.RoleCodesOf(userId);

    private static void RequestOn(WebApplicationFactory<Program> replica, string sessionKey)
    {
        var replicas = replica.Services.GetRequiredService<BackendReplicas>();
        RequestContext.Set(IPlacementDirector.PlacementHintKey, replicas.AddressOf(replicas.Self.ReplicaId)!);
        try
        {
            replica.Services.GetRequiredService<IOidcSessionRefresh>().Request(sessionKey);
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    private async Task<Guid> SaveProviderAsync()
    {
        var providerId = Guid.NewGuid();
        using var client = factory.CreateClient();
        var saved = await client.PutAsJsonAsync("/api/integrations/oidc", new UpdateOidcSettingsRequest(true, false,
        [
            new OidcProviderConfigurationRequest(
                providerId,
                "IdP",
                "https://idp.example",
                "https://idp.example/.well-known/openid-configuration",
                "https://idp.example/authorize",
                "https://idp.example/token",
                "client",
                "client-secret",
                "openid",
                "/api/auth/oidc/callback",
                AutoProvisionUsers: false,
                UseIdpRoles: true,
                RolesClaimName: "roles"),
        ]));
        saved.EnsureSuccessStatusCode();
        return providerId;
    }

    private async Task<string> SeedSessionAsync(Guid userId, Guid providerId)
    {
        var key = SessionKeys.Of(Guid.NewGuid().ToString("N"));
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.UserSessions.Add(new UserSession
        {
            Key = key,
            UserId = userId,
            UserName = "federated",
            CreatedAt = now.AddHours(-1),
            ExpiresAt = now.AddDays(1),
            OidcProviderId = providerId,
            IdpRefreshTokenProtected = scope.ServiceProvider.GetRequiredService<SessionTokenProtector>().Protect("refresh-token"),
        });
        await db.SaveChangesAsync();
        return key;
    }

    private WebApplicationFactory<Program> ReplicaWithAProviderThatAssertsNoRole() => factory.WithWebHostBuilder(builder =>
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IOidcBackchannelClient>();
            var provider = Substitute.For<IOidcBackchannelClient>();
            var answer = new OidcRefreshAnswer("id-token", "rotated-token", 3600);
            provider.RefreshTokensAsync(Arg.Any<OidcRefreshRequest>(), Arg.Any<CancellationToken>()).Returns(answer);
            provider.ValidateRefreshAsync(Arg.Any<OidcRefreshRequest>(), answer, Arg.Any<CancellationToken>())
                .Returns(new OidcExchangeResult(new OidcAuthenticatedUser("subject", null, false, null, null, "IdP", []), "rotated-token", null));
            services.AddSingleton(provider);
            services.AddSingleton(new BackendSiloExtension(silo => silo.AddIncomingGrainCallFilter(async call =>
            {
                await call.Invoke();
                if (call.Grain is OidcSessionRefreshGrain)
                {
                    ended.TrySetResult();
                }
            })));
        }));
}

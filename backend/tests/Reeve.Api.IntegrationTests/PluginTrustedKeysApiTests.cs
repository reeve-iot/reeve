using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginTrustedKeysApiTests : IDisposable
{
    private static readonly string Declared = Convert.ToBase64String(Enumerable.Repeat((byte)1, 1952).ToArray());
    private static readonly string Revoked = Convert.ToBase64String(Enumerable.Repeat((byte)2, 1952).ToArray());
    private static readonly string Posted = Convert.ToBase64String(Enumerable.Repeat((byte)0, 1952).ToArray());

    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public PluginTrustedKeysApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose() => TestAuthHandler.UserId = defaultUserId;

    private static void Managed(IWebHostBuilder builder)
    {
        builder.UseSetting("Managed:TrustedKeys:Trusted:0:Key", Declared);
        builder.UseSetting("Managed:TrustedKeys:Trusted:0:Signer", "reeve");
        builder.UseSetting("Managed:TrustedKeys:Revoked:0:Key", Revoked);
    }

    private async Task<Guid> SeedRowAsync()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var row = new TrustedSigningKey(Guid.NewGuid(), Posted, "table", Guid.NewGuid(), DateTimeOffset.UnixEpoch, null);
        db.TrustedSigningKeys.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task AsAdminAsync(string name) =>
        TestAuthHandler.UserId = await factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

    private static async Task AssertFeatureManagedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("errorCode").GetString().Should().Be("feature_managed");
        body.GetProperty("feature").GetString().Should().Be("trusted-keys");
    }

    [Fact]
    public async Task A_managed_list_refuses_trusting_a_key_with_409_feature_managed()
    {
        using var managed = factory.WithWebHostBuilder(Managed);
        var managedClient = managed.CreateClient();
        await AsAdminAsync("keys-trust-admin");

        var response = await managedClient.PostAsJsonAsync("/api/plugins/trusted-keys", new TrustSigningKeyRequest(Posted, "reeve", null));

        await AssertFeatureManagedAsync(response);
    }

    [Fact]
    public async Task A_managed_list_refuses_a_revoke_with_409_feature_managed()
    {
        var rowId = await SeedRowAsync();
        using var managed = factory.WithWebHostBuilder(Managed);
        var managedClient = managed.CreateClient();
        await AsAdminAsync("keys-revoke-admin");

        var response = await managedClient.DeleteAsync($"/api/plugins/trusted-keys/{rowId}");

        await AssertFeatureManagedAsync(response);
    }

    [Fact]
    public async Task A_managed_list_answers_a_caller_without_the_permission_with_403_not_409()
    {
        using var managed = factory.WithWebHostBuilder(Managed);
        var managedClient = managed.CreateClient();
        TestAuthHandler.UserId = await factory.CreateUserAsync("keys-guest", SeedIds.GuestRoleId);

        var trust = await managedClient.PostAsJsonAsync("/api/plugins/trusted-keys", new TrustSigningKeyRequest(Posted, "reeve", null));
        var revoke = await managedClient.DeleteAsync($"/api/plugins/trusted-keys/{Guid.NewGuid()}");

        trust.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        revoke.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_managed_list_shows_the_declared_keys_and_ignores_the_rows()
    {
        await SeedRowAsync();
        using var managed = factory.WithWebHostBuilder(Managed);
        var managedClient = managed.CreateClient();
        await AsAdminAsync("keys-list-admin");

        var keys = await managedClient.GetFromJsonAsync<List<TrustedSigningKeyDto>>("/api/plugins/trusted-keys");

        keys.Should().HaveCount(2);
        keys.Should().ContainSingle(k => k.IsActive && k.PublicKeyMlDsa65 == Declared && k.SignedByIdentifier == "reeve");
        keys.Should().ContainSingle(k => !k.IsActive && k.PublicKeyMlDsa65 == Revoked);
    }

    [Fact]
    public async Task Without_the_section_the_list_stays_writable_and_is_not_reported_as_managed()
    {
        await AsAdminAsync("keys-open-admin");

        var trust = await client.PostAsJsonAsync("/api/plugins/trusted-keys", new TrustSigningKeyRequest(Posted, "reeve", null));
        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");

        trust.StatusCode.Should().Be(HttpStatusCode.OK);
        me.GetProperty("features").GetProperty("managedFeatures").EnumerateArray().Select(e => e.GetString())
            .Should().NotContain("trusted-keys");
    }

    [Fact]
    public async Task The_current_user_lists_trusted_keys_as_managed_when_the_deployment_declares_them()
    {
        using var managed = factory.WithWebHostBuilder(Managed);
        var managedClient = managed.CreateClient();
        await AsAdminAsync("keys-me-admin");

        var me = await managedClient.GetFromJsonAsync<JsonElement>("/api/auth/me");

        me.GetProperty("features").GetProperty("managedFeatures").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("trusted-keys");
    }
}

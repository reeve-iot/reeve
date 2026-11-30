using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Plugins;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class PluginUninstallTypeApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;
    private readonly string defaultUserName = TestAuthHandler.UserName;

    public PluginUninstallTypeApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        TestAuthHandler.UserName = defaultUserName;
        TestAuthHandler.ExcludedPermissions.Clear();
        factory.Clock.Reset();
    }

    private async Task<Guid> SeedAdministratorAsync()
    {
        var adminId = await factory.CreateUserAsync(
            $"plugin-uninstall-admin-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        TestAuthHandler.UserId = adminId;
        return adminId;
    }

    private Task SeedInstallationAsync(string pluginTypeId, Guid installedByUserId) =>
        SeedInstallationAsync(factory, pluginTypeId, installedByUserId);

    internal static async Task SeedInstallationAsync(ReeveApiFactory factory, string pluginTypeId, Guid installedByUserId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginInstallations.Add(new PluginInstallation(
            Guid.NewGuid(), pluginTypeId, "1.0.0", installedByUserId, factory.Clock.UtcNow));
        await db.SaveChangesAsync();
    }

    private async Task SeedInstanceAsync(string pluginTypeId, string displayName)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        db.PluginInstances.Add(new PluginInstance(
            Guid.NewGuid(), pluginTypeId, displayName, false, factory.Clock.UtcNow));
        await db.SaveChangesAsync();
    }

    private async Task<int> CountInstallationsAsync(string pluginTypeId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        return await db.PluginInstallations
            .AsNoTracking()
            .CountAsync(i => i.PluginTypeId == pluginTypeId);
    }

    [Fact]
    public async Task Uninstalling_a_type_with_an_instance_returns_409_naming_it()
    {
        var adminId = await SeedAdministratorAsync();
        await SeedInstallationAsync("acme-agent", adminId);
        await SeedInstanceAsync("acme-agent", "Kitchen agent");

        var response = await client.DeleteAsync("/api/plugins/types/acme-agent");

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("reason").GetString().Should().Be("instances_exist",
            "the refusal carries a machine-readable code the frontend branches on, not just a status");
        body.RootElement.GetProperty("instances").EnumerateArray()
            .Select(element => element.GetString())
            .Should().Equal(["Kitchen agent"],
                "the operator has to be told WHICH instance blocks the uninstall, by its display name");

        (await CountInstallationsAsync("acme-agent")).Should().Be(1,
            "a refused uninstall must leave the installation record exactly as it was");
    }

    [Fact]
    public async Task Uninstalling_an_unknown_type_returns_404()
    {
        await SeedAdministratorAsync();

        var response = await client.DeleteAsync("/api/plugins/types/never-installed");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        body.RootElement.GetProperty("detail").GetString().Should().Be("Plugin type is not installed");
    }

    [Fact]
    public async Task Reinstall_writer_clears_the_uninstall_tombstone_with_its_installation_write()
    {
        var adminId = await SeedAdministratorAsync();
        await SeedInstallationAsync("acme-agent", adminId);

        var uninstall = await client.DeleteAsync("/api/plugins/types/acme-agent");
        uninstall.StatusCode.Should().Be(HttpStatusCode.NoContent, await uninstall.Content.ReadAsStringAsync());
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            (await db.PluginUninstallTombstones.AsNoTracking().CountAsync(t => t.TypeId == "acme-agent"))
                .Should().Be(1, "the durable uninstall leaves positive evidence for replicas");

            await PluginInstallationWriter.UpsertAsync(
                db, Guid.NewGuid(), " Acme-Agent ", "2.0.0", adminId, factory.Clock.UtcNow, CancellationToken.None);
            await db.SaveChangesAsync();
            (await db.PluginUninstallTombstones.AsNoTracking().CountAsync(t => t.TypeId == "acme-agent"))
                .Should().Be(0, "a new installation record and tombstone removal share this save");
        }
    }

    [Fact]
    public async Task Uninstalling_an_installed_type_with_no_instances_returns_204_and_drops_the_record()
    {
        var adminId = await SeedAdministratorAsync();
        await SeedInstallationAsync("acme-agent", adminId);

        var response = await client.DeleteAsync("/api/plugins/types/acme-agent");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await CountInstallationsAsync("acme-agent")).Should().Be(0,
            "the durable installed-record is what 'installed' means, so the uninstall has to remove it");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var audit = await db.AuditEntries
            .AsNoTracking()
            .Where(entry => entry.EventType == "plugin.type.uninstalled" && entry.UserId == adminId)
            .ToListAsync();
        audit.Should().ContainSingle("a destructive, cluster-wide removal has to leave exactly one audit trail")
            .Which.MetadataJson.Should().Contain("acme-agent",
                "the audit row's only identity is the type id, which is a string the entity-id column cannot hold");
    }

    [Fact]
    public async Task Uninstalling_without_integrations_manage_returns_403_and_keeps_the_record()
    {
        var adminId = await factory.CreateUserAsync($"uninstall-owner-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId);
        await SeedInstallationAsync("acme-agent", adminId);

        TestAuthHandler.UserId = await factory.CreateUserAsync(
            $"uninstall-member-{Guid.NewGuid():N}", SeedIds.HouseholdMemberRoleId);

        var response = await client.DeleteAsync("/api/plugins/types/acme-agent");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "uninstall is destructive and cluster-wide, so it is gated on integrations.manage like every other write");
        (await CountInstallationsAsync("acme-agent")).Should().Be(1,
            "a 403 that still removed the record would be a permission gate in name only");
    }

    [Fact]
    public async Task Uninstalling_a_type_id_containing_a_slash_is_not_addressable_by_this_route()
    {
        var adminId = await SeedAdministratorAsync();
        await SeedInstallationAsync("acme/coordinator", adminId);

        var raw = await client.DeleteAsync("/api/plugins/types/acme/coordinator");

        raw.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using (var rawBody = JsonDocument.Parse(await raw.Content.ReadAsStringAsync()))
        {
            rawBody.RootElement.GetProperty("detail").GetString().Should().Be(
                "The requested endpoint was not found.",
                "the second segment leaves the path matching no route, so the controller never runs");
        }

        var encoded = await client.DeleteAsync("/api/plugins/types/acme%2Fcoordinator");

        encoded.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using (var encodedBody = JsonDocument.Parse(await encoded.Content.ReadAsStringAsync()))
        {
            encodedBody.RootElement.GetProperty("detail").GetString().Should().Be(
                "Plugin type is not installed",
                "this one does reach the controller — bound to the literal escape, which is nobody's type id");
        }

        (await CountInstallationsAsync("acme/coordinator")).Should().Be(1,
            "neither form addressed the record, so neither may have removed it");
    }
}

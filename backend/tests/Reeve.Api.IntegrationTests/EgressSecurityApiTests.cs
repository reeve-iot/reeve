using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Contracts;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Persistence.SeedData;
using Reeve.Infrastructure.Security;
using Xunit;

namespace Reeve.Api.IntegrationTests;

[Collection("IntegrationTests")]
public sealed class EgressSecurityApiTests : IDisposable
{
    private readonly ReeveApiFactory factory;
    private readonly HttpClient client;
    private readonly Guid defaultUserId = TestAuthHandler.UserId;

    public EgressSecurityApiTests(ReeveApiFactory factory)
    {
        this.factory = factory;
        client = factory.CreateClient();
        factory.ResetDatabaseAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        TestAuthHandler.UserId = defaultUserId;
        factory.Clock.Reset();
    }

    private async Task<Guid> SeedAdminAsync(string name = "egress-admin")
    {
        var adminId = await factory.CreateUserAsync(name, SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;
        return adminId;
    }

    private async Task<Guid> SeedDbEntryAsync(EgressAllowlistEntryKind kind, string pattern, bool enabled = true)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = factory.Clock.UtcNow;
        var entry = new EgressAllowlistEntry(Guid.NewGuid(), kind, pattern, enabled, null, null, now, now);
        db.EgressAllowlistEntries.Add(entry);
        await db.SaveChangesAsync();
        return entry.Id;
    }

    [Fact]
    public async Task GetAllowlist_returns_db_rows_with_source_db()
    {
        await SeedAdminAsync();
        await SeedDbEntryAsync(EgressAllowlistEntryKind.Host, "db.example.com");

        var response = await client.GetAsync("/api/admin/egress/allowlist");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var entries = await response.Content.ReadFromJsonAsync<List<EgressAllowlistEntryResponse>>();
        entries.Should().ContainSingle(e => e.Pattern == "db.example.com" && e.Source == "db" && e.Kind == "Host");
    }

    [Fact]
    public async Task GetAllowlist_of_a_managed_feature_returns_only_the_section_entries_with_source_config()
    {
        using var configFactory = factory.WithWebHostBuilder(b =>
            ManagedHost(b, "config.example.com"));
        var configClient = configFactory.CreateClient();
        var adminId = await factory.CreateUserAsync("egress-cfg-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var response = await configClient.GetAsync("/api/admin/egress/allowlist");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var entries = await response.Content.ReadFromJsonAsync<List<EgressAllowlistEntryResponse>>();
        entries.Should().ContainSingle(e => e.Pattern == "config.example.com" && e.Source == "config" && e.Kind == "Host");
        entries!.Should().NotBeEmpty().And.OnlyContain(e => e.Source == "config");
    }

    [Fact]
    public async Task A_managed_allowlist_ignores_database_rows_in_the_listing()
    {
        await SeedDbEntryAsync(EgressAllowlistEntryKind.Host, "ignored-row.example.com");
        using var configFactory = factory.WithWebHostBuilder(b => ManagedHost(b, "config.example.com"));
        var configClient = configFactory.CreateClient();
        TestAuthHandler.UserId = await factory.CreateUserAsync("egress-ign-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        var entries = await configClient.GetFromJsonAsync<List<EgressAllowlistEntryResponse>>("/api/admin/egress/allowlist");

        entries.Should().NotContain(e => e.Pattern == "ignored-row.example.com");
    }

    [Fact]
    public async Task A_managed_allowlist_refuses_a_write_from_a_user_without_egress_manage_with_403_not_409()
    {
        using var configFactory = factory.WithWebHostBuilder(b => ManagedHost(b, "config.example.com"));
        var configClient = configFactory.CreateClient();
        TestAuthHandler.UserId = await factory.CreateUserAsync("egress-403-guest", SeedIds.GuestRoleId);

        var response = await configClient.PostAsJsonAsync("/api/admin/egress/allowlist",
            new CreateEgressAllowlistRequest([new EgressAllowlistEntryInput("Host", "x.example.com", null)]));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_managed_allowlist_refuses_add_with_409_feature_managed()
    {
        using var configFactory = factory.WithWebHostBuilder(b => ManagedHost(b, "config.example.com"));
        var configClient = configFactory.CreateClient();
        TestAuthHandler.UserId = await factory.CreateUserAsync("egress-add-cfg", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        var response = await configClient.PostAsJsonAsync("/api/admin/egress/allowlist",
            new CreateEgressAllowlistRequest([new EgressAllowlistEntryInput("Host", "x.example.com", null)]));

        await AssertFeatureManagedAsync(response);
    }

    [Fact]
    public async Task A_managed_allowlist_refuses_unblock_with_409_feature_managed()
    {
        var eventId = await SeedBlockedAsync("blocked.example.com", "HostNotAllowlisted");
        using var configFactory = factory.WithWebHostBuilder(b => ManagedHost(b, "config.example.com"));
        var configClient = configFactory.CreateClient();
        TestAuthHandler.UserId = await factory.CreateUserAsync("egress-unb-cfg", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        var response = await configClient.PostAsJsonAsync("/api/admin/egress/allowlist/unblock", new UnblockEgressRequest(eventId));

        await AssertFeatureManagedAsync(response);
    }

    [Fact]
    public async Task The_current_user_lists_the_managed_features_only_when_the_deployment_manages_them()
    {
        using var configFactory = factory.WithWebHostBuilder(b => ManagedHost(b, "config.example.com"));
        var configClient = configFactory.CreateClient();
        TestAuthHandler.UserId = await factory.CreateUserAsync("egress-me-admin", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);

        var managed = await configClient.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/auth/me");
        var unmanaged = await client.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/auth/me");

        managed.GetProperty("features").GetProperty("managedFeatures").EnumerateArray().Select(e => e.GetString()).Should().Equal("egress");
        unmanaged.GetProperty("features").GetProperty("managedFeatures").GetArrayLength().Should().Be(0);
    }

    private static void ManagedHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder, string host)
    {
        builder.UseSetting("Managed:Egress:Entries:0:Kind", "Host");
        builder.UseSetting("Managed:Egress:Entries:0:Pattern", host);
    }

    private static async Task AssertFeatureManagedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var body = await response.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        body.GetProperty("errorCode").GetString().Should().Be("feature_managed");
        body.GetProperty("feature").GetString().Should().Be("egress");
    }

    [Fact]
    public async Task GetAllowlist_without_egress_view_returns_403()
    {
        var noPermId = await factory.CreateUserAsync("egress-noperm", SeedIds.GuestRoleId);
        TestAuthHandler.UserId = noPermId;

        var response = await client.GetAsync("/api/admin/egress/allowlist");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Post_allowlist_adds_entry_to_the_reconciled_snapshot_and_writes_audit()
    {
        await SeedAdminAsync();
        var body = new CreateEgressAllowlistRequest(
        [
            new EgressAllowlistEntryInput("IpAddress", "10.11.12.13", "ci runner"),
            new EgressAllowlistEntryInput("Host", "added.example.com", null),
        ]);

        var response = await client.PostAsJsonAsync("/api/admin/egress/allowlist", body);

        response.StatusCode.Should().Be(HttpStatusCode.OK);

        await EventuallyAsync(() => factory.Services.GetRequiredService<IEgressAllowlistProvider>()
            .Current.AllowedAddresses.Contains(IPAddress.Parse("10.11.12.13")));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.EgressAllowlistEntries.CountAsync()).Should().Be(2);
        (await db.AuditEntries.CountAsync(a => a.Scope == "egress" && a.EventType == "egress.allowlist.added"))
            .Should().Be(2);
    }

    [Fact]
    public async Task Post_allowlist_dedupes_by_kind_and_pattern()
    {
        await SeedAdminAsync();
        await SeedDbEntryAsync(EgressAllowlistEntryKind.Host, "dupe.example.com");

        var response = await client.PostAsJsonAsync("/api/admin/egress/allowlist",
            new CreateEgressAllowlistRequest([new EgressAllowlistEntryInput("Host", "dupe.example.com", null)]));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.EgressAllowlistEntries.CountAsync(e => e.Pattern == "dupe.example.com")).Should().Be(1);
    }

    [Fact]
    public async Task Post_allowlist_with_invalid_ip_returns_400()
    {
        await SeedAdminAsync();

        var response = await client.PostAsJsonAsync("/api/admin/egress/allowlist",
            new CreateEgressAllowlistRequest([new EgressAllowlistEntryInput("IpAddress", "not-an-ip", null)]));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("bad pattern with spaces/and/path")]
    [InlineData("https://registry.example.com")]
    public async Task Post_allowlist_with_an_invalid_host_pattern_returns_400_and_stores_nothing(string pattern)
    {
        await SeedAdminAsync();

        var response = await client.PostAsJsonAsync("/api/admin/egress/allowlist",
            new CreateEgressAllowlistRequest(
            [
                new EgressAllowlistEntryInput("Host", "valid.example.com", null),
                new EgressAllowlistEntryInput("Host", pattern, null),
            ]));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.EgressAllowlistEntries.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Post_allowlist_without_egress_manage_returns_403()
    {
        await factory.CreateUserAsync("egress-operator", SeedIds.PowerUserRoleId);
        TestAuthHandler.UserId = (await factory.CreateUserAsync("egress-operator2", SeedIds.PowerUserRoleId));

        var response = await client.PostAsJsonAsync("/api/admin/egress/allowlist",
            new CreateEgressAllowlistRequest([new EgressAllowlistEntryInput("Host", "x.example.com", null)]));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Patch_allowlist_toggles_enabled_invalidates_and_audits()
    {
        await SeedAdminAsync();
        var id = await SeedDbEntryAsync(EgressAllowlistEntryKind.IpAddress, "10.20.30.40", enabled: true);
        await EventuallyAsync(() => factory.Services.GetRequiredService<IEgressAllowlistProvider>()
            .Current.AllowedAddresses.Contains(IPAddress.Parse("10.20.30.40")));

        var response = await client.PatchAsJsonAsync($"/api/admin/egress/allowlist/{id}",
            new UpdateEgressAllowlistEntryRequest(Enabled: false, Note: "disabled by test"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = await response.Content.ReadFromJsonAsync<EgressAllowlistEntryResponse>();
        dto!.Enabled.Should().BeFalse();
        dto.Note.Should().Be("disabled by test");

        await EventuallyAsync(() => !factory.Services.GetRequiredService<IEgressAllowlistProvider>()
            .Current.AllowedAddresses.Contains(IPAddress.Parse("10.20.30.40")));

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.AuditEntries.CountAsync(a => a.Scope == "egress" && a.EventType == "egress.allowlist.toggled"))
            .Should().Be(1);
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
    }

    [Fact]
    public async Task Patch_allowlist_unknown_id_returns_404()
    {
        await SeedAdminAsync();
        var response = await client.PatchAsJsonAsync($"/api/admin/egress/allowlist/{Guid.NewGuid()}",
            new UpdateEgressAllowlistEntryRequest(Enabled: false, Note: null));
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Delete_allowlist_removes_db_row_invalidates_and_audits()
    {
        await SeedAdminAsync();
        var id = await SeedDbEntryAsync(EgressAllowlistEntryKind.Host, "delete.example.com");

        var response = await client.DeleteAsync($"/api/admin/egress/allowlist/{id}");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.EgressAllowlistEntries.AnyAsync(e => e.Id == id)).Should().BeFalse();
        (await db.AuditEntries.CountAsync(a => a.Scope == "egress" && a.EventType == "egress.allowlist.removed"))
            .Should().Be(1);
    }

    [Fact]
    public async Task Delete_of_a_managed_entry_returns_409_feature_managed()
    {
        using var configFactory = factory.WithWebHostBuilder(b =>
            ManagedHost(b, "config.example.com"));
        var configClient = configFactory.CreateClient();
        var adminId = await factory.CreateUserAsync("egress-del-cfg", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var entries = await configClient.GetFromJsonAsync<List<EgressAllowlistEntryResponse>>("/api/admin/egress/allowlist");
        var configEntry = entries!.Single(e => e.Source == "config" && e.Pattern == "config.example.com");

        var response = await configClient.DeleteAsync($"/api/admin/egress/allowlist/{configEntry.Id}");

        await AssertFeatureManagedAsync(response);
    }

    [Fact]
    public async Task Delete_unknown_id_returns_404()
    {
        await SeedAdminAsync();
        var response = await client.DeleteAsync($"/api/admin/egress/allowlist/{Guid.NewGuid()}");
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Blocked_list_finds_a_row_whose_hour_spans_the_asked_time_range()
    {
        await SeedAdminAsync();
        var start = factory.Clock.UtcNow;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
            db.BlockedEgressEvents.Add(new BlockedEgressEvent(Guid.NewGuid(), "spanning.example.com", 443, "https", null, "HostNotAllowlisted",
                "core:webhook", null, null, null, null, start, start.AddMinutes(50), 9));
            await db.SaveChangesAsync();
        }

        (await HostsInAsync(start.AddMinutes(10), start.AddMinutes(20))).Should().Equal("spanning.example.com");
        (await HostsInAsync(start.AddMinutes(-20), start.AddMinutes(-10))).Should().BeEmpty();
        (await HostsInAsync(start.AddMinutes(51), start.AddMinutes(60))).Should().BeEmpty();

        async Task<IEnumerable<string>> HostsInAsync(DateTimeOffset from, DateTimeOffset to) =>
            (await client.GetFromJsonAsync<PaginatedBlockedEgressResponse>(
                $"/api/admin/egress/blocked?fromUtc={Uri.EscapeDataString(from.ToString("O"))}&toUtc={Uri.EscapeDataString(to.ToString("O"))}"))!
            .Entries.Select(row => row.Host);
    }

    private async Task<Guid> SeedBlockedAsync(string host, string reason, string? pluginTypeId = null, Guid? pluginInstanceId = null)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var now = factory.Clock.UtcNow;
        var subsystem = pluginTypeId is null ? "core:webhook" : "plugin";
        var evt = new BlockedEgressEvent(Guid.NewGuid(), host, 443, "https", null, reason, subsystem,
            pluginTypeId, pluginInstanceId, null, null, now, now, 1);
        db.BlockedEgressEvents.Add(evt);
        await db.SaveChangesAsync();
        return evt.Id;
    }

    [Theory]
    [InlineData("HostNotAllowlisted", "blocked.example.com", "Host")]
    [InlineData("BlockedPrivateIp", "internal.lan", "PrivateHost")]
    [InlineData("BlockedPrivateIp", "192.168.1.10", "IpAddress")]
    public async Task Unblock_creates_allowlist_entry_with_derived_kind(string reason, string host, string expectedKind)
    {
        await SeedAdminAsync();
        var eventId = await SeedBlockedAsync(host, reason);

        var response = await client.PostAsJsonAsync("/api/admin/egress/allowlist/unblock", new UnblockEgressRequest(eventId));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = await response.Content.ReadFromJsonAsync<EgressAllowlistEntryResponse>();
        dto!.Kind.Should().Be(expectedKind);
        dto.Pattern.Should().Be(host);
        dto.Source.Should().Be("db");

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.AuditEntries.CountAsync(a => a.Scope == "egress" && a.EventType == "egress.allowlist.unblocked"))
            .Should().Be(1);
    }

    [Fact]
    public async Task Unblock_private_target_writes_elevated_metadata()
    {
        await SeedAdminAsync();
        var eventId = await SeedBlockedAsync("192.168.1.11", "BlockedPrivateIp");

        (await client.PostAsJsonAsync("/api/admin/egress/allowlist/unblock", new UnblockEgressRequest(eventId)))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        var audit = await db.AuditEntries.SingleAsync(a => a.EventType == "egress.allowlist.unblocked");
        audit.MetadataJson.Should().MatchRegex("\"elevated\"\\s*:\\s*true");
        audit.MetadataJson.Should().Contain(eventId.ToString());
    }

    [Theory]
    [InlineData("NonHttpScheme")]
    [InlineData("EmbeddedCredentials")]
    [InlineData("DnsUnresolvable")]
    public async Task Unblock_not_fixable_reason_returns_400_and_creates_no_entry(string reason)
    {
        await SeedAdminAsync();
        var eventId = await SeedBlockedAsync("ftp.example.com", reason);

        var response = await client.PostAsJsonAsync("/api/admin/egress/allowlist/unblock", new UnblockEgressRequest(eventId));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.EgressAllowlistEntries.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Unblock_plugin_host_returns_409_pointing_to_grant_and_creates_no_operator_entry()
    {
        await SeedAdminAsync();
        var instanceId = Guid.NewGuid();
        var eventId = await SeedBlockedAsync("plugin.example.com", "PluginHostNotAllowlisted", "acme.weather", instanceId);

        var response = await client.PostAsJsonAsync("/api/admin/egress/allowlist/unblock", new UnblockEgressRequest(eventId));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        problem.GetProperty("pluginTypeId").GetString().Should().Be("acme.weather");
        problem.GetProperty("pluginInstanceId").GetString().Should().Be(instanceId.ToString());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.EgressAllowlistEntries.AnyAsync()).Should().BeFalse();
    }

    [Fact]
    public async Task Unblock_unknown_event_returns_404()
    {
        await SeedAdminAsync();
        var response = await client.PostAsJsonAsync("/api/admin/egress/allowlist/unblock", new UnblockEgressRequest(Guid.NewGuid()));
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task GetBlocked_paginates_and_filters_like_audit()
    {
        await SeedAdminAsync();
        await SeedBlockedAsync("a.example.com", "HostNotAllowlisted");
        await SeedBlockedAsync("b.example.com", "HostNotAllowlisted");
        await SeedBlockedAsync("c.example.com", "DnsUnresolvable");

        var byReason = await client.GetFromJsonAsync<PaginatedBlockedEgressResponse>(
            "/api/admin/egress/blocked?reason=HostNotAllowlisted");
        byReason!.TotalCount.Should().Be(2);
        byReason.Entries.Should().NotBeEmpty().And.OnlyContain(e => e.Reason == "HostNotAllowlisted");

        var byHost = await client.GetFromJsonAsync<PaginatedBlockedEgressResponse>(
            "/api/admin/egress/blocked?host=c.example.com");
        byHost!.TotalCount.Should().Be(1);
        byHost.Entries.Single().Host.Should().Be("c.example.com");

        var page1 = await client.GetFromJsonAsync<PaginatedBlockedEgressResponse>(
            "/api/admin/egress/blocked?page=1&pageSize=2");
        page1!.Page.Should().Be(1);
        page1.PageSize.Should().Be(2);
        page1.TotalCount.Should().Be(3);
        page1.Entries.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetBlocked_export_csv_returns_header_and_rows()
    {
        await SeedAdminAsync();
        await SeedBlockedAsync("csv.example.com", "HostNotAllowlisted");

        var response = await client.GetAsync("/api/admin/egress/blocked/export.csv");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().StartWith("Id,Host,Port,Scheme,ResolvedIp,Reason,Subsystem");
        body.Should().Contain("csv.example.com");
    }

    [Fact]
    public async Task GetBlocked_without_egress_view_returns_403()
    {
        var noPermId = await factory.CreateUserAsync("blocked-noperm", SeedIds.GuestRoleId);
        TestAuthHandler.UserId = noPermId;
        var response = await client.GetAsync("/api/admin/egress/blocked");
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Operator_poweruser_can_view_allowlist()
    {
        var operatorId = await factory.CreateUserAsync("egress-op-view", SeedIds.PowerUserRoleId);
        TestAuthHandler.UserId = operatorId;

        var response = await client.GetAsync("/api/admin/egress/allowlist");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Operator_poweruser_cannot_manage_allowlist()
    {
        var operatorId = await factory.CreateUserAsync("egress-op-manage", SeedIds.PowerUserRoleId);
        TestAuthHandler.UserId = operatorId;

        var add = await client.PostAsJsonAsync("/api/admin/egress/allowlist",
            new CreateEgressAllowlistRequest([new EgressAllowlistEntryInput("Host", "op.example.com", null)]));
        var del = await client.DeleteAsync($"/api/admin/egress/allowlist/{Guid.NewGuid()}");
        var unblock = await client.PostAsJsonAsync("/api/admin/egress/allowlist/unblock", new UnblockEgressRequest(Guid.NewGuid()));

        add.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        del.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        unblock.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Admin_can_view_and_manage_allowlist()
    {
        await SeedAdminAsync();

        (await client.GetAsync("/api/admin/egress/allowlist")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.PostAsJsonAsync("/api/admin/egress/allowlist",
            new CreateEgressAllowlistRequest([new EgressAllowlistEntryInput("Host", "admin.example.com", null)])))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Patch_of_a_managed_entry_returns_409_feature_managed()
    {
        using var configFactory = factory.WithWebHostBuilder(b =>
            ManagedHost(b, "config.example.com"));
        var configClient = configFactory.CreateClient();
        var adminId = await factory.CreateUserAsync("egress-patch-cfg", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        TestAuthHandler.UserId = adminId;

        var entries = await configClient.GetFromJsonAsync<List<EgressAllowlistEntryResponse>>("/api/admin/egress/allowlist");
        var configEntry = entries!.Single(e => e.Source == "config" && e.Pattern == "config.example.com");

        var response = await configClient.PatchAsJsonAsync($"/api/admin/egress/allowlist/{configEntry.Id}",
            new UpdateEgressAllowlistEntryRequest(Enabled: false, Note: null));

        await AssertFeatureManagedAsync(response);
    }

    [Fact]
    public async Task Unblock_reuses_existing_entry_case_insensitively()
    {
        await SeedAdminAsync();
        await SeedDbEntryAsync(EgressAllowlistEntryKind.Host, "Example.com", enabled: true);
        var eventId = await SeedBlockedAsync("example.com", "HostNotAllowlisted");

        var response = await client.PostAsJsonAsync("/api/admin/egress/allowlist/unblock", new UnblockEgressRequest(eventId));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ReeveDbContext>();
        (await db.EgressAllowlistEntries.CountAsync(e => e.Kind == EgressAllowlistEntryKind.Host)).Should().Be(1);
    }

    [Fact]
    public async Task GetBlocked_export_csv_neutralizes_formula_injection_in_host()
    {
        await SeedAdminAsync();
        await SeedBlockedAsync("-evil.example", "HostNotAllowlisted");
        await SeedBlockedAsync("normal.example.com", "HostNotAllowlisted");

        var response = await client.GetAsync("/api/admin/egress/blocked/export.csv");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain(",'-evil.example,");
        body.Should().Contain(",normal.example.com,");
    }

    [Fact]
    public async Task GetBlocked_export_without_egress_view_returns_403_without_attachment_header()
    {
        var noPermId = await factory.CreateUserAsync("egress-export-noperm", SeedIds.GuestRoleId);
        TestAuthHandler.UserId = noPermId;

        var response = await client.GetAsync("/api/admin/egress/blocked/export.csv");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Content.Headers.ContentDisposition.Should().BeNull();
    }
}

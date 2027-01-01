using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Alerts.Delivery;
using Reeve.Infrastructure.IntegrationTests.Configuration.Watching;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.RuntimeSettings;

namespace Reeve.Infrastructure.IntegrationTests.Alerts;

[Collection("InfrastructureIntegration")]
public sealed class AlertDeliverySettingsStoreTests
{
    [Fact]
    public async Task A_setting_written_through_the_runtime_store_reads_back_as_written()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var settings = new AlertDeliverySettings(IssueSeverity.Critical, [Guid.NewGuid(), Guid.NewGuid()]);

        await settings.WriteAsync(Store(db));

        (await AlertDeliverySettings.ReadAsync(db)).Should().BeEquivalentTo(settings);
    }

    [Fact]
    public async Task Without_a_stored_setting_delivery_is_off()
    {
        await using var db = await TestDbContextFactory.CreateAsync();

        var settings = await AlertDeliverySettings.ReadAsync(db);

        settings.SinkInstanceIds.Should().BeEmpty();
    }

    [Theory]
    [InlineData("{\"minSeverity\":0,\"sinkInstanceIds\":[\"6b1f6b57-0d25-4c24-9e2e-0f5c6bdb9a11\"]}")]
    [InlineData("{\"minSeverity\":\"loud\",\"sinkInstanceIds\":[]}")]
    [InlineData("[]")]
    public async Task A_stored_setting_delivery_cannot_use_turns_delivery_off_instead_of_failing_the_reader(string json)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.runtime_settings (category, key, value, sensitive, updated_utc)
            VALUES ('alerts', 'delivery', {json}::jsonb, false, now())
            """));

        var settings = await AlertDeliverySettings.ReadAsync(db);

        settings.SinkInstanceIds.Should().BeEmpty();
    }

    [Fact]
    public async Task Forgetting_an_instance_removes_only_its_id_from_the_selection()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var gone = Guid.NewGuid();
        var kept = Guid.NewGuid();
        await new AlertDeliverySettings(IssueSeverity.Warning, [kept, gone]).WriteAsync(Store(db));

        await AlertDeliverySinks.ForgetAsync(db, gone, DateTimeOffset.UtcNow, CancellationToken.None);

        var settings = await AlertDeliverySettings.ReadAsync(db);
        settings.SinkInstanceIds.Should().Equal(kept);
        settings.MinSeverity.Should().Be(IssueSeverity.Warning);
    }

    [Fact]
    public async Task Forgetting_the_only_selected_instance_leaves_delivery_off_and_the_threshold()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var gone = Guid.NewGuid();
        await new AlertDeliverySettings(IssueSeverity.Critical, [gone]).WriteAsync(Store(db));

        await AlertDeliverySinks.ForgetAsync(db, gone, DateTimeOffset.UtcNow, CancellationToken.None);

        (await AlertDeliverySettings.ReadAsync(db)).Should().BeEquivalentTo(new AlertDeliverySettings(IssueSeverity.Critical, []));
    }

    [Fact]
    public async Task Forgetting_an_instance_nothing_selected_changes_nothing_and_needs_no_setting()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var kept = Guid.NewGuid();

        (await AlertDeliverySinks.ForgetAsync(db, Guid.NewGuid(), DateTimeOffset.UtcNow, CancellationToken.None)).Should().Be(0);
        await new AlertDeliverySettings(IssueSeverity.Error, [kept]).WriteAsync(Store(db));
        (await AlertDeliverySinks.ForgetAsync(db, Guid.NewGuid(), DateTimeOffset.UtcNow, CancellationToken.None)).Should().Be(0);

        (await AlertDeliverySettings.ReadAsync(db)).SinkInstanceIds.Should().Equal(kept);
    }

    [Theory]
    [InlineData("""["G","other"]""", """["other"]""", 1)]
    [InlineData("""["other","G","another"]""", """["other","another"]""", 1)]
    [InlineData("""["G"]""", "[]", 1)]
    [InlineData("""["G","other","G"]""", """["other"]""", 1)]
    [InlineData("""[1,null,"G","1",true,{"a":"G"},["G"],2.5]""", """[1,null,"1",true,{"a":"G"},["G"],2.5]""", 1)]
    [InlineData("""["other","another"]""", """["other","another"]""", 0)]
    [InlineData("""[1,null,true,"g"]""", """[1,null,true,"g"]""", 0)]
    [InlineData("[]", "[]", 0)]
    public async Task Forgetting_removes_every_string_equal_to_the_id_and_no_other_element(string stored, string expected, int updated)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var now = new DateTimeOffset(2026, 11, 3, 9, 0, 0, TimeSpan.Zero);
        var gone = Guid.Parse("11111111-2222-3333-4444-555555555555");
        await StoreAsync(db, "delivery", Setting(stored.Replace("G", gone.ToString("D"))));

        (await AlertDeliverySinks.ForgetAsync(db, gone, now, CancellationToken.None)).Should().Be(updated);

        var row = await db.RuntimeSettings.AsNoTracking().SingleAsync(setting => setting.Key == "delivery");
        JsonNode.DeepEquals(JsonNode.Parse(row.Value), JsonNode.Parse(Setting(expected.Replace("G", gone.ToString("D"))))).Should().BeTrue();
        (row.UpdatedUtc == now).Should().Be(updated == 1);
    }

    [Theory]
    [InlineData("""{"minSeverity":"Warning"}""")]
    [InlineData("""{"sinkInstanceIds":null}""")]
    [InlineData("""{"sinkInstanceIds":"11111111-2222-3333-4444-555555555555"}""")]
    [InlineData("""{"sinkInstanceIds":{"x":"11111111-2222-3333-4444-555555555555"}}""")]
    [InlineData("""["11111111-2222-3333-4444-555555555555"]""")]
    [InlineData("\"11111111-2222-3333-4444-555555555555\"")]
    public async Task Forgetting_leaves_a_setting_whose_selection_is_not_an_array_untouched(string stored)
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        await StoreAsync(db, "delivery", stored);

        (await AlertDeliverySinks.ForgetAsync(db, Guid.Parse("11111111-2222-3333-4444-555555555555"), DateTimeOffset.UtcNow, CancellationToken.None)).Should().Be(0);

        var row = await db.RuntimeSettings.AsNoTracking().SingleAsync(setting => setting.Key == "delivery");
        JsonNode.DeepEquals(JsonNode.Parse(row.Value), JsonNode.Parse(stored)).Should().BeTrue();
    }

    [Fact]
    public async Task Forgetting_edits_only_the_delivery_setting()
    {
        await using var db = await TestDbContextFactory.CreateAsync();
        var gone = Guid.NewGuid();
        var neighbour = $$"""{"sinkInstanceIds":["{{gone:D}}"]}""";
        await StoreAsync(db, "delivery", neighbour);
        await StoreAsync(db, "other", neighbour, category: "alerts");
        await StoreAsync(db, "delivery", neighbour, category: "elsewhere");

        (await AlertDeliverySinks.ForgetAsync(db, gone, DateTimeOffset.UtcNow, CancellationToken.None)).Should().Be(1);

        var values = await db.RuntimeSettings.AsNoTracking().ToDictionaryAsync(setting => setting.Category + "/" + setting.Key, setting => setting.Value);
        JsonNode.Parse(values["alerts/delivery"])!["sinkInstanceIds"]!.AsArray().Should().BeEmpty();
        JsonNode.Parse(values["alerts/other"])!["sinkInstanceIds"]!.AsArray().Should().HaveCount(1);
        JsonNode.Parse(values["elsewhere/delivery"])!["sinkInstanceIds"]!.AsArray().Should().HaveCount(1);
    }

    private static string Setting(string selection) => "{\"minSeverity\":\"Warning\",\"sinkInstanceIds\":" + selection + ",\"extra\":{\"k\":[1]}}";

    private static async Task StoreAsync(ReeveDbContext db, string key, string json, string category = "alerts")
    {
        await db.ArrangeByHandAsync(() => db.Database.ExecuteSqlAsync($"""
            INSERT INTO core.runtime_settings (category, key, value, sensitive, updated_utc)
            VALUES ({category}, {key}, {json}::jsonb, false, '2026-11-01T08:00:00Z')
            ON CONFLICT (category, key) DO UPDATE SET value = EXCLUDED.value
            """));
    }

    private static RuntimeSettingsStore Store(ReeveDbContext db) =>
        new(db, new RuntimeSettingsEncryptor(TestDbContextFactory.DataProtectionProvider), new Reeve.Infrastructure.Observability.KnownSecretRegistry());
}

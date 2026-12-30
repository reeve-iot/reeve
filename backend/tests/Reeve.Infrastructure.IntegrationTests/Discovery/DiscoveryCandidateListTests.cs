using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Discovery;

namespace Reeve.Infrastructure.IntegrationTests.Discovery;

[Collection("InfrastructureIntegration")]
public sealed class DiscoveryCandidateListTests(ITestOutputHelper output)
{
    private static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TimeToLive = TimeSpan.FromHours(1);

    [Theory]
    [InlineData(50)]
    [InlineData(1200)]
    public async Task A_pass_that_changes_nothing_or_only_what_belongs_to_one_sighting_sends_no_statement(int devices)
    {
        await using var world = await DiscoveryCandidateWorld.CreateAsync();
        DeviceSighting[] Pass(int signal) =>
            [.. Enumerable.Range(0, devices).Select(device => Sighting(
                $"dev-{device}", $$"""{"host":"h{{device}}","manufacturerData":{"76":"{{signal}}"},"messageType":"{{signal}}","rssi":{{signal}}}"""))];

        var first = await world.StatementsOfAsync(() => world.SeeAsync(Pass(-50)));
        world.Time.Advance(ScanInterval);
        var again = await world.StatementsOfAsync(() => world.SeeAsync(Pass(-50)));
        world.Time.Advance(ScanInterval);
        var signalOnly = await world.StatementsOfAsync(() => world.SeeAsync(Pass(-51)));

        output.WriteLine($"{devices} devices: {first} statements at first, {again} again, {signalOnly} with another signal strength");
        again.Should().Be(0);
        signalOnly.Should().Be(0);
        var listed = world.List.Current();
        listed.Should().HaveCount(Math.Min(devices, 1000)).And.OnlyContain(candidate =>
            candidate.LastSeenUtc == DiscoveryCandidateWorld.Start + 2 * ScanInterval && candidate.MetadataJson.Contains("\"rssi\":-51"));
        (await world.RowsAsync()).Should().HaveCount(listed.Length, "the limit holds at once");
    }

    [Fact]
    public async Task Changed_metadata_is_stored_once()
    {
        await using var world = await DiscoveryCandidateWorld.CreateAsync();
        await world.SeeAsync(Sighting("lamp", """{"host":"10.0.0.5"}"""));

        (await world.StatementsOfAsync(() => world.SeeAsync(Sighting("lamp", """{"host":"10.0.0.9"}""")))).Should().BePositive();

        (await world.StoredDetailsAsync("lamp")).Should().Contain("10.0.0.9");
        (await world.StatementsOfAsync(() => world.SeeAsync(Sighting("lamp", """{"host":"10.0.0.9"}""")))).Should().Be(0);
    }

    [Fact]
    public async Task Another_suggested_plugin_is_stored_once()
    {
        await using var world = await DiscoveryCandidateWorld.CreateAsync();
        await world.SeeAsync(Sighting("lamp"));

        await world.SeeAsync(Sighting("lamp") with { SuggestedPluginTypeId = "acme.plugin" });

        (await world.RowsAsync()).Should().ContainSingle().Which.SuggestedPluginTypeId.Should().Be("acme.plugin");
        (await world.StatementsOfAsync(() => world.SeeAsync(Sighting("lamp") with { SuggestedPluginTypeId = "acme.plugin" }))).Should().Be(0);
    }

    [Fact]
    public async Task After_a_restart_the_list_is_back_what_was_hidden_stays_hidden_and_an_unchanged_pass_sends_nothing()
    {
        await using var world = await DiscoveryCandidateWorld.CreateAsync();
        await world.SeeAsync(Sighting("lamp", """{"host":"h","rssi":-50}"""), Sighting("phone"));
        var phone = world.List.Current().Single(candidate => candidate.Identifier == "phone");
        await world.List.DismissAsync(phone.Id);
        for (var pass = 0; pass < 20; pass++)
        {
            world.Time.Advance(ScanInterval);
            await world.SeeAsync(Sighting("lamp", """{"host":"h","rssi":-50}"""), Sighting("phone"));
        }

        await world.RestartAsync();

        var restored = world.List.Current();
        restored.Should().HaveCount(2);
        restored.Single(candidate => candidate.Identifier == "lamp").MetadataJson.Should().Be("""{"host":"h","rssi":-50}""");
        restored.Single(candidate => candidate.Identifier == "phone").DismissedAtUtc.Should().Be(DiscoveryCandidateWorld.Start);
        (await world.StatementsOfAsync(() => world.SeeAsync(Sighting("lamp", """{"host":"h","rssi":-70}"""), Sighting("phone")))).Should().Be(0);
        world.DetectedAudits.Should().Be(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{\"host\":")]
    public async Task Details_that_are_missing_or_cut_off_after_a_restart_are_stored_again(string? found)
    {
        await using var world = await DiscoveryCandidateWorld.CreateAsync();
        await world.AddRowAsync("lamp", DiscoveryCandidateWorld.Start);
        if (found is not null)
        {
            await world.StoreDetailsAsync("lamp", found);
        }

        await world.RestartAsync();
        world.List.Current().Should().ContainSingle().Which.MetadataJson.Should().Be("{}");
        await world.SeeAsync(Sighting("lamp"));

        (await world.StoredDetailsAsync("lamp")).Should().Be(Sighting("lamp").MetadataJson);
    }

    [Fact]
    public async Task A_device_that_is_gone_leaves_the_list_at_its_expiry_and_the_database_after_the_grace()
    {
        await using var world = await DiscoveryCandidateWorld.CreateAsync();
        await world.SeeAsync(Sighting("gone"), Sighting("back"));

        world.Time.Advance(TimeToLive);
        world.List.Current().Should().BeEmpty();
        await world.SeeAsync(Sighting("back"));
        world.Time.Advance(DiscoveryCandidateList.KeptAfterExpiry);
        await world.SeeAsync();

        (await world.RowsAsync()).Should().ContainSingle().Which.Identifier.Should().Be("back");
        (await world.StoredDetailsAsync("gone")).Should().BeNull();
        world.List.Current().Should().ContainSingle().Which.FirstSeenUtc.Should().Be(DiscoveryCandidateWorld.Start);
        world.DetectedAudits.Should().Be(2, "a device seen again within the grace is not a new one");
    }

    [Fact]
    public async Task A_hidden_device_that_was_away_for_less_than_a_day_stays_hidden()
    {
        await using var world = await DiscoveryCandidateWorld.CreateAsync();
        await world.SeeAsync(Sighting("phone"));
        await world.List.DismissAsync(world.List.Current().Single().Id);

        world.Time.Advance(DiscoveryCandidateList.DismissedKeptAfterExpiry);
        await world.SeeAsync();
        await world.SeeAsync(Sighting("phone"));
        world.List.Current().Should().ContainSingle().Which.DismissedAtUtc.Should().NotBeNull();

        world.Time.Advance(TimeToLive + DiscoveryCandidateList.DismissedKeptAfterExpiry);
        await world.SeeAsync();
        (await world.RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_full_list_lets_a_new_device_in_for_the_quiet_one_that_is_missed_least_and_never_for_a_present_one()
    {
        await using var world = await DiscoveryCandidateWorld.CreateAsync(new DiscoveryOptions { MaxCandidates = 3 });
        await world.SeeAsync(Sighting("hidden"));
        await world.List.DismissAsync(world.List.Current().Single().Id);
        world.Time.Advance(ScanInterval);
        await world.SeeAsync(Sighting("quiet"), Sighting("present"));
        world.Time.Advance(3 * ScanInterval);

        (await world.SeeAsync(Sighting("present"), Sighting("new"))).NotSaved.Should().Be(0);
        Identifiers(await world.RowsAsync()).Should().BeEquivalentTo("hidden", "present", "new");

        await world.SeeAsync(Sighting("hidden"), Sighting("present"), Sighting("new"), Sighting("one-too-many"));
        Identifiers(await world.RowsAsync()).Should().BeEquivalentTo("hidden", "present", "new");
    }

    [Fact]
    public async Task Stored_devices_over_the_limit_are_not_read_at_the_start_and_go_with_the_first_pass()
    {
        await using var world = await DiscoveryCandidateWorld.CreateAsync(new DiscoveryOptions { MaxCandidates = 2 });
        await world.AddRowAsync("older", DiscoveryCandidateWorld.Start.AddMinutes(-40));
        await world.AddRowAsync("oldest", DiscoveryCandidateWorld.Start.AddMinutes(-50));
        await world.AddRowAsync("newest", DiscoveryCandidateWorld.Start.AddMinutes(-1));

        (await world.StatementsOfAsync(world.RestartAsync)).Should().Be(3, "the rows are one statement and each kept device is one read");
        world.List.Current().Select(candidate => candidate.Identifier).Should().Equal("newest", "older");

        await world.SeeAsync(Sighting("oldest"), Sighting("older"), Sighting("newest"));
        Identifiers(await world.RowsAsync()).Should().BeEquivalentTo("older", "newest");
    }

    [Fact]
    public async Task A_device_whose_details_cannot_be_deleted_stays_stored_until_they_can()
    {
        await using var world = await DiscoveryCandidateWorld.CreateAsync();
        await world.SeeAsync(Sighting("stuck"), Sighting("gone"));
        world.DetailsThatCannotBeDeleted = DiscoveredCandidate.MetadataKey("ble", "stuck");
        world.Time.Advance(TimeToLive + DiscoveryCandidateList.KeptAfterExpiry);

        await world.SeeAsync();
        Identifiers(await world.RowsAsync()).Should().Equal("stuck");

        world.DetailsThatCannotBeDeleted = null;
        await world.SeeAsync();
        (await world.RowsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_device_that_cannot_be_saved_is_reported_and_does_not_stop_the_next_one()
    {
        await using var world = await DiscoveryCandidateWorld.CreateAsync();
        var tooLong = new string('x', 501);

        var outcome = await world.SeeAsync(Sighting("lamp") with { SuggestedPluginTypeId = tooLong }, Sighting("plug"));

        outcome.NotSaved.Should().Be(1);
        outcome.FirstFailure.Should().NotBeNullOrEmpty();
        Identifiers(await world.RowsAsync()).Should().Equal("plug");
        world.DetectedAudits.Should().Be(1);
    }

    private static DeviceSighting Sighting(string identifier, string metadataJson = """{"host":"10.0.0.5","port":8080}""") =>
        new("ble", identifier, null, metadataJson);

    private static IEnumerable<string> Identifiers(IEnumerable<DiscoveredCandidate> rows) => rows.Select(row => row.Identifier);
}

using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

public sealed class ManagedDirectoryTests : IDisposable
{
    private readonly ManagedHarness harness = new();

    public void Dispose() => harness.Dispose();

    [Fact]
    public void A_directory_that_does_not_exist_stops_the_boot_and_names_the_path()
    {
        var missing = Path.Combine(harness.Directory_, "absent");
        var configuration = new ConfigurationManager();
        configuration["Managed:Directory"] = missing;

        var act = () => configuration.AddManagedDirectory(new FakeTimeProvider());

        act.Should().Throw<ManagedDirectoryException>().Which.Path.Should().Be(missing);
    }

    [Fact]
    public void A_file_that_is_not_json_stops_the_boot_and_names_the_file()
    {
        harness.Write("broken.json", "{ not json");
        var configuration = new ConfigurationManager();
        configuration["Managed:Directory"] = harness.Directory_;

        var act = () => configuration.AddManagedDirectory(new FakeTimeProvider());

        act.Should().Throw<ManagedDirectoryException>().Which.Path.Should().EndWith("broken.json");
    }

    [Fact]
    public void Without_a_directory_setting_nothing_is_added()
    {
        var configuration = new ConfigurationManager();
        var before = ((IConfigurationBuilder)configuration).Sources.Count;

        var state = configuration.AddManagedDirectory(new FakeTimeProvider());

        state.Directory.Should().BeNull();
        ((IConfigurationBuilder)configuration).Sources.Should().HaveCount(before);
    }

    [Fact]
    public void Keys_outside_the_managed_sections_stay_readable_while_the_directory_is_faulted()
    {
        harness.Write("a.json", """{ "Database": { "Password": "kept" }, "Managed": { "Widget": { "Limit": 3 } } }""");
        harness.Configuration["Managed:Directory"] = harness.Directory_;
        var state = harness.Configuration.AddManagedDirectory(harness.Time);

        harness.Write("b.json", "{ not json");
        harness.Poll();

        state.Fault.Should().NotBeNull();
        harness.Configuration["Database:Password"].Should().Be("kept");
        harness.Configuration["Managed:Widget:Limit"].Should().Be("3");
    }

    [Fact]
    public void Every_json_file_is_a_source_and_a_later_file_wins_on_the_same_key()
    {
        harness.Write("a.json", """{ "Managed": { "Widget": { "Limit": 1, "Keep": "a" } } }""");
        harness.Write("b.json", """{ "Managed": { "Widget": { "Limit": 2 } } }""");
        harness.Write("notes.txt", "not read");
        var configuration = new ConfigurationManager();
        configuration["Managed:Directory"] = harness.Directory_;

        configuration.AddManagedDirectory(new FakeTimeProvider());

        configuration["Managed:Widget:Limit"].Should().Be("2");
        configuration["Managed:Widget:Keep"].Should().Be("a");
    }

    [Fact]
    public void A_change_on_disk_is_seen_after_one_poll_interval()
    {
        harness.Write("a.json", """{ "Key": "one" }""");
        var configuration = new ConfigurationManager();
        configuration["Managed:Directory"] = harness.Directory_;
        configuration.AddManagedDirectory(harness.Time);

        harness.Write("a.json", """{ "Key": "two" }""");
        harness.Time.Advance(ManagedDirectoryConfiguration.PollInterval);

        configuration["Key"].Should().Be("two");
    }
}

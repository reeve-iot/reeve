using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Reeve.Api.ClusterHost;
using Reeve.Api.Configuration;
using Reeve.Cluster.Redis;
using Xunit;

namespace Reeve.Api.Tests.ClusterHost;

[Collection("secret environment")]
public sealed class ClusterAskAuthenticationTests
{
    private const string Database = "Host=db.invalid;Port=5432;Database=reeve;Username=reeve;Password=unused";
    private const string Key = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string PreviousKey = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private static ServiceProvider Compose(IConfiguration configuration, bool migrateOnly = false)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReeveClusterHost(configuration, new StartupWatchdog(new FakeTimeProvider()), migrateOnly);
        return services.BuildServiceProvider();
    }

    private static ServiceProvider Compose(params (string Key, string? Value)[] settings) =>
        Compose(new ConfigurationBuilder()
            .AddInMemoryCollection(new[] { ("REPLICA_ID", (string?)"r1"), ("ConnectionStrings:PrimaryDatabase", Database) }
                .Concat(settings)
                .Select(s => new KeyValuePair<string, string?>(s.Item1, s.Item2)))
            .Build());

    private static string Validate(ServiceProvider provider)
    {
        var read = () => provider.GetRequiredService<IOptions<ClusterAskAuthenticationOptions>>().Value;
        return read.Should().Throw<OptionsValidationException>().Which.Message;
    }

    [Fact]
    public void The_key_is_read_from_a_file_and_signs_the_relay_with_its_utf8_bytes()
    {
        const string name = "Cluster__Redis__AskAuthenticationKey_FILE";
        var previous = Environment.GetEnvironmentVariable(name);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, Key + "\n");
            Environment.SetEnvironmentVariable(name, path);
            using var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["REPLICA_ID"] = "r1",
                ["ConnectionStrings:PrimaryDatabase"] = Database,
            });
            configuration.AddSecretFiles();

            using var provider = Compose(configuration);

            provider.GetRequiredService<IOptions<ClusterAskAuthenticationOptions>>().Value.AskAuthenticationKey.Should().Be(Key);
            var relay = provider.GetRequiredService<IOptions<ClusterRedisOptions>>().Value;
            relay.AskAuthenticationKey.Should().Equal(Encoding.UTF8.GetBytes(Key));
            relay.AskAuthenticationPreviousKeys.Should().BeEmpty();
            relay.AcceptUnauthenticatedAsks.Should().BeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
            File.Delete(path);
        }
    }

    [Fact]
    public void A_serving_host_without_a_key_refuses_to_start_and_names_the_setting_and_the_escape_hatch()
    {
        using var provider = Compose();

        var message = Validate(provider);

        message.Should().Contain("Cluster:Redis:AskAuthenticationKey is required")
            .And.Contain("Cluster:Redis:AskAuthenticationKey_FILE")
            .And.Contain("Cluster:Redis:AllowNoAskAuthenticationKey=true");
        provider.GetRequiredService<IOptions<ClusterRedisOptions>>().Value.AskAuthenticationKey.Should().BeNull();
    }

    [Fact]
    public void A_key_shorter_than_32_bytes_refuses_to_start_and_never_reaches_the_relay()
    {
        using var provider = Compose(("Cluster:Redis:AskAuthenticationKey", new string('k', 31)));

        Validate(provider).Should().Contain("Cluster:Redis:AskAuthenticationKey must be at least 32 bytes");
        provider.GetRequiredService<IOptions<ClusterRedisOptions>>().Value.AskAuthenticationKey.Should().BeNull();
    }

    [Fact]
    public void The_length_is_counted_in_utf8_bytes()
    {
        using var provider = Compose(("Cluster:Redis:AskAuthenticationKey", new string('é', 16)));

        provider.GetRequiredService<IOptions<ClusterAskAuthenticationOptions>>().Value.AskAuthenticationKey.Should().HaveLength(16);
        provider.GetRequiredService<IOptions<ClusterRedisOptions>>().Value.AskAuthenticationKey.Should().HaveCount(32);
    }

    [Fact]
    public void The_escape_hatch_runs_the_relay_unauthenticated()
    {
        using var provider = Compose(("Cluster:Redis:AllowNoAskAuthenticationKey", "true"));

        provider.GetRequiredService<IOptions<ClusterAskAuthenticationOptions>>().Value.AllowNoAskAuthenticationKey.Should().BeTrue();
        provider.GetRequiredService<IOptions<ClusterRedisOptions>>().Value.AskAuthenticationKey.Should().BeNull();
    }

    [Fact]
    public void The_previous_key_and_the_introduction_flag_reach_the_relay()
    {
        using var provider = Compose(
            ("Cluster:Redis:AskAuthenticationKey", Key),
            ("Cluster:Redis:AskAuthenticationPreviousKey", PreviousKey),
            ("Cluster:Redis:AcceptUnauthenticatedAsks", "true"));

        provider.GetRequiredService<IOptions<ClusterAskAuthenticationOptions>>().Value.Should().NotBeNull();
        var relay = provider.GetRequiredService<IOptions<ClusterRedisOptions>>().Value;
        relay.AskAuthenticationKey.Should().Equal(Encoding.UTF8.GetBytes(Key));
        relay.AskAuthenticationPreviousKeys.Should().ContainSingle().Which.Should().Equal(Encoding.UTF8.GetBytes(PreviousKey));
        relay.AcceptUnauthenticatedAsks.Should().BeTrue();
    }

    [Fact]
    public void A_short_previous_key_is_refused()
    {
        using var provider = Compose(
            ("Cluster:Redis:AskAuthenticationKey", Key),
            ("Cluster:Redis:AskAuthenticationPreviousKey", "short"));

        Validate(provider).Should().Contain("Cluster:Redis:AskAuthenticationPreviousKey must be at least 32 bytes");
    }

    [Fact]
    public void A_previous_key_without_a_current_key_is_refused()
    {
        using var provider = Compose(
            ("Cluster:Redis:AllowNoAskAuthenticationKey", "true"),
            ("Cluster:Redis:AskAuthenticationPreviousKey", PreviousKey));

        Validate(provider).Should().Contain("Cluster:Redis:AskAuthenticationPreviousKey only verifies during a rotation");
    }

    [Fact]
    public void Accepting_unauthenticated_asks_without_a_key_is_refused()
    {
        using var provider = Compose(
            ("Cluster:Redis:AllowNoAskAuthenticationKey", "true"),
            ("Cluster:Redis:AcceptUnauthenticatedAsks", "true"));

        Validate(provider).Should().Contain("Cluster:Redis:AcceptUnauthenticatedAsks only applies while introducing");
    }

    [Fact]
    public void The_migrate_only_job_runs_no_relay_and_needs_no_key()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["REPLICA_ID"] = "m", ["ConnectionStrings:PrimaryDatabase"] = Database })
            .Build();

        using var provider = Compose(configuration, migrateOnly: true);

        provider.GetService<IValidateOptions<ClusterAskAuthenticationOptions>>().Should().BeNull();
    }
}

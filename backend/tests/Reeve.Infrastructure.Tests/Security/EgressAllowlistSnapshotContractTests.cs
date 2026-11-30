using System.Net;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class EgressAllowlistSnapshotContractTests
{
    [Fact]
    public void Snapshot_ExposesConfiguredHostsPrivateHostsAndAddresses()
    {
        var snapshot = TestEgressAllowlistProvider.BuildSnapshot(new TestAllowlist
        {
            AllowedHosts = ["public.example.com"],
            AllowedPrivateHosts = ["lan.internal"],
            AllowedAddresses = [IPAddress.Parse("198.51.100.4")],
        });

        snapshot.AllowedHostPatterns.Should().ContainSingle(p => p.MatchesHost("public.example.com"));
        snapshot.AllowedPrivateHostPatterns.Should().ContainSingle(p => p.MatchesHost("lan.internal"));
        snapshot.AllowedAddresses.Should().Contain(IPAddress.Parse("198.51.100.4"));
    }

    [Fact]
    public void Provider_contract_returns_its_current_snapshot()
    {
        IEgressAllowlistProvider provider = new TestEgressAllowlistProvider(TestEgressAllowlistProvider.Empty);

        provider.Current.AllowedHostPatterns.Should().BeEmpty();
        provider.Current.Should().BeSameAs(TestEgressAllowlistProvider.Empty);
    }

    [Fact]
    public void Configured_entries_build_the_three_lists_and_are_kept_for_the_admin_listing()
    {
        var entries = new[]
        {
            new ConfiguredEgressEntry(EgressAllowlistEntryKind.Host, "public.example.com", "docs"),
            new ConfiguredEgressEntry(EgressAllowlistEntryKind.PrivateHost, "lan.internal", null),
            new ConfiguredEgressEntry(EgressAllowlistEntryKind.IpAddress, "198.51.100.4", null),
        };

        var snapshot = EgressAllowlistSnapshot.FromEntries(entries);

        snapshot.AllowedHostPatterns.Should().ContainSingle(p => p.MatchesHost("public.example.com"));
        snapshot.AllowedPrivateHostPatterns.Should().ContainSingle(p => p.MatchesHost("lan.internal"));
        snapshot.AllowedAddresses.Should().Contain(IPAddress.Parse("198.51.100.4"));
        snapshot.ConfiguredEntries.Should().Equal(entries);
    }

    [Fact]
    public void A_database_snapshot_carries_no_configured_entries()
    {
        var row = new EgressAllowlistEntry(Guid.NewGuid(), EgressAllowlistEntryKind.Host,
            "row.example", true, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

        var snapshot = EgressAllowlistSnapshot.Build([row], Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        snapshot.ConfiguredEntries.Should().BeEmpty();
        snapshot.AllowedHostPatterns.Should().ContainSingle(p => p.MatchesHost("row.example"));
    }

    private static EgressAllowlistEntry Row(EgressAllowlistEntryKind kind, string pattern) =>
        new(Guid.NewGuid(), kind, pattern, true, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static SsrfGuard GuardOver(EgressAllowlistSnapshot snapshot) =>
        new(Microsoft.Extensions.Options.Options.Create(new SsrfGuardOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SsrfGuard>.Instance,
            HostTlsTrust.None, CertificateRejectionAlertReporter.None,
            allowlistProvider: new TestEgressAllowlistProvider(snapshot));

    [Fact]
    public void Stored_host_rows_that_are_all_invalid_keep_the_host_list_strict()
    {
        var snapshot = EgressAllowlistSnapshot.Build(
            [Row(EgressAllowlistEntryKind.Host, "bad pattern with spaces/and/path"), Row(EgressAllowlistEntryKind.Host, "https://registry.example.com")],
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        var guard = GuardOver(snapshot);

        guard.Invoking(g => g.ValidateUrl("https://registry.example.com/v2/"))
            .Should().Throw<SsrfBlockedException>().Which.Reason.Should().Be(SsrfBlockReason.HostNotAllowlisted);
        guard.Invoking(g => g.ValidateUrl("https://anything.example.org/"))
            .Should().Throw<SsrfBlockedException>().Which.Reason.Should().Be(SsrfBlockReason.HostNotAllowlisted);
    }

    [Fact]
    public void An_invalid_stored_host_row_is_skipped_while_the_valid_rows_still_admit()
    {
        var snapshot = EgressAllowlistSnapshot.Build(
            [Row(EgressAllowlistEntryKind.Host, "https://registry.example.com"), Row(EgressAllowlistEntryKind.Host, "api.example.com")],
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        var guard = GuardOver(snapshot);

        guard.Invoking(g => g.ValidateUrl("https://api.example.com/")).Should().NotThrow();
        guard.Invoking(g => g.ValidateUrl("https://registry.example.com/")).Should().Throw<SsrfBlockedException>();
    }

    [Fact]
    public void Without_host_rows_the_host_list_stays_open()
    {
        var snapshot = EgressAllowlistSnapshot.Build(
            [Row(EgressAllowlistEntryKind.PrivateHost, "nas.lan")],
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        GuardOver(snapshot).Invoking(g => g.ValidateUrl("https://anything.example.org/")).Should().NotThrow();
    }

    [Theory]
    [InlineData("[fd00::20]", "http://[fd00::20]:8123/")]
    [InlineData("b\u00fccher.example", "https://xn--bcher-kva.example/")]
    [InlineData("xn--bcher-kva.example", "https://b\u00fccher.example/")]
    public void A_strict_list_admits_an_address_literal_or_international_name_it_names(string pattern, string url)
    {
        var snapshot = EgressAllowlistSnapshot.Build(
            [Row(EgressAllowlistEntryKind.Host, "api.example.com"), Row(EgressAllowlistEntryKind.Host, pattern)],
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        var guard = GuardOver(snapshot);

        guard.Invoking(g => g.ValidateUrl(url)).Should().NotThrow();
        guard.Invoking(g => g.ValidateUrl("http://[fd00::21]/")).Should().Throw<SsrfBlockedException>();
    }
}

using System.Net;
using AwesomeAssertions;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Security;

namespace Reeve.Infrastructure.Tests.Configuration.Managed;

public sealed class ManagedEgressTests
{
    private static ManagedEgressEntryOptions Entry(string? kind, string? pattern, string? note = null) =>
        new() { Kind = kind, Pattern = pattern, Note = note };

    [Fact]
    public void Valid_entries_of_every_kind_pass()
    {
        var problems = ManagedEgress.Validate(new ManagedEgressOptions
        {
            Entries = [Entry("Host", "api.example.com"), Entry("privatehost", "*.lan"), Entry("IpAddress", "10.0.0.4", "nas")],
        });

        problems.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Bogus", "a.example.com")]
    [InlineData(null, "a.example.com")]
    [InlineData("IpAddress", "not-an-ip")]
    [InlineData("IpAddress", "10.0.0.0/8")]
    [InlineData("Host", "")]
    [InlineData("Host", "bad pattern with spaces/and/path")]
    [InlineData("Host", "https://registry.example.com")]
    [InlineData("PrivateHost", "https://nas.lan")]
    [InlineData("PrivateHost", "nas.lan/admin")]
    public void An_entry_with_a_bad_kind_or_pattern_is_reported_with_its_index(string? kind, string? pattern)
    {
        var problems = ManagedEgress.Validate(new ManagedEgressOptions { Entries = [Entry("Host", "ok.example.com"), Entry(kind, pattern)] });

        problems.Should().ContainSingle().Which.Should().StartWith("Entries:1:");
    }

    [Fact]
    public void A_note_over_the_limit_is_reported()
    {
        var problems = ManagedEgress.Validate(new ManagedEgressOptions
        {
            Entries = [Entry("Host", "a.example.com", new string('n', ManagedEgress.MaxNoteLength + 1))],
        });

        problems.Should().ContainSingle().Which.Should().Contain("Note");
    }

    [Fact]
    public void Build_dedupes_by_kind_and_case_insensitive_pattern_and_fills_the_three_lists()
    {
        var snapshot = ManagedEgress.Build(new ManagedEgressOptions
        {
            Entries = [Entry("Host", "Api.Example.com"), Entry("host", "api.example.com"), Entry("PrivateHost", "nas.lan"), Entry("IpAddress", "192.0.2.7", " cam ")],
        });

        snapshot.ConfiguredEntries.Should().HaveCount(3);
        snapshot.ConfiguredEntries.Single(e => e.Kind == EgressAllowlistEntryKind.IpAddress).Note.Should().Be("cam");
        snapshot.AllowedHostPatterns.Should().ContainSingle(p => p.MatchesHost("api.example.com"));
        snapshot.AllowedPrivateHostPatterns.Should().ContainSingle(p => p.MatchesHost("nas.lan"));
        snapshot.AllowedAddresses.Should().Contain(IPAddress.Parse("192.0.2.7"));
    }
}

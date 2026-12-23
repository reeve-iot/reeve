using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Application.Configuration;
using Reeve.Domain.Entities;
using Reeve.Infrastructure.Configuration.Managed;
using Reeve.Infrastructure.Security;
using Reeve.Infrastructure.Security.Reconciling;

namespace Reeve.Infrastructure.Tests.Security;

public sealed class EgressAllowlistSnapshotBuildTests
{
    [Fact]
    public void Build_omits_malformed_database_rows_and_keeps_valid_ones()
    {
        var malformed = new EgressRow(Guid.NewGuid(), EgressAllowlistEntryKind.IpAddress, "not-an-address");
        var valid = new EgressRow(Guid.NewGuid(), EgressAllowlistEntryKind.Host, "row.example");

        var state = EgressAllowlistSnapshot.Build([malformed, valid], NullLogger.Instance);

        state.AllowedHostPatterns.Should().ContainSingle(pattern => pattern.MatchesHost("row.example"));
        state.AllowedAddresses.Should().BeEmpty();
    }
}

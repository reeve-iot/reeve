using AwesomeAssertions;
using Reeve.Application.ReplicaStatus;

namespace Reeve.Application.Tests.ReplicaStatus;

public sealed class PoolClientFaultTextTests
{
    [Fact]
    public void A_build_mismatch_that_lasted_names_the_pool_both_builds_and_the_ten_minutes_without_calling_it_a_refusal()
    {
        var fault = new PoolClientFaultStatus("garage", PoolClientFaultKind.BuildMismatch, new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero), [], null, "1.6.0+new", "1.5.0+old");

        var sentences = PoolClientFaultText.Sentences("reeve-0", fault).ToList();

        var sentence = sentences.Should().ContainSingle().Subject;
        sentence.Should().Contain("Pool 'garage' runs build 1.5.0+old beside this replica's build 1.6.0+new for more than 10 minutes");
        sentence.Should().NotContain("refuses").And.NotContain("build_mismatch");
    }
}

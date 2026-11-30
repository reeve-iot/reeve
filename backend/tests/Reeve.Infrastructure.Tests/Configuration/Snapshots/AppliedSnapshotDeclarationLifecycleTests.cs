using AwesomeAssertions;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotDeclarationLifecycleTests : IDisposable
{
    private readonly AppliedSnapshotHarness harness = new();

    public void Dispose() => harness.Dispose();

    private async Task<string> BootAsync()
    {
        harness.Declare("""{ "Name": "a" }""");
        harness.Boot();
        await harness.ValidateAsync();
        return harness.Declaration.Candidate!.Sha;
    }

    [Fact]
    public async Task A_running_declaration_follows_the_configuration()
    {
        var before = await BootAsync();

        harness.Declare("""{ "Name": "b" }""");
        harness.Poll();

        harness.Declaration.Candidate!.Sha.Should().NotBe(before);
    }

    [Fact]
    public async Task A_disposed_declaration_stops_following_the_configuration()
    {
        var before = await BootAsync();
        harness.Declaration.Dispose();

        harness.Declare("""{ "Name": "b" }""");
        harness.Poll();

        harness.Declaration.Candidate!.Sha.Should().Be(before);
    }

    [Fact]
    public async Task Starting_a_running_declaration_again_leaves_one_watch_which_disposal_releases()
    {
        var before = await BootAsync();
        harness.Declaration.Start();
        harness.Declaration.Dispose();

        harness.Declare("""{ "Name": "b" }""");
        harness.Poll();

        harness.Declaration.Candidate!.Sha.Should().Be(before);
    }
}

using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotRedactionTests : IDisposable
{
    private readonly AppliedSnapshotHarness harness = new();

    public void Dispose() => harness.Dispose();

    [Fact]
    public async Task The_active_secret_stays_masked_while_a_different_declaration_is_refreshed_past_the_rotation_retention()
    {
        harness.Declare("""{ "Name": "a", "Token": "active-secret-value" }""");
        harness.Boot();
        await harness.ValidateAsync();
        var active = harness.Declaration.Candidate!;
        var loader = harness.Provider!.GetRequiredService<IAppliedSnapshotLoader>();
        await loader.LoadAsync(1, active.Sha, active.Document, CancellationToken.None);

        harness.Declare("""{ "Name": "a", "Token": "pending-secret-value" }""");
        harness.Poll();
        await harness.StatusAsync();
        harness.Time.Advance(TimeSpan.FromHours(25));
        await harness.StatusAsync();

        harness.Secrets.Mask("x active-secret-value y").Should().NotContain("active-secret-value");
        harness.Secrets.Mask("x pending-secret-value y").Should().NotContain("pending-secret-value");
    }

    [Fact]
    public async Task The_resolved_file_secret_of_the_active_snapshot_stays_masked_while_the_declaration_points_elsewhere()
    {
        var active = harness.SecretFile("active.txt", "active-file-secret");
        var pending = harness.SecretFile("pending.txt", "pending-file-secret");
        harness.Declare($$"""{ "Name": "a", "Token_FILE": "{{active.Replace("\\", "\\\\")}}" }""");
        harness.Boot();
        await harness.ValidateAsync();
        var candidate = harness.Declaration.Candidate!;
        var loader = harness.Provider!.GetRequiredService<IAppliedSnapshotLoader>();
        await loader.LoadAsync(1, candidate.Sha, candidate.Document, CancellationToken.None);

        harness.Declare($$"""{ "Name": "a", "Token_FILE": "{{pending.Replace("\\", "\\\\")}}" }""");
        harness.Poll();
        await harness.StatusAsync();
        harness.Time.Advance(TimeSpan.FromHours(25));
        await harness.StatusAsync();

        harness.Secrets.Mask("x active-file-secret y").Should().NotContain("active-file-secret");
    }
}

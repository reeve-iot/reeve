using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotMaterialiseTests : IDisposable
{
    private readonly AppliedSnapshotHarness harness = new();

    public void Dispose() => harness.Dispose();

    private async Task<(IAppliedSnapshotLoader Loader, AppliedSnapshotCandidate Candidate)> BootAsync(string section)
    {
        harness.Declare(section);
        harness.Boot();
        await harness.ValidateAsync();
        return (harness.Provider!.GetRequiredService<IAppliedSnapshotLoader>(), harness.Declaration.Candidate!);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n")]
    public async Task A_secret_file_with_nothing_in_it_is_an_unresolved_reference(string contents)
    {
        var path = harness.SecretFile("blank", contents);
        var (loader, candidate) = await BootAsync($$"""{ "Name": "a", "Token_FILE": "{{path}}" }""");

        var installed = await loader.LoadAsync(1, candidate.Sha, candidate.Document, CancellationToken.None);

        installed.Record.Should().BeNull();
        installed.Unresolved.Should().ContainSingle().Which.Field.Should().Be("Token");
    }

    [Fact]
    public async Task A_secret_path_that_cannot_be_read_as_a_file_is_an_unresolved_reference()
    {
        var directory = Path.GetDirectoryName(harness.SecretFile("present", "present-secret-value"))!;
        var (loader, candidate) = await BootAsync($$"""{ "Name": "a", "Token_FILE": "{{directory}}" }""");

        var installed = await loader.LoadAsync(1, candidate.Sha, candidate.Document, CancellationToken.None);

        installed.Record.Should().BeNull();
        installed.Unresolved.Should().ContainSingle().Which.Field.Should().Be("Token");
    }

    [Fact]
    public async Task A_caller_that_is_already_cancelled_when_a_file_is_read_is_cancelled_and_the_file_is_not_called_unresolved()
    {
        var path = harness.SecretFile("token", "file-secret-value");
        var (loader, candidate) = await BootAsync($$"""{ "Name": "a", "Token_FILE": "{{path}}" }""");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var load = () => loader.LoadAsync(1, candidate.Sha, candidate.Document, cancelled.Token);

        await load.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_caller_that_is_already_cancelled_when_a_reference_answers_empty_is_cancelled_and_the_reference_is_not_called_unresolved()
    {
        harness.Resolver.Values["vault:kv/app#empty"] = string.Empty;
        var (loader, candidate) = await BootAsync("""{ "Name": "a", "Token_REF": "vault:kv/app#empty" }""");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var load = () => loader.LoadAsync(1, candidate.Sha, candidate.Document, cancelled.Token);

        await load.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_stored_document_that_does_not_fit_the_configuration_record_is_not_served_and_says_so()
    {
        var (loader, _) = await BootAsync("""{ "Name": "a" }""");

        var installed = await loader.LoadAsync(1, new string('a', 64), """{"config":{"Name":"a","Limit":"many"},"schema":1}""", CancellationToken.None);

        installed.Record.Should().BeNull();
        installed.Unresolved.Should().BeEmpty();
        installed.Problem.Should().NotBeNullOrEmpty();
    }
}

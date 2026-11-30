using AwesomeAssertions;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotCheckedDeclarationTests : IDisposable
{
    private const string Hanging = "vault:kv/app#hanging";

    private readonly AppliedSnapshotHarness harness = new();

    public void Dispose() => harness.Dispose();

    private async Task BootAsync(string reference = "vault:kv/app#token")
    {
        harness.Declare($$"""{ "Name": "a", "Token_REF": "{{reference}}" }""");
        harness.Boot();
        await harness.ValidateAsync();
    }

    [Fact]
    public async Task A_declaration_whose_references_were_not_checked_reports_no_sha()
    {
        await BootAsync();

        var status = harness.Declarations.Current().Single();

        status.Sha.Should().BeNull();
        status.Error.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_checked_declaration_reports_its_sha_with_the_references_that_did_not_resolve()
    {
        await BootAsync();

        var status = await harness.StatusAsync();

        status!.Sha.Should().Be(harness.Declaration.Candidate!.Sha);
        status.UnresolvedReferences.Should().ContainSingle().Which.Field.Should().Be("Token");
    }

    [Fact]
    public async Task A_checked_declaration_whose_references_resolve_reports_none_unresolved()
    {
        harness.Resolver.Values["vault:kv/app#token"] = "secret-value";
        await BootAsync();

        var status = await harness.StatusAsync();

        status!.Sha.Should().NotBeNull();
        status.UnresolvedReferences.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reload_that_changes_the_declaration_unreports_the_sha_until_the_next_check()
    {
        await BootAsync();
        await harness.StatusAsync();
        harness.Declare("""{ "Name": "b", "Token_REF": "vault:kv/app#token" }""");
        harness.Poll();

        var raced = harness.Declarations.Current().Single();

        raced.Sha.Should().BeNull();
        (await harness.StatusAsync())!.Sha.Should().Be(harness.Declaration.Candidate!.Sha);
    }

    [Fact]
    public async Task A_reload_that_leaves_the_declaration_unchanged_does_not_drop_a_checked_sha()
    {
        await BootAsync();
        var before = await harness.StatusAsync();
        harness.ChangeUnrelatedSetting("changed");
        harness.Poll();

        var after = harness.Declarations.Current().Single();

        after.Sha.Should().NotBeNull().And.Be(before!.Sha);
        after.UnresolvedReferences.Should().NotBeEmpty().And.Equal(before.UnresolvedReferences);
    }

    [Fact]
    public async Task A_check_that_finishes_after_the_declaration_was_replaced_does_not_vouch_for_the_new_declaration()
    {
        harness.Resolver.Hanging.Add(Hanging);
        await BootAsync(Hanging);
        var running = harness.CheckAsync();
        await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        harness.Declare($$"""{ "Name": "b", "Token_REF": "{{Hanging}}" }""");
        harness.Poll();

        harness.Time.Advance(harness.Schedule.Budget);
        await running;

        harness.Declarations.Current().Single().Sha.Should().BeNull("the references of the new declaration were never checked");
    }

    [Fact]
    public async Task A_check_that_was_replaced_by_a_newer_one_and_finishes_last_does_not_overwrite_the_newer_result()
    {
        harness.Resolver.Hanging.Add(Hanging);
        await BootAsync(Hanging);
        using var slowDeadline = new CancellationTokenSource();
        var slow = harness.Declaration.CheckAsync(slowDeadline.Token, CancellationToken.None, CancellationToken.None);
        (await harness.Resolver.Entered.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        harness.Resolver.Values["vault:kv/app#token"] = "secret-value";
        harness.Declare("""{ "Name": "b", "Token_REF": "vault:kv/app#token" }""");
        harness.Poll();
        await harness.Declaration.CheckAsync(CancellationToken.None, CancellationToken.None, CancellationToken.None);

        await slowDeadline.CancelAsync();
        await slow;

        var status = harness.Declarations.Current().Single();
        status.Sha.Should().Be(harness.Declaration.Candidate!.Sha, "the newest check published and the abandoned one did not replace it");
        status.UnresolvedReferences.Should().BeEmpty();
    }

    [Fact]
    public async Task A_declaration_with_a_shape_error_reports_the_error_and_needs_no_check()
    {
        harness.Declare("""{ "Limit": 3 }""");
        harness.Boot();
        await harness.ValidateAsync();

        var status = harness.Declarations.Current().Single();

        status.Sha.Should().BeNull();
        status.Error.Should().Contain("Name is required");
    }
}

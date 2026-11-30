using AwesomeAssertions;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotCanonicalFormTests
{
    private static string ShaOf(string section, AppliedSnapshotTestFeature? feature = null)
    {
        using var harness = new AppliedSnapshotHarness();
        harness.Declare(section);
        harness.Boot(feature);
        harness.Declaration.Start();
        return harness.Declaration.Candidate!.Sha;
    }

    [Fact]
    public void Key_order_whitespace_and_comments_do_not_change_the_sha()
    {
        var compact = ShaOf("""{ "Name": "a", "Limit": 3 }""");

        var spread = ShaOf("""
            {
                // the same content, written differently
                "Limit": 3,

                "Name": "a"
            }
            """);

        spread.Should().Be(compact);
    }

    [Fact]
    public void A_changed_value_changes_the_sha()
    {
        ShaOf("""{ "Name": "a", "Limit": 4 }""").Should().NotBe(ShaOf("""{ "Name": "a", "Limit": 3 }"""));
    }

    [Fact]
    public void The_same_content_under_another_schema_version_has_another_sha()
    {
        var first = ShaOf("""{ "Name": "a" }""", new AppliedSnapshotTestFeature { SchemaVersion = 1 });

        ShaOf("""{ "Name": "a" }""", new AppliedSnapshotTestFeature { SchemaVersion = 2 }).Should().NotBe(first);
    }

    [Fact]
    public void A_changed_inline_secret_is_a_new_sha()
    {
        ShaOf("""{ "Name": "a", "Token": "inline-secret-two" }""")
            .Should().NotBe(ShaOf("""{ "Name": "a", "Token": "inline-secret-one" }"""));
    }

    [Fact]
    public async Task Rotating_the_target_of_a_secret_file_keeps_the_sha_and_reaches_the_resolved_value()
    {
        using var harness = new AppliedSnapshotHarness();
        var path = harness.SecretFile("token", "first-secret-value");
        harness.Declare($$"""{ "Name": "a", "Token_FILE": "{{path}}" }""");
        harness.Boot();
        harness.Declaration.Start();
        var before = harness.Declaration.Candidate!.Sha;

        harness.SecretFile("token", "rotated-secret-value");
        await harness.CheckAsync();

        harness.Declaration.Candidate!.Sha.Should().Be(before);
        (await harness.Declaration.ResolveAsync(harness.Declaration.Candidate!, CancellationToken.None))!.Config!.Token.Should().Be("rotated-secret-value");
    }

    [Fact]
    public async Task Rotating_the_target_of_a_secret_reference_keeps_the_sha_and_reaches_the_resolved_value()
    {
        using var harness = new AppliedSnapshotHarness();
        harness.Resolver.Values["vault:kv/app#token"] = "first-secret-value";
        harness.Declare("""{ "Name": "a", "Token_REF": "vault:kv/app#token" }""");
        harness.Boot();
        harness.Declaration.Start();
        var before = harness.Declaration.Candidate!.Sha;

        harness.Resolver.Values["vault:kv/app#token"] = "rotated-secret-value";

        harness.Declaration.Candidate!.Sha.Should().Be(before);
        (await harness.Declaration.ResolveAsync(harness.Declaration.Candidate!, CancellationToken.None))!.Config!.Token.Should().Be("rotated-secret-value");
    }

    [Fact]
    public void A_reference_and_an_inline_value_of_the_same_secret_are_different_declarations()
    {
        var byFile = ShaOf("""{ "Name": "a", "Token_FILE": "/run/secrets/token" }""");

        ShaOf("""{ "Name": "a", "Token": "shared-secret-value" }""").Should().NotBe(byFile);
    }

    [Fact]
    public void The_stored_document_keeps_a_reference_as_a_reference_and_does_not_hold_an_inline_value()
    {
        using var harness = new AppliedSnapshotHarness();
        harness.Declare("""
            { "Name": "a", "Token": "inline-secret-value",
              "Endpoints": [ { "Url": "https://a.example", "Password_FILE": "/run/secrets/password" },
                             { "Url": "https://b.example", "Password_REF": "vault:kv/app#password" } ] }
            """);
        harness.Boot();
        harness.Declaration.Start();

        var document = harness.Declaration.Candidate!.Document;

        document.Should().NotContain("inline-secret-value");
        document.Should().Contain("/run/secrets/password").And.Contain("vault:kv/app#password").And.Contain("https://a.example");
    }

    [Fact]
    public void An_inline_value_is_protected_when_the_document_is_read_and_not_when_the_declaration_is_evaluated()
    {
        using var harness = new AppliedSnapshotHarness { Protection = new RefusingDataProtectionProvider() };
        harness.Declare("""{ "Name": "a", "Token": "inline-secret-value" }""");
        harness.Boot();
        harness.Declaration.Start();

        var candidate = harness.Declaration.Candidate;

        candidate.Should().NotBeNull();
        var read = () => candidate!.Sealed();
        read.Should().Throw<System.Security.Cryptography.CryptographicException>();
    }

    [Fact]
    public async Task A_declared_inline_value_is_part_of_the_resolved_candidate()
    {
        using var harness = new AppliedSnapshotHarness();
        harness.Declare("""{ "Name": "a", "Token": "inline-secret-value" }""");
        harness.Boot();
        harness.Declaration.Start();

        var material = (await harness.Declaration.ResolveAsync(harness.Declaration.Candidate!, CancellationToken.None))!;

        material.Config!.Token.Should().Be("inline-secret-value");
        material.Unresolved.Should().BeEmpty();
    }
}

internal sealed class RefusingDataProtectionProvider : Microsoft.AspNetCore.DataProtection.IDataProtectionProvider
{
    public Microsoft.AspNetCore.DataProtection.IDataProtector CreateProtector(string purpose) => new RefusingProtector();

    private sealed class RefusingProtector : Microsoft.AspNetCore.DataProtection.IDataProtector
    {
        public Microsoft.AspNetCore.DataProtection.IDataProtector CreateProtector(string purpose) => this;

        public byte[] Protect(byte[] plaintext) => throw new InvalidOperationException("The key ring is not readable.");

        public byte[] Unprotect(byte[] protectedData) => throw new InvalidOperationException("The key ring is not readable.");
    }
}

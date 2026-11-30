using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Reeve.Application.Configuration;
using Reeve.Application.ReplicaStatus;
using Reeve.Infrastructure.Configuration.Managed;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

public sealed class AppliedSnapshotDeclarationTests : IDisposable
{
    private readonly AppliedSnapshotHarness harness = new();

    public void Dispose() => harness.Dispose();

    [Fact]
    public async Task A_valid_declaration_reports_its_sha_and_nothing_else()
    {
        harness.Declare("""{ "Name": "a", "Limit": 3 }""");
        harness.Boot();
        await harness.ValidateAsync();

        var status = await harness.StatusAsync();

        status.Should().NotBeNull();
        status!.Sha.Should().Be(harness.Declaration.Candidate!.Sha).And.HaveLength(64);
        status.Error.Should().BeNull();
        status.UnresolvedReferences.Should().BeEmpty();
        harness.Reporter.Open.Should().BeEmpty();
    }

    [Theory]
    [InlineData("""{ "Name": "a", "Limt": 3 }""", "Limt")]
    [InlineData("""{ "Name": "a", "Limit": -1 }""", "Limit must be positive")]
    [InlineData("""{ "Limit": 3 }""", "Name is required")]
    [InlineData("""{ "Name": "a", "Limit": "many" }""", "could not be read")]
    [InlineData("""{ "Name": "a", "Limit": "many" }""", "Limit has")]
    [InlineData("""{ "Name": "a", "Endpoints": [ { "Url": "https://a.example", "Pasword": "x" } ] }""", "Pasword")]
    [InlineData("""{ "Name": "a", "Limit_FILE": "/run/secrets/limit" }""", "Limit_FILE")]
    public async Task A_section_with_a_shape_error_is_reported_and_has_no_sha(string section, string named)
    {
        harness.Declare(section);
        harness.Boot();
        await harness.ValidateAsync();

        var status = await harness.StatusAsync();

        status!.Sha.Should().BeNull();
        status.Error.Should().Contain(named);
        harness.Declaration.Candidate.Should().BeNull();
        harness.Reporter.Open.Should().ContainSingle().Which.Feature.Should().Be(AppliedSnapshotTestFeature.Key);
    }

    [Fact]
    public async Task A_secret_given_in_two_forms_is_a_shape_error_that_does_not_echo_either_value()
    {
        harness.Declare("""{ "Name": "a", "Token": "inline-secret-value", "Token_REF": "vault:kv/app#token" }""");
        harness.Boot();
        await harness.ValidateAsync();

        var status = await harness.StatusAsync();

        status!.Sha.Should().BeNull();
        status.Error.Should().Contain("Token").And.NotContain("inline-secret-value");
    }

    [Fact]
    public async Task A_corrected_section_clears_the_error_and_reports_the_sha()
    {
        harness.Declare("""{ "Name": "a", "Limit": -1 }""");
        harness.Boot();
        await harness.ValidateAsync();
        harness.Reporter.Open.Should().NotBeEmpty();

        harness.Declare("""{ "Name": "a", "Limit": 2 }""");
        harness.Poll();

        (await harness.StatusAsync())!.Sha.Should().NotBeNull();
        harness.Reporter.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task A_reference_that_does_not_resolve_is_named_without_its_value_and_a_resolving_one_is_not_listed()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"reeve-missing-{Guid.NewGuid():N}");
        var present = harness.SecretFile("present", "present-secret-value");
        harness.Resolver.Values["vault:kv/app#known"] = "known-secret-value";
        harness.Declare($$"""
            { "Name": "a", "Token_REF": "vault:kv/app#known",
              "Endpoints": [ { "Url": "https://a.example", "Password_FILE": "{{missing}}" },
                             { "Url": "https://b.example", "Password_FILE": "{{present}}" },
                             { "Url": "https://c.example", "Password_REF": "vault:kv/app#absent" } ] }
            """);
        harness.Boot();
        await harness.ValidateAsync();

        var status = await harness.StatusAsync();

        status!.Sha.Should().NotBeNull("an unresolved reference does not make the shape invalid");
        status.UnresolvedReferences.Should().BeEquivalentTo(
        [
            new UnresolvedSnapshotReference("Endpoints:0:Password", missing),
            new UnresolvedSnapshotReference("Endpoints:2:Password", "vault:kv/app#absent"),
        ]);
        status.UnresolvedReferences.Select(item => item.Reference).Should().NotContain(["present-secret-value", "known-secret-value"]);
    }

    [Fact]
    public async Task A_resolved_reference_is_registered_for_log_redaction()
    {
        var path = harness.SecretFile("token", "file-secret-value");
        harness.Declare($$"""{ "Name": "a", "Token_FILE": "{{path}}" }""");
        harness.Boot();
        await harness.ValidateAsync();

        await harness.CheckAsync();

        harness.Secrets.Mask("sent file-secret-value upstream").Should().NotContain("file-secret-value");
    }

    [Fact]
    public async Task A_section_that_disappears_while_running_is_reported_missing_and_the_feature_stays_managed()
    {
        harness.Declare("""{ "Name": "a" }""");
        harness.Boot();
        await harness.ValidateAsync();

        harness.Remove();
        harness.Poll();

        var status = await harness.StatusAsync();
        status!.Sha.Should().BeNull();
        status.Error.Should().Be(DeclaredSnapshotStatus.DeclarationMissing);
        harness.Config.IsManaged.Should().BeTrue();
        harness.Reporter.Open.Should().ContainSingle().Which.Feature.Should().Be(AppliedSnapshotTestFeature.Key);
    }

    [Fact]
    public async Task A_section_that_returns_after_disappearing_is_reported_again()
    {
        harness.Declare("""{ "Name": "a" }""");
        harness.Boot();
        await harness.ValidateAsync();
        var sha = harness.Declaration.Candidate!.Sha;
        harness.Remove();
        harness.Poll();

        harness.Declare("""{ "Name": "a" }""");
        harness.Poll();

        (await harness.StatusAsync())!.Sha.Should().Be(sha);
        harness.Reporter.Open.Should().BeEmpty();
    }

    [Fact]
    public async Task A_boot_with_an_invalid_declaration_starts_and_serves_version_zero()
    {
        harness.Declare("""{ "Limit": -1, "Unknown": 1 }""");
        harness.Boot();

        var validate = () => harness.ValidateAsync();

        await validate.Should().NotThrowAsync();
        harness.Config.IsManaged.Should().BeTrue();
        harness.Config.TryGet().Should().BeSameAs(AppliedSnapshotTestFeature.VersionZero);
    }

    [Fact]
    public async Task A_boot_with_an_unresolvable_reference_starts_and_serves_version_zero()
    {
        harness.Declare("""{ "Name": "a", "Token_REF": "vault:kv/app#absent" }""");
        harness.Boot();

        var validate = () => harness.ValidateAsync();

        await validate.Should().NotThrowAsync();
        harness.Config.TryGet().Should().BeSameAs(AppliedSnapshotTestFeature.VersionZero);
    }

    [Fact]
    public void A_configured_directory_that_does_not_exist_still_stops_the_boot()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationManager();
        configuration["Managed:Directory"] = Path.Combine(Path.GetTempPath(), $"reeve-absent-{Guid.NewGuid():N}");

        var add = () => configuration.AddManagedDirectory(harness.Time);

        add.Should().Throw<ManagedDirectoryException>();
    }

    [Fact]
    public async Task A_feature_whose_section_is_present_at_boot_is_managed_and_refuses_writes()
    {
        harness.Declare("""{ "Name": "a" }""");
        harness.Boot();
        await harness.ValidateAsync();

        harness.Config.IsManaged.Should().BeTrue();
        harness.Config.Invoking(config => config.EnsureWritable()).Should().Throw<FeatureManagedException>()
            .Which.Feature.Should().Be(AppliedSnapshotTestFeature.Key);
        harness.Provider!.GetRequiredService<IManagedFeatures>().Keys.Should().Contain(AppliedSnapshotTestFeature.Key);
    }

    [Fact]
    public async Task A_feature_whose_section_is_absent_at_boot_is_unmanaged_declares_nothing_and_serves_version_zero()
    {
        harness.Boot();
        await harness.ValidateAsync();

        harness.Config.IsManaged.Should().BeFalse();
        harness.Config.Invoking(config => config.EnsureWritable()).Should().NotThrow();
        harness.Config.TryGet().Should().BeSameAs(AppliedSnapshotTestFeature.VersionZero);
        (await harness.StatusAsync()).Should().BeNull();
        harness.Declarations.Current().Should().BeEmpty();
    }

    [Fact]
    public async Task A_section_that_appears_after_boot_does_not_make_the_feature_managed()
    {
        harness.Boot();
        await harness.ValidateAsync();

        harness.Declare("""{ "Name": "a" }""");
        harness.Poll();

        harness.Config.IsManaged.Should().BeFalse();
        harness.Declarations.Current().Should().BeEmpty();
    }
}

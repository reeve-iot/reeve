using System.Text.Json.Nodes;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Secrets;
using Microsoft.Extensions.Configuration;
using Reeve.Application.Configuration.Snapshots;
using Reeve.Infrastructure.Configuration.Snapshots;

namespace Reeve.Infrastructure.Tests.Configuration.Snapshots;

internal sealed class AppliedSnapshotDefaultedConfig
{
    public string? Name { get; init; }

    public string? Secret { get; init; } = "built-in-default";
}

internal sealed class AppliedSnapshotFaultingConfig
{
    public string? Boom
    {
        get => null;
        init => throw new InvalidCastException("The setter refuses the value.");
    }
}

internal sealed class AppliedSnapshotShapeDescriptor<TConfig>(IReadOnlyList<string> secretFields, Func<TConfig, IReadOnlyList<string>>? validate = null)
    : IAppliedSnapshotDescriptor<TConfig>
    where TConfig : class
{
    public string Feature => "snapshot-shape";

    public string Section => "SnapshotTest";

    public int SchemaVersion => 1;

    public IReadOnlyList<string> SecretFields { get; } = secretFields;

    public string DataProtectionPurpose => "Reeve.Tests.SnapshotShape.v1";

    public IReadOnlyList<string> Validate(TConfig declared) => validate?.Invoke(declared) ?? [];
}

public sealed class AppliedSnapshotCodecShapeTests
{
    private const string SectionPath = "Managed:SnapshotTest";

    private static IConfigurationSection Section(params (string Key, string? Value)[] pairs) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(pairs.Select(pair => new KeyValuePair<string, string?>($"{SectionPath}:{pair.Key}", pair.Value)))
            .Build()
            .GetSection(SectionPath);

    private static AppliedSnapshotCodec<AppliedSnapshotTestConfig> TestCodec() => new(new AppliedSnapshotTestFeature(), c => c.Get<AppliedSnapshotTestConfig>());

    [Fact]
    public void A_secret_suffix_on_a_nested_setting_that_is_not_a_secret_is_refused()
    {
        var declared = TestCodec().Declare(
            Section(("Name", "a"), ("Endpoints:0:Url", "https://a.example"), ("Endpoints:0:Url_FILE", "/run/secrets/url")), SectionPath);

        declared.Problems.Should().ContainSingle().Which.Should().Contain("Endpoints:0:Url_FILE");
        declared.Sha.Should().BeNull();
    }

    [Fact]
    public void An_unknown_key_with_a_secret_suffix_is_reported_once()
    {
        var declared = TestCodec().Declare(Section(("Name", "a"), ("Bogus_FILE", "/run/secrets/bogus")), SectionPath);

        declared.Problems.Should().ContainSingle().Which.Should().Contain("Bogus_FILE");
    }

    [Theory]
    [InlineData("Token", "inline-secret-value")]
    [InlineData("Token_FILE", "/run/secrets/token")]
    [InlineData("Token_REF", "vault:kv/app#token")]
    public void A_secret_given_in_any_form_satisfies_a_rule_that_needs_a_value(string key, string value)
    {
        var feature = new AppliedSnapshotShapeDescriptor<AppliedSnapshotTestConfig>(
            ["Token"], config => string.IsNullOrEmpty(config.Token) ? ["Token is required"] : []);

        var declared = new AppliedSnapshotCodec<AppliedSnapshotTestConfig>(feature, c => c.Get<AppliedSnapshotTestConfig>()).Declare(Section(("Name", "a"), (key, value)), SectionPath);

        declared.Problems.Should().BeEmpty();
        declared.Sha.Should().NotBeNull();
    }

    [Fact]
    public void A_secret_given_in_no_form_still_fails_a_rule_that_needs_a_value()
    {
        var feature = new AppliedSnapshotShapeDescriptor<AppliedSnapshotTestConfig>(
            ["Token"], config => string.IsNullOrEmpty(config.Token) ? ["Token is required"] : []);

        var declared = new AppliedSnapshotCodec<AppliedSnapshotTestConfig>(feature, c => c.Get<AppliedSnapshotTestConfig>()).Declare(Section(("Name", "a")), SectionPath);

        declared.Problems.Should().Contain("Token is required");
    }

    [Fact]
    public void A_secret_declared_by_file_replaces_the_built_in_default_of_its_setting()
    {
        var feature = new AppliedSnapshotShapeDescriptor<AppliedSnapshotDefaultedConfig>(["Secret"]);

        var declared = new AppliedSnapshotCodec<AppliedSnapshotDefaultedConfig>(feature, c => c.Get<AppliedSnapshotDefaultedConfig>())
            .Declare(Section(("Name", "a"), ("Secret_FILE", "/run/secrets/secret")), SectionPath);

        declared.Problems.Should().BeEmpty();
        declared.Tree!.ContainsKey("Secret").Should().BeFalse("the built-in default must not outrank the declared file");
        declared.Tree["Secret_FILE"]!.GetValue<string>().Should().Be("/run/secrets/secret");
    }

    [Fact]
    public void A_fault_that_is_not_a_malformed_value_is_not_reported_as_one()
    {
        var feature = new AppliedSnapshotShapeDescriptor<AppliedSnapshotFaultingConfig>([]);
        var codec = new AppliedSnapshotCodec<AppliedSnapshotFaultingConfig>(feature, c => c.Get<AppliedSnapshotFaultingConfig>());

        var declare = () => codec.Declare(Section(("Boom", "x")), SectionPath);

        declare.Should().Throw<Exception>();
    }

    [Fact]
    public void A_list_element_with_a_secret_is_declared_without_a_problem()
    {
        var declared = TestCodec().Declare(
            Section(("Name", "a"), ("Endpoints:0:Url", "https://a.example"), ("Endpoints:0:Password_FILE", "/run/secrets/password")),
            SectionPath);

        declared.Problems.Should().BeEmpty();
        declared.Forms.Should().ContainSingle().Which.Display.Should().Be("Endpoints:0:Password");
    }

    [Fact]
    public async Task A_site_with_no_secret_registers_nothing_and_an_inline_secret_registers_once()
    {
        var registry = Substitute.For<IKnownSecretRegistry>();
        var resolver = Substitute.For<ISecretResolver>();
        var tree = new JsonObject { ["Name"] = "a", ["Endpoints"] = new JsonArray(new JsonObject { ["Url"] = "u", ["Password"] = "inline-secret-value" }) };

        var material = await new AppliedSnapshotCodec<AppliedSnapshotTestConfig>(new AppliedSnapshotTestFeature(), c => c.Get<AppliedSnapshotTestConfig>())
            .MaterialiseAsync(tree, resolver, registry, "active", CancellationToken.None, CancellationToken.None);

        material.Config!.Endpoints!.Single().Password.Should().Be("inline-secret-value");
        registry.Received(1).Register(Arg.Any<string>(), Arg.Any<string?>());
        registry.Received(1).Register(Arg.Any<string>(), "inline-secret-value");
    }
    [Theory]
    [InlineData(SecretProviderFailureKind.Unavailable, true)]
    [InlineData(SecretProviderFailureKind.NotFound, false)]
    [InlineData(SecretProviderFailureKind.Destroyed, false)]
    [InlineData(SecretProviderFailureKind.Forbidden, false)]
    public async Task A_reference_whose_source_did_not_answer_is_told_apart_from_one_that_has_no_value(SecretProviderFailureKind kind, bool unreachable)
    {
        var resolver = Substitute.For<ISecretResolver>();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns<Task<SecretValue>>(_ => throw new SecretProviderException(kind, "The source refused."));

        var material = await MaterialiseTokenReferenceAsync(resolver);

        material.Unresolved.Should().ContainSingle().Which.Field.Should().Be("Token");
        material.Unreachable.Should().BeEquivalentTo(unreachable ? ["Token"] : Array.Empty<string>());
    }

    [Fact]
    public async Task A_reference_whose_source_ran_out_of_time_did_not_answer()
    {
        var resolver = Substitute.For<ISecretResolver>();
        resolver.ResolveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns<Task<SecretValue>>(_ => throw new OperationCanceledException());

        var material = await MaterialiseTokenReferenceAsync(resolver);

        material.Unreachable.Should().BeEquivalentTo(["Token"]);
    }

    [Fact]
    public async Task A_file_that_is_not_there_has_no_value_rather_than_no_answer()
    {
        var tree = new JsonObject { ["Name"] = "a", ["Token_FILE"] = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "token") };

        var material = await new AppliedSnapshotCodec<AppliedSnapshotTestConfig>(new AppliedSnapshotTestFeature(), c => c.Get<AppliedSnapshotTestConfig>())
            .MaterialiseAsync(tree, Substitute.For<ISecretResolver>(), Substitute.For<IKnownSecretRegistry>(), "active", CancellationToken.None, CancellationToken.None, tolerateUnresolved: true);

        material.Unresolved.Should().ContainSingle();
        material.Unreachable.Should().BeEmpty();
    }

    private static Task<AppliedSnapshotMaterial<AppliedSnapshotTestConfig>> MaterialiseTokenReferenceAsync(ISecretResolver resolver) =>
        new AppliedSnapshotCodec<AppliedSnapshotTestConfig>(new AppliedSnapshotTestFeature(), c => c.Get<AppliedSnapshotTestConfig>())
            .MaterialiseAsync(new JsonObject { ["Name"] = "a", ["Token_REF"] = "ref:vault:kv/app#token" }, resolver, Substitute.For<IKnownSecretRegistry>(), "active",
                CancellationToken.None, CancellationToken.None, tolerateUnresolved: true);
}

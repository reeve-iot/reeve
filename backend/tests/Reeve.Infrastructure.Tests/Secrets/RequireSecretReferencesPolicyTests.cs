using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Secrets;
using Xunit;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class RequireSecretReferencesPolicyTests
{
    private static ISecretProviderRegistry WithProvider()
    {
        var registry = Substitute.For<ISecretProviderRegistry>();
        registry.Providers.Returns([Substitute.For<ISecretProvider>()]);
        return registry;
    }

    [Fact]
    public void Rejects_typed_values_in_sensitive_fields_when_required_and_provider_exists()
    {
        var submitted = new Dictionary<string, string> { ["token"] = "typed-value" };

        var act = () => RequireSecretReferencesPolicy.ValidateSubmittedValues(
            submitted, ["token"], required: true, WithProvider());

        act.Should().Throw<ArgumentException>().WithMessage("*requires*secret reference*");
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\t")]
    public void Rejects_whitespace_literals_because_they_are_stored_verbatim(string value)
    {
        var submitted = new Dictionary<string, string> { ["token"] = value };

        var act = () => RequireSecretReferencesPolicy.ValidateSubmittedValues(
            submitted, ["token"], required: true, WithProvider());

        act.Should().Throw<ArgumentException>().WithMessage("*requires*secret reference*");
    }

    [Fact]
    public void Allows_keep_sentinel_and_reference_values()
    {
        var submitted = new Dictionary<string, string>
        {
            ["unchanged"] = "***",
            ["bound"] = "ref:home-vault:app/token#value",
        };

        var act = () => RequireSecretReferencesPolicy.ValidateSubmittedValues(
            submitted, ["unchanged", "bound"], required: true, WithProvider());

        act.Should().NotThrow();
    }

    [Fact]
    public void Does_not_treat_an_empty_existing_value_as_a_new_policy_presence_error()
    {
        var submitted = new Dictionary<string, string> { ["token"] = string.Empty };

        var act = () => RequireSecretReferencesPolicy.ValidateSubmittedValues(
            submitted, ["token"], required: true, WithProvider());

        act.Should().NotThrow();
    }

    [Fact]
    public void Allows_existing_options_flow_literal_and_rejects_a_new_literal()
    {
        var existing = new Dictionary<string, string> { ["token"] = "old-secret" };
        var kept = () => RequireSecretReferencesPolicy.ValidateSubmittedValues(
            new Dictionary<string, string> { ["token"] = "old-secret" }, ["token"], true, WithProvider(), existing,
            new Dictionary<string, string> { ["token"] = "old-secret" });
        var replaced = () => RequireSecretReferencesPolicy.ValidateSubmittedValues(
            new Dictionary<string, string> { ["token"] = "new-secret" }, ["token"], true, WithProvider(), existing,
            new Dictionary<string, string> { ["token"] = "old-secret" });

        kept.Should().NotThrow();
        replaced.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Install_password_parameters_reject_new_literals_but_allow_reference_and_keep_forms()
    {
        var workload = new Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadManifest
        {
            Id = "worker",
            DisplayName = "Worker",
            Image = default!,
            Kind = default,
            Health = default!,
            Parameters = [new() { Name = "accessKey", Type = Reeve.Workloads.Abstractions.Contracts.Deployment.WorkloadParameterType.Password }],
        };
        var literal = () => RequireSecretReferencesPolicy.ValidateWorkloadParameters([workload],
            new Dictionary<string, string?> { ["accessKey"] = "typed-secret" }, null, true, WithProvider());
        var reference = () => RequireSecretReferencesPolicy.ValidateWorkloadParameters([workload],
            new Dictionary<string, string?> { ["accessKey"] = "ref:home-vault:app/key#value" }, null, true, WithProvider());
        var keep = () => RequireSecretReferencesPolicy.ValidateWorkloadParameters([workload],
            new Dictionary<string, string?> { ["accessKey"] = "***" }, null, true, WithProvider());

        literal.Should().Throw<ArgumentException>();
        reference.Should().NotThrow();
        keep.Should().NotThrow();
    }
}

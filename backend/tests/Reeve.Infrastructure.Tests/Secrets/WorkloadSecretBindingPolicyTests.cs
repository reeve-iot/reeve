using AwesomeAssertions;
using Reeve.Infrastructure.Secrets;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Contracts.Deployment;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class WorkloadSecretBindingPolicyTests
{
    private static readonly Reeve.Workloads.Core.WorkloadParameterSecretCodec Codec = new(
        Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("binding-policy-tests"));

    [Fact]
    public void A_password_reference_in_a_manifest_default_is_a_binding_change()
    {
        var workload = new WorkloadManifest
        {
            Id = "controller",
            DisplayName = "Controller",
            Image = new WorkloadImage { Ref = "registry.example/controller", Digest = "sha256:" + new string('a', 64) },
            Kind = WorkloadKind.Service,
            Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
            Parameters =
            [
                new WorkloadParameter
                {
                    Name = "apiPassword",
                    Type = WorkloadParameterType.Password,
                    Default = "ref:vault:apps/bridge#password",
                },
            ],
        };

        var changes = WorkloadSecretBindingPolicy.ChangesByWorkload(
            [workload], new Dictionary<string, IReadOnlyDictionary<string, string?>>(),
            new Dictionary<string, string?>(), Codec);

        changes.Should().ContainSingle(change => change.WorkloadId == "controller"
            && change.Change.Field == "apiPassword"
            && change.Change.CurrentReference == "ref:vault:apps/bridge#password");
    }

    [Fact]
    public void An_omitted_stored_reference_is_retained_without_a_binding_change()
    {
        var workload = PasswordWorkload();
        IReadOnlyDictionary<string, string?> prior = new Dictionary<string, string?>
        {
            ["apiPassword"] = "ref:vault:apps/bridge#password",
        };

        var candidate = WorkloadSecretBindingPolicy.BuildCandidate(workload, prior,
            new Dictionary<string, string?> { ["logLevel"] = "debug" }, Codec);

        candidate.Candidate["apiPassword"].Should().Be("ref:vault:apps/bridge#password");
        WorkloadSecretBindingPolicy.Changes([workload], candidate.Prior, candidate.Candidate).Should().BeEmpty();
    }

    [Fact]
    public void ChangesByWorkload_does_not_report_an_omitted_prior_reference_as_an_unbind()
    {
        var workload = PasswordWorkload();
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> prior =
            new Dictionary<string, IReadOnlyDictionary<string, string?>>
            {
                [workload.Id] = new Dictionary<string, string?>
                {
                    ["apiPassword"] = "ref:vault:apps/bridge#password",
                },
            };

        WorkloadSecretBindingPolicy.ChangesByWorkload([workload], prior,
            new Dictionary<string, string?>(), Codec).Should().BeEmpty();
    }

    [Fact]
    public void An_explicit_null_clears_a_stored_reference()
    {
        var workload = PasswordWorkload();
        IReadOnlyDictionary<string, string?> prior = new Dictionary<string, string?>
        {
            ["apiPassword"] = "ref:vault:apps/bridge#password",
        };

        var candidate = WorkloadSecretBindingPolicy.BuildCandidate(workload, prior,
            new Dictionary<string, string?> { ["apiPassword"] = null }, Codec);

        candidate.Candidate.GetValueOrDefault("apiPassword").Should().BeNull();
        WorkloadSecretBindingPolicy.Changes([workload], candidate.Prior, candidate.Candidate)
            .Should().ContainSingle(change => change.PreviousReference == "ref:vault:apps/bridge#password"
                && change.CurrentReference == null);
    }

    [Fact]
    public void An_ambiguous_existing_claim_is_removed_from_the_effective_candidate()
    {
        var workload = WorkloadWithVolume("controller", "state");
        IReadOnlyDictionary<string, string?> prior = new Dictionary<string, string?>
        {
            ["existingClaim.state"] = "reeve-wl-controller-state-abc12345",
        };
        var submitted = new Dictionary<string, string?>
        {
            ["existingClaim.state"] = "reeve-wl-controller-state-abc12345",
        };

        var candidate = WorkloadSecretBindingPolicy.BuildCandidate(workload, prior, submitted, Codec,
            new HashSet<string>(StringComparer.Ordinal) { "existingClaim.state" });

        candidate.Candidate.Should().NotContainKey("existingClaim.state");
        candidate.DroppedKeys.Should().Contain("existingClaim.state");
    }

    [Fact]
    public void A_plaintext_resubmission_does_not_match_an_encrypted_stored_parameter()
    {
        var workload = PasswordWorkload();
        var protectedPrior = Codec.ProtectNamedParameters(
            new Dictionary<string, string?> { ["apiPassword"] = "literal-password" }, ["apiPassword"]);
        IReadOnlyDictionary<string, string?> submitted = new Dictionary<string, string?>
        {
            ["apiPassword"] = "literal-password",
        };

        WorkloadSecretBindingPolicy.MatchesStored(submitted,
            [protectedPrior.ToDictionary(pair => pair.Key, pair => (string?)pair.Value)], Codec).Should().BeFalse(
            "stored enc:v1 data is not the plaintext submitted by the operator");
    }

    [Fact]
    public void A_case_only_reference_change_is_a_binding_change()
    {
        var workload = PasswordWorkload();
        var prior = new Dictionary<string, string?>
        {
            ["apiPassword"] = "ref:vault:apps/bridge#password",
        };
        var candidate = WorkloadSecretBindingPolicy.BuildCandidate(workload, prior,
            new Dictionary<string, string?> { ["apiPassword"] = "ref:vault:Apps/bridge#password" }, Codec);

        WorkloadSecretBindingPolicy.Changes([workload], candidate.Prior, candidate.Candidate)
            .Should().ContainSingle(change => change.PreviousReference == "ref:vault:apps/bridge#password"
                && change.CurrentReference == "ref:vault:Apps/bridge#password");
    }

    [Fact]
    public void A_reference_in_a_non_password_parameter_is_rejected()
    {
        var workload = PasswordWorkload();
        var submitted = new Dictionary<string, string?> { ["logLevel"] = "ref:vault:apps/bridge#password" };
        var candidate = WorkloadSecretBindingPolicy.BuildCandidate(workload,
            new Dictionary<string, string?>(), submitted, Codec);
        WorkloadSecretBindingPolicy.Changes([workload], candidate.Prior, candidate.Candidate).Should().BeEmpty(
            "non-password references do not enter the binding permission decision");

        var act = () => WorkloadSecretBindingPolicy.ValidateReferences([workload], submitted,
            new SecretProviderRegistry(Array.Empty<Reeve.Application.Secrets.ISecretProvider>()), Codec);

        act.Should().Throw<ArgumentException>().WithMessage("*only allowed in workload password parameter*");
    }

    [Fact]
    public void An_encrypted_password_is_not_mistaken_for_a_reference_during_change_classification()
    {
        var workload = PasswordWorkload();
        var codec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(
            Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("binding-policy-tests"));
        var protectedPrior = codec.ProtectNamedParameters(
            new Dictionary<string, string?> { ["apiPassword"] = "old-password" },
            ["apiPassword"]);

        var candidate = WorkloadSecretBindingPolicy.BuildCandidate(workload,
            protectedPrior.ToDictionary(pair => pair.Key, pair => (string?)pair.Value),
            new Dictionary<string, string?> { ["apiPassword"] = "ref:vault:apps/bridge#password" }, codec);

        candidate.Prior["apiPassword"].Should().StartWith("enc:v1:");
        WorkloadSecretBindingPolicy.Changes([workload], candidate.Prior, candidate.Candidate)
            .Should().ContainSingle(change => change.PreviousReference == null
                && change.CurrentReference == "ref:vault:apps/bridge#password");
    }

    [Fact]
    public void First_install_verification_does_not_treat_an_encrypted_literal_as_a_reference()
    {
        var codec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(
            Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("stored-match-tests"));
        var protectedValues = codec.ProtectNamedParameters(
            new Dictionary<string, string?> { ["apiPassword"] = "old-password" },
            ["apiPassword"]);

        WorkloadSecretBindingPolicy.MatchesStored(
            new Dictionary<string, string?> { ["apiPassword"] = "ref:vault:apps/bridge#password" },
            [protectedValues.ToDictionary(pair => pair.Key, pair => (string?)pair.Value)], codec).Should().BeFalse();
    }

    [Fact]
    public void First_install_candidate_treats_an_encrypted_input_as_ordinary_text_without_throwing()
    {
        var workload = PasswordWorkload();
        var codec = new Reeve.Workloads.Core.WorkloadParameterSecretCodec(
            Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create("first-install-tests"));
        var protectedValues = codec.ProtectNamedParameters(
            new Dictionary<string, string?> { ["apiPassword"] = "literal-password" },
            ["apiPassword"]);

        var candidate = WorkloadSecretBindingPolicy.BuildCandidate(workload,
            new Dictionary<string, string?>(),
            protectedValues.ToDictionary(pair => pair.Key, pair => (string?)pair.Value), codec);

        candidate.Candidate["apiPassword"].Should().StartWith("enc:v1:");
        WorkloadSecretBindingPolicy.Changes([workload], candidate.Prior, candidate.Candidate).Should().BeEmpty();
    }

    private static WorkloadManifest PasswordWorkload() => new()
    {
        Id = "controller",
        DisplayName = "Controller",
        Image = new WorkloadImage { Ref = "registry.example/controller", Digest = "sha256:" + new string('a', 64) },
        Kind = WorkloadKind.Service,
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
        Parameters =
        [
            new WorkloadParameter { Name = "apiPassword", Type = WorkloadParameterType.Password },
            new WorkloadParameter { Name = "logLevel", Type = WorkloadParameterType.Text },
        ],
    };

    private static WorkloadManifest WorkloadWithVolume(string id, string volumeId) => new()
    {
        Id = id,
        DisplayName = id,
        Image = new WorkloadImage { Ref = "registry.example/" + id, Digest = "sha256:" + new string('a', 64) },
        Kind = WorkloadKind.Service,
        Health = new WorkloadHealth { Mode = WorkloadHealthMode.Container },
        Parameters = [new WorkloadParameter { Name = $"existingClaim.{volumeId}", Type = WorkloadParameterType.Text }],
        Volumes = [new WorkloadVolume { Id = volumeId, MountPath = "/data", Size = "1Gi", Criticality = VolumeCriticality.Critical }],
    };
}

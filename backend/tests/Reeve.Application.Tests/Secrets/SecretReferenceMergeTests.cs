using AwesomeAssertions;
using Reeve.Application.Secrets;

namespace Reeve.Application.Tests.Secrets;

public sealed class SecretReferenceMergeTests
{
    [Theory]
    [InlineData("ref:vault:app#old", "ref:vault:app#old", false)]
    [InlineData(null, "ref:vault:app#new", true)]
    [InlineData("ref:vault:app#old", "ref:vault:app#new", true)]
    [InlineData("ref:vault:app#old", null, true)]
    [InlineData("literal", "literal", false)]
    public void HasBindingChanges_classifies_reference_add_change_and_removal(string? priorValue, string? incomingValue, bool expected)
    {
        var prior = priorValue is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["password"] = priorValue };
        var incoming = incomingValue is null ? new Dictionary<string, string?>() : new Dictionary<string, string?> { ["password"] = incomingValue };

        SecretReferenceMerge.HasBindingChanges(prior, incoming).Should().Be(expected);
    }

    [Fact]
    public void BindingChanges_identifies_only_reference_transitions_for_audit_without_values()
    {
        var prior = new Dictionary<string, string?>
        {
            ["same"] = "ref:vault:app#same",
            ["changed"] = "ref:vault:app#old",
            ["removed"] = "ref:vault:app#removed",
            ["literal"] = "old",
        };
        var incoming = new Dictionary<string, string?>
        {
            ["same"] = "ref:vault:app#same",
            ["changed"] = "ref:vault:other#new",
            ["added"] = "ref:vault:app#added",
            ["literal"] = "new",
        };

        SecretReferenceMerge.BindingChanges(prior, incoming).Should().BeEquivalentTo(
        new[]
        {
            new SecretReferenceBindingChange("changed", "ref:vault:app#old", "ref:vault:other#new"),
            new SecretReferenceBindingChange("removed", "ref:vault:app#removed", null),
            new SecretReferenceBindingChange("added", null, "ref:vault:app#added"),
        }, options => options.WithStrictOrdering());
    }

    [Theory]
    [InlineData("old", "***", null, "old", true)]
    [InlineData("enc:opaque-ciphertext", "***", "***", "enc:opaque-ciphertext", true)]
    [InlineData("ref:vault:app#token", "***", "ref:vault:app#token", "ref:vault:app#token", true)]
    [InlineData("enc:protected-value", "old-readable-value", "old-readable-value", "enc:protected-value", true)]
    [InlineData("old", "new", null, "new", false)]
    [InlineData("old", "ref:vault:app#token", null, "ref:vault:app#token", false)]
    public void Merge_marks_when_the_stored_raw_form_must_be_kept(
        string? storedRaw, string? incoming, string? currentReadable, string? expectedValue, bool expectedPreserve)
    {
        var merged = SecretReferenceMerge.Merge(storedRaw, incoming, currentReadable);

        merged.StoredValue.Should().Be(expectedValue);
        merged.PreserveStoredForm.Should().Be(expectedPreserve);
    }

    [Theory]
    [InlineData("***\n1000000001, key")]
    [InlineData("***more")]
    public void A_secret_that_mixes_the_mask_with_other_text_is_refused_by_name(string value)
    {
        var act = () => SecretMask.RefuseMixed(new Dictionary<string, string> { ["deviceKeys"] = value }, ["devicekeys"]);

        act.Should().Throw<ArgumentException>().WithMessage("*'deviceKeys'*enter the whole value again*");
    }

    [Theory]
    [InlineData("deviceKeys", "***")]
    [InlineData("deviceKeys", "1000000001, key")]
    [InlineData("deviceKeys", "")]
    [InlineData("notes", "*** bold ***")]
    public void The_mask_alone_a_new_value_and_a_field_that_is_no_secret_are_accepted(string field, string value)
    {
        var act = () => SecretMask.RefuseMixed(new Dictionary<string, string> { [field] = value }, ["deviceKeys"]);

        act.Should().NotThrow();
    }

    [Fact]
    public async Task Resolution_failure_does_not_return_a_configuration_with_a_blank_secret()
    {
        var stored = new Dictionary<string, string> { ["Password"] = "ref:vault:app#password" };
        var act = () => SecretReferenceMerge.ResolveAsync(
            stored, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Password" },
            (_, _) => Task.FromException<string>(new SecretProviderException(SecretProviderFailureKind.Unavailable, "offline")));

        await act.Should().ThrowAsync<SecretProviderException>();
    }

    [Fact]
    public async Task Resolution_preserves_leading_trailing_whitespace_and_newlines()
    {
        const string resolved = "  secret-value\r\n";
        var values = await SecretReferenceMerge.ResolveAsync(
            new Dictionary<string, string> { ["Password"] = "ref:vault:app#password" },
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Password" },
            (_, _) => Task.FromResult(resolved));

        values["Password"].Should().Be(resolved);
    }

    [Fact]
    public async Task Non_sensitive_fields_cannot_resolve_references()
    {
        var stored = new Dictionary<string, string> { ["Host"] = "ref:vault:app#host" };
        var act = () => SecretReferenceMerge.ResolveAsync(stored, new HashSet<string>(),
            (_, _) => Task.FromResult("secret"));

        await act.Should().ThrowAsync<SecretProviderException>();
    }
}

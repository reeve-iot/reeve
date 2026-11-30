using AwesomeAssertions;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Secrets;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class PluginWriteAuthorityTests
{
    [Theory]
    [InlineData("11111111111111111111111111111111")]
    [InlineData("22222222222222222222222222222222")]
    [InlineData("33333333333333333333333333333333")]
    public void Plugin_code_cannot_access_raw_instance_settings_for_own_sibling_or_other_type_key(string instanceKey)
    {
        PluginWriteAuthority.IsInstanceSettingsValueKey(instanceKey, "settings").Should().BeTrue();
        PluginWriteAuthority.IsInstanceSettingsValueKey(instanceKey, "other").Should().BeFalse();
    }

    [Fact]
    public void Reference_set_is_immutable_but_a_mask_or_resolved_literal_writeback_keeps_it()
    {
        var prior = new Dictionary<string, string> { ["token"] = "ref:vault:app/key#token" };
        PluginWriteAuthority.CanWriteInstanceReferences(prior,
            new Dictionary<string, string> { ["token"] = "ref:vault:app/key#token" }).Should().BeTrue();
        var masked = SecretReferenceMerge.Merge(prior["token"], "***");
        PluginWriteAuthority.CanWriteInstanceReferences(prior,
            new Dictionary<string, string> { ["token"] = masked.StoredValue! }).Should().BeTrue();
        var readBack = SecretReferenceMerge.Merge(prior["token"], "resolved-literal", "resolved-literal");
        PluginWriteAuthority.CanWriteInstanceReferences(prior,
            new Dictionary<string, string> { ["token"] = readBack.StoredValue! }).Should().BeTrue();
        PluginWriteAuthority.CanWriteInstanceReferences(prior,
            new Dictionary<string, string> { ["token"] = "new-literal" }).Should().BeFalse();
        PluginWriteAuthority.CanDeleteInstanceConfig(prior).Should().BeFalse();
    }

    [Theory]
    [InlineData(false, "ref:vault:app/key#secret", false)]
    [InlineData(true, "literal", false)]
    [InlineData(true, "ref:vault:app/other#secret", false)]
    [InlineData(true, "ref:vault:app/key#secret", true)]
    public void Plugin_code_cannot_add_remove_or_change_references(bool priorHasReference, string submitted, bool allowed)
    {
        var prior = priorHasReference
            ? new Dictionary<string, string> { ["token"] = "ref:vault:app/key#secret" }
            : new Dictionary<string, string>();
        var merged = new Dictionary<string, string> { ["token"] = submitted };

        PluginWriteAuthority.CanWriteInstanceReferences(prior, merged).Should().Be(allowed);
    }

    [Fact]
    public void Plugin_code_cannot_remove_an_existing_reference_by_omitting_the_field()
    {
        var prior = new Dictionary<string, string> { ["token"] = "ref:vault:app/key#secret" };

        PluginWriteAuthority.CanWriteInstanceReferences(prior, new Dictionary<string, string>()).Should().BeFalse();
    }
}

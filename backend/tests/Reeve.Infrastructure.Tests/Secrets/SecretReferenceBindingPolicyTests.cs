using AwesomeAssertions;
using NSubstitute;
using Reeve.Application.Secrets;
using Reeve.Infrastructure.Secrets;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class SecretReferenceBindingPolicyTests
{
    private static ISecretProviderRegistry Registry(string id = "vault", string prefix = "app/")
    {
        var provider = Substitute.For<ISecretProvider>();
        provider.Id.Returns(id);
        provider.AllowedPrefixes.Returns([prefix]);
        provider.SupportsVersions.Returns(true);
        return new SecretProviderRegistry([provider]);
    }

    [Fact]
    public void Rejects_a_reference_for_an_ordinary_text_field()
    {
        var schema = new[] { new PluginConfigField("Host", "Host", PluginConfigFieldType.Text, false, false, null, null) };
        var act = () => SecretReferenceBindingPolicy.Validate("ref:vault:app/key#value", "Host", schema, Registry());
        act.Should().Throw<SecretReferenceRefusedException>().Which.Kind.Should().Be(SecretProviderFailureKind.InvalidReference);
    }

    [Fact]
    public void Rejects_an_unknown_provider_or_a_path_outside_its_allowlist()
    {
        var schema = new[] { new PluginConfigField("Password", "Password", PluginConfigFieldType.Password, false, false, null, null) };
        var unknown = () => SecretReferenceBindingPolicy.Validate("ref:missing:app/key#value", "Password", schema, Registry());
        var outside = () => SecretReferenceBindingPolicy.Validate("ref:vault:other/key#value", "Password", schema, Registry());
        unknown.Should().Throw<SecretReferenceRefusedException>().Which.Kind.Should().Be(SecretProviderFailureKind.UnknownProvider);
        outside.Should().Throw<SecretReferenceRefusedException>().Which.Kind.Should().Be(SecretProviderFailureKind.Forbidden);
    }

    [Theory]
    [InlineData("ref:vault:pasted-hunter2-secret#value")]
    [InlineData("ref:missing:pasted-hunter2-secret#value")]
    [InlineData("ref:vault:app/pasted-hunter2-secret")]
    public void A_refused_reference_is_a_bad_request_that_never_echoes_what_was_typed(string reference)
    {
        var schema = new[] { new PluginConfigField("Password", "Password", PluginConfigFieldType.Password, false, false, null, null) };

        var refused = ((Action)(() => SecretReferenceBindingPolicy.Validate(reference, "Password", schema, Registry())))
            .Should().Throw<ArgumentException>().Which;

        refused.Should().BeOfType<SecretReferenceRefusedException>();
        refused.Message.Should().NotContain("hunter2");
    }

    [Fact]
    public void Accepts_sensitive_fields_from_plugin_schema_or_config_flow()
    {
        var sensitive = new[] { new PluginConfigField("Token", "Token", PluginConfigFieldType.Text, false, true, null, null) };
        var schemaReference = () => SecretReferenceBindingPolicy.Validate("ref:vault:app/key#value", "Token", sensitive, Registry());
        var flowReference = () => SecretReferenceBindingPolicy.Validate("ref:vault:app/key#value", "FlowToken", [], Registry(), ["FlowToken"]);
        schemaReference.Should().NotThrow();
        flowReference.Should().NotThrow();
    }

    [Fact]
    public void Rejects_a_flow_sensitive_name_when_the_loaded_schema_marks_it_ordinary()
    {
        var schema = new[] { new PluginConfigField("Token", "Token", PluginConfigFieldType.Text, false, false, null, null) };
        var act = () => SecretReferenceBindingPolicy.Validate(
            "ref:vault:app/key#value", "Token", schema, Registry(), ["Token"]);
        act.Should().Throw<SecretReferenceRefusedException>()
            .Which.Kind.Should().Be(SecretProviderFailureKind.InvalidReference);
    }

    [Fact]
    public void Allows_password_typed_fields_even_when_sensitive_flag_is_false()
    {
        var schema = new[] { new PluginConfigField("Password", "Password", PluginConfigFieldType.Password, false, false, null, null) };
        var act = () => SecretReferenceBindingPolicy.Validate("ref:vault:app/key#value", "Password", schema, Registry());
        act.Should().NotThrow();
    }
}

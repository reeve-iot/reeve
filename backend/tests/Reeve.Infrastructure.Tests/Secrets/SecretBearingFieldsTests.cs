using AwesomeAssertions;
using Reeve.Infrastructure.Secrets;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Secrets;

public sealed class SecretBearingFieldsTests
{
    [Fact]
    public void Schema_secret_fields_and_password_fields_are_allowed_but_schema_ordinary_fields_cannot_be_widened()
    {
        var schema = new[]
        {
            Field("token", PluginConfigFieldType.Text, sensitive: true),
            Field("password", PluginConfigFieldType.Password, sensitive: false),
            Field("host", PluginConfigFieldType.Text, sensitive: false)
        };
        var fields = SecretBearingFields.Of(schema, ["host", "flowToken"]);

        fields.Allows("TOKEN").Should().BeTrue();
        fields.Allows("password").Should().BeTrue();
        fields.Allows("host").Should().BeFalse();
        fields.Allows("flowToken").Should().BeTrue();
    }

    [Fact]
    public void Unknown_schema_allows_only_explicitly_recorded_flow_fields()
    {
        var fields = SecretBearingFields.Of(null, ["oauthSecret"]);

        fields.SchemaKnown.Should().BeFalse();
        fields.Allows("oauthSecret").Should().BeTrue();
        fields.Allows("unlisted").Should().BeFalse();
    }

    private static PluginConfigField Field(string name, PluginConfigFieldType type, bool sensitive) =>
        new(name, name, type, false, sensitive, null, null);
}

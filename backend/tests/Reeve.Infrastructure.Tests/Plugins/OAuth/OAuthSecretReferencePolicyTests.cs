using System.Text.Json;
using AwesomeAssertions;
using Reeve.Contracts;
using Reeve.Infrastructure.Plugins.OAuth;
using Reeve.Infrastructure.Secrets;
using Reeve.PluginAbstractions;

namespace Reeve.Infrastructure.Tests.Plugins.OAuth;

public sealed class OAuthSecretReferencePolicyTests
{
    [Fact]
    public void OAuth_reference_must_equal_an_answer_from_a_secret_bearing_flow_field()
    {
        const string reference = "ref:vault:spotify/client#secret";
        var schema = new[] { new PluginConfigField("clientSecret", "Client secret", PluginConfigFieldType.Password,
            false, false, null, null) };
        var fields = SecretBearingFields.Of(schema, []);

        OAuthSecretReferencePolicy.IsSubmittedBySecretField(reference,
            [new KeyValuePair<string, object?>("clientSecret", reference)], fields).Should().BeTrue();
        OAuthSecretReferencePolicy.IsSubmittedBySecretField(reference,
            [new KeyValuePair<string, object?>("host", reference)], fields).Should().BeFalse();
        OAuthSecretReferencePolicy.IsSubmittedBySecretField(reference,
            [new KeyValuePair<string, object?>("clientSecret", "another-reference")], fields).Should().BeFalse();
    }

    [Fact]
    public void An_answer_parsed_from_an_HTTP_request_body_is_recognised()
    {
        const string reference = "ref:vault:spotify/client#secret";
        var fields = SecretBearingFields.Of(
            [new PluginConfigField("clientSecret", "Client secret", PluginConfigFieldType.Password, false, false, null, null)], []);
        var request = JsonSerializer.Deserialize<ConfigFlowSubmitRequest>(
            "{\"stepId\":\"credentials\",\"answers\":{\"clientSecret\":\"" + reference + "\",\"port\":8080,\"enabled\":true,\"name\":null}}",
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        request.Answers["clientSecret"].Should().BeOfType<JsonElement>();
        OAuthSecretReferencePolicy.IsSubmittedBySecretField(reference, request.Answers, fields).Should().BeTrue();
        OAuthSecretReferencePolicy.IsSubmittedBySecretField("ref:vault:other#key", request.Answers, fields).Should().BeFalse();
        OAuthSecretReferencePolicy.IsSubmittedBySecretField("8080", request.Answers,
            SecretBearingFields.Of(null, ["port"])).Should().BeFalse("only a string answer can carry a reference");
    }
}

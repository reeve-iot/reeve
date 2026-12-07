using AwesomeAssertions;
using Reeve.Infrastructure.Workloads.Extension;
using static Reeve.Infrastructure.Tests.Workloads.Extension.ReeveValidatorCorpus;
using Reeve.PluginDeployment;

namespace Reeve.Infrastructure.Tests.Workloads.Extension;

public sealed class ReeveValidatorParityTests
{
    public static TheoryData<string> Names()
    {
        var data = new TheoryData<string>();
        foreach (var name in Inputs.Keys)
        {
            data.Add(name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Reeve_answers_what_the_reference_answers(string name)
    {
        var input = Inputs[name];

        var reeve = ValidatorErrors(input, ReeveManifestExtensionValidator.Registered);

        Table.Should().ContainKey(name);
        reeve.Select(Format).Should().Equal(Table[name]);
    }

    [Fact]
    public void The_table_covers_the_corpus_and_nothing_else()
    {
        Table.Keys.Should().BeEquivalentTo(Inputs.Keys);
    }

    private static readonly IReadOnlyDictionary<string, string[]> Table =
        new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["valid"] = [],
            ["protocol version not numeric"] = ["DEPLOYMENT_INVALID_PROTOCOL_VERSION @ deployment.workloads[0].extensions.reeve.protocol.version: protocol.version '1.0-beta' must be a numeric-version string (e.g. 1, 1.2)."],
            ["protocol minSupported not numeric"] = ["DEPLOYMENT_INVALID_PROTOCOL_VERSION @ deployment.workloads[0].extensions.reeve.protocol.minSupported: protocol.minSupported 'x' must be a numeric-version string (e.g. 1, 1.2)."],
            ["floor above version"] = ["DEPLOYMENT_PROTOCOL_FLOOR_ABOVE_VERSION @ deployment.workloads[0].extensions.reeve.protocol.minSupported: protocol.minSupported '2' cannot exceed protocol.version '1' (the accepted floor cannot be above the native version)."],
            ["dotted floor above dotted version"] = ["DEPLOYMENT_PROTOCOL_FLOOR_ABOVE_VERSION @ deployment.workloads[0].extensions.reeve.protocol.minSupported: protocol.minSupported '1.10' cannot exceed protocol.version '1.2' (the accepted floor cannot be above the native version)."],
            ["floor equal to version"] = [],
            ["dotted protocol"] = [],
            ["overlong protocol component"] = ["DEPLOYMENT_INVALID_PROTOCOL_VERSION @ deployment.workloads[0].extensions.reeve.protocol.minSupported: protocol.minSupported '99999999999999999999' must be a numeric-version string (e.g. 1, 1.2)."],
            ["both protocol tokens blank"] = ["DEPLOYMENT_MISSING_FIELD @ deployment.workloads[0].extensions.reeve.protocol.version: Field 'version' must not be empty.", "DEPLOYMENT_MISSING_FIELD @ deployment.workloads[0].extensions.reeve.protocol.minSupported: Field 'minSupported' must not be empty."],
            ["version blank"] = ["DEPLOYMENT_MISSING_FIELD @ deployment.workloads[0].extensions.reeve.protocol.version: Field 'version' must not be empty."],
            ["minSupported blank"] = ["DEPLOYMENT_MISSING_FIELD @ deployment.workloads[0].extensions.reeve.protocol.minSupported: Field 'minSupported' must not be empty."],
            ["version whitespace"] = ["DEPLOYMENT_MISSING_FIELD @ deployment.workloads[0].extensions.reeve.protocol.version: Field 'version' must not be empty."],
            ["apiSchema declared"] = [],
            ["apiSchema null"] = [],
            ["apiSchema not numeric"] = ["DEPLOYMENT_INVALID_API_SCHEMA @ deployment.workloads[0].extensions.reeve.apiSchema: apiSchema 'v2-beta' must be a non-negative integer of at most 9 digits (e.g. 1, 2). It is the module↔sidecar pair contract, declared independently of protocol.version/minSupported (the session envelope) and compared by equality, so it carries no dotted components."],
            ["apiSchema dotted"] = ["DEPLOYMENT_INVALID_API_SCHEMA @ deployment.workloads[0].extensions.reeve.apiSchema: apiSchema '1.2' must be a non-negative integer of at most 9 digits (e.g. 1, 2). It is the module↔sidecar pair contract, declared independently of protocol.version/minSupported (the session envelope) and compared by equality, so it carries no dotted components."],
            ["apiSchema empty"] = ["DEPLOYMENT_INVALID_API_SCHEMA @ deployment.workloads[0].extensions.reeve.apiSchema: apiSchema '' must be a non-negative integer of at most 9 digits (e.g. 1, 2). It is the module↔sidecar pair contract, declared independently of protocol.version/minSupported (the session envelope) and compared by equality, so it carries no dotted components."],
            ["apiSchema nine digits"] = [],
            ["apiSchema ten digits"] = ["DEPLOYMENT_INVALID_API_SCHEMA @ deployment.workloads[0].extensions.reeve.apiSchema: apiSchema '1234567890' must be a non-negative integer of at most 9 digits (e.g. 1, 2). It is the module↔sidecar pair contract, declared independently of protocol.version/minSupported (the session envelope) and compared by equality, so it carries no dotted components."],
            ["apiSchema negative"] = ["DEPLOYMENT_INVALID_API_SCHEMA @ deployment.workloads[0].extensions.reeve.apiSchema: apiSchema '-1' must be a non-negative integer of at most 9 digits (e.g. 1, 2). It is the module↔sidecar pair contract, declared independently of protocol.version/minSupported (the session envelope) and compared by equality, so it carries no dotted components."],
            ["apiSchema a number"] = ["DEPLOYMENT_WRONG_TYPE @ deployment.workloads[0].extensions.reeve.apiSchema: Field 'apiSchema' must be a string but was Number."],
            ["unknown namespace key"] = ["DEPLOYMENT_UNKNOWN_KEY @ deployment.workloads[0].extensions.reeve.apiSchemaa: Unknown key 'apiSchemaa' in the 'reeve' extension namespace."],
            ["two unknown namespace keys"] = ["DEPLOYMENT_UNKNOWN_KEY @ deployment.workloads[0].extensions.reeve.a: Unknown key 'a' in the 'reeve' extension namespace.", "DEPLOYMENT_UNKNOWN_KEY @ deployment.workloads[0].extensions.reeve.b: Unknown key 'b' in the 'reeve' extension namespace."],
            ["unknown protocol key"] = ["DEPLOYMENT_UNKNOWN_KEY @ deployment.workloads[0].extensions.reeve.protocol.floor: Unknown key 'floor' in 'protocol'."],
            ["two unknown protocol keys"] = ["DEPLOYMENT_UNKNOWN_KEY @ deployment.workloads[0].extensions.reeve.protocol.a: Unknown key 'a' in 'protocol'.", "DEPLOYMENT_UNKNOWN_KEY @ deployment.workloads[0].extensions.reeve.protocol.b: Unknown key 'b' in 'protocol'."],
            ["protocol missing"] = ["DEPLOYMENT_MISSING_FIELD @ deployment.workloads[0].extensions.reeve.protocol: Required field 'protocol' is missing."],
            ["protocol null"] = ["DEPLOYMENT_MISSING_FIELD @ deployment.workloads[0].extensions.reeve.protocol: Required field 'protocol' is missing."],
            ["protocol a string"] = ["DEPLOYMENT_WRONG_TYPE @ deployment.workloads[0].extensions.reeve.protocol: Field 'protocol' must be an object but was String."],
            ["version missing"] = ["DEPLOYMENT_MISSING_FIELD @ deployment.workloads[0].extensions.reeve.protocol.version: Required field 'version' is missing."],
            ["minSupported missing"] = ["DEPLOYMENT_MISSING_FIELD @ deployment.workloads[0].extensions.reeve.protocol.minSupported: Required field 'minSupported' is missing."],
            ["version a number"] = ["DEPLOYMENT_WRONG_TYPE @ deployment.workloads[0].extensions.reeve.protocol.version: Field 'version' must be a string but was Number."],
            ["minSupported a number"] = ["DEPLOYMENT_WRONG_TYPE @ deployment.workloads[0].extensions.reeve.protocol.minSupported: Field 'minSupported' must be a string but was Number."],
            ["no extensions"] = [],
            ["empty extensions"] = [],
            ["null extensions"] = [],
            ["foreign namespace only"] = [],
            ["capitalised namespace"] = [],
            ["misspelt namespace"] = [],
            ["namespace a number"] = [],
            ["extensions an array"] = [],
            ["namespace declared twice"] = [],
            ["mode http"] = [],
            ["mode adapter-session"] = [],
            ["mode adaptersession"] = ["DEPLOYMENT_UNKNOWN_ENUM_VALUE @ deployment.workloads[0].health.mode: health.mode 'adaptersession' is not a mode this host understands (container, http, adapter-session)."],
            ["mode adapter_session"] = ["DEPLOYMENT_UNKNOWN_ENUM_VALUE @ deployment.workloads[0].health.mode: health.mode 'adapter_session' is not a mode this host understands (container, http, adapter-session)."],
            ["mode Http"] = ["DEPLOYMENT_UNKNOWN_ENUM_VALUE @ deployment.workloads[0].health.mode: health.mode 'Http' is not a mode this host understands (container, http, adapter-session)."],
            ["mode padded http"] = ["DEPLOYMENT_UNKNOWN_ENUM_VALUE @ deployment.workloads[0].health.mode: health.mode ' http ' is not a mode this host understands (container, http, adapter-session)."],
            ["mode blank"] = [],
            ["mode a number"] = [],
            ["health a string"] = [],
            ["unknown mode and bad protocol"] = ["DEPLOYMENT_UNKNOWN_ENUM_VALUE @ deployment.workloads[0].health.mode: health.mode 'typo' is not a mode this host understands (container, http, adapter-session).", "DEPLOYMENT_INVALID_PROTOCOL_VERSION @ deployment.workloads[0].extensions.reeve.protocol.version: protocol.version 'x' must be a numeric-version string (e.g. 1, 1.2)."],
            ["second workload has the defect"] = ["DEPLOYMENT_PROTOCOL_FLOOR_ABOVE_VERSION @ deployment.workloads[1].extensions.reeve.protocol.minSupported: protocol.minSupported '2' cannot exceed protocol.version '1' (the accepted floor cannot be above the native version)."],
            ["adapter takes gateway keys only"] = [],
        };
}

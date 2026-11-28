using System.Text.Json;
using Reeve.Workloads.Abstractions.Contracts.Deployment;
using Reeve.Workloads.Manifest;

namespace Reeve.Infrastructure.Tests.Workloads.Extension;

internal static class ReeveValidatorCorpus
{
    public const string GoodDigest = "sha256:0000000000000000000000000000000000000000000000000000000000000000";

    private const string GoodProtocol = "\"protocol\": { \"version\": \"1\", \"minSupported\": \"1\" }";

    public static string Workload(
        string id = "adapter",
        string mode = "container",
        string? extensions = "{ \"reeve\": { " + GoodProtocol + " } }",
        string? env = null,
        string? health = null)
    {
        var healthJson = health ?? (mode == "http"
            ? "{ \"http\": { \"port\": 8080 }, \"mode\": \"http\" }"
            : $"{{ \"mode\": \"{mode}\" }}");
        var extensionsJson = extensions is null ? string.Empty : $", \"extensions\": {extensions}";
        var envJson = env is null ? string.Empty : $", \"env\": {env}";
        return $$"""
            {
              "id": "{{id}}",
              "displayName": "Adapter",
              "image": { "ref": "registry.example.com/reeve/adapter", "digest": "{{GoodDigest}}" },
              "kind": "service",
              "health": {{healthJson}}{{extensionsJson}}{{envJson}}
            }
            """;
    }

    public static string Reeve(string body) => $"{{ \"reeve\": {body} }}";

    public static string Protocol(string version, string minSupported, string extra = "")
        => Reeve($"{{ \"protocol\": {{ \"version\": \"{version}\", \"minSupported\": \"{minSupported}\" }}{extra} }}");

    public static string Deployment(params string[] workloads)
        => $$"""{ "schemaVersion": 1, "workloads": [ {{string.Join(",", workloads)}} ] }""";

    private static string Env(params string[] froms)
        => "[ " + string.Join(", ", froms.Select((from, i) => $"{{ \"name\": \"V{i}\", \"from\": \"{from}\" }}")) + " ]";

    public static readonly IReadOnlyDictionary<string, string> Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["valid"] = Deployment(Workload()),
        ["protocol version not numeric"] = Deployment(Workload(extensions: Protocol("1.0-beta", "1"))),
        ["protocol minSupported not numeric"] = Deployment(Workload(extensions: Protocol("1", "x"))),
        ["floor above version"] = Deployment(Workload(extensions: Protocol("1", "2"))),
        ["dotted floor above dotted version"] = Deployment(Workload(extensions: Protocol("1.2", "1.10"))),
        ["floor equal to version"] = Deployment(Workload(extensions: Protocol("2", "2"))),
        ["dotted protocol"] = Deployment(Workload(extensions: Protocol("1.2", "1.2"))),
        ["overlong protocol component"] = Deployment(Workload(extensions: Protocol("1", "99999999999999999999"))),
        ["both protocol tokens blank"] = Deployment(Workload(extensions: Protocol("", ""))),
        ["version blank"] = Deployment(Workload(extensions: Protocol("", "1"))),
        ["minSupported blank"] = Deployment(Workload(extensions: Protocol("1", ""))),
        ["version whitespace"] = Deployment(Workload(extensions: Protocol(" ", "1"))),
        ["apiSchema declared"] = Deployment(Workload(extensions: Protocol("1", "1", ", \"apiSchema\": \"2\""))),
        ["apiSchema null"] = Deployment(Workload(extensions: Protocol("1", "1", ", \"apiSchema\": null"))),
        ["apiSchema not numeric"] = Deployment(Workload(extensions: Protocol("1", "1", ", \"apiSchema\": \"v2-beta\""))),
        ["apiSchema dotted"] = Deployment(Workload(extensions: Protocol("1", "1", ", \"apiSchema\": \"1.2\""))),
        ["apiSchema empty"] = Deployment(Workload(extensions: Protocol("1", "1", ", \"apiSchema\": \"\""))),
        ["apiSchema nine digits"] = Deployment(Workload(extensions: Protocol("1", "1", ", \"apiSchema\": \"123456789\""))),
        ["apiSchema ten digits"] = Deployment(Workload(extensions: Protocol("1", "1", ", \"apiSchema\": \"1234567890\""))),
        ["apiSchema negative"] = Deployment(Workload(extensions: Protocol("1", "1", ", \"apiSchema\": \"-1\""))),
        ["apiSchema a number"] = Deployment(Workload(extensions: Protocol("1", "1", ", \"apiSchema\": 2"))),
        ["unknown namespace key"] = Deployment(Workload(extensions: Protocol("1", "1", ", \"apiSchemaa\": \"2\""))),
        ["two unknown namespace keys"] = Deployment(Workload(extensions: Protocol("1", "1", ", \"a\": 1, \"b\": 2"))),
        ["unknown protocol key"] = Deployment(Workload(extensions: Reeve("{ \"protocol\": { \"version\": \"1\", \"minSupported\": \"1\", \"floor\": \"1\" } }"))),
        ["two unknown protocol keys"] = Deployment(Workload(extensions: Reeve("{ \"protocol\": { \"version\": \"1\", \"minSupported\": \"1\", \"a\": 1, \"b\": 2 } }"))),
        ["protocol missing"] = Deployment(Workload(extensions: Reeve("{ }"))),
        ["protocol null"] = Deployment(Workload(extensions: Reeve("{ \"protocol\": null }"))),
        ["protocol a string"] = Deployment(Workload(extensions: Reeve("{ \"protocol\": \"1\" }"))),
        ["version missing"] = Deployment(Workload(extensions: Reeve("{ \"protocol\": { \"minSupported\": \"1\" } }"))),
        ["minSupported missing"] = Deployment(Workload(extensions: Reeve("{ \"protocol\": { \"version\": \"1\" } }"))),
        ["version a number"] = Deployment(Workload(extensions: Reeve("{ \"protocol\": { \"version\": 1, \"minSupported\": \"1\" } }"))),
        ["minSupported a number"] = Deployment(Workload(extensions: Reeve("{ \"protocol\": { \"version\": \"1\", \"minSupported\": 1 } }"))),
        ["no extensions"] = Deployment(Workload(extensions: null)),
        ["empty extensions"] = Deployment(Workload(extensions: "{}")),
        ["null extensions"] = Deployment(Workload(extensions: "null")),
        ["foreign namespace only"] = Deployment(Workload(extensions: "{ \"acme\": { \"anything\": 1 } }")),
        ["capitalised namespace"] = Deployment(Workload(extensions: "{ \"Reeve\": { " + GoodProtocol + " } }")),
        ["misspelt namespace"] = Deployment(Workload(extensions: "{ \"reve\": { " + GoodProtocol + " } }")),
        ["namespace a number"] = Deployment(Workload(extensions: "{ \"reeve\": 5 }")),
        ["extensions an array"] = Deployment(Workload(extensions: "[]")),
        ["namespace declared twice"] = Deployment(Workload(extensions:
            "{ \"reeve\": { " + GoodProtocol + " }, \"reeve\": { \"protocol\": { \"version\": \"9\", \"minSupported\": \"9\" } } }")),
        ["mode http"] = Deployment(Workload(mode: "http")),
        ["mode adapter-session"] = Deployment(Workload(mode: "adapter-session")),
        ["mode adaptersession"] = Deployment(Workload(mode: "adaptersession")),
        ["mode adapter_session"] = Deployment(Workload(mode: "adapter_session")),
        ["mode Http"] = Deployment(Workload(mode: "Http")),
        ["mode padded http"] = Deployment(Workload(mode: " http ")),
        ["mode blank"] = Deployment(Workload(mode: "")),
        ["mode a number"] = Deployment(Workload(health: "{ \"mode\": 1 }")),
        ["health a string"] = Deployment(Workload(health: "\"adapter-session\"")),
        ["unknown mode and bad protocol"] = Deployment(Workload(mode: "typo", extensions: Protocol("x", "1"))),
        ["second workload has the defect"] = Deployment(
            Workload(id: "a"), Workload(id: "b", extensions: Protocol("1", "2"))),
        ["adapter takes gateway keys only"] = Deployment(Workload(mode: "adapter-session", env: Env(
            "bootstrap:gatewayUrl", "bootstrap:workloadToken", "bootstrap:backendBaseUrl", "bootstrap:instanceId"))),
    };

    public static IReadOnlyList<DeploymentValidationError> ValidatorErrors(
        string deployment, IReadOnlyList<IWorkloadExtensionValidator> validators)
        => Subtract(
            Parse(deployment, validators),
            Parse(deployment, [new SilentReeveValidator(validators.SelectMany(v => v.BootstrapKeys).ToHashSet(StringComparer.Ordinal))]));

    public static IReadOnlyList<DeploymentValidationError> Parse(
        string deployment, IReadOnlyList<IWorkloadExtensionValidator> validators)
    {
        using var document = JsonDocument.Parse(deployment);
        DeploymentManifestParser.Parse(document.RootElement, validators, out var errors);
        return errors;
    }

    public static List<DeploymentValidationError> Subtract(
        IEnumerable<DeploymentValidationError> from, IEnumerable<DeploymentValidationError> remove)
    {
        var remaining = from.ToList();
        foreach (var error in remove)
        {
            remaining.Remove(error);
        }

        return remaining;
    }

    public static string Format(DeploymentValidationError error) => $"{error.Code} @ {error.Path}: {error.Message}";

    private sealed class SilentReeveValidator(IReadOnlySet<string> bootstrapKeys) : IWorkloadExtensionValidator
    {
        public string Namespace => "reeve";

        public IReadOnlySet<string> BootstrapKeys => bootstrapKeys;

        public bool Required => true;

        public void Validate(
            JsonElement workload, JsonElement extension, string path, ICollection<DeploymentValidationError> errors)
        {
        }
    }
}

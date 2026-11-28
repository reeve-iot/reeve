using System.Text.Json;
using Microsoft.Extensions.Logging;
using Reeve.Contracts.Workloads;
using Reeve.Infrastructure.Plugins.Workloads;
using Reeve.Workloads.Abstractions.Contracts;
using Reeve.Workloads.Abstractions.Rendering;
using Reeve.Workloads.Core.Rendering;
using Reeve.Workloads.Manifest;
using Reeve.Workloads.Providers.Docker;
using Reeve.Workloads.Providers.Docker.Rendering;
using Reeve.Workloads.Providers.Kubernetes;
using Reeve.Workloads.Providers.Kubernetes.Rendering;
using Reeve.Workloads.Providers.Manual;

namespace Reeve.PluginDev;

internal static class DeployCommand
{
    internal const string PlaceholderToken = "rwt_PLACEHOLDER";

    public static Task<int> RunAsync(string[] args, ILogger log)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine("Usage: reeve-plugindev deploy <validate|render> <manifest> [options]. Run with --help for details.");
            return Task.FromResult(2);
        }

        var verb = args[0];
        var rest = args[1..];
        return verb switch
        {
            "validate" => Task.FromResult(RunValidate(rest, log)),
            "render" => Task.FromResult(RunRender(rest, log)),
            _ => UnknownVerb(verb),
        };
    }

    private static Task<int> UnknownVerb(string verb)
    {
        Console.Error.WriteLine($"Unknown 'deploy' verb '{verb}'. Expected 'validate' or 'render'.");
        return Task.FromResult(2);
    }


    private static int RunValidate(string[] args, ILogger log)
    {
        var parsed = CommandLineArgs.Parse(args);
        var manifestPath = ResolveManifestArg(args, parsed);
        if (manifestPath is null)
        {
            Console.Error.WriteLine("Missing manifest. Usage: reeve-plugindev deploy validate <manifest> [--schema <path>].");
            return 2;
        }

        DeployManifestLoader.DeploymentSection section;
        try
        {
            section = DeployManifestLoader.Load(Path.GetFullPath(manifestPath));
        }
        catch (DeployManifestException ex)
        {
            Console.Error.WriteLine($"FAIL: {ex.Message}");
            return 1;
        }

        DeploymentManifestParser.Parse(section.Element, Reeve.Infrastructure.Workloads.Extension.ReeveManifestExtensionValidator.Registered, out var parserErrors);

        var schemaPath = parsed.GetValueOrDefault("schema");
        SchemaOutcome schema;
        try
        {
            schema = ValidateAgainstSchema(section.Element, schemaPath);
        }
        catch (DeployManifestException ex)
        {
            Console.Error.WriteLine($"FAIL: {ex.Message}");
            return 1;
        }

        var ok = parserErrors.Count == 0 && schema.IsValid;

        Console.WriteLine($"Validating {section.Description} ({manifestPath})");
        Console.WriteLine($"  schema: {schema.SchemaSource}");
        Console.WriteLine();

        if (ok)
        {
            Console.WriteLine("PASS — the deployment section is valid (strict parser + published schema agree).");
            return 0;
        }

        Console.WriteLine("FAIL — the deployment section is invalid:");
        Console.WriteLine();

        if (parserErrors.Count > 0)
        {
            Console.WriteLine($"  Strict parser ({parserErrors.Count} problem(s)):");
            foreach (var e in parserErrors)
            {
                Console.WriteLine($"    - [{e.Code}] {e.Path}: {e.Message}");
            }
        }

        if (!schema.IsValid)
        {
            Console.WriteLine($"  JSON Schema ({schema.Failures.Count} keyword failure(s)):");
            foreach (var f in schema.Failures)
            {
                Console.WriteLine($"    - {f}");
            }
        }

        return 1;
    }

    internal readonly record struct SchemaOutcome(bool IsValid, IReadOnlyList<string> Failures, string SchemaSource);

    internal static SchemaOutcome ValidateDeploymentAgainstSchema(JsonElement deployment, string? schemaPathOverride = null)
        => ValidateAgainstSchema(deployment, schemaPathOverride);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Corvus.Text.Json.Validator.JsonSchema> SchemaCache = new();

    private static SchemaOutcome ValidateAgainstSchema(JsonElement deployment, string? schemaPathOverride)
    {
        string schemaText;
        string source;
        if (!string.IsNullOrEmpty(schemaPathOverride))
        {
            var full = Path.GetFullPath(schemaPathOverride);
            if (!File.Exists(full))
            {
                throw new DeployManifestException($"Schema file not found: {full}");
            }

            schemaText = File.ReadAllText(full);
            source = full;
        }
        else
        {
            schemaText = EmbeddedSchema.Read();
            source = "embedded deployment.schema.json (published)";
        }

        var schema = SchemaCache.GetOrAdd(schemaText, SchemaEvaluator.Build);
        var result = schema.Evaluate(deployment);

        var failures = result.Failures
            .Select(f => $"{f.InstanceLocation}: {f.Keyword} = {f.Message}")
            .ToList();

        return new SchemaOutcome(result.IsValid, failures, source);
    }


    private static int RunRender(string[] args, ILogger log)
    {
        var parsed = CommandLineArgs.Parse(args);
        var manifestPath = ResolveManifestArg(args, parsed);
        if (manifestPath is null)
        {
            Console.Error.WriteLine(
                "Missing manifest. Usage: reeve-plugindev deploy render <manifest> --provider kubernetes|compose|manual [--out <dir>].");
            return 2;
        }

        var providerArg = parsed.GetValueOrDefault("provider") ?? parsed.GetValueOrDefault("format");
        if (string.IsNullOrEmpty(providerArg))
        {
            Console.Error.WriteLine("Missing --provider. Expected one of: kubernetes, compose, manual.");
            return 2;
        }

        if (!TryMapProvider(providerArg, out var format, out var provider, out var providerLabel))
        {
            Console.Error.WriteLine($"Unknown --provider '{providerArg}'. Expected one of: kubernetes, compose, manual.");
            return 2;
        }

        DeployManifestLoader.DeploymentSection section;
        try
        {
            section = DeployManifestLoader.Load(Path.GetFullPath(manifestPath));
        }
        catch (DeployManifestException ex)
        {
            Console.Error.WriteLine($"FAIL: {ex.Message}");
            return 1;
        }

        var deployment = DeploymentManifestParser.Parse(section.Element, Reeve.Infrastructure.Workloads.Extension.ReeveManifestExtensionValidator.Registered, out var parserErrors);
        if (parserErrors.Count > 0 || deployment is null)
        {
            Console.Error.WriteLine("FAIL — the deployment section is invalid; run 'deploy validate' for details. Problems:");
            foreach (var e in parserErrors)
            {
                Console.Error.WriteLine($"  - [{e.Code}] {e.Path}: {e.Message}");
            }

            return 1;
        }

        var rawGatewayUrl = parsed.GetValueOrDefault("gateway-url") ?? DeploySpecBuilder.PlaceholderGatewayUrl;
        var gatewayUrl = Reeve.Infrastructure.Workloads.HostBootstrap.ArtifactGatewayUrl.Normalize(rawGatewayUrl) ?? rawGatewayUrl;
        var pluginTypeId = parsed.GetValueOrDefault("plugin-type-id") ?? DeploySpecBuilder.DefaultPluginTypeId;
        var revealToken = parsed.ContainsKey("reveal-token");

        IReadOnlyDictionary<string, string?> operatorValues;
        try
        {
            operatorValues = ParseParams(parsed.GetValueOrDefault("params"));
        }
        catch (DeployManifestException ex)
        {
            Console.Error.WriteLine($"FAIL: {ex.Message}");
            return 1;
        }

        var options = new WorkloadArtifactRenderOptions
        {
            RevealedCredentials = revealToken
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [Reeve.Infrastructure.Workloads.HostBootstrap.ReeveCredentials.GatewayToken] = PlaceholderToken,
                }
                : new Dictionary<string, string>(StringComparer.Ordinal),
            ExternalSecretMode = !revealToken,
        };

        var registry = BuildRendererRegistry();

        var outDir = parsed.GetValueOrDefault("out");
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        Console.WriteLine($"Rendering {deployment.Workloads.Count} workload(s) as provider '{providerLabel}' ({format}).");
        Console.WriteLine($"  gateway-url: {gatewayUrl}");
        Console.WriteLine($"  token:       {(revealToken ? $"{PlaceholderToken} (author placeholder — NOT a real token)" : "external-secret mode (no token emitted)")}");
        Console.WriteLine();

        var trustedCaCertificates = Reeve.Infrastructure.Configuration.TlsOptions.Normalize(
            Environment.GetEnvironmentVariable("Tls__TrustedCaCertificates"));
        foreach (var workload in deployment.Workloads.OrderBy(w => w.Id, StringComparer.Ordinal))
        {
            var spec = DeploySpecBuilder.Build(workload, deployment.Workloads, provider, gatewayUrl, pluginTypeId, operatorValues, trustedCaCertificates);
            var rendered = registry.Render(format, spec, options);

            Console.WriteLine($"# ---- workload '{workload.Id}' ({format}) ----");
            if (!string.IsNullOrEmpty(outDir))
            {
                var fileName = $"{workload.Id}.{FileExtension(format)}";
                var path = Path.Combine(outDir, fileName);
                File.WriteAllText(path, rendered.PrimaryContent);
                Console.WriteLine($"  wrote {path}");

                if (rendered.SecretOneLiner is not null)
                {
                    var secretPath = Path.Combine(outDir, $"{workload.Id}.secret.sh");
                    File.WriteAllText(secretPath, rendered.SecretOneLiner + Environment.NewLine);
                    Console.WriteLine($"  wrote {secretPath} (out-of-band secret one-liner — never commit)");
                }
            }
            else
            {
                Console.WriteLine(rendered.PrimaryContent);
                if (rendered.SecretOneLiner is not null)
                {
                    Console.WriteLine();
                    Console.WriteLine("# secret (out-of-band — never commit this into the manifest YAML):");
                    Console.WriteLine($"#   {rendered.SecretOneLiner}");
                }
            }

            if (rendered.Notes.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("# notes:");
                foreach (var note in rendered.Notes)
                {
                    Console.WriteLine($"#   - {note}");
                }
            }

            Console.WriteLine();
        }

        return 0;
    }

    internal static IWorkloadArtifactRendererRegistry BuildRendererRegistry()
    {
        var renderers = new IWorkloadArtifactRenderer[]
        {
            new ComposeArtifactRenderer(),
            new KubernetesArtifactRenderer(),
            new HelmValuesArtifactRenderer(),
            new EnvArtifactRenderer(),
        };
        return new WorkloadArtifactRendererRegistry(renderers);
    }

    internal static bool TryMapProvider(
        string arg, out WorkloadArtifactFormatId format, out WorkloadProviderId provider, out string label)
    {
        switch (arg.Trim().ToLowerInvariant())
        {
            case "kubernetes":
            case "k8s":
                format = KubernetesArtifactRenderer.FormatId;
                provider = KubernetesProvider.Id;
                label = "kubernetes";
                return true;
            case "compose":
            case "docker":
                format = ComposeArtifactRenderer.FormatId;
                provider = DockerProvider.Id;
                label = "compose";
                return true;
            case "manual":
            case "helm":
            case "helm-values":
                format = HelmValuesArtifactRenderer.FormatId;
                provider = ManualProvider.Id;
                label = "manual";
                return true;
            case "env":
                format = EnvArtifactRenderer.FormatId;
                provider = ManualProvider.Id;
                label = "env";
                return true;
            default:
                format = default;
                provider = default;
                label = string.Empty;
                return false;
        }
    }

    private static string FileExtension(WorkloadArtifactFormatId format) => format.Value switch
    {
        "compose" => "compose.yaml",
        "kubernetes" => "k8s.yaml",
        "helm-values" => "values.yaml",
        "env" => "env",
        _ => "txt",
    };

    private static IReadOnlyDictionary<string, string?> ParseParams(string? json)
    {
        var map = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return map;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new DeployManifestException($"--params is not valid JSON: {ex.Message}");
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new DeployManifestException("--params must be a JSON object of name → value.");
            }

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                map[prop.Name] = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString(),
                    JsonValueKind.Null => null,
                    _ => prop.Value.GetRawText(),
                };
            }
        }

        return map;
    }

    private static string? ResolveManifestArg(string[] args, IReadOnlyDictionary<string, string> parsed)
    {
        if (parsed.TryGetValue("manifest", out var flagged) && !string.IsNullOrEmpty(flagged))
        {
            return flagged;
        }

        if (args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return args[0];
        }

        return null;
    }
}

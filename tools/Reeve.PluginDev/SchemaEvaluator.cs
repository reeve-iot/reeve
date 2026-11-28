using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Corvus.Text.Json.RuntimeEvaluator;
using CorvusSchema = Corvus.Text.Json.Validator.JsonSchema;
using JsonSchemaResultsCollector = Corvus.Text.Json.JsonSchemaResultsCollector;
using JsonSchemaResultsLevel = Corvus.Text.Json.JsonSchemaResultsLevel;

namespace Reeve.PluginDev;

internal static class SchemaEvaluator
{
    internal readonly record struct Failure(string InstanceLocation, string Keyword, string Message);

    internal sealed record Evaluation(bool IsValid, IReadOnlyList<Failure> Failures);

    internal const int LargestExactExponent = 1_000_000_000;

    private static readonly CorvusSchema.Options Options = new(
        additionalSchemaFiles: [],
        allowFileSystemAndHttpResolution: false,
        defaultDialect: JsonSchemaDialect.Draft202012,
        alwaysAssertFormat: false,
        additionalDocumentResolver: null!);

    internal static CorvusSchema Build(string schemaText)
        => CorvusSchema.FromText(schemaText, CanonicalUri(schemaText), Options, refreshCache: true);

    internal static CorvusSchema BuildFromFile(string path) => Build(File.ReadAllText(path));

    internal static Evaluation Evaluate(this CorvusSchema schema, JsonElement instance)
    {
        using var collector = JsonSchemaResultsCollector.Create(JsonSchemaResultsLevel.Detailed);
        if (schema.Validate(WithExponentsInRange(instance.GetRawText()), collector))
        {
            return new Evaluation(true, []);
        }

        var failed = new List<(string Evaluation, Failure Failure)>();
        foreach (var result in collector.EnumerateResults())
        {
            if (result.IsMatch)
            {
                continue;
            }

            failed.Add((result.GetEvaluationLocationText(), new Failure(
                result.GetDocumentEvaluationLocationText(),
                Keyword(result.GetSchemaEvaluationLocationText()),
                result.GetMessageText())));
        }

        var leaves = failed
            .Where(f => !failed.Any(other => other.Evaluation.StartsWith(f.Evaluation + "/", StringComparison.Ordinal)))
            .Select(f => f.Failure)
            .Where(f => f.Message.Length > 0)
            .Distinct()
            .ToList();

        return new Evaluation(false, leaves);
    }

    internal static string WithExponentsInRange(string json)
    {
        var utf8 = Encoding.UTF8.GetBytes(json);
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { AllowMultipleValues = false });
        StringBuilder? rewritten = null;
        var copied = 0;
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.Number)
            {
                continue;
            }

            var token = reader.ValueSpan;
            var marker = token.IndexOfAny((byte)'e', (byte)'E');
            if (marker < 0)
            {
                continue;
            }

            var digitsStart = marker + 1;
            if (digitsStart < token.Length && token[digitsStart] is (byte)'+' or (byte)'-')
            {
                digitsStart++;
            }

            var digits = token[digitsStart..].TrimStart((byte)'0');
            if (digits.Length < 10)
            {
                continue;
            }

            rewritten ??= new StringBuilder(json.Length);
            var tokenStart = (int)reader.TokenStartIndex;
            rewritten.Append(Encoding.UTF8.GetString(utf8, copied, tokenStart + digitsStart - copied));
            rewritten.Append(LargestExactExponent);
            copied = tokenStart + token.Length;
        }

        if (rewritten is null)
        {
            return json;
        }

        rewritten.Append(Encoding.UTF8.GetString(utf8, copied, utf8.Length - copied));
        return rewritten.ToString();
    }

    private static string Keyword(string schemaLocation)
        => schemaLocation[(schemaLocation.LastIndexOf('/') + 1)..]
            .Replace("~1", "/", StringComparison.Ordinal)
            .Replace("~0", "~", StringComparison.Ordinal);

    private static string CanonicalUri(string schemaText)
    {
        if (JsonNode.Parse(schemaText) is JsonObject root
            && root.TryGetPropertyValue("$id", out var id)
            && id?.GetValueKind() == JsonValueKind.String)
        {
            return id.GetValue<string>();
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(schemaText)));
        return $"urn:reeve:plugindev:schema:{hash}";
    }
}

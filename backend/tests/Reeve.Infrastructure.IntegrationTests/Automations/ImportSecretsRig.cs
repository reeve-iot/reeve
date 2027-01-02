using System.Reflection;
using Reeve.Infrastructure.Configuration.Managed;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Auditing;
using Reeve.Application.Automations;
using Reeve.Infrastructure.Automations;
using Reeve.Infrastructure.Automations.Blocks;
using Reeve.Infrastructure.Persistence;
using Reeve.Tests.Shared;
using ReeveWorkflow.Abstractions;
using ReeveWorkflow.Blocks;
using ReeveWorkflow.Core.Hosting;

namespace Reeve.Infrastructure.IntegrationTests.Automations;

internal sealed class ImportSecretsRig : IDisposable
{
    internal static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    internal const string Reference = "ref:vault:app/key#value";

    public ReeveDbContext Db { get; }
    public WorkflowService Workflows { get; }
    public WorkflowBundleService Bundles { get; }
    public IAuditWriter Audit { get; } = Substitute.For<IAuditWriter>();
    public Guid UserId { get; } = Guid.NewGuid();
    public TestCodec Codec { get; }

    private ImportSecretsRig(ReeveDbContext db, SecretPolicy policy)
    {
        Db = db;
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(Now);
        var blocks = new WorkflowBlockRegistry(
            [new SsrfGuardedHttpRequestBlockFactory(), new AuthorizingSubWorkflowBlockFactory()], [], true);
        var codec = Codec = new TestCodec(policy);
        var secrets = new WorkflowDefinitionSecrets(blocks, codec);
        Workflows = new WorkflowService(db, db.WorkflowStore(), WorkflowContextForTests.EditorFor(db, blocks, clock, codec), WorkflowContextForTests.CatalogOver(db, blocks, codec), clock, blocks, Audit, WorkflowContextForTests.SettlementsFor(db), secrets, DeploymentCapabilities.All, WorkflowContextForTests.CompanionsFor(db), WorkflowContextForTests.NamesFor(db));
        Bundles = new WorkflowBundleService(db, db.WorkflowStore(), clock, Workflows,
            WorkflowContextForTests.DraftPublisherFor(db, blocks, codec),
            new Reeve.Infrastructure.Devices.ModelFindings.ObjectFindings(db, NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>()), secrets, DeploymentCapabilities.All, NSubstitute.Substitute.For<Reeve.Application.Scenes.ISceneService>(), NSubstitute.Substitute.For<Reeve.Infrastructure.BusinessEvents.IBusinessEvents>(), WorkflowContextForTests.NamesFor(db));
    }

    public static async Task<ImportSecretsRig> CreateAsync(string name, SecretPolicy? policy = null)
    {
        var db = await TestDbContextFactory.CreateAsync(name);
        var rig = new ImportSecretsRig(db, policy ?? new SecretPolicy());
        await db.SeedUserAsync(rig.UserId);
        return rig;
    }

    public static string HttpDefinition(IReadOnlyDictionary<string, string>? headers, string? callee = null)
    {
        var configuration = new JsonObject { ["Url"] = "http://one.invalid/", ["Method"] = "GET", ["ThrowOnFailure"] = true };
        if (headers is not null)
        {
            var map = new JsonObject();
            foreach (var (key, value) in headers)
                map[key] = value;
            configuration["Headers"] = map;
        }

        var nodes = new JsonArray
        {
            new JsonObject { ["id"] = "start", ["blockTypeId"] = "WorkflowInput", ["position"] = new JsonObject { ["x"] = -100, ["y"] = 0 }, ["configuration"] = new JsonObject() },
            new JsonObject { ["id"] = "http1", ["blockTypeId"] = "HttpRequest", ["position"] = new JsonObject { ["x"] = 0, ["y"] = 0 }, ["configuration"] = configuration },
        };
        var edges = new JsonArray { new JsonObject { ["id"] = "e_start", ["sourceNodeId"] = "start", ["targetNodeId"] = "http1" } };
        if (callee is not null)
        {
            nodes.Add(new JsonObject
            {
                ["id"] = "call", ["blockTypeId"] = "SubWorkflow", ["position"] = new JsonObject { ["x"] = 200, ["y"] = 0 },
                ["configuration"] = new JsonObject { ["WorkflowId"] = callee },
            });
            edges.Add(new JsonObject { ["id"] = "e_call", ["sourceNodeId"] = "http1", ["targetNodeId"] = "call", ["mappings"] = new JsonObject() });
        }

        return SeededWorkflow.WellFormed(new JsonObject { ["nodes"] = nodes, ["edges"] = edges }.ToJsonString());
    }

    public static string Named(string definitionJson, string nodeId, string name)
    {
        var definition = JsonNode.Parse(definitionJson)!;
        definition["nodes"]!.AsArray().OfType<JsonObject>().Single(n => (string?)n["id"] == nodeId)["displayName"] = name;
        return definition.ToJsonString();
    }

    public static string? NameOf(string? definitionJson, string nodeId) =>
        (string?)JsonNode.Parse(definitionJson!)!["nodes"]!.AsArray()
            .OfType<JsonObject>().Single(n => (string?)n["id"] == nodeId)["displayName"];

    public static WorkflowExportDto Export(string name, string definitionJson) => new(
        SchemaVersion: "1.0", ExportedAtUtc: Now, Name: name, Description: null,
        DefinitionJson: definitionJson, InputParametersJson: null, OutputParametersJson: null);

    public static Dictionary<string, string>? HeadersOf(string? definitionJson) =>
        ((JsonObject?)((JsonObject?)JsonNode.Parse(definitionJson!)!["nodes"]!.AsArray()
            .OfType<JsonObject>().Single(n => (string?)n["id"] == "http1")["configuration"])?["Headers"])
        ?.ToDictionary(pair => pair.Key, pair => (string)pair.Value!);

    public async Task<Dictionary<string, string>?> StoredHeadersAsync(Guid workflowId)
    {
        Db.ClearBoth();
        var text = await Db.WorkflowStore().WorkflowVersions.AsNoTracking()
            .Where(v => v.WorkflowId == workflowId).OrderByDescending(v => v.VersionNumber)
            .Select(v => v.DefinitionJson).FirstAsync();
        return HeadersOf(text);
    }

    public List<(string Action, string Reference)> SecretRows() =>
        [.. Audit.ReceivedCalls().Where(c => c.GetMethodInfo().Name == nameof(IAuditWriter.WriteAsync))
            .Select(c => (AuditEntry)c.GetArguments()[0]!)
            .Where(e => e.Action.StartsWith("secrets.", StringComparison.Ordinal))
            .Select(e => (e.Action, JsonSerializer.SerializeToElement(e.Metadata).GetProperty("reference").GetString()!))];

    public void Dispose() => Db.Dispose();
}

internal sealed record SecretPolicy(bool MayBind = true, bool ProtectRefuses = false);

internal sealed class TestCodec(SecretPolicy policy) : IWorkflowSecretCodec
{
    public const string RefusedProtect = "Plaintext secrets are not accepted here; use a secret reference.";
    public const string RefusedBind = "Binding a secret reference needs the secrets.bind permission.";

    public WorkflowSecretForm Classify(string value) =>
        value.StartsWith("enc:", StringComparison.Ordinal) ? WorkflowSecretForm.Protected
        : value.StartsWith("ref:", StringComparison.Ordinal) ? WorkflowSecretForm.Reference
        : WorkflowSecretForm.Plain;

    public List<string> Minted { get; } = [];

    public ValueTask<string> ProtectAsync(WorkflowSecretSite site, string plaintext, CancellationToken cancellationToken)
    {
        if (policy.ProtectRefuses)
            throw new WorkflowSecretRefusedException(RefusedProtect);
        var minted = $"enc:{site.WorkflowId:N}:{Minted.Count}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext))}";
        Minted.Add(minted);
        return ValueTask.FromResult(minted);
    }

    public ValueTask AdmitReferencesAsync(
        WorkflowSecretSave save, IReadOnlyList<string> bound, IReadOnlyList<string> unbound, CancellationToken cancellationToken) =>
        policy.MayBind || bound.Count + unbound.Count == 0
            ? ValueTask.CompletedTask
            : throw new WorkflowSecretRefusedException(RefusedBind);

    public ValueTask<string> RevealAsync(WorkflowSecretSite site, string stored, CancellationToken cancellationToken) =>
        throw new NotSupportedException();
}

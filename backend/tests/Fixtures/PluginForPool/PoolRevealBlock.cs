using System.Security.Cryptography;
using System.Text;
using ReeveWorkflow.Abstractions;

namespace PluginForPool;

public sealed class PoolRevealBlockFactory() : PoolExecutionBlockFactory(Id)
{
    public const string Id = "pool-fixture.reveal";

    public override IReadOnlyCollection<BlockPortDefinition> Inputs =>
    [
        new("Headers", "Headers", PortValueType.Of("Map<String,String>"), false) { SecretValues = true },
        new("Input", "Input", PortValueType.String, false),
        new("Twice", "Twice", PortValueType.Boolean, false),
    ];

    public override IReadOnlyCollection<BlockPortDefinition> Outputs =>
    [
        new("Revealed", "Revealed", PortValueType.Of("Map<String,String>"), false),
        new("RevealedDigest", "Revealed digest", PortValueType.String, false),
    ];

    public override IWorkflowBlockPlugin Create() => new PoolRevealBlock();
}

public sealed class PoolRevealBlock : IWorkflowBlockPlugin
{
    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        var headers = (IReadOnlyDictionary<string, string>)inputs["Headers"]!;
        var input = inputs.TryGetValue("Input", out var named) && named is string name ? name : "Headers";
        var first = context.Secrets.RevealAsync(input, headers, cancellationToken).AsTask();
        if (inputs.TryGetValue("Twice", out var twice) && twice is true)
        {
            var second = context.Secrets.RevealAsync(input, headers, cancellationToken).AsTask();
            await Task.WhenAll(first, second);
        }

        var revealed = await first;
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", revealed.Select(pair => $"{pair.Key}={pair.Value}")))));
        return new Dictionary<string, object?>
        {
            ["Revealed"] = revealed.ToDictionary(pair => pair.Key, pair => pair.Value),
            ["RevealedDigest"] = digest,
        };
    }
}

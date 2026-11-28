using System.Text.Json;
using ReeveWorkflow.Abstractions;

namespace Reeve.Infrastructure.Plugins.Wasm;

public sealed class WasmWorkflowBlockPlugin : IWorkflowBlockPlugin
{
    private readonly IWasmRuntime _runtime;
    private readonly IWasmModule _module;
    private readonly string _blockTypeId;

    private static readonly JsonSerializerOptions SerializeOptions = new()
    {
    };

    public WasmWorkflowBlockPlugin(IWasmRuntime runtime, IWasmModule module, string blockTypeId)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _module = module ?? throw new ArgumentNullException(nameof(module));
        ArgumentException.ThrowIfNullOrWhiteSpace(blockTypeId);
        _blockTypeId = blockTypeId;
    }

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs,
        WorkflowBlockContext context,
        CancellationToken cancellationToken)
    {
        string envelopeJson;
        try
        {
            envelopeJson = JsonSerializer.Serialize(
                new { blockTypeId = _blockTypeId, inputs },
                SerializeOptions);
        }
        catch (JsonException ex)
        {
            throw new WasmMarshalException(
                $"Failed to serialize inputs for WASM block '{_blockTypeId}': {ex.Message}", ex);
        }
        catch (NotSupportedException ex) when (ex.InnerException is JsonException or null)
        {
            throw new WasmMarshalException(
                $"Failed to serialize inputs for WASM block '{_blockTypeId}' (unsupported value type): {ex.Message}", ex);
        }

        var outJson = await CallExecuteAsync(envelopeJson, cancellationToken).ConfigureAwait(false);

        return ParseOutputs(outJson);
    }

    private async Task<string> CallExecuteAsync(string envelopeJson, CancellationToken cancellationToken)
    {
        var module = _module is WasmBlockModuleSlot slot
            ? slot.Current ?? throw new ObjectDisposedException(nameof(IWasmModule), "The WASM plugin has no live module.")
            : _module;
        try
        {
            return await _runtime.CallAsync(module, "execute", envelopeJson, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (_module is WasmBlockModuleSlot { Current: { } live } && !ReferenceEquals(live, module))
        {
            return await _runtime.CallAsync(live, "execute", envelopeJson, cancellationToken).ConfigureAwait(false);
        }
    }

    private IReadOnlyDictionary<string, object?> ParseOutputs(string outJson)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(outJson);
        }
        catch (JsonException ex)
        {
            throw new WasmMarshalException(
                $"WASM block '{_blockTypeId}' returned non-JSON output: {ex.Message}", ex);
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new WasmMarshalException(
                    $"WASM block '{_blockTypeId}' execute response must be a JSON object with an 'outputs' " +
                    $"property, but the root was '{doc.RootElement.ValueKind}'. Received: {outJson}");
            }

            if (!doc.RootElement.TryGetProperty("outputs", out var outputsEl)
                || outputsEl.ValueKind != JsonValueKind.Object)
            {
                throw new WasmMarshalException(
                    $"WASM block '{_blockTypeId}' execute response is missing a valid 'outputs' object. " +
                    $"Received: {outJson}");
            }

            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var property in outputsEl.EnumerateObject())
            {
                result[property.Name] = property.Value.Clone();
            }

            return result;
        }
    }
}

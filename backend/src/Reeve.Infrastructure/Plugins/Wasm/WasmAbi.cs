using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Infrastructure.Plugins.Wasm;

internal static class WasmAbi
{
    public const string ErrorPermissionDenied = "permission_denied";

    public const string ErrorInvalidRequest = "invalid_request";

    public const string ErrorHostError = "host_error";

    public const string ErrorNotSupported = "not_supported";

    public const string CurrentAbiVersion = "1.0.0";

    public const int CurrentAbiMajor = 1;

    public static bool IsSupportedAbiVersion(string? abiVersion)
    {
        if (string.IsNullOrWhiteSpace(abiVersion))
        {
            return false;
        }

        var trimmed = abiVersion.Trim();
        var dot = trimmed.IndexOf('.');
        var majorStr = dot < 0 ? trimmed : trimmed[..dot];
        if (!int.TryParse(majorStr, out var major) || major < 0)
        {
            return false;
        }

        return major == CurrentAbiMajor;
    }

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        AllowOutOfOrderMetadataProperties = true,
    };

    public static T ReadRequest<T>(string requestJson)
    {
        if (string.IsNullOrWhiteSpace(requestJson))
        {
            requestJson = "{}";
        }

        try
        {
            return JsonSerializer.Deserialize<T>(requestJson, Json)
                   ?? throw new WasmMarshalException($"Capability request deserialized to null for {typeof(T).Name}.");
        }
        catch (JsonException ex)
        {
            throw new WasmMarshalException($"Malformed capability request for {typeof(T).Name}: {ex.Message}", ex);
        }
        catch (NotSupportedException ex)
        {
            throw new WasmMarshalException($"Unbindable capability request for {typeof(T).Name}: {ex.Message}", ex);
        }
    }

    public static string Ok(object? value = null) =>
        JsonSerializer.Serialize(new EnvelopeOut(true, value, null, null, null), Json);

    public static string Err(string error, string? code = null, string? message = null) =>
        JsonSerializer.Serialize(new EnvelopeOut(false, null, error, code, message), Json);

    public static string Denied(string permissionCode) =>
        Err(ErrorPermissionDenied, permissionCode, $"Permission '{permissionCode}' is not granted to this plugin.");

    private static readonly AsyncLocal<CancellationToken> GuestCallToken = new();

    public static T WithGuestCall<T>(CancellationToken guestCall, Func<T> call)
    {
        var outer = GuestCallToken.Value;
        GuestCallToken.Value = guestCall;
        try
        {
            return call();
        }
        finally
        {
            GuestCallToken.Value = outer;
        }
    }

    public static CancellationTokenSource HostCallDeadline(TimeSpan budget)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(GuestCallToken.Value);
        deadline.CancelAfter(budget);
        return deadline;
    }

    public static bool GuestCallEnded => GuestCallToken.Value.IsCancellationRequested;

    public static T RunSync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return work(ct).WaitAsync(ct).ConfigureAwait(false).GetAwaiter().GetResult();
    }

    public static void RunSync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        work(ct).WaitAsync(ct).ConfigureAwait(false).GetAwaiter().GetResult();
    }

    public static void RunSync(Func<Task> work) => work().ConfigureAwait(false).GetAwaiter().GetResult();

    private sealed record EnvelopeOut(
        bool Ok,
        object? Value,
        string? Error,
        string? Code,
        string? Message);
}

internal sealed class WasmHostCallEndedException(bool guestCallEnded, Exception inner)
    : Exception(guestCallEnded ? "The plugin call ended before the host call finished." : "The host call did not finish within its deadline.", inner)
{
    public bool GuestCallEnded { get; } = guestCallEnded;
}

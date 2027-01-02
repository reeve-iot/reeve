using System.Text.Json.Serialization;

namespace Reeve.Infrastructure.Devices.ModelChanges;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(Structural), "structural")]
[JsonDerivedType(typeof(Passthrough), "passthrough")]
[JsonDerivedType(typeof(Settle), "settle")]
internal abstract record ModelChangeCause
{
    internal sealed record Structural(Guid ModelEventId) : ModelChangeCause;

    internal sealed record Passthrough(IReadOnlyList<string>? ChangedKeys) : ModelChangeCause
    {
        public static Passthrough Of(IReadOnlySet<string> keys) => new(keys.Count == 0 ? null : [.. keys.Order(StringComparer.Ordinal)]);
    }

    internal sealed record Settle : ModelChangeCause;
}

internal sealed record DeviceModelChanged(Guid DeviceId, ModelChangeCause Cause);

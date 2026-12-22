using Reeve.Infrastructure.Automations.Fires;

namespace Reeve.Infrastructure.Automations.Matching;

internal sealed record TriggerMatch(IReadOnlyDictionary<string, object?>? Payload, FireInterval? Interval = null);

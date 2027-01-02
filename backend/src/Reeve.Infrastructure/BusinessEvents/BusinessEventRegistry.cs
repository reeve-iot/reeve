using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Infrastructure.BusinessEvents;

internal sealed record BusinessEventType(Type Payload, string Name, BusinessEventDelivery Delivery);

internal sealed record BusinessEventFollower(
    string Domain, Type Payload, Func<IServiceProvider, IEventContext, string, CancellationToken, Task> HandleAsync);

internal sealed class BusinessEventRegistry
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowOutOfOrderMetadataProperties = true,
    };

    private readonly Dictionary<Type, BusinessEventType> byPayload;
    private readonly ILookup<string, BusinessEventFollower> byName;

    public BusinessEventRegistry(IEnumerable<BusinessEventType> types, IEnumerable<BusinessEventFollower> followers)
    {
        byPayload = types.ToDictionary(type => type.Payload);
        byName = followers.ToLookup(follower => Of(follower.Payload).Name);
    }

    public static string Write<TEvent>(TEvent happened) => JsonSerializer.Serialize(happened, Json);

    public static TEvent Read<TEvent>(string payload) =>
        JsonSerializer.Deserialize<TEvent>(payload, Json)
        ?? throw new JsonException($"The payload of a business event holds no {typeof(TEvent).Name}.");

    public BusinessEventType Of(Type payload) =>
        byPayload.GetValueOrDefault(payload)
        ?? throw new InvalidOperationException(
            $"{payload.Name} is not registered as a business event: add it with AddBusinessEvent or AddDirectBusinessEvent.");

    public string[] DomainsFollowing(string name) => [.. byName[name].Select(follower => follower.Domain).Distinct()];

    public IReadOnlyList<BusinessEventFollower> FollowersIn(string domain, string name) =>
        [.. byName[name].Where(follower => follower.Domain == domain)];
}

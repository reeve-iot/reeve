using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Reeve.PluginHost.Envelope;

namespace Reeve.PluginHost.Link;

internal sealed record LinkHello(string Build, string PluginTypeId, string? Refusal);

internal sealed record LinkWelcome(LogLevel LogLevel, LinkReplicaList Replicas);

internal sealed record LinkReplicaList(bool Complete, IReadOnlyList<HostReplica> Live)
{
    public static LinkReplicaList Of(IReplicaView view) => new(view.Complete, view.Live);
}

internal sealed record LinkLogLine(string Category, LogLevel Level, string Message, string? Exception);

internal sealed record LinkInstanceCall(Guid InstanceId, string Target, JsonElement Request, TimeSpan? Deadline);

internal sealed record LinkOutputsRequest(string PluginTypeId);

internal sealed record LinkHomeRequest(Guid BindingId);

internal sealed record LinkHome(BindingHome? Home);

internal sealed record LinkLoan(Guid LoanId, Guid BindingId, string HomeReplicaId, string? Incarnation);

internal sealed record LinkReturn(Guid LoanId);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(LinkHello))]
[JsonSerializable(typeof(LinkWelcome))]
[JsonSerializable(typeof(LinkReplicaList))]
[JsonSerializable(typeof(LinkLogLine))]
[JsonSerializable(typeof(LinkInstanceCall))]
[JsonSerializable(typeof(LinkOutputsRequest))]
[JsonSerializable(typeof(IReadOnlyList<PoolOutput>))]
[JsonSerializable(typeof(LinkHomeRequest))]
[JsonSerializable(typeof(LinkHome))]
[JsonSerializable(typeof(LinkLoan))]
[JsonSerializable(typeof(LinkReturn))]
internal sealed partial class LinkJson : JsonSerializerContext;

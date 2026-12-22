using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Reeve.Contracts;

/// <summary>A plugin pool as the operator sees it. <c>Connected</c> is whether this replica's client of the pool's cluster
/// is connected now, and <c>Build</c> is the build the pool runs, which a connected pool shares with the backend; it is absent
/// while the pool is not connected. <c>Since</c> is the time the client entered its present state, connected or not, and is
/// absent only for a pool this replica holds no client for. <c>Types</c> lists the plugin types placed in the pool, each with
/// its instances. <c>IsDefault</c> marks the pool that new installs of a native plugin type go to when the install names
/// none; at most one pool is the default, and a type already placed keeps its pool whatever the default becomes.
/// <c>RequiredProcesses</c> is 1 when the pool counts as away while no process of it is connected, and 0 when its absence
/// raises no alert. <c>ApplicationId</c> is the <c>plugin-pool</c> application Reeve runs the pool as; it is absent for a
/// pool row Reeve did not deploy, which cannot connect. <c>Replicas</c> is the number of processes the pool is set to run,
/// from 1 to 20, and <c>ActiveReplicas</c> is how many of them are active members of the pool's cluster now; it is absent
/// when the membership could not be read.</summary>
public sealed record PluginPoolResponse(
    string Id,
    string Name,
    bool Connected,
    DateTimeOffset? Since,
    string? Build,
    IReadOnlyList<PluginPoolTypeResponse>? Types = null,
    int RequiredProcesses = 1,
    bool IsDefault = false,
    Guid? ApplicationId = null,
    int Replicas = 1,
    int? ActiveReplicas = null);

/// <summary>A plugin type a pool holds, or, in the list of unplaced types, a native type this host offers that no pool
/// holds and that therefore does not run. <c>DisplayName</c> and <c>Instances</c> are empty for a type with no pooled
/// factory: an assignment of a type this host does not offer, and a native type that declares only workflow blocks, trigger
/// types or alert subscribers.</summary>
public sealed record PluginPoolTypeResponse(
    string PluginTypeId,
    string? DisplayName,
    IReadOnlyList<PluginPoolInstanceResponse> Instances);

/// <summary>An instance of a pooled type. <c>RunningPoolId</c> is the pool the running instance was started in and is
/// absent when it does not run.</summary>
public sealed record PluginPoolInstanceResponse(
    Guid InstanceId,
    string Name,
    bool Enabled,
    string? RunningPoolId);

/// <summary>Request body for deploying a pool: its id and name, an absent <c>RequiredProcesses</c> being 1, an absent
/// <c>Replicas</c> being 1 and otherwise from 1 to 20, and the
/// parameters and requirements fingerprint of the <c>plugin-pool</c> application that runs it, as its preview returned
/// them. Sending it is the operator's consent to what the preview listed.</summary>
public sealed record PluginPoolDeployRequest
{
    [JsonPropertyName("id")]
    [StringLength(256)]
    public string? Id { get; init; }

    [JsonPropertyName("name")]
    [StringLength(200)]
    public string? Name { get; init; }

    [JsonPropertyName("requiredProcesses")]
    public int? RequiredProcesses { get; init; }

    [JsonPropertyName("replicas")]
    public int? Replicas { get; init; }

    [JsonPropertyName("parameters")]
    public IReadOnlyDictionary<string, string?>? Parameters { get; init; }

    [JsonPropertyName("requirementsFingerprint")]
    [StringLength(256)]
    public string? RequirementsFingerprint { get; init; }
}

/// <summary>Request body for changing a pool: its required process count, 0 or 1, and its replica count, from 1 to 20.
/// A field left out stays as it is, and at least one is given. A replica count above 1 is refused when the workload
/// provider runs one replica of a workload.</summary>
public sealed record PluginPoolUpdateRequest(int? RequiredProcesses = null, int? Replicas = null);

public sealed record PluginPoolSpreadResponse(int Moved);


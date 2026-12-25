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
/// when the membership could not be read. <c>Python</c> is the Python the pool's saved setting gives it, as a text to show; it
/// is absent for a pool Reeve did not deploy, which has no such setting.</summary>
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
    int? ActiveReplicas = null,
    string? Python = null);

/// <summary>A plugin type a pool holds, or, in the list of unplaced types, a native type this host offers that no pool
/// holds and that therefore does not run. <c>DisplayName</c> and <c>Instances</c> are empty for a type with no pooled
/// factory: an assignment of a type this host does not offer, and a native type that declares only workflow blocks, trigger
/// types or alert subscribers. <c>Python</c> is the Python the installed version needs, as a text to show, and is absent for
/// a plugin that is not written in Python. <c>PythonRefusal</c> says that the pool's saved setting offers no such Python and
/// what to choose; it is absent when the pool fits.</summary>
public sealed record PluginPoolTypeResponse(
    string PluginTypeId,
    string? DisplayName,
    IReadOnlyList<PluginPoolInstanceResponse> Instances,
    string? Python = null,
    string? PythonRefusal = null);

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


/// <summary>One pool with what runs in it. <c>Replicas</c> is absent when the membership of the pool's cluster cannot be
/// read. <c>Instances</c> lists every instance of the types placed in the pool. <c>StatesReadable</c> is false when the
/// pool did not say what state its instances are in, and <c>PlacementReadable</c> is false when it did not say on which
/// replica they run; each leaves only its own fields of the instances absent.</summary>
public sealed record PluginPoolDetailsResponse(
    PluginPoolResponse Pool,
    IReadOnlyList<PluginPoolReplicaResponse>? Replicas,
    IReadOnlyList<PluginPoolDetailInstanceResponse> Instances,
    bool StatesReadable,
    bool PlacementReadable);

/// <summary>Where a replica of a pool stands. <c>NotResponding</c> is a member that is still listed as active and has not
/// reported for too long, and <c>Dead</c> is a replica the cluster gave up on.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PluginPoolReplicaState
{
    Active,
    NotResponding,
    Joining,
    Stopping,
    Dead,
}

/// <summary>A replica of a pool. <c>Key</c> identifies it from one reading to the next and says nothing about where it
/// is. <c>Build</c> is absent when the replica's name does not carry one. A <c>Dead</c> replica is listed only while the
/// pool lists fewer replicas than it is set to run.</summary>
public sealed record PluginPoolReplicaResponse(
    string Key,
    string HostName,
    PluginPoolReplicaState State,
    string? Build,
    DateTimeOffset StartedAt,
    DateTimeOffset LastSeenAt);

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PluginPoolInstanceState
{
    Starting,
    Running,
    Failed,
    Stopping,
    Stopped,
}

/// <summary>An instance of a type placed in a pool. <c>State</c> is absent when the pool reports none for it.
/// <c>HealthStatus</c> and <c>HealthMessage</c> are given for a running instance, <c>FaultCode</c> and
/// <c>FaultMessage</c> for a failed one. <c>ReplicaKey</c> is the key of the replica the instance is placed on, and is
/// absent when it is placed on none of the listed replicas or the placement could not be read. <c>FailedStarts</c> is the
/// number of starts that failed since the last one that succeeded and is absent when none did, and <c>NextStartAt</c> is
/// when the pool tries again, absent while a start is under way.</summary>
public sealed record PluginPoolDetailInstanceResponse(
    Guid InstanceId,
    string Name,
    string PluginTypeId,
    bool Enabled,
    PluginPoolInstanceState? State,
    string? HealthStatus,
    string? HealthMessage,
    string? FaultCode,
    string? FaultMessage,
    string? ReplicaKey,
    int? FailedStarts = null,
    DateTimeOffset? NextStartAt = null);

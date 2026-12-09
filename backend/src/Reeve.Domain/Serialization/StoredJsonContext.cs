using System.Text.Json.Serialization;
using Reeve.Domain.Entities;

namespace Reeve.Domain.Serialization;

[JsonSerializable(typeof(PluginGrantUpdateRestorePoint))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(SortedDictionary<string, string>))]
internal sealed partial class StoredJsonContext : JsonSerializerContext;

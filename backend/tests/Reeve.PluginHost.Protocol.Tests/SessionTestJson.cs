using System.Text.Json.Serialization;

namespace Reeve.PluginHost.Protocol.Tests;

public sealed record Greeting(string Name);

[JsonSerializable(typeof(Greeting))]
internal sealed partial class SessionTestJson : JsonSerializerContext;

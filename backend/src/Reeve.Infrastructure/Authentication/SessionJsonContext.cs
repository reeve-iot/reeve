using System.Text.Json.Serialization;
using Reeve.Application.Authentication;

namespace Reeve.Infrastructure.Authentication;

[JsonSerializable(typeof(StoredSession))]
internal sealed partial class SessionJsonContext : JsonSerializerContext;

using Reeve.Mobile.Core.Abstractions;

namespace Reeve.Mobile.Core.Models;

public sealed record FavouritesCopy(SessionIdentity Owner, IReadOnlyList<Guid> DeviceIds);

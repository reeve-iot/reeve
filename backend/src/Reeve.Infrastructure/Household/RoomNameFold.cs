using Microsoft.EntityFrameworkCore;
using Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Household;

public static class RoomNameFold
{
    public const string Collation = "pg_c_utf8";

    public static IQueryable<Room> NamedLike(this IQueryable<Room> rooms, Guid homeId, string name) =>
        rooms.Where(room => room.HomeId == homeId
            && EF.Functions.Collate(room.Name, Collation).ToLower() == EF.Functions.Collate(name, Collation).ToLower());
}

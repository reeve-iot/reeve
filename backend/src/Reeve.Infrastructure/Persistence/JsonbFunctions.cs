using Microsoft.EntityFrameworkCore;

namespace Reeve.Infrastructure.Persistence;

internal static class JsonbFunctions
{
    public static string DeleteAtPath(string json, string[] path) =>
        throw new InvalidOperationException("DeleteAtPath translates to jsonb_delete_path and cannot run on the client.");

    internal static void Map(ModelBuilder modelBuilder)
    {
        var function = modelBuilder.HasDbFunction(typeof(JsonbFunctions).GetMethod(nameof(DeleteAtPath), [typeof(string), typeof(string[])])!)
            .HasName("jsonb_delete_path")
            .IsBuiltIn()
            .HasStoreType("jsonb");
        function.HasParameter("json").HasStoreType("jsonb");
        function.HasParameter("path").HasStoreType("text[]");
    }
}

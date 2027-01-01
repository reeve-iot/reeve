using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class RefusingTrigger
{
    private const string Message = "refused by a trigger of the test";

    public static Task RefuseAsync(DbContext db, string operation, string table)
    {
        var statement = "CREATE OR REPLACE FUNCTION public.refuse_by_test() RETURNS trigger LANGUAGE plpgsql AS "
            + "$body$ BEGIN RAISE EXCEPTION '" + Message + "'; END $body$;"
            + "CREATE TRIGGER refuse_by_test BEFORE " + operation + " ON " + table
            + " FOR EACH ROW EXECUTE FUNCTION public.refuse_by_test();";
        return db.Database.ExecuteSqlRawAsync(statement);
    }

    public static Task AllowAsync(DbContext db, string table)
    {
        var statement = "DROP TRIGGER refuse_by_test ON " + table;
        return db.Database.ExecuteSqlRawAsync(statement);
    }

    public static async Task ShouldBeRefusedAsync(Func<Task> act) =>
        (await act.Should().ThrowAsync<Exception>()).Which.ToString().Should().Contain(Message);
}

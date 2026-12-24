using System.Text.Json;
using Reeve.Infrastructure.Persistence.SeedData;

namespace Reeve.Api.IntegrationTests.ClusterAcceptance;

internal static class AcceptanceSupport
{
    public static async Task<Guid> AdministratorAsync(ClusterAcceptanceFactory factory, string name)
    {
        var admin = await factory.CreateUserAsync($"{name}-{Guid.NewGuid():N}", SeedIds.AdministratorRoleId, isBuiltInAdministrator: true);
        AcceptanceIdentity.Set(admin);
        return admin;
    }

    public static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("errorCode").GetString();
    }
}

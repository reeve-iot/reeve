using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Devices;
using Reeve.Infrastructure.Utility;

namespace Reeve.Infrastructure.Tests.Utility;

internal sealed class PermissiveUtilityDeviceAccessFilter(ReeveDbContext dbContext)
    : UtilityDeviceAccessFilter(TestAccessContexts.Create(dbContext, Substitute.For<IAuthorizationService>()))
{
    public override Task<HashSet<Guid>> FilterAccessibleDeviceIdsAsync(
        Guid userId,
        IEnumerable<Guid> deviceIds,
        CancellationToken ct)
    {
        return Task.FromResult(new HashSet<Guid>(deviceIds));
    }
}

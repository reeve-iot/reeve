using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Reeve.Application.Authorization;
using Reeve.Application.Generations;
using Reeve.Infrastructure.Authentication;
using Reeve.Infrastructure.Authorization;
using Reeve.Infrastructure.Authorization.Reconciling;
using Reeve.Infrastructure.Configuration;
using Reeve.Infrastructure.Devices;
using Reeve.Infrastructure.Persistence;

namespace Reeve.Infrastructure.IntegrationTests;

internal static class TestAccessContexts
{
    public static DeviceAccessContextProvider Create(ReeveDbContext db, TimeProvider? time = null)
    {
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns((System.Security.Claims.ClaimsPrincipal?)null);
        var authz = new AuthorizationService(db, HomeConfigs.Over(db), new TestClock(DateTimeOffset.UtcNow),
            currentUserAccessor: accessor,
            patScopeFilter: new PatScopeFilter(db, NSubstitute.Substitute.For<Reeve.Application.Auditing.IAuditWriter>()));
        return Create(db, authz, accessor, time);
    }

    public static DeviceAccessContextProvider Create(
        ReeveDbContext db, IAuthorizationService authz, ICurrentUserAccessor accessor, TimeProvider? time = null)
        => Create(db, new MemoryCache(new MemoryCacheOptions()), authz, accessor, time ?? TimeProvider.System);

    public static DeviceAccessContextProvider Create(
        ReeveDbContext db, IMemoryCache cache, IAuthorizationService authz, ICurrentUserAccessor accessor)
        => Create(db, cache, authz, accessor, TimeProvider.System);

    private static DeviceAccessContextProvider Create(
        ReeveDbContext db, IMemoryCache cache, IAuthorizationService authz,
        ICurrentUserAccessor accessor, TimeProvider time)
        => new(new DbAccessView(db), cache, Options.Create(new AuthorizationCacheOptions()),
            new AuthorizationCacheClock(time), authz, accessor, HomeConfigs.Over(db), NullLogger<DeviceAccessContextProvider>.Instance);

    public static DeviceAccessContextProvider CreateOverStateLoadedNow(
        ReeveDbContext db, IMemoryCache cache, IAuthorizationService authz, ICurrentUserAccessor accessor)
    {
        var state = AccessState.Build(
            AccessStateLoader.LoadAsync(db, CancellationToken.None).GetAwaiter().GetResult(), Interlocked.Increment(ref versionSeed));
        return new(new LoadedAccessView(state), cache, Options.Create(new AuthorizationCacheOptions()),
            new AuthorizationCacheClock(TimeProvider.System), authz, accessor, HomeConfigs.Over(db), NullLogger<DeviceAccessContextProvider>.Instance);
    }

    private static long versionSeed;

    private sealed class LoadedAccessView(AccessState state) : IConfigView<AccessState>
    {
        public AccessState? TryGet() => state;
    }

    private sealed class DbAccessView(ReeveDbContext db) : IConfigView<AccessState>
    {

        public AccessState? TryGet()
        {
            var rows = AccessStateLoader.LoadAsync(db, CancellationToken.None).GetAwaiter().GetResult();
            return AccessState.Build(rows, Interlocked.Increment(ref versionSeed));
        }
    }
}

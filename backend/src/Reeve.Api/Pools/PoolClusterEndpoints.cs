using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Orleans.Runtime;
using Reeve.Infrastructure.Plugins.Pools.Clients;
using Reeve.Infrastructure.Plugins.Pools.ClusterStore;
using Reeve.PluginHost.Grains.PoolCluster;

namespace Reeve.Api.Pools;

public static class PoolClusterEndpoints
{
    public static void MapPoolCluster(this WebApplication app)
    {
        var group = app.MapGroup(string.Empty)
            .AllowAnonymous()
            .DisableRateLimiting()
            .AddEndpointFilter<PoolClusterAuthentication>()
            .AddEndpointFilter<PoolClusterBadRequests>();

        MapMembership(group, app.Services.GetRequiredService<PoolMembershipCopies>());
        MapStorage(group);
        group.MapPost(PoolClusterRoutes.Certificate, IssueCertificateAsync).WithName("PoolClusterCertificate");
    }

    private static void MapMembership(RouteGroupBuilder group, PoolMembershipCopies copies)
    {
        Call(group, PoolClusterRoutes.MembershipInitialize, PoolClusterJson.Default.InitializeMembershipRequest, async (scope, request, stores, cancellationToken) =>
        {
            var table = await stores.MembershipAsync(scope).ConfigureAwait(false);
            await table.InitializeMembershipTableAsync(request.TryInitTableVersion, cancellationToken).ConfigureAwait(false);
            return Results.NoContent();
        });
        Call(group, PoolClusterRoutes.MembershipCleanup, PoolClusterJson.Default.CleanupRequest, async (scope, request, stores, cancellationToken) =>
        {
            var table = await stores.MembershipAsync(scope).ConfigureAwait(false);
            await table.CleanupDefunctSiloEntriesAsync(request.BeforeDate, cancellationToken).ConfigureAwait(false);
            return Results.NoContent();
        });
        Call(group, PoolClusterRoutes.MembershipReadRow, PoolClusterJson.Default.SiloRequest, PoolClusterJson.Default.MembershipDataWire, async (scope, request, stores, cancellationToken) =>
        {
            var table = await stores.MembershipAsync(scope).ConfigureAwait(false);
            return MembershipDataWire.From(await table.ReadRowAsync(MembershipWireParsing.Silo(request.Silo), cancellationToken).ConfigureAwait(false));
        });
        Call(group, PoolClusterRoutes.MembershipReadAll, PoolClusterJson.Default.MembershipDataWire, async (scope, stores, cancellationToken) =>
        {
            var table = await stores.MembershipAsync(scope).ConfigureAwait(false);
            return MembershipDataWire.From(await table.ReadAllOrEmptyAsync(cancellationToken).ConfigureAwait(false));
        }).WithMetadata(new PeriodicPoolCall());
        Call(group, PoolClusterRoutes.MembershipInsert, PoolClusterJson.Default.InsertRowRequest, PoolClusterJson.Default.RowWriteResult, async (scope, request, stores, cancellationToken) =>
        {
            var table = await stores.MembershipAsync(scope).ConfigureAwait(false);
            try
            {
                return new RowWriteResult(await table.InsertRowAsync(request.Entry.ToEntry(), request.Version.ToVersion(), cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                copies.Changed(scope.PoolId);
            }
        });
        Call(group, PoolClusterRoutes.MembershipUpdate, PoolClusterJson.Default.UpdateRowRequest, PoolClusterJson.Default.RowWriteResult, async (scope, request, stores, cancellationToken) =>
        {
            var table = await stores.MembershipAsync(scope).ConfigureAwait(false);
            try
            {
                return new RowWriteResult(await table.UpdateRowAsync(request.Entry.ToEntry(), request.ETag, request.Version.ToVersion(), cancellationToken).ConfigureAwait(false));
            }
            finally
            {
                copies.Changed(scope.PoolId);
            }
        });
        Call(group, PoolClusterRoutes.MembershipIAmAlive, PoolClusterJson.Default.IAmAliveRequest, async (scope, request, stores, cancellationToken) =>
        {
            var table = await stores.MembershipAsync(scope).ConfigureAwait(false);
            await table.UpdateIAmAliveAsync(request.ToEntry(DateTime.UtcNow), cancellationToken).ConfigureAwait(false);
            return Results.NoContent();
        }).WithMetadata(new PeriodicPoolCall());
    }

    private static void MapStorage(RouteGroupBuilder group)
    {
        group.MapPost(PoolClusterRoutes.StorageRead, async (HttpContext context, PoolGrainStates states) =>
            Results.Json(
                await states.ReadAsync(
                    PoolClusterAuthentication.ScopeOf(context),
                    await ReadBodyAsync(context, PoolClusterJson.Default.GrainStateKey).ConfigureAwait(false),
                    context.RequestAborted).ConfigureAwait(false),
                PoolClusterJson.Default.GrainStateRead));
        group.MapPost(PoolClusterRoutes.StorageWrite, async (HttpContext context, PoolGrainStates states) =>
            Outcome(await states.WriteAsync(
                PoolClusterAuthentication.ScopeOf(context),
                await ReadBodyAsync(context, PoolClusterJson.Default.GrainStateWriteRequest).ConfigureAwait(false),
                context.RequestAborted).ConfigureAwait(false)));
        group.MapPost(PoolClusterRoutes.StorageClear, async (HttpContext context, PoolGrainStates states) =>
            Outcome(await states.ClearAsync(
                PoolClusterAuthentication.ScopeOf(context),
                await ReadBodyAsync(context, PoolClusterJson.Default.GrainStateClearRequest).ConfigureAwait(false),
                context.RequestAborted).ConfigureAwait(false)));
    }

    private static IResult Outcome(GrainStateOutcome outcome) => outcome switch
    {
        GrainStateOutcome.Written written => Results.Json(new GrainStateWritten(written.ETag), PoolClusterJson.Default.GrainStateWritten),
        GrainStateOutcome.Cleared cleared => Results.Json(new GrainStateWritten(cleared.ETag), PoolClusterJson.Default.GrainStateWritten),
        GrainStateOutcome.Conflicted conflicted => Results.Json(
            new GrainStateConflict(conflicted.StoredETag, conflicted.CurrentETag),
            PoolClusterJson.Default.GrainStateConflict,
            statusCode: StatusCodes.Status409Conflict),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
    };

    private static async Task<IResult> IssueCertificateAsync(HttpContext context, IPoolCertificateAuthority authority)
    {
        var scope = PoolClusterAuthentication.ScopeOf(context);
        var issued = await authority.IssueForPoolAsync(scope.PoolId, PoolClusterAuthentication.FingerprintOf(context), context.RequestAborted).ConfigureAwait(false);
        return Results.Json(new PoolCertificateWire(scope.PoolId, issued.Pkcs12, issued.CaCertificate), PoolClusterJson.Default.PoolCertificateWire);
    }

    private static RouteHandlerBuilder Call(
        RouteGroupBuilder group,
        string route,
        Func<PoolScope, PoolClusterStores, CancellationToken, Task<IResult>> handle) =>
        group.MapPost(route, async (HttpContext context, PoolClusterStores stores) =>
            await handle(PoolClusterAuthentication.ScopeOf(context), stores, context.RequestAborted).ConfigureAwait(false));

    private static RouteHandlerBuilder Call<TResponse>(
        RouteGroupBuilder group,
        string route,
        JsonTypeInfo<TResponse> responseInfo,
        Func<PoolScope, PoolClusterStores, CancellationToken, Task<TResponse>> handle) =>
        group.MapPost(route, async (HttpContext context, PoolClusterStores stores) =>
            Results.Json(await handle(PoolClusterAuthentication.ScopeOf(context), stores, context.RequestAborted).ConfigureAwait(false), responseInfo));

    private static RouteHandlerBuilder Call<TRequest>(
        RouteGroupBuilder group,
        string route,
        JsonTypeInfo<TRequest> requestInfo,
        Func<PoolScope, TRequest, PoolClusterStores, CancellationToken, Task<IResult>> handle) =>
        group.MapPost(route, async (HttpContext context, PoolClusterStores stores) =>
            await handle(
                PoolClusterAuthentication.ScopeOf(context),
                await ReadBodyAsync(context, requestInfo).ConfigureAwait(false),
                stores,
                context.RequestAborted).ConfigureAwait(false));

    private static RouteHandlerBuilder Call<TRequest, TResponse>(
        RouteGroupBuilder group,
        string route,
        JsonTypeInfo<TRequest> requestInfo,
        JsonTypeInfo<TResponse> responseInfo,
        Func<PoolScope, TRequest, PoolClusterStores, CancellationToken, Task<TResponse>> handle) =>
        group.MapPost(route, async (HttpContext context, PoolClusterStores stores) =>
            Results.Json(
                await handle(
                    PoolClusterAuthentication.ScopeOf(context),
                    await ReadBodyAsync(context, requestInfo).ConfigureAwait(false),
                    stores,
                    context.RequestAborted).ConfigureAwait(false),
                responseInfo));

    private static async Task<T> ReadBodyAsync<T>(HttpContext context, JsonTypeInfo<T> typeInfo)
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(context.Request.Body, typeInfo, context.RequestAborted).ConfigureAwait(false)
                ?? throw new PoolClusterWireException("The request body is empty.");
        }
        catch (JsonException exception)
        {
            throw new PoolClusterWireException("The request body is not valid.", exception);
        }
    }
}

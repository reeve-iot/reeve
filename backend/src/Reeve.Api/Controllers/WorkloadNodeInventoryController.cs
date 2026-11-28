using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Discovery;
using Reeve.Contracts.Workloads;
using Reeve.Domain.Permissions;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Api.Controllers;

/// <summary>Kubernetes-only device inventory: the docker provider never populates this store, so an
/// empty list is valid and the install wizard degrades to manual path entry.</summary>
[ApiController]
[Route("api/workloads/node-inventory")]
[Authorize(Policy = PermissionCodes.IntegrationsManage)]
public sealed class WorkloadNodeInventoryController(
    INodeHardwareInventoryStore inventoryStore) : ReeveControllerBase
{
    private readonly INodeHardwareInventoryStore inventoryStore = inventoryStore;

    /// <summary>Pass <paramref name="node"/> to scope to one node; omit for every node's inventory.
    /// Always 200 with an honest <c>ok</c> flag — an empty inventory is a valid state.</summary>
    [HttpGet]
    [ProducesResponseType<WorkloadNodeInventoryResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<WorkloadNodeInventoryResponse>> List(
        [FromQuery(Name = "node")] string? node,
        CancellationToken cancellationToken)
    {
        var items = string.IsNullOrWhiteSpace(node)
            ? await inventoryStore.GetAllAsync(cancellationToken)
            : await inventoryStore.GetForNodeAsync(node, cancellationToken);

        var devices = items
            .Select(item => new WorkloadNodeDeviceDto
            {
                NodeName = item.NodeName,
                DevicePath = item.DevicePath,
                DeviceKind = item.DeviceKind,
                Label = item.Label,
            })
            .ToList();

        return Ok(new WorkloadNodeInventoryResponse { Ok = true, Devices = devices });
    }
}

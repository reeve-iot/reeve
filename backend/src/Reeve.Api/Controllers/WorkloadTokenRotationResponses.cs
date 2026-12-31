using System.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Reeve.Application.Workloads;
using Reeve.Contracts.Workloads;
using Reeve.Workloads.Abstractions.Contracts;

namespace Reeve.Api.Controllers;

internal static class WorkloadTokenRotationResponses
{
    public static ActionResult From(Guid instanceId, WorkloadTokenRotationResult result) => result switch
    {
        WorkloadTokenRotationResult.Rotated rotated =>
            new OkObjectResult(new WorkloadTokenRotateResponse(rotated.Mint.RawToken, rotated.Mint.Token)),
        WorkloadTokenRotationResult.UpdateInProgress updating => new ConflictObjectResult(new WorkloadCommandConflictResponse
        {
            WorkloadInstanceId = instanceId,
            ActiveIntentId = updating.ActiveIntentId,
            Message = "An update intent is active on this workload instance — token rotation is rejected until it completes.",
        }),
        _ => throw new UnreachableException(),
    };
}

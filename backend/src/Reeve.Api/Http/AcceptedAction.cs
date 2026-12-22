using Microsoft.AspNetCore.Mvc;

namespace Reeve.Api.Http;

internal static class AcceptedAction
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    internal static async Task<ActionResult> RunAsync(
        HttpContext context, Func<CancellationToken, Task<ActionResult>> action, TimeProvider? time = null)
    {
        context.RequestAborted.ThrowIfCancellationRequested();
        using var limit = new CancellationTokenSource(Limit, time ?? TimeProvider.System);
        try
        {
            return await action(limit.Token);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            ApiRequestLogLevel.MarkDeviceOutcome(context);
            return new ObjectResult(new ProblemDetails
            {
                Status = StatusCodes.Status504GatewayTimeout,
                Detail = "No confirmation in time. Check the device before you repeat.",
            })
            {
                StatusCode = StatusCodes.Status504GatewayTimeout,
            };
        }
    }
}

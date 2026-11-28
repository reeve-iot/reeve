using Reeve.Application.Abstractions;

namespace Reeve.Api.Http;

public sealed class ResponseCompletedFollowUp(IHttpContextAccessor accessor, ILogger<ResponseCompletedFollowUp> logger) : IAcknowledgedWriteFollowUp
{
    public Task AfterAcknowledgementAsync(Func<Task> followUp)
    {
        if (accessor.HttpContext is not { } http)
        {
            return followUp();
        }

        http.Response.OnCompleted(async () =>
        {
            try
            {
                await followUp().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                logger.LogWarning("A follow-up after an acknowledged write failed ({ExceptionType}).", exception.GetType().Name);
            }
        });
        return Task.CompletedTask;
    }
}

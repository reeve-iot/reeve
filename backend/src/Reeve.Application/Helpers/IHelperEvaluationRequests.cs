namespace Reeve.Application.Helpers;

public interface IHelperEvaluationRequests
{
    Task<bool> RequestAsync(Guid helperId);
}

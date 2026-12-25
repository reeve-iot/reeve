using Orleans;

namespace Reeve.Infrastructure.Helpers;

[Alias("reeve.helpers.IHelperEvaluationGrain")]
internal interface IHelperEvaluationGrain : IGrainWithGuidKey
{
    [Alias("InputsChanged")]
    Task InputsChangedAsync();
}

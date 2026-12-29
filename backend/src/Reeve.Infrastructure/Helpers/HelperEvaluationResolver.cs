using ReeveWorkflow.Core.Expressions;

namespace Reeve.Infrastructure.Helpers;

internal interface IHelperEvaluationResolvers
{
    IHelperResolver ForPass();
}

internal sealed class HelperEvaluationResolvers(HelperResolver resolver) : IHelperEvaluationResolvers
{
    public IHelperResolver ForPass() => new Pass(resolver);

    private sealed class Pass(HelperResolver resolver) : IHelperResolver
    {
        private Dictionary<HelperPath, HelperReading> readings = [];

        public async ValueTask<IReadOnlyDictionary<HelperPath, NamespacePathCheckAnswer>> CheckAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken)
        {
            readings = await resolver.ReadHeldAsync(paths, cancellationToken).ConfigureAwait(false);
            return paths.ToDictionary(
                path => path,
                path => readings.TryGetValue(path, out var reading) && HelperTerms.Of(reading.Type, reading.ResultType) is { } term
                    ? new NamespacePathCheckAnswer(NamespacePathCheck.Yes, term)
                    : NamespacePathCheckAnswer.No);
        }

        public ValueTask<IReadOnlyDictionary<HelperPath, object?>> ReadAsync(
            IReadOnlyCollection<HelperPath> paths, CancellationToken cancellationToken) =>
            ValueTask.FromResult<IReadOnlyDictionary<HelperPath, object?>>(resolver.Values(paths, readings));
    }
}

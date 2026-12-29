using Reeve.Infrastructure.Helpers;
using ReeveWorkflow.Core.Expressions;

namespace Reeve.Tests.Shared;

internal sealed class FakeHelperEvaluationResolvers(IHelperResolver resolver) : IHelperEvaluationResolvers
{
    public IHelperResolver ForPass() => resolver;
}

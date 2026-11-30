using Xunit;
using Xunit.Sdk;
using Xunit.v3;

[assembly: Parallelization(Mode = ParallelMode.None)]

namespace Reeve.Api.IntegrationTests;

public static class TestAssemblyConfiguration
{
}

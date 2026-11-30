using System.Runtime.CompilerServices;
using Xunit;

namespace Reeve.Tests.Shared;

public sealed class PerformanceFactAttribute : FactAttribute
{
    public PerformanceFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!PerformanceTestGate.Enabled)
            Skip = PerformanceTestGate.SkipReason;
    }
}

public static class PerformanceTestGate
{
    public const string EnvironmentVariable = "REEVE_RUN_PERFORMANCE_TESTS";

    public static bool Enabled =>
        Environment.GetEnvironmentVariable(EnvironmentVariable)?.Trim().ToLowerInvariant() is "1" or "true";

    public const string SkipReason =
        "performance bound: this passes or fails on the runner's CPU, so set "
        + "REEVE_RUN_PERFORMANCE_TESTS=1 to run it locally; CI never does.";
}

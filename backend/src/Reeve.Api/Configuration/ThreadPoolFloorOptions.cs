namespace Reeve.Api.Configuration;

public sealed class ThreadPoolFloorOptions
{
    public const string SectionName = "ThreadPool";

    public int MinWorkerThreads { get; set; } = 16;

    public static int Apply(ThreadPoolFloorOptions options)
    {
        if (options.MinWorkerThreads is < 1 or > 1024)
        {
            throw new InvalidOperationException(
                $"ThreadPool:MinWorkerThreads must be between 1 and 1024; it is {options.MinWorkerThreads}.");
        }

        ThreadPool.GetMinThreads(out var workers, out var completionPorts);
        var floor = Math.Max(workers, options.MinWorkerThreads);
        if (floor != workers && !ThreadPool.SetMinThreads(floor, completionPorts))
        {
            throw new InvalidOperationException($"The runtime refused a worker-thread floor of {floor}.");
        }

        return floor;
    }
}

namespace Reeve.PluginAbstractions;

public interface IReevePlugin : IAsyncDisposable
{
    Task StartAsync(CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
    /// <summary>Answers from memory without blocking: the host reads it on every status tick under a 2 s deadline and reports a
    /// getter that misses it as Degraded. The session owner's report is the text every replica shows.</summary>
    PluginHealthReport GetHealth();
}

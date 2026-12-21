namespace Reeve.Application.Generations;

public interface IConfigChanges
{
    Task PublishAsync(ConfigGroup group, CancellationToken ct);
}

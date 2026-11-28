namespace Reeve.Application.Abstractions;

public interface ISystemClock
{
    DateTimeOffset UtcNow { get; }
}

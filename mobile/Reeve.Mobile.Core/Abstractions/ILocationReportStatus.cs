namespace Reeve.Mobile.Core.Abstractions;

public interface ILocationReportStatus
{
    string? Refusal { get; }

    event Action? RefusalChanged;
}

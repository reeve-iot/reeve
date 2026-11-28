namespace Reeve.Domain.Workloads;

public sealed class WorkloadSettingsRow
{
    private WorkloadSettingsRow()
    {
    }

    public WorkloadSettingsRow(string feature, string document, DateTimeOffset updatedUtc)
    {
        Feature = feature;
        Document = document;
        UpdatedUtc = updatedUtc;
    }

    public void Replace(string document, DateTimeOffset updatedUtc)
    {
        Document = document;
        UpdatedUtc = updatedUtc;
    }

    public string Feature { get; private set; } = string.Empty;

    public string Document { get; private set; } = string.Empty;

    public DateTimeOffset UpdatedUtc { get; private set; }
}

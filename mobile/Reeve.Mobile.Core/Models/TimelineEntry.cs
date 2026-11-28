namespace Reeve.Mobile.Core.Models;

public sealed record TimelineEntry(string Title, string Detail, DateTimeOffset TimestampUtc, string Kind);

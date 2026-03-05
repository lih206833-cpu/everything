namespace FastSearch.Core.Models;

public enum FileChangeKind
{
    Created = 1,
    Changed = 2,
    Deleted = 3,
    Renamed = 4
}

public sealed record FileChangeEvent(
    FileChangeKind Kind,
    string Path,
    string? OldPath = null,
    DateTimeOffset? ObservedAtUtc = null)
{
    public DateTimeOffset TimestampUtc { get; init; } = ObservedAtUtc ?? DateTimeOffset.UtcNow;
}

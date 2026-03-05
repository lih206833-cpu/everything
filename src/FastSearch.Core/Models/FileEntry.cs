namespace FastSearch.Core.Models;

public sealed record FileEntry(
    string Path,
    string Name,
    string Extension,
    string DirectoryPath,
    long SizeBytes,
    DateTimeOffset ModifiedUtc,
    DateTimeOffset CreatedUtc,
    long Attributes,
    bool IsDeleted = false,
    string? LastSeenScanId = null);

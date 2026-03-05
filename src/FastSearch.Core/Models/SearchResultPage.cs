namespace FastSearch.Core.Models;

public sealed record SearchResultPage(
    IReadOnlyList<FileEntry> Items,
    bool HasMore,
    string? NextCursor,
    TimeSpan Elapsed);

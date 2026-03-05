namespace FastSearch.Core.Models;

public sealed class SearchQuery
{
    public string Text { get; init; } = string.Empty;

    public string? Extension { get; init; }

    public string? RootPath { get; init; }

    public long? MinSizeBytes { get; init; }

    public long? MaxSizeBytes { get; init; }

    public DateTimeOffset? ModifiedFromUtc { get; init; }

    public DateTimeOffset? ModifiedToUtc { get; init; }

    public string? Cursor { get; init; }

    public int Page { get; init; } = 1;

    public int PageSize { get; init; } = 200;
}

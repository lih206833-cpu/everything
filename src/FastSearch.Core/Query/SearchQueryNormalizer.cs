using FastSearch.Core.Models;

namespace FastSearch.Core.Query;

public static class SearchQueryNormalizer
{
    public static SearchQuery Normalize(SearchQuery query)
    {
        var page = query.Page <= 0 ? 1 : query.Page;
        var pageSize = query.PageSize <= 0 ? 200 : Math.Min(query.PageSize, 1000);
        var cursor = string.IsNullOrWhiteSpace(query.Cursor) ? null : query.Cursor.Trim();

        string? extension = query.Extension?.Trim();
        if (!string.IsNullOrWhiteSpace(extension) && !extension.StartsWith('.'))
        {
            extension = "." + extension;
        }

        return new SearchQuery
        {
            Text = query.Text?.Trim() ?? string.Empty,
            Extension = string.IsNullOrWhiteSpace(extension) ? null : extension.ToLowerInvariant(),
            RootPath = string.IsNullOrWhiteSpace(query.RootPath) ? null : query.RootPath.Trim(),
            MinSizeBytes = query.MinSizeBytes,
            MaxSizeBytes = query.MaxSizeBytes,
            ModifiedFromUtc = query.ModifiedFromUtc,
            ModifiedToUtc = query.ModifiedToUtc,
            Cursor = cursor,
            Page = page,
            PageSize = pageSize
        };
    }
}

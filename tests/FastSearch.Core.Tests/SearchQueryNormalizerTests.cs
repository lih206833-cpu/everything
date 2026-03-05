using FastSearch.Core.Models;
using FastSearch.Core.Query;

namespace FastSearch.Core.Tests;

public sealed class SearchQueryNormalizerTests
{
    [Fact]
    public void Normalize_ShouldClampPagingAndNormalizeExtension()
    {
        var normalized = SearchQueryNormalizer.Normalize(new SearchQuery
        {
            Extension = "TXT",
            Cursor = "  abc123  ",
            Page = 0,
            PageSize = 99999
        });

        Assert.Equal(".txt", normalized.Extension);
        Assert.Equal("abc123", normalized.Cursor);
        Assert.Equal(1, normalized.Page);
        Assert.Equal(1000, normalized.PageSize);
    }
}

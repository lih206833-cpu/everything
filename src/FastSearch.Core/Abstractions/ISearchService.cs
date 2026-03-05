using FastSearch.Core.Models;

namespace FastSearch.Core.Abstractions;

public interface ISearchService
{
    Task<SearchResultPage> SearchAsync(SearchQuery query, SearchMode mode, CancellationToken cancellationToken);
}

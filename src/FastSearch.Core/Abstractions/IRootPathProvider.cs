namespace FastSearch.Core.Abstractions;

public interface IRootPathProvider
{
    IReadOnlyList<string> GetSearchRoots();
}

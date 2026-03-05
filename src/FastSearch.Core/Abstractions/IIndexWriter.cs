using FastSearch.Core.Models;

namespace FastSearch.Core.Abstractions;

public interface IIndexWriter
{
    Task InitializeAsync(CancellationToken cancellationToken);

    Task UpsertAsync(IReadOnlyList<FileEntry> entries, CancellationToken cancellationToken);

    Task MarkDeletedAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken);

    Task MarkMissingAsDeletedAsync(string scanId, CancellationToken cancellationToken);

    Task<IndexStats> GetStatsAsync(CancellationToken cancellationToken);

    Task<string?> GetStateAsync(string key, CancellationToken cancellationToken);

    Task SetStateAsync(string key, string value, CancellationToken cancellationToken);
}

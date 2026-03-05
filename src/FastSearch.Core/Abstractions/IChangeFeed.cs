using FastSearch.Core.Models;

namespace FastSearch.Core.Abstractions;

public interface IChangeFeed
{
    Task<ChangeCursor?> TryGetBootstrapCursorAsync(IReadOnlyList<string> roots, CancellationToken cancellationToken);

    Task StartAsync(IReadOnlyList<string> roots, CancellationToken cancellationToken);

    Task StopAsync(CancellationToken cancellationToken);

    IAsyncEnumerable<FileChangeEvent> ReadChangesAsync(ChangeCursor? cursor, CancellationToken cancellationToken);
}

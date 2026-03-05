using FastSearch.Core.Models;

namespace FastSearch.Core.Abstractions;

public interface IIndexOrchestrator
{
    Task InitializeAsync(CancellationToken cancellationToken);

    Task StartFullScanAsync(IProgress<ScanProgress>? progress, CancellationToken cancellationToken);

    Task StartIncrementalAsync(CancellationToken cancellationToken);

    Task StopIncrementalAsync(CancellationToken cancellationToken);
}

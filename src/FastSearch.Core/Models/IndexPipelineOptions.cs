namespace FastSearch.Core.Models;

public sealed class IndexPipelineOptions
{
    public int ScanWorkerCount { get; init; } = Math.Max(2, Math.Min(Environment.ProcessorCount, 8));

    public int WriteBatchSize { get; init; } = 1000;

    public int QueueCapacity { get; init; } = 20_000;

    public TimeSpan CursorFlushInterval { get; init; } = TimeSpan.FromSeconds(2);
}

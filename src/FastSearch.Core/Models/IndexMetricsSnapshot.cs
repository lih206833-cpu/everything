namespace FastSearch.Core.Models;

public sealed record IndexMetricsSnapshot(
    long IndexedFilesTotal,
    double ThroughputFilesPerSecond,
    int PendingQueueDepth,
    double EventLagMilliseconds,
    DateTimeOffset CapturedUtc);

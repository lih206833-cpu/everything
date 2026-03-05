namespace FastSearch.Core.Models;

public sealed record IndexStats(
    long ActiveFiles,
    long DeletedFiles,
    DateTimeOffset? LastFullScanUtc);

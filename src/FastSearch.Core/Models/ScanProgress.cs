namespace FastSearch.Core.Models;

public sealed record ScanProgress(
    string RootPath,
    long EnumeratedFiles,
    long IndexedFiles);

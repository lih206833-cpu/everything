using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FastSearch.App.Wpf.Collections;
using FastSearch.Core.Abstractions;
using FastSearch.Core.Models;
using Microsoft.Extensions.Logging;
using System.Windows;

namespace FastSearch.App.Wpf.ViewModels;

public partial class MainViewModel(
    ISearchService searchService,
    IIndexOrchestrator indexOrchestrator,
    IIndexWriter indexWriter,
    IIndexMetricsProvider metricsProvider,
    ILogger<MainViewModel> logger) : ObservableObject, IAsyncDisposable
{
    private const int DebounceMs = 80;
    private const int DefaultPageSize = 200;

    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private bool _initialized;
    private bool _hasMorePages;
    private string? _nextCursor;
    private long _queryVersion;
    private long _prefetchVersion;
    private string? _prefetchCursor;
    private Task<SearchResultPage?>? _prefetchTask;
    private CancellationTokenSource? _debounceCts;

    public RangeObservableCollection<FileEntry> Results { get; } = [];

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _extensionFilter = string.Empty;

    [ObservableProperty]
    private string _rootPathFilter = string.Empty;

    [ObservableProperty]
    private string _minSizeMb = string.Empty;

    [ObservableProperty]
    private string _maxSizeMb = string.Empty;

    [ObservableProperty]
    private bool _isIndexing;

    [ObservableProperty]
    private bool _isLoadingMore;

    [ObservableProperty]
    private int _resultCount;

    [ObservableProperty]
    private long _indexedCount;

    [ObservableProperty]
    private double _queryLatencyMs;

    [ObservableProperty]
    private int _pendingQueueDepth;

    [ObservableProperty]
    private double _eventLagMs;

    [ObservableProperty]
    private string _statusText = "Initializing...";

    [ObservableProperty]
    private FileEntry? _selectedItem;

    public async Task InitializeAsync()
    {
        if (_initialized)
        {
            return;
        }

        await indexOrchestrator.InitializeAsync(CancellationToken.None);
        await indexOrchestrator.StartIncrementalAsync(CancellationToken.None);
        await RefreshStatsAsync(CancellationToken.None);
        await SearchInternalAsync(resetPaging: true, cancellationToken: CancellationToken.None);
        StatusText = "Ready. Incremental watcher is running.";
        _initialized = true;
    }

    partial void OnSearchTextChanged(string value) => QueueDebouncedSearch();

    partial void OnExtensionFilterChanged(string value) => QueueDebouncedSearch();

    partial void OnRootPathFilterChanged(string value) => QueueDebouncedSearch();

    partial void OnMinSizeMbChanged(string value) => QueueDebouncedSearch();

    partial void OnMaxSizeMbChanged(string value) => QueueDebouncedSearch();

    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task SearchNowAsync()
    {
        await SearchInternalAsync(resetPaging: true, cancellationToken: CancellationToken.None);
    }

    [RelayCommand]
    private void ClearFilters()
    {
        ExtensionFilter = string.Empty;
        RootPathFilter = string.Empty;
        MinSizeMb = string.Empty;
        MaxSizeMb = string.Empty;
    }

    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task StartFullScanAsync()
    {
        if (IsIndexing)
        {
            return;
        }

        IsIndexing = true;
        StatusText = "Full scan started...";
        try
        {
            var progress = new Progress<ScanProgress>(p =>
            {
                StatusText = $"Indexing {p.RootPath} | Enumerated: {p.EnumeratedFiles:N0} | Indexed: {p.IndexedFiles:N0}";
            });

            await indexOrchestrator.StartFullScanAsync(progress, CancellationToken.None);
            await RefreshStatsAsync(CancellationToken.None);
            await SearchInternalAsync(resetPaging: true, cancellationToken: CancellationToken.None);
            StatusText = "Full scan completed.";
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Full scan failed.");
            StatusText = $"Full scan failed: {ex.Message}";
        }
        finally
        {
            IsIndexing = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenSelectedFile))]
    private void OpenSelectedFile()
    {
        if (SelectedItem is null)
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = SelectedItem.Path,
            UseShellExecute = true
        });
    }

    [RelayCommand(CanExecute = nameof(CanOpenSelectedFile))]
    private void OpenContainingFolder()
    {
        if (SelectedItem is null)
        {
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"/select,\"{SelectedItem.Path}\"",
            UseShellExecute = true
        });
    }

    private bool CanOpenSelectedFile() => SelectedItem is not null;

    partial void OnSelectedItemChanged(FileEntry? value)
    {
        OpenSelectedFileCommand.NotifyCanExecuteChanged();
        OpenContainingFolderCommand.NotifyCanExecuteChanged();
    }

    public async ValueTask DisposeAsync()
    {
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        ClearPrefetch();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await indexOrchestrator.StopIncrementalAsync(cts.Token);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to stop incremental indexer during shutdown.");
        }
        finally
        {
            _loadGate.Dispose();
        }
    }

    private void QueueDebouncedSearch()
    {
        _debounceCts?.Cancel();
        _debounceCts?.Dispose();
        _debounceCts = new CancellationTokenSource();
        _ = DebouncedSearchAsync(_debounceCts.Token);
    }

    private async Task DebouncedSearchAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(DebounceMs, cancellationToken);
            await SearchInternalAsync(resetPaging: true, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Ignore cancellation for debounce.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Debounced search failed.");
        }
    }

    public async Task LoadNextPageIfNeededAsync(CancellationToken cancellationToken = default)
    {
        if (!_hasMorePages)
        {
            return;
        }

        await SearchInternalAsync(resetPaging: false, cancellationToken: cancellationToken);
    }

    private async Task SearchInternalAsync(bool resetPaging, CancellationToken cancellationToken)
    {
        if (resetPaging)
        {
            Interlocked.Increment(ref _queryVersion);
            _hasMorePages = true;
            _nextCursor = null;
            ClearPrefetch();
        }

        var version = Volatile.Read(ref _queryVersion);
        await _loadGate.WaitAsync(cancellationToken);
        IsLoadingMore = true;

        try
        {
            if (version != Volatile.Read(ref _queryVersion))
            {
                return;
            }

            SearchResultPage? page;
            if (resetPaging)
            {
                page = await FetchPageAsync(cursor: null, cancellationToken);
            }
            else
            {
                page = await AcquireNextPageAsync(version, cancellationToken);
            }

            if (page is null)
            {
                return;
            }

            var metrics = metricsProvider.GetSnapshot();
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (version != Volatile.Read(ref _queryVersion))
                {
                    return;
                }

                if (resetPaging)
                {
                    Results.ReplaceRange(page.Items);
                }
                else
                {
                    Results.AddRange(page.Items);
                }

                _hasMorePages = page.HasMore;
                _nextCursor = page.NextCursor;
                ResultCount = Results.Count;
                QueryLatencyMs = page.Elapsed.TotalMilliseconds;
                PendingQueueDepth = metrics.PendingQueueDepth;
                EventLagMs = metrics.EventLagMilliseconds;

                var moreSuffix = _hasMorePages ? "+" : string.Empty;
                StatusText = $"Loaded {Results.Count:N0}{moreSuffix} | Query {page.Elapsed.TotalMilliseconds:N0} ms | Queue={metrics.PendingQueueDepth}";
            });
        }
        finally
        {
            IsLoadingMore = false;
            _loadGate.Release();
        }

        StartPrefetch(version);
    }

    private async Task<SearchResultPage?> AcquireNextPageAsync(long version, CancellationToken cancellationToken)
    {
        if (!_hasMorePages || string.IsNullOrWhiteSpace(_nextCursor))
        {
            return null;
        }

        var cursor = _nextCursor;
        if (_prefetchTask is not null &&
            _prefetchVersion == version &&
            string.Equals(_prefetchCursor, cursor, StringComparison.Ordinal))
        {
            var prefetched = await _prefetchTask;
            ClearPrefetch();
            if (prefetched is not null)
            {
                return prefetched;
            }
        }

        return await FetchPageAsync(cursor, cancellationToken);
    }

    private async Task<SearchResultPage> FetchPageAsync(string? cursor, CancellationToken cancellationToken)
    {
        var query = new SearchQuery
        {
            Text = SearchText,
            Extension = ExtensionFilter,
            RootPath = RootPathFilter,
            MinSizeBytes = ParseSizeMb(MinSizeMb),
            MaxSizeBytes = ParseSizeMb(MaxSizeMb),
            Cursor = cursor,
            PageSize = DefaultPageSize
        };

        return await searchService.SearchAsync(query, SearchMode.Auto, cancellationToken);
    }

    private void StartPrefetch(long version)
    {
        if (!_hasMorePages || string.IsNullOrWhiteSpace(_nextCursor))
        {
            ClearPrefetch();
            return;
        }

        var cursor = _nextCursor;
        if (_prefetchTask is not null &&
            !_prefetchTask.IsCompleted &&
            _prefetchVersion == version &&
            string.Equals(_prefetchCursor, cursor, StringComparison.Ordinal))
        {
            return;
        }

        _prefetchVersion = version;
        _prefetchCursor = cursor;
        _prefetchTask = FetchPageSafelyAsync(cursor, version);
    }

    private async Task<SearchResultPage?> FetchPageSafelyAsync(string cursor, long version)
    {
        try
        {
            var page = await FetchPageAsync(cursor, CancellationToken.None);
            return version == Volatile.Read(ref _queryVersion) ? page : null;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Background prefetch failed.");
            return null;
        }
    }

    private void ClearPrefetch()
    {
        _prefetchTask = null;
        _prefetchCursor = null;
        _prefetchVersion = 0;
    }

    private async Task RefreshStatsAsync(CancellationToken cancellationToken)
    {
        var stats = await indexWriter.GetStatsAsync(cancellationToken);
        IndexedCount = stats.ActiveFiles;
    }

    private static long? ParseSizeMb(string value)
    {
        if (!double.TryParse(value, out var mb) || mb <= 0)
        {
            return null;
        }

        return (long)(mb * 1024 * 1024);
    }
}

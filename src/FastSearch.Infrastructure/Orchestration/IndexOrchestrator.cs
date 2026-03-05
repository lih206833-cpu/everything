using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using FastSearch.Core.Abstractions;
using FastSearch.Core.Models;
using Microsoft.Extensions.Logging;

namespace FastSearch.Infrastructure.Orchestration;

public sealed class IndexOrchestrator(
    IRootPathProvider rootPathProvider,
    IFileEnumerator fileEnumerator,
    IIndexWriter indexWriter,
    IChangeFeed changeFeed,
    IndexPipelineOptions pipelineOptions,
    ILogger<IndexOrchestrator> logger)
    : IIndexOrchestrator, IIndexMetricsProvider
{
    private const string CursorStateKey = "change_feed_cursor";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private CancellationTokenSource? _incrementalCts;
    private Task? _changeLoopTask;

    private long _indexedFilesTotal;
    private long _pendingQueueDepth;
    private double _throughputFilesPerSecond;
    private double _eventLagMilliseconds;

    public Task InitializeAsync(CancellationToken cancellationToken) => indexWriter.InitializeAsync(cancellationToken);

    public async Task StartFullScanAsync(IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
    {
        var scanId = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
        var roots = rootPathProvider.GetSearchRoots().Where(Directory.Exists).ToList();
        if (roots.Count == 0)
        {
            logger.LogWarning("No accessible roots found for full scan.");
            return;
        }

        logger.LogInformation("Start full scan. scanId={ScanId}, roots={RootCount}", scanId, roots.Count);

        var queue = Channel.CreateBounded<(string Root, FileEntry Entry)>(new BoundedChannelOptions(pipelineOptions.QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        var rootStats = new ConcurrentDictionary<string, RootProgress>(StringComparer.OrdinalIgnoreCase);
        var stopwatch = Stopwatch.StartNew();

        var writerTask = Task.Run(async () =>
        {
            var batch = new List<FileEntry>(pipelineOptions.WriteBatchSize);
            while (await queue.Reader.WaitToReadAsync(cancellationToken))
            {
                while (queue.Reader.TryRead(out var item))
                {
                    Interlocked.Decrement(ref _pendingQueueDepth);
                    batch.Add(item.Entry with
                    {
                        LastSeenScanId = scanId,
                        IsDeleted = false
                    });

                    rootStats.GetOrAdd(item.Root, _ => new RootProgress()).IncrementIndexed();

                    if (batch.Count >= pipelineOptions.WriteBatchSize)
                    {
                        await indexWriter.UpsertAsync(batch, cancellationToken);
                        Interlocked.Add(ref _indexedFilesTotal, batch.Count);
                        batch.Clear();
                    }
                }
            }

            if (batch.Count > 0)
            {
                await indexWriter.UpsertAsync(batch, cancellationToken);
                Interlocked.Add(ref _indexedFilesTotal, batch.Count);
                batch.Clear();
            }
        }, cancellationToken);

        var rootSlots = new SemaphoreSlim(pipelineOptions.ScanWorkerCount, pipelineOptions.ScanWorkerCount);
        var producerTasks = roots.Select(async root =>
        {
            await rootSlots.WaitAsync(cancellationToken);
            try
            {
                var rootProgress = rootStats.GetOrAdd(root, _ => new RootProgress());
                await foreach (var entry in fileEnumerator.EnumerateAsync(root, cancellationToken))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    rootProgress.IncrementEnumerated();
                    Interlocked.Increment(ref _pendingQueueDepth);
                    await queue.Writer.WriteAsync((root, entry), cancellationToken);

                    progress?.Report(new ScanProgress(
                        root,
                        rootProgress.Enumerated,
                        rootProgress.Indexed));
                }
            }
            finally
            {
                rootSlots.Release();
            }
        }).ToArray();

        try
        {
            await Task.WhenAll(producerTasks);
            queue.Writer.TryComplete();
            await writerTask;
            await indexWriter.MarkMissingAsDeletedAsync(scanId, cancellationToken);

            stopwatch.Stop();
            _throughputFilesPerSecond = stopwatch.Elapsed.TotalSeconds <= 0
                ? 0
                : Interlocked.Read(ref _indexedFilesTotal) / stopwatch.Elapsed.TotalSeconds;

            logger.LogInformation(
                "Full scan completed. indexed={Indexed}, elapsedMs={ElapsedMs}, throughput={Throughput:F2}/s",
                Interlocked.Read(ref _indexedFilesTotal),
                stopwatch.Elapsed.TotalMilliseconds,
                _throughputFilesPerSecond);
        }
        catch
        {
            queue.Writer.TryComplete();
            throw;
        }
    }

    public async Task StartIncrementalAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_incrementalCts is not null)
            {
                return;
            }

            _incrementalCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var roots = rootPathProvider.GetSearchRoots().Where(Directory.Exists).ToList();
            var savedCursor = await LoadCursorAsync(_incrementalCts.Token);
            var bootstrapCursor = savedCursor ?? await changeFeed.TryGetBootstrapCursorAsync(roots, _incrementalCts.Token);

            await changeFeed.StartAsync(roots, _incrementalCts.Token);
            _changeLoopTask = Task.Run(() => ProcessChangesAsync(bootstrapCursor, _incrementalCts.Token), _incrementalCts.Token);
            logger.LogInformation("Incremental indexing started. roots={RootCount}, cursorSource={CursorSource}", roots.Count, bootstrapCursor?.Source ?? "none");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopIncrementalAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_incrementalCts is null)
            {
                return;
            }

            await _incrementalCts.CancelAsync();
            if (_changeLoopTask is not null)
            {
                try
                {
                    await _changeLoopTask.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    // Expected during shutdown.
                }
            }

            await changeFeed.StopAsync(cancellationToken);

            _incrementalCts.Dispose();
            _incrementalCts = null;
            _changeLoopTask = null;
            logger.LogInformation("Incremental indexing stopped.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public IndexMetricsSnapshot GetSnapshot()
    {
        return new IndexMetricsSnapshot(
            IndexedFilesTotal: Interlocked.Read(ref _indexedFilesTotal),
            ThroughputFilesPerSecond: _throughputFilesPerSecond,
            PendingQueueDepth: (int)Interlocked.Read(ref _pendingQueueDepth),
            EventLagMilliseconds: _eventLagMilliseconds,
            CapturedUtc: DateTimeOffset.UtcNow);
    }

    private async Task ProcessChangesAsync(ChangeCursor? cursor, CancellationToken cancellationToken)
    {
        var lastCursorFlushAt = DateTimeOffset.UtcNow;
        try
        {
            await foreach (var change in changeFeed.ReadChangesAsync(cursor, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ApplyChangeAsync(change, cancellationToken);

                var lagMs = (DateTimeOffset.UtcNow - change.TimestampUtc).TotalMilliseconds;
                _eventLagMilliseconds = lagMs < 0 ? 0 : lagMs;

                if (DateTimeOffset.UtcNow - lastCursorFlushAt >= pipelineOptions.CursorFlushInterval)
                {
                    var next = new ChangeCursor(
                        Source: "watcher",
                        Position: change.TimestampUtc.UtcTicks.ToString(),
                        CapturedUtc: change.TimestampUtc);
                    await SaveCursorAsync(next, cancellationToken);
                    lastCursorFlushAt = DateTimeOffset.UtcNow;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected.
        }
    }

    private async Task ApplyChangeAsync(FileChangeEvent change, CancellationToken cancellationToken)
    {
        try
        {
            switch (change.Kind)
            {
                case FileChangeKind.Created:
                case FileChangeKind.Changed:
                {
                    var entry = TryCreateEntry(change.Path);
                    if (entry is not null)
                    {
                        await indexWriter.UpsertAsync([entry with { LastSeenScanId = null, IsDeleted = false }], cancellationToken);
                        Interlocked.Increment(ref _indexedFilesTotal);
                    }

                    break;
                }
                case FileChangeKind.Deleted:
                    await indexWriter.MarkDeletedAsync([change.Path], cancellationToken);
                    break;
                case FileChangeKind.Renamed:
                    if (!string.IsNullOrWhiteSpace(change.OldPath))
                    {
                        await indexWriter.MarkDeletedAsync([change.OldPath], cancellationToken);
                    }

                    var renamedEntry = TryCreateEntry(change.Path);
                    if (renamedEntry is not null)
                    {
                        await indexWriter.UpsertAsync([renamedEntry with { LastSeenScanId = null, IsDeleted = false }], cancellationToken);
                        Interlocked.Increment(ref _indexedFilesTotal);
                    }

                    break;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            logger.LogDebug(ex, "Ignore change due to access/IO issue: {Kind}, {Path}", change.Kind, change.Path);
        }
    }

    private static FileEntry? TryCreateEntry(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || Directory.Exists(path) || !File.Exists(path))
        {
            return null;
        }

        var info = new FileInfo(path);
        return new FileEntry(
            Path: path,
            Name: info.Name,
            Extension: info.Extension.ToLowerInvariant(),
            DirectoryPath: info.DirectoryName ?? string.Empty,
            SizeBytes: info.Length,
            ModifiedUtc: info.LastWriteTimeUtc,
            CreatedUtc: info.CreationTimeUtc,
            Attributes: (long)info.Attributes);
    }

    private async Task SaveCursorAsync(ChangeCursor cursor, CancellationToken cancellationToken)
    {
        var serialized = string.Join("|", cursor.Source, cursor.Position, cursor.CapturedUtc.ToString("O"));
        await indexWriter.SetStateAsync(CursorStateKey, serialized, cancellationToken);
    }

    private async Task<ChangeCursor?> LoadCursorAsync(CancellationToken cancellationToken)
    {
        var serialized = await indexWriter.GetStateAsync(CursorStateKey, cancellationToken);
        if (string.IsNullOrWhiteSpace(serialized))
        {
            return null;
        }

        var split = serialized.Split('|', 3, StringSplitOptions.None);
        if (split.Length != 3)
        {
            return null;
        }

        if (!DateTimeOffset.TryParse(split[2], out var captured))
        {
            return null;
        }

        return new ChangeCursor(split[0], split[1], captured);
    }

    private sealed class RootProgress
    {
        private long _enumerated;
        private long _indexed;

        public long Enumerated => Interlocked.Read(ref _enumerated);

        public long Indexed => Interlocked.Read(ref _indexed);

        public void IncrementEnumerated() => Interlocked.Increment(ref _enumerated);

        public void IncrementIndexed() => Interlocked.Increment(ref _indexed);
    }
}

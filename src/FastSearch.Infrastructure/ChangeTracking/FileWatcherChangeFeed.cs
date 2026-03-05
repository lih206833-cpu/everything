using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Threading.Channels;
using FastSearch.Core.Abstractions;
using FastSearch.Core.Models;
using Microsoft.Extensions.Logging;

namespace FastSearch.Infrastructure.ChangeTracking;

public sealed class FileWatcherChangeFeed(ILogger<FileWatcherChangeFeed> logger) : IChangeFeed
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<FileChangeEvent> _channel = Channel.CreateBounded<FileChangeEvent>(
        new BoundedChannelOptions(50_000)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    private readonly TimeSpan _dedupeWindow = TimeSpan.FromMilliseconds(500);

    public Task<ChangeCursor?> TryGetBootstrapCursorAsync(IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (UsnJournalProbe.TryGetCurrentCursor(root, out var cursor))
            {
                logger.LogInformation("USN bootstrap cursor detected for root {Root}", root);
                return Task.FromResult<ChangeCursor?>(cursor);
            }
        }

        return Task.FromResult<ChangeCursor?>(new ChangeCursor(
            Source: "watcher",
            Position: DateTimeOffset.UtcNow.Ticks.ToString(),
            CapturedUtc: DateTimeOffset.UtcNow));
    }

    public async Task StartAsync(IReadOnlyList<string> roots, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var root in roots)
            {
                TryAttachWatcher(root);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var watcher in _watchers.Values)
            {
                watcher.Dispose();
            }

            _watchers.Clear();
            _lastSeen.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    public IAsyncEnumerable<FileChangeEvent> ReadChangesAsync(ChangeCursor? cursor, CancellationToken cancellationToken)
    {
        return _channel.Reader.ReadAllAsync(cancellationToken);
    }

    private void TryAttachWatcher(string root)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root) || _watchers.ContainsKey(root))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName |
                               NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite |
                               NotifyFilters.CreationTime |
                               NotifyFilters.Size
            };

            watcher.Created += (_, e) => Enqueue(new FileChangeEvent(FileChangeKind.Created, e.FullPath));
            watcher.Changed += (_, e) => Enqueue(new FileChangeEvent(FileChangeKind.Changed, e.FullPath));
            watcher.Deleted += (_, e) => Enqueue(new FileChangeEvent(FileChangeKind.Deleted, e.FullPath));
            watcher.Renamed += (_, e) => Enqueue(new FileChangeEvent(FileChangeKind.Renamed, e.FullPath, e.OldFullPath));
            watcher.Error += (_, e) =>
            {
                logger.LogWarning(e.GetException(), "Watcher error on root {Root}", root);
            };

            watcher.EnableRaisingEvents = true;
            _watchers[root] = watcher;
            logger.LogInformation("Watcher attached to root {Root}", root);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            logger.LogWarning(ex, "Skip watcher for inaccessible root {Root}", root);
        }
    }

    private void Enqueue(FileChangeEvent change)
    {
        var now = DateTimeOffset.UtcNow;
        var key = BuildDedupeKey(change);
        if (_lastSeen.TryGetValue(key, out var lastSeen) && now - lastSeen < _dedupeWindow)
        {
            return;
        }

        _lastSeen[key] = now;
        _channel.Writer.TryWrite(change with { TimestampUtc = now });
    }

    private static string BuildDedupeKey(FileChangeEvent change)
    {
        if (change.Kind == FileChangeKind.Renamed && !string.IsNullOrWhiteSpace(change.OldPath))
        {
            return $"{change.Kind}|{change.OldPath}|{change.Path}";
        }

        return $"{change.Kind}|{change.Path}";
    }

    private static class UsnJournalProbe
    {
        private const uint FsctlQueryUsnJournal = 0x000900F4;
        private const uint GenericRead = 0x80000000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint FileShareDelete = 0x00000004;
        private const uint OpenExisting = 3;

        [StructLayout(LayoutKind.Sequential)]
        private struct UsnJournalDataV0
        {
            public ulong UsnJournalId;
            public long FirstUsn;
            public long NextUsn;
            public long LowestValidUsn;
            public long MaxUsn;
            public ulong MaximumSize;
            public ulong AllocationDelta;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFile(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(
            SafeFileHandle deviceHandle,
            uint ioControlCode,
            IntPtr inBuffer,
            uint nInBufferSize,
            out UsnJournalDataV0 outBuffer,
            uint nOutBufferSize,
            out uint pBytesReturned,
            IntPtr overlapped);

        public static bool TryGetCurrentCursor(string rootPath, out ChangeCursor cursor)
        {
            cursor = default!;
            if (string.IsNullOrWhiteSpace(rootPath))
            {
                return false;
            }

            var volume = Path.GetPathRoot(rootPath);
            if (string.IsNullOrWhiteSpace(volume))
            {
                return false;
            }

            volume = volume.TrimEnd('\\');
            if (volume.Length < 2 || volume[1] != ':')
            {
                return false;
            }

            var handle = CreateFile(
                fileName: @"\\.\" + volume,
                desiredAccess: GenericRead,
                shareMode: FileShareRead | FileShareWrite | FileShareDelete,
                securityAttributes: IntPtr.Zero,
                creationDisposition: OpenExisting,
                flagsAndAttributes: 0,
                templateFile: IntPtr.Zero);

            if (handle.IsInvalid)
            {
                return false;
            }

            using (handle)
            {
                if (!DeviceIoControl(
                        deviceHandle: handle,
                        ioControlCode: FsctlQueryUsnJournal,
                        inBuffer: IntPtr.Zero,
                        nInBufferSize: 0,
                        out var data,
                        nOutBufferSize: (uint)Marshal.SizeOf<UsnJournalDataV0>(),
                        pBytesReturned: out _,
                        overlapped: IntPtr.Zero))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != 0 && error != 2)
                    {
                        // Ignore for fallback behavior.
                    }

                    return false;
                }

                cursor = new ChangeCursor(
                    Source: "usn",
                    Position: $"{volume}|{data.UsnJournalId}|{data.NextUsn}",
                    CapturedUtc: DateTimeOffset.UtcNow);
                return true;
            }
        }
    }
}

using FastSearch.Core.Abstractions;
using FastSearch.Core.Models;
using Microsoft.Extensions.Logging;

namespace FastSearch.Infrastructure.Scanning;

public sealed class FileSystemFileEnumerator(ILogger<FileSystemFileEnumerator> logger) : IFileEnumerator
{
    public async IAsyncEnumerable<FileEntry> EnumerateAsync(
        string rootPath,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            yield break;
        }

        var pending = new Stack<string>();
        pending.Push(rootPath);
        var counter = 0;

        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Pop();

            IEnumerable<string> subDirectories;
            try
            {
                subDirectories = Directory.EnumerateDirectories(current, "*", options);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                logger.LogDebug(ex, "Skip directory listing due to access/IO issue: {Path}", current);
                continue;
            }

            foreach (var subDirectory in subDirectories)
            {
                pending.Push(subDirectory);
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(current, "*", options);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                logger.LogDebug(ex, "Skip file listing due to access/IO issue: {Path}", current);
                continue;
            }

            foreach (var path in files)
            {
                cancellationToken.ThrowIfCancellationRequested();

                FileInfo info;
                try
                {
                    info = new FileInfo(path);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                {
                    logger.LogDebug(ex, "Skip file metadata due to access/IO issue: {Path}", path);
                    continue;
                }

                yield return new FileEntry(
                    Path: path,
                    Name: info.Name,
                    Extension: info.Extension.ToLowerInvariant(),
                    DirectoryPath: info.DirectoryName ?? string.Empty,
                    SizeBytes: info.Exists ? info.Length : 0,
                    ModifiedUtc: info.Exists ? info.LastWriteTimeUtc : DateTimeOffset.UtcNow,
                    CreatedUtc: info.Exists ? info.CreationTimeUtc : DateTimeOffset.UtcNow,
                    Attributes: (long)info.Attributes);

                counter++;
                if (counter % 4096 == 0)
                {
                    await Task.Yield();
                }
            }
        }
    }
}

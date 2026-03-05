using FastSearch.Core.Models;

namespace FastSearch.Core.Abstractions;

public interface IFileEnumerator
{
    IAsyncEnumerable<FileEntry> EnumerateAsync(string rootPath, CancellationToken cancellationToken);
}

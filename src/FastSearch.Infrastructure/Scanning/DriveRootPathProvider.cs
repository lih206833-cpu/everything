using FastSearch.Core.Abstractions;

namespace FastSearch.Infrastructure.Scanning;

public sealed class DriveRootPathProvider : IRootPathProvider
{
    public IReadOnlyList<string> GetSearchRoots()
    {
        var roots = new List<string>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                {
                    continue;
                }

                if (drive.DriveType is DriveType.CDRom or DriveType.NoRootDirectory)
                {
                    continue;
                }

                roots.Add(drive.RootDirectory.FullName);
            }
            catch
            {
                // Ignore transient drive enumeration/access errors.
            }
        }

        return roots;
    }
}

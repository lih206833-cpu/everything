namespace FastSearch.Infrastructure.Config;

public sealed class AppDataPaths
{
    public AppDataPaths()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        DataDirectory = Path.Combine(local, "FastSearch", "data");
        LogDirectory = Path.Combine(local, "FastSearch", "logs");
        DatabasePath = Path.Combine(DataDirectory, "index.sqlite3");
        ConfigPath = Path.Combine(roaming, "FastSearch", "config.json");
    }

    public string DataDirectory { get; }

    public string LogDirectory { get; }

    public string DatabasePath { get; }

    public string ConfigPath { get; }

    public void EnsureCreated()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(ConfigPath)!);
    }
}

namespace Rsx.Portal.Infrastructure;

public sealed class DataPaths
{
    public string DataDir { get; }
    public string KeysDir => Path.Combine(DataDir, "keys");
    public string BackupDir => Path.Combine(DataDir, "backup");
    public string LogDir => Path.Combine(DataDir, "logs");

    public DataPaths(string dataDir)
    {
        DataDir = dataDir;
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(KeysDir);
        Directory.CreateDirectory(LogDir);
    }

    public static string DefaultDataDir() =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RsxPortal")
            : Path.Combine(AppContext.BaseDirectory, "data");
}

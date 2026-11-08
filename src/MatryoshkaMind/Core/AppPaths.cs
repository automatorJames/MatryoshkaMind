namespace MatryoshkaMind.Core;

/// <summary>
/// Where MatryoshkaMind keeps its own state. Nothing here lives inside the user's
/// library folders; the only files the app ever writes into a library folder are
/// notes and exports, and only inside its dedicated notes subfolder.
///
/// The published service uses %LOCALAPPDATA%\MatryoshkaMind; a development run (Visual Studio,
/// dotnet run) uses %LOCALAPPDATA%\MatryoshkaMind.Dev, so the two can run side by side.
/// MM_DATA_DIR overrides either.
/// </summary>
public sealed class AppPaths : IDisposable
{
    private FileStream? _lock;

    public AppPaths(bool development)
    {
        var folder = development ? "MatryoshkaMind.Dev" : "MatryoshkaMind";
        Root = Environment.GetEnvironmentVariable("MM_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), folder);

        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(WorkDir);
        Directory.CreateDirectory(PromptDir);
    }

    public string Root { get; }
    public string AppDb => Path.Combine(Root, "matryoshka.db");
    public string LibraryDb => Path.Combine(Root, "library.db");
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string ProfileFile => Path.Combine(Root, "about-me.md");
    public string UsageFile => Path.Combine(Root, "usage.json");
    public string LockFile => Path.Combine(Root, "instance.lock");

    /// <summary>Working directory for spawned Claude processes (keeps their transcripts out of real projects).</summary>
    public string WorkDir => Path.Combine(Root, "work");
    public string PromptDir => Path.Combine(WorkDir, "prompts");
    public string McpConfigFile => Path.Combine(WorkDir, "mcp.json");

    /// <summary>
    /// One MatryoshkaMind per data folder: two instances writing the same SQLite files (and
    /// re-indexing the same library) would trip over each other. Held until the process exits.
    /// </summary>
    public void AcquireInstanceLock()
    {
        try
        {
            _lock = new FileStream(LockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            using var w = new StreamWriter(_lock, leaveOpen: true);
            w.Write($"pid {Environment.ProcessId}, started {DateTime.Now:s}, {Environment.ProcessPath}");
            w.Flush();
        }
        catch (IOException)
        {
            throw new InvalidOperationException(
                $"Another MatryoshkaMind is already running on {Root} (instance.lock is held). " +
                "Stop it first — e.g. Stop-Service MatryoshkaMind — or point this one elsewhere with MM_DATA_DIR.");
        }
    }

    public void Dispose() => _lock?.Dispose();
}

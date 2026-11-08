namespace MatryoshkaMind.Core;

/// <summary>
/// Where MatryoshkaMind keeps its own state. Nothing here lives inside the user's
/// library folders; the only files the app ever writes into a library folder are
/// notes and exports, and only inside its dedicated notes subfolder.
/// </summary>
public sealed class AppPaths
{
    public AppPaths()
    {
        Root = Environment.GetEnvironmentVariable("MM_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MatryoshkaMind");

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

    /// <summary>Working directory for spawned Claude processes (keeps their transcripts out of real projects).</summary>
    public string WorkDir => Path.Combine(Root, "work");
    public string PromptDir => Path.Combine(WorkDir, "prompts");
    public string McpConfigFile => Path.Combine(WorkDir, "mcp.json");
}

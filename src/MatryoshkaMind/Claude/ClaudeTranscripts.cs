namespace MatryoshkaMind.Claude;

/// <summary>
/// Claude Code's saved conversations: %USERPROFILE%\.claude\projects\&lt;encoded working dir&gt;\&lt;session id&gt;.jsonl.
/// Each root turn's conversation is saved as its own snapshot (resume + fork), so these are looked up and
/// cleaned up by id.
/// </summary>
public static class ClaudeTranscripts
{
    private static string ProjectsRoot =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");

    public static string? Find(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        try
        {
            if (!Directory.Exists(ProjectsRoot)) return null;
            foreach (var dir in Directory.EnumerateDirectories(ProjectsRoot))
            {
                var file = Path.Combine(dir, sessionId + ".jsonl");
                if (File.Exists(file)) return file;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    public static bool Exists(string? sessionId) => Find(sessionId) is not null;

    /// <summary>Best effort: a snapshot nobody will resume again (deleted or regenerated turn).</summary>
    public static void Delete(string? sessionId)
    {
        if (Find(sessionId) is not { } file) return;
        try { File.Delete(file); } catch { /* in use or gone; harmless */ }
        // Claude Code may keep a same-named folder of tool-result attachments beside it.
        var folder = Path.Combine(Path.GetDirectoryName(file)!, sessionId!);
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); } catch { }
    }
}

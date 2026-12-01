using System.Text.Json;
using MatryoshkaMind.Core;
using MatryoshkaMind.Library;

namespace MatryoshkaMind.Code;

/// <summary>A pinned repo: its path relative to the code root (unique, what the model calls it) and its full path.</summary>
public sealed record RepoRef(string Name, string Path)
{
    public static List<RepoRef> Read(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<RepoRef>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    public static string? Write(IReadOnlyCollection<RepoRef> refs) => refs.Count > 0 ? JsonSerializer.Serialize(refs) : null;
}

public sealed record RepoInfo(string Name, string Path, bool IsGit, string? Branch, DateTime LastActivity)
{
    public RepoRef Ref => new(Name, Path);
}

/// <summary>Finds the repos under the configured source directory.</summary>
public sealed class RepoCatalog(SettingsService settings)
{
    private const int MaxDepth = 4;

    public bool IsConfigured => settings.Current.CodeEnabled && Directory.Exists(settings.Current.CodeDirectory);

    /// <summary>
    /// Every git repo under the root (folders that merely group repos are looked inside), most recently active first;
    /// then, if enabled, the root's direct subfolders that neither are nor contain git repos.
    /// </summary>
    public List<RepoInfo> List()
    {
        if (!IsConfigured) return [];
        var s = settings.Current;
        var root = Normalize(s.CodeDirectory);
        if (IsGit(root)) return [Describe(new DirectoryInfo(root).Name, root, true)];

        var excluded = new GlobMatcher(s.CodeExclusionPatterns);
        var found = new List<RepoInfo>();
        foreach (var dir in Children(root, root, excluded))
        {
            var before = found.Count;
            Collect(root, dir, 1, excluded, found);
            if (found.Count == before && s.CodeIncludeNonGit) found.Add(Describe(RelName(root, dir), dir, false));
        }
        return found.OrderByDescending(r => r.IsGit).ThenByDescending(r => r.LastActivity).ToList();
    }

    /// <summary>Whether a pinned repo may be read now: code is enabled and it's still a folder under the configured root.</summary>
    public bool IsAvailable(RepoRef r)
    {
        if (!IsConfigured) return false;
        try
        {
            var root = Normalize(settings.Current.CodeDirectory);
            var path = Normalize(r.Path);
            return Directory.Exists(path)
                && (path.Equals(root, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(root.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    public static bool IsGit(string dir) => Directory.Exists(Path.Combine(dir, ".git")) || File.Exists(Path.Combine(dir, ".git"));

    private static void Collect(string root, string dir, int depth, GlobMatcher excluded, List<RepoInfo> found)
    {
        if (IsGit(dir)) { found.Add(Describe(RelName(root, dir), dir, true)); return; }
        if (depth >= MaxDepth) return;
        foreach (var child in Children(root, dir, excluded)) Collect(root, child, depth + 1, excluded, found);
    }

    private static List<string> Children(string root, string dir, GlobMatcher excluded)
    {
        try
        {
            return new DirectoryInfo(dir).EnumerateDirectories()
                .Where(d => !d.Name.StartsWith('.') && d.LinkTarget is null && !excluded.IsExcluded(RelName(root, d.FullName)))
                .Select(d => d.FullName).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static RepoInfo Describe(string name, string path, bool git)
    {
        string? branch = null;
        var last = Directory.GetLastWriteTime(path);
        if (git)
        {
            try
            {
                var gitDir = Path.Combine(path, ".git");
                if (File.Exists(gitDir)) // a worktree or submodule: the file says where its git folder is
                    gitDir = Path.GetFullPath(File.ReadAllText(gitDir).Trim()["gitdir:".Length..].Trim(), path);
                var head = File.ReadAllText(Path.Combine(gitDir, "HEAD")).Trim();
                branch = head.StartsWith("ref: refs/heads/") ? head["ref: refs/heads/".Length..] : head[..Math.Min(7, head.Length)];
                foreach (var f in new[] { Path.Combine(gitDir, "logs", "HEAD"), Path.Combine(gitDir, "index") })
                    if (File.Exists(f) && File.GetLastWriteTime(f) is var t && t > last) last = t;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { /* shown without a branch */ }
        }
        return new RepoInfo(name, path, git, branch, last);
    }

    private static string RelName(string root, string dir) => Path.GetRelativePath(root, dir).Replace('\\', '/');

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}

/// <summary>
/// Per browser tab: which chat the user came from (so "Send to chat" on the Code page knows where to send) and the
/// repos pinned to a new question that has no session yet.
/// </summary>
public sealed class ChatPins
{
    public Guid? CurrentSessionId { get; set; }
    public List<RepoRef> Draft { get; } = [];
}

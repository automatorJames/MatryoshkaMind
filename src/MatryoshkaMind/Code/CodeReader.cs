using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using MatryoshkaMind.Core;
using MatryoshkaMind.Library;

namespace MatryoshkaMind.Code;

/// <summary>
/// Read-only access to a repo's files. A file is readable only if it's in the listing: what git tracks (or would,
/// so .gitignore is honoured), minus the user's exclusions and anything behind a link.
/// </summary>
public sealed class CodeReader(SettingsService settings, ILogger<CodeReader> log)
{
    private const int MaxFiles = 50_000;
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(15);
    private readonly ConcurrentDictionary<string, (DateTime at, List<string> files)> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Readable files, relative to the repo with forward slashes, sorted.</summary>
    public List<string> Files(string repo)
    {
        var s = settings.Current;
        var key = string.Join('\n', [repo, .. s.CodeExclusionPatterns]);
        if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.at < CacheFor) return hit.files;

        var exclude = new GlobMatcher(s.CodeExclusionPatterns);
        var linked = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var files = (GitFiles(repo) ?? Walk(repo, exclude))
            .Where(f => !exclude.IsExcluded(f) && !BehindLink(repo, f, linked) && File.Exists(Path.Combine(repo, f)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxFiles)
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        _cache[key] = (DateTime.UtcNow, files);
        return files;
    }

    /// <summary>The file's listed path, or null if it isn't readable (unlisted, excluded, outside the repo).</summary>
    public string? Find(string repo, string path)
    {
        var wanted = path.Trim().Replace('\\', '/');
        if (wanted.StartsWith("./")) wanted = wanted[2..];
        return Files(repo).FirstOrDefault(f => f.Equals(wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A listed file's text (null if binary or too big), with likely secrets masked if that's enabled.</summary>
    public string? Text(string repo, string listed, bool redact = true)
    {
        var full = Path.Combine(repo, listed);
        if (new FileInfo(full).Length > settings.Current.CodeMaxFileSizeKb * 1024L) return null;
        var bytes = File.ReadAllBytes(full);
        // NULs mean binary, unless a byte-order mark says it's UTF-16.
        var utf16 = bytes is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..];
        if (!utf16 && bytes.AsSpan(0, Math.Min(bytes.Length, 8000)).Contains((byte)0)) return null;
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        return redact ? Clean(text) : text;
    }

    public string Clean(string text) => settings.Current.RedactSecrets ? SecretRedactor.RedactCode(text) : text;

    private List<string>? GitFiles(string repo)
    {
        if (!RepoCatalog.IsGit(repo)) return null;
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            // A repo's own config can name an fsmonitor program for git to run; listing files shouldn't run anything.
            foreach (var a in new[] { "-c", "core.fsmonitor=false", "-C", repo, "ls-files", "-z", "--cached", "--others", "--exclude-standard" })
                psi.ArgumentList.Add(a);
            psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            using var p = Process.Start(psi)!;
            p.ErrorDataReceived += (_, _) => { };
            p.BeginErrorReadLine();
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(20_000) || !output.Wait(5_000))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                throw new TimeoutException("git ls-files timed out");
            }
            if (p.ExitCode != 0) throw new InvalidOperationException($"git ls-files exited with {p.ExitCode}");
            return [.. output.Result.Split('\0', StringSplitOptions.RemoveEmptyEntries)];
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Couldn't list {Repo} with git; walking the folder instead", repo);
            return null;
        }
    }

    private static List<string> Walk(string repo, GlobMatcher exclude)
    {
        var files = new List<string>();
        var pending = new Queue<string>([repo]);
        while (pending.TryDequeue(out var dir) && files.Count < MaxFiles)
        {
            try
            {
                foreach (var e in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    var rel = Path.GetRelativePath(repo, e.FullName).Replace('\\', '/');
                    if (exclude.IsExcluded(rel) || e.LinkTarget is not null) continue;
                    if (e is DirectoryInfo) pending.Enqueue(e.FullName);
                    else files.Add(rel);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* skip what can't be read */ }
        }
        return files;
    }

    /// <summary>Whether the file, or a folder between it and the repo, is a symlink or junction (it could lead anywhere).</summary>
    private static bool BehindLink(string repo, string rel, Dictionary<string, bool> seen)
    {
        if (new FileInfo(Path.Combine(repo, rel)).LinkTarget is not null) return true;
        for (var dir = Path.GetDirectoryName(rel); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
        {
            if (!seen.TryGetValue(dir, out var link))
                seen[dir] = link = new DirectoryInfo(Path.Combine(repo, dir)).LinkTarget is not null;
            if (link) return true;
        }
        return false;
    }
}

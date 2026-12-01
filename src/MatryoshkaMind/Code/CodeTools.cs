using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using MatryoshkaMind.Claude;
using MatryoshkaMind.Library;
using ModelContextProtocol.Server;

namespace MatryoshkaMind.Code;

/// <summary>
/// Read-only MCP tools over the repos pinned to the chat. Which repos those are comes from the run's grant (a header
/// only that run knows), so a run can't reach a repo the user hasn't pinned.
/// </summary>
[McpServerToolType]
public sealed class CodeTools(McpEndpoint mcp, CodeReader code, IHttpContextAccessor http)
{
    public const string ListName = "list_code_files", SearchName = "search_code", ReadName = "read_code_file";
    public static readonly string[] Names = [ListName, SearchName, ReadName];

    private const int MaxOutput = 40_000;
    private const int MaxLine = 400;
    private static readonly TimeSpan SearchBudget = TimeSpan.FromSeconds(20);

    private RepoRef? Repo(string name, out string error)
    {
        var granted = mcp.Granted(http.HttpContext?.Request.Headers[McpEndpoint.GrantHeader].ToString());
        var repo = granted.FirstOrDefault(r => r.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
        error = repo is not null ? "" : granted.Count == 0
            ? "No repo is pinned to this chat."
            : $"'{name}' isn't pinned to this chat. Pinned: {string.Join(", ", granted.Select(r => r.Name))}.";
        return repo;
    }

    [McpServerTool(Name = ListName, ReadOnly = true)]
    [Description("List the files of a pinned repo. Large listings are summarised as folders with file counts: narrow with folder or glob. Start here to get your bearings.")]
    public string ListFiles(
        [Description("The pinned repo's name.")] string repo,
        [Description("Only files under this folder, e.g. 'src/Core' (optional).")] string? folder = null,
        [Description("Wildcard matched against file and folder names, e.g. '*.cs', or against whole paths if it has a '/', e.g. 'src/**/*.ts' (optional).")] string? glob = null)
    {
        if (Repo(repo, out var error) is not { } r) return error;
        return Outline(Filter(code.Files(r.Path), folder, glob), folder);
    }

    internal static string Outline(List<string> files, string? folder)
    {
        if (files.Count == 0) return "No files match.";
        var flat = string.Join('\n', files);
        if (files.Count <= 400 && flat.Length <= MaxOutput) return $"{files.Count:N0} files\n{flat}";

        // Too many to spell out: the files directly here, and each subfolder (two levels) with its count.
        var prefix = Prefix(folder);
        string Group(string file)
        {
            var parts = file[prefix.Length..].Split('/');
            return parts.Length == 1 ? "" : prefix + string.Join('/', parts.Take(Math.Min(2, parts.Length - 1))) + "/";
        }
        var lines = new List<string> { $"{files.Count:N0} files; pass folder or glob to see inside these:" };
        foreach (var g in files.GroupBy(Group).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (g.Key.Length > 0) lines.Add($"{g.Key} ({g.Count():N0})");
            else lines.AddRange(g);
        }
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (sb.Length > MaxOutput) { sb.AppendLine("[… more; narrow with folder or glob]"); break; }
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    [McpServerTool(Name = SearchName, ReadOnly = true)]
    [Description("Search the contents of a pinned repo's files, line by line, with a .NET regular expression (case-insensitive unless told otherwise). Returns path:line: text.")]
    public string Search(
        [Description("The pinned repo's name.")] string repo,
        [Description("Regular expression, e.g. 'class \\w+Engine', or plain text.")] string pattern,
        [Description("Only files under this folder (optional).")] string? folder = null,
        [Description("Wildcard filter such as '*.cs' (optional).")] string? glob = null,
        [Description("Match case.")] bool case_sensitive = false,
        [Description("Max matching lines (1-300).")] int max_results = 80)
    {
        if (Repo(repo, out var error) is not { } r) return error;
        return SearchIn(r.Path, pattern, folder, glob, case_sensitive, max_results);
    }

    internal string SearchIn(string path, string pattern, string? folder, string? glob, bool caseSensitive, int maxResults)
    {
        if (string.IsNullOrEmpty(pattern)) return "Give a pattern to search for.";
        var options = RegexOptions.CultureInvariant | (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase);
        var timeout = TimeSpan.FromSeconds(1);
        Regex rx;
        var sb = new StringBuilder();
        try { rx = new Regex(pattern, options, timeout); }
        catch (ArgumentException)
        {
            rx = new Regex(Regex.Escape(pattern), options, timeout);
            sb.AppendLine("(not a valid regular expression; searched as plain text)");
        }

        maxResults = Math.Clamp(maxResults, 1, 300);
        var clock = Stopwatch.StartNew();
        int hits = 0, scanned = 0;
        foreach (var f in Filter(code.Files(path), folder, glob))
        {
            try
            {
                if (code.Text(path, f, redact: false) is not { } raw) continue;
                scanned++;
                // Redacting is the slow part, so only files that match at all pay for it; matches then come from the clean text.
                var any = false;
                foreach (var l in raw.Split('\n'))
                {
                    if (clock.Elapsed > SearchBudget) return sb.AppendLine("[… search stopped for time; narrow it with folder or glob]").ToString();
                    if (rx.IsMatch(l.TrimEnd('\r'))) { any = true; break; }
                }
                if (!any) continue;
                var lines = code.Clean(raw).Split('\n');
                for (var i = 0; i < lines.Length; i++)
                {
                    if (clock.Elapsed > SearchBudget) return sb.AppendLine("[… search stopped for time; narrow it with folder or glob]").ToString();
                    var line = lines[i].TrimEnd('\r');
                    if (!rx.IsMatch(line)) continue;
                    sb.AppendLine($"{f}:{i + 1}: {Prompts.Truncate(line.Trim(), MaxLine)}");
                    if (++hits >= maxResults || sb.Length > MaxOutput)
                        return sb.AppendLine("[… there may be more matches; narrow the search]").ToString();
                }
            }
            catch (RegexMatchTimeoutException) { return "That pattern takes too long to evaluate; simplify it."; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* locked or gone: skip */ }
        }
        if (hits == 0) sb.AppendLine($"No matches in {scanned:N0} files.");
        return sb.ToString();
    }

    [McpServerTool(Name = ReadName, ReadOnly = true)]
    [Description("Read a file of a pinned repo, with line numbers. Long files are paged: pass start_line to continue.")]
    public string ReadFile(
        [Description("The pinned repo's name.")] string repo,
        [Description("Path relative to the repo, as listed.")] string path,
        [Description("First line to return (1-based).")] int start_line = 1,
        [Description("Max lines to return (1-1500).")] int max_lines = 800)
    {
        if (Repo(repo, out var error) is not { } r) return error;
        return ReadFrom(r.Path, path, start_line, max_lines);
    }

    internal string ReadFrom(string repoPath, string path, int startLine, int maxLines)
    {
        if (code.Find(repoPath, path) is not { } listed)
            return $"'{path}' isn't a readable file in this repo (it may not exist, or be ignored or excluded). Use {ListName} to see what is.";
        string? text;
        try { text = code.Text(repoPath, listed); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return $"Couldn't read {listed}: {ex.Message}"; }
        if (text is null) return $"{listed} is binary or too large to read.";

        var lines = text.Split('\n');
        startLine = Math.Max(1, startLine);
        if (startLine > lines.Length) return $"{listed} has only {lines.Length:N0} lines.";
        var sb = new StringBuilder();
        var last = Math.Min(lines.Length, startLine - 1 + Math.Clamp(maxLines, 1, 1500));
        var n = startLine;
        for (; n <= last && sb.Length < MaxOutput; n++)
        {
            var line = lines[n - 1].TrimEnd('\r');
            sb.Append(n).Append('\t').AppendLine(line.Length > 2000 ? line[..2000] + " […]" : line);
        }
        var footer = n <= lines.Length ? $"[… {lines.Length - n + 1:N0} more lines; call again with start_line={n}]" : "";
        return $"# {listed} (lines {startLine}–{n - 1} of {lines.Length:N0})\n{sb}{footer}";
    }

    private static string Prefix(string? folder)
    {
        var f = (folder ?? "").Trim().Replace('\\', '/').Trim('/');
        return f is "" or "." ? "" : f + "/";
    }

    private static List<string> Filter(List<string> files, string? folder, string? glob)
    {
        var prefix = Prefix(folder);
        var match = string.IsNullOrWhiteSpace(glob) ? null : new GlobMatcher([glob]);
        return files.Where(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && match?.IsExcluded(f) != false).ToList();
    }
}

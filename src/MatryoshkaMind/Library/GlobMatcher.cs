using System.Text.RegularExpressions;

namespace MatryoshkaMind.Library;

/// <summary>
/// Wildcard exclusions. A pattern without a slash is tested against the file name and every folder
/// name on the path (so "node_modules" or "*secret*" exclude anywhere); a pattern with a slash is
/// tested against the whole path relative to the library root. '*' = any run of characters within a
/// name, '**' = across folders, '?' = one character. Case-insensitive.
/// </summary>
public sealed class GlobMatcher
{
    private readonly List<Regex> _nameRules = [];
    private readonly List<Regex> _pathRules = [];

    public GlobMatcher(IEnumerable<string> patterns)
    {
        foreach (var raw in patterns)
        {
            var p = raw.Trim().Replace('\\', '/');
            if (p.Length == 0) continue;
            var rx = new Regex("^" + ToRegex(p) + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            (p.Contains('/') ? _pathRules : _nameRules).Add(rx);
        }
    }

    public bool IsExcluded(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').TrimStart('/');
        foreach (var segment in rel.Split('/', StringSplitOptions.RemoveEmptyEntries))
            foreach (var r in _nameRules)
                if (r.IsMatch(segment)) return true;
        foreach (var r in _pathRules)
            if (r.IsMatch(rel)) return true;
        return false;
    }

    private static string ToRegex(string glob)
    {
        var s = Regex.Escape(glob);
        s = s.Replace(@"\*\*/", "(?:.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        return s;
    }
}

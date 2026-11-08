using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatryoshkaMind.Core;
using Microsoft.Data.Sqlite;

namespace MatryoshkaMind.Library;

public sealed record LibraryDoc(
    long Id, string Path, string Root, string Name, string Ext, long Size, DateTime Modified,
    int Chars, string? Title, string? Keywords, string? Summary, string? Error);

public sealed record SearchHit(LibraryDoc Doc, string Snippet, double Score);

/// <summary>
/// Local full-text index of the library (SQLite FTS5, porter stemming). Costs no model usage.
/// Text itself isn't duplicated: read_document re-extracts from the source file on demand.
/// </summary>
public sealed partial class LibraryIndex
{
    private readonly string _connString;
    private readonly SemaphoreSlim _write = new(1, 1);

    public LibraryIndex(AppPaths paths)
    {
        _connString = new SqliteConnectionStringBuilder { DataSource = paths.LibraryDb, Pooling = true }.ToString();
        using var c = Open();
        Exec(c, """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS docs(
              id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE COLLATE NOCASE, root TEXT NOT NULL, name TEXT NOT NULL,
              ext TEXT NOT NULL, size INTEGER NOT NULL, mtime INTEGER NOT NULL, chars INTEGER NOT NULL DEFAULT 0,
              title TEXT, keywords TEXT, summary TEXT, summarized_at INTEGER, tf TEXT, error TEXT, indexed_at INTEGER);
            CREATE VIRTUAL TABLE IF NOT EXISTS chunks USING fts5(text, doc_id UNINDEXED, ord UNINDEXED, tokenize='porter unicode61');
            CREATE VIRTUAL TABLE IF NOT EXISTS docmeta USING fts5(name, title, keywords, summary, doc_id UNINDEXED, tokenize='porter unicode61');
            CREATE TABLE IF NOT EXISTS ai_spend(day TEXT PRIMARY KEY, tokens REAL NOT NULL);
            """);
    }

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connString);
        c.Open();
        return c;
    }

    private static void Exec(SqliteConnection c, string sql, params (string, object?)[] args)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    // ------------------------------------------------------------- writes

    public Dictionary<string, (long id, long size, long mtime)> Snapshot()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, id, size, mtime FROM docs";
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, (long, long, long)>(StringComparer.OrdinalIgnoreCase);
        while (r.Read()) map[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2), r.GetInt64(3));
        return map;
    }

    public async Task UpsertAsync(string path, string root, FileInfo fi, string? text, string? error)
    {
        await _write.WaitAsync();
        try
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            long? existing = null;
            using (var q = c.CreateCommand())
            {
                q.CommandText = "SELECT id FROM docs WHERE path=$p";
                q.Parameters.AddWithValue("$p", path);
                if (q.ExecuteScalar() is long id) existing = id;
            }
            if (existing is long old) DeleteContent(c, old);

            var title = text is null ? null : GuessTitle(text, fi.Name);
            var tf = text is null ? null : JsonSerializer.Serialize(TopTerms(text, 40));
            long docId;
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = existing is null
                    ? "INSERT INTO docs(path,root,name,ext,size,mtime,chars,title,tf,error,indexed_at) VALUES($p,$r,$n,$e,$s,$m,$c,$t,$tf,$err,$now) RETURNING id"
                    : "UPDATE docs SET root=$r,name=$n,ext=$e,size=$s,mtime=$m,chars=$c,title=$t,tf=$tf,error=$err,indexed_at=$now,summary=NULL,summarized_at=NULL WHERE path=$p RETURNING id";
                cmd.Parameters.AddWithValue("$p", path);
                cmd.Parameters.AddWithValue("$r", root);
                cmd.Parameters.AddWithValue("$n", fi.Name);
                cmd.Parameters.AddWithValue("$e", fi.Extension.ToLowerInvariant());
                cmd.Parameters.AddWithValue("$s", fi.Length);
                cmd.Parameters.AddWithValue("$m", fi.LastWriteTimeUtc.Ticks);
                cmd.Parameters.AddWithValue("$c", text?.Length ?? 0);
                cmd.Parameters.AddWithValue("$t", (object?)title ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$tf", (object?)tf ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$err", (object?)error ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.Ticks);
                docId = (long)cmd.ExecuteScalar()!;
            }

            if (text is not null)
            {
                var ord = 0;
                foreach (var chunk in Chunk(text))
                    Exec(c, "INSERT INTO chunks(text,doc_id,ord) VALUES($t,$d,$o)", ("$t", chunk), ("$d", docId), ("$o", ord++));
            }
            Exec(c, "INSERT INTO docmeta(name,title,keywords,summary,doc_id) VALUES($n,$t,NULL,NULL,$d)",
                ("$n", NameForSearch(fi.Name)), ("$t", title), ("$d", docId));
            tx.Commit();
        }
        finally { _write.Release(); }
    }

    public async Task RemoveAsync(IEnumerable<long> ids)
    {
        await _write.WaitAsync();
        try
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            foreach (var id in ids)
            {
                DeleteContent(c, id);
                Exec(c, "DELETE FROM docs WHERE id=$id", ("$id", id));
            }
            tx.Commit();
        }
        finally { _write.Release(); }
    }

    private static void DeleteContent(SqliteConnection c, long id)
    {
        Exec(c, "DELETE FROM chunks WHERE doc_id=$id", ("$id", id));
        Exec(c, "DELETE FROM docmeta WHERE doc_id=$id", ("$id", id));
    }

    /// <summary>Recomputes per-document keywords with TF-IDF across the whole library.</summary>
    public async Task RecomputeKeywordsAsync()
    {
        var tfs = new List<(long id, Dictionary<string, int> tf)>();
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT id, tf FROM docs WHERE tf IS NOT NULL";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var tf = JsonSerializer.Deserialize<Dictionary<string, int>>(r.GetString(1)) ?? [];
                tfs.Add((r.GetInt64(0), tf));
            }
        }
        if (tfs.Count == 0) return;

        var df = new Dictionary<string, int>();
        foreach (var (_, tf) in tfs)
            foreach (var t in tf.Keys) df[t] = df.GetValueOrDefault(t) + 1;
        var n = (double)tfs.Count;

        await _write.WaitAsync();
        try
        {
            using var c = Open();
            using var tx = c.BeginTransaction();
            foreach (var (id, tf) in tfs)
            {
                var kws = tf.Select(kv => (kv.Key, score: (1 + Math.Log(kv.Value)) * Math.Log(n / df[kv.Key])))
                    .Where(x => x.score > 0).OrderByDescending(x => x.score).Take(8).Select(x => x.Key);
                var kw = string.Join(", ", kws);
                Exec(c, "UPDATE docs SET keywords=$k WHERE id=$id", ("$k", kw), ("$id", id));
                Exec(c, "UPDATE docmeta SET keywords=$k WHERE doc_id=$id", ("$k", kw), ("$id", id));
            }
            tx.Commit();
        }
        finally { _write.Release(); }

        // corpus-level vocabulary for the overview / profile drafter
        TopCorpusTerms = df.Where(kv => kv.Value >= 3 && kv.Value < n * 0.5)
            .OrderByDescending(kv => kv.Value).Take(120).Select(kv => kv.Key).ToList();
    }

    public List<string> TopCorpusTerms { get; private set; } = [];

    public async Task SetSummaryAsync(long id, string summary, string? keywords)
    {
        await _write.WaitAsync();
        try
        {
            using var c = Open();
            Exec(c, "UPDATE docs SET summary=$s, summarized_at=$t WHERE id=$id", ("$s", summary), ("$t", DateTime.UtcNow.Ticks), ("$id", id));
            Exec(c, "UPDATE docmeta SET summary=$s || ' ' || coalesce($k,'') WHERE doc_id=$id", ("$s", summary), ("$k", keywords), ("$id", id));
        }
        finally { _write.Release(); }
    }

    public double SpentToday()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT tokens FROM ai_spend WHERE day=$d";
        cmd.Parameters.AddWithValue("$d", DateTime.Now.ToString("yyyy-MM-dd"));
        return cmd.ExecuteScalar() is double d ? d : 0;
    }

    public void AddSpend(double tokens)
    {
        using var c = Open();
        Exec(c, "INSERT INTO ai_spend(day,tokens) VALUES($d,$t) ON CONFLICT(day) DO UPDATE SET tokens=tokens+$t",
            ("$d", DateTime.Now.ToString("yyyy-MM-dd")), ("$t", tokens));
    }

    // -------------------------------------------------------------- reads

    private const string DocCols = "d.id,d.path,d.root,d.name,d.ext,d.size,d.mtime,d.chars,d.title,d.keywords,d.summary,d.error";

    private static LibraryDoc ReadDoc(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetInt64(5),
        new DateTime(r.GetInt64(6), DateTimeKind.Utc).ToLocalTime(), r.GetInt32(7),
        r.IsDBNull(8) ? null : r.GetString(8), r.IsDBNull(9) ? null : r.GetString(9),
        r.IsDBNull(10) ? null : r.GetString(10), r.IsDBNull(11) ? null : r.GetString(11));

    public LibraryDoc? Get(long id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DocCols} FROM docs d WHERE d.id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadDoc(r) : null;
    }

    public LibraryDoc? GetByPath(string path)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"SELECT {DocCols} FROM docs d WHERE d.path=$p";
        cmd.Parameters.AddWithValue("$p", path);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadDoc(r) : null;
    }

    public List<SearchHit> Search(string query, int limit = 10)
    {
        var fts = ToFtsQuery(query);
        if (fts is null) return [];

        // Per document: best chunk score, plus a small, capped bonus for a few more matching chunks
        // (so huge dumps that mention a term hundreds of times can't drown out a well-named note),
        // plus a strong boost when the file name / title / keywords / summary match.
        var scores = new Dictionary<long, (double score, string snippet, int extra)>();
        var nameCoverage = new Dictionary<long, double>();
        using var c = Open();
        try
        {
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT doc_id, snippet(chunks, 0, '«', '»', ' … ', 28), bm25(chunks)
                    FROM chunks WHERE chunks MATCH $q ORDER BY bm25(chunks) LIMIT 600
                    """;
                cmd.Parameters.AddWithValue("$q", fts);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var id = r.GetInt64(0);
                    var s = -r.GetDouble(2);
                    if (!scores.TryGetValue(id, out var cur)) scores[id] = (s, r.GetString(1), 0);
                    else if (cur.extra < 3) scores[id] = (cur.score + s * 0.1, cur.snippet, cur.extra + 1);
                }
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "SELECT doc_id, bm25(docmeta, 10.0, 6.0, 3.0, 2.0), name, title FROM docmeta WHERE docmeta MATCH $q ORDER BY 2 LIMIT 300";
                cmd.Parameters.AddWithValue("$q", fts);
                using var r = cmd.ExecuteReader();
                var words = Words().Matches(query).Select(m => m.Value.ToLowerInvariant()).Where(w => w.Length > 1 && !Stopwords.Contains(w)).Distinct().ToList();
                while (r.Read())
                {
                    var id = r.GetInt64(0);
                    // Coverage: fraction of query words in the file NAME (titles are guessed from first lines, which
                    // for logs/config dumps are noise) — rewards "all the terms are in the file name".
                    var nameTitle = r.IsDBNull(2) ? "" : r.GetString(2);
                    var coverage = words.Count == 0 ? 0 : words.Count(w => nameTitle.Contains(w, StringComparison.OrdinalIgnoreCase)) / (double)words.Count;
                    var s = -r.GetDouble(1) * 2.0;
                    scores[id] = scores.TryGetValue(id, out var cur) ? (cur.score + s, cur.snippet, cur.extra) : (s, "", 0);
                    nameCoverage[id] = coverage;
                }
            }
        }
        catch (SqliteException)
        {
            return [];
        }

        var hits = new List<SearchHit>();
        // A file whose name/title contains most of the query words is very likely what the user means.
        double Final(long id, double score) => score * (1 + 2 * Math.Pow(nameCoverage.GetValueOrDefault(id), 2));
        foreach (var (id, (score, snippet, _)) in scores.OrderByDescending(kv => Final(kv.Key, kv.Value.score)).Take(limit))
        {
            var doc = Get(id);
            if (doc is null) continue;
            hits.Add(new SearchHit(doc, snippet.Length > 0 ? snippet : (doc.Summary ?? doc.Title ?? ""), score));
        }
        return hits;
    }

    public List<LibraryDoc> List(string? nameContains = null, string? ext = null, DateTime? after = null, DateTime? before = null,
        string sort = "recent", int limit = 50, int offset = 0)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var where = new List<string> { "1=1" };
        if (!string.IsNullOrWhiteSpace(nameContains)) { where.Add("d.name LIKE $n"); cmd.Parameters.AddWithValue("$n", $"%{nameContains}%"); }
        if (!string.IsNullOrWhiteSpace(ext)) { where.Add("d.ext = $e"); cmd.Parameters.AddWithValue("$e", ext.StartsWith('.') ? ext.ToLowerInvariant() : "." + ext.ToLowerInvariant()); }
        if (after is not null) { where.Add("d.mtime >= $a"); cmd.Parameters.AddWithValue("$a", after.Value.ToUniversalTime().Ticks); }
        if (before is not null) { where.Add("d.mtime <= $b"); cmd.Parameters.AddWithValue("$b", before.Value.ToUniversalTime().Ticks); }
        var order = sort switch { "name" => "d.name COLLATE NOCASE", "size" => "d.chars DESC", "oldest" => "d.mtime", _ => "d.mtime DESC" };
        cmd.CommandText = $"SELECT {DocCols} FROM docs d WHERE {string.Join(" AND ", where)} ORDER BY {order} LIMIT $lim OFFSET $off";
        cmd.Parameters.AddWithValue("$lim", limit);
        cmd.Parameters.AddWithValue("$off", offset);
        using var r = cmd.ExecuteReader();
        var list = new List<LibraryDoc>();
        while (r.Read()) list.Add(ReadDoc(r));
        return list;
    }

    /// <summary>Fast name/title lookup for the composer's @-mention picker.</summary>
    public List<LibraryDoc> Suggest(string partial, int limit = 8)
    {
        if (string.IsNullOrWhiteSpace(partial)) return List(limit: limit);
        var fts = ToFtsQuery(partial, allTerms: true);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            SELECT {DocCols} FROM docs d WHERE d.name LIKE $like
            UNION
            SELECT {DocCols} FROM docs d WHERE d.id IN (SELECT doc_id FROM docmeta WHERE docmeta MATCH $q LIMIT 40)
            LIMIT $lim
            """;
        cmd.Parameters.AddWithValue("$like", $"%{partial}%");
        cmd.Parameters.AddWithValue("$q", fts ?? "\"\"");
        cmd.Parameters.AddWithValue("$lim", limit);
        try
        {
            using var r = cmd.ExecuteReader();
            var list = new List<LibraryDoc>();
            while (r.Read()) list.Add(ReadDoc(r));
            return list.OrderByDescending(d => d.Name.Contains(partial, StringComparison.OrdinalIgnoreCase)).ThenByDescending(d => d.Modified).ToList();
        }
        catch (SqliteException) { return []; }
    }

    public LibraryStats Stats()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT count(*), coalesce(sum(chars),0), sum(error IS NOT NULL), sum(summary IS NOT NULL), min(mtime), max(mtime) FROM docs;
            """;
        using var r = cmd.ExecuteReader();
        r.Read();
        var stats = new LibraryStats
        {
            Documents = r.GetInt32(0),
            Characters = r.GetInt64(1),
            Errors = r.IsDBNull(2) ? 0 : r.GetInt32(2),
            Summarized = r.IsDBNull(3) ? 0 : r.GetInt32(3),
            Oldest = r.IsDBNull(4) ? null : new DateTime(r.GetInt64(4), DateTimeKind.Utc).ToLocalTime(),
            Newest = r.IsDBNull(5) ? null : new DateTime(r.GetInt64(5), DateTimeKind.Utc).ToLocalTime(),
        };
        r.Close();
        cmd.CommandText = "SELECT ext, count(*) FROM docs GROUP BY ext ORDER BY 2 DESC";
        using var r2 = cmd.ExecuteReader();
        while (r2.Read()) stats.ByType[r2.GetString(0)] = r2.GetInt32(1);
        return stats;
    }

    /// <summary>Folder-level breakdown (relative to the library roots), for overviews.</summary>
    public List<(string folder, int count)> Folders(int limit = 30)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT path, root FROM docs";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var rel = System.IO.Path.GetRelativePath(r.GetString(1), r.GetString(0));
            var dir = System.IO.Path.GetDirectoryName(rel);
            var key = string.IsNullOrEmpty(dir) ? "(top level)" : dir.Split(System.IO.Path.DirectorySeparatorChar)[0];
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        return counts.OrderByDescending(kv => kv.Value).Take(limit).Select(kv => (kv.Key, kv.Value)).ToList();
    }

    public LibraryDoc? NextToSummarize()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        // Substantive documents first, newest first.
        cmd.CommandText = $"SELECT {DocCols} FROM docs d WHERE d.summary IS NULL AND d.error IS NULL AND d.chars BETWEEN 1200 AND 400000 ORDER BY d.mtime DESC LIMIT 1";
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadDoc(r) : null;
    }

    // ------------------------------------------------------------ helpers

    public static string? ToFtsQuery(string query, bool allTerms = false)
    {
        var terms = Words().Matches(query).Select(m => m.Value.ToLowerInvariant())
            .Where(w => w.Length > 1 && !Stopwords.Contains(w)).Distinct().Take(16).ToList();
        if (terms.Count == 0) return null;
        return string.Join(allTerms ? " AND " : " OR ", terms.Select(t => $"\"{t}\"*"));
    }

    private static string NameForSearch(string fileName) =>
        Splitter().Replace(System.IO.Path.GetFileNameWithoutExtension(fileName), " ");

    private static string GuessTitle(string text, string fileName)
    {
        foreach (var raw in text.Split('\n').Take(12))
        {
            var line = raw.Trim().TrimStart('#', ' ', '*', '-').Trim();
            if (line.Length >= 4 && line.Count(char.IsLetter) >= 3)
                return line.Length > 120 ? line[..120] + "…" : line;
        }
        return System.IO.Path.GetFileNameWithoutExtension(fileName);
    }

    public static IEnumerable<string> Chunk(string text, int target = 1100)
    {
        var sb = new StringBuilder();
        foreach (var para in text.Split('\n'))
        {
            if (sb.Length + para.Length > target && sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
            }
            if (para.Length > target * 2)
            {
                for (var i = 0; i < para.Length; i += target)
                    yield return para.Substring(i, Math.Min(target, para.Length - i));
                continue;
            }
            sb.Append(para).Append('\n');
        }
        if (sb.Length > 0 && sb.ToString().Trim().Length > 0) yield return sb.ToString();
    }

    public static Dictionary<string, int> TopTerms(string text, int n)
    {
        var tf = new Dictionary<string, int>();
        foreach (Match m in Words().Matches(text.Length > 400_000 ? text[..400_000] : text))
        {
            var w = m.Value.ToLowerInvariant();
            if (w.Length < 3 || w.Length > 30 || Stopwords.Contains(w) || w.All(char.IsDigit)) continue;
            tf[w] = tf.GetValueOrDefault(w) + 1;
        }
        return tf.OrderByDescending(kv => kv.Value).Take(n).ToDictionary();
    }

    [GeneratedRegex(@"[\p{L}\p{N}][\p{L}\p{N}'_-]*")]
    private static partial Regex Words();

    [GeneratedRegex(@"[_\-.]+|(?<=[a-z])(?=[A-Z])")]
    private static partial Regex Splitter();

    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a","about","above","after","again","against","all","am","an","and","any","are","as","at","be","because","been",
        "before","being","below","between","both","but","by","can","could","did","do","does","doing","down","during","each",
        "few","for","from","further","had","has","have","having","he","her","here","hers","herself","him","himself","his",
        "how","i","if","in","into","is","it","its","itself","just","me","more","most","my","myself","no","nor","not","now",
        "of","off","on","once","only","or","other","our","ours","ourselves","out","over","own","same","she","should","so",
        "some","such","than","that","the","their","theirs","them","themselves","then","there","these","they","this","those",
        "through","to","too","under","until","up","very","was","we","were","what","when","where","which","while","who",
        "whom","why","will","with","would","you","your","yours","yourself","yourselves","also","get","got","like","use",
        "used","using","one","two","may","might","must","shall","let","via","per","etc","yes","okay","ok","http","https","www","com",
    };
}

public sealed class LibraryStats
{
    public int Documents { get; set; }
    public long Characters { get; set; }
    public int Errors { get; set; }
    public int Summarized { get; set; }
    public DateTime? Oldest { get; set; }
    public DateTime? Newest { get; set; }
    public Dictionary<string, int> ByType { get; } = [];
}

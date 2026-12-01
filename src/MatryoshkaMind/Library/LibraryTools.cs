using System.ComponentModel;
using System.Text;
using MatryoshkaMind.Core;
using ModelContextProtocol.Server;

namespace MatryoshkaMind.Library;

/// <summary>MCP tools exposed to spawned Claude runs. Read-only, except save_note.</summary>
[McpServerToolType]
public sealed class LibraryTools(LibraryIndex index, SettingsService settings, NotesService notes, ProfileService profile)
{
    public static readonly string[] Names = ["search_library", "read_document", "list_documents", "library_overview", "save_note"];

    private string Clean(string s) => settings.Current.RedactSecrets ? SecretRedactor.Redact(s) : s;

    [McpServerTool(Name = "search_library", ReadOnly = true)]
    [Description("Full-text search over the user's personal document library (notes, docs, write-ups). Matches word stems; results are ranked, with a snippet («» marks hits). Try several phrasings/synonyms if the first search misses.")]
    public string SearchLibrary(
        [Description("Search words. Plain keywords work best, e.g. 'paas iaas migration firewall'.")] string query,
        [Description("Max results (1-25).")] int max_results = 10)
    {
        var hits = index.Search(query, Math.Clamp(max_results, 1, 25));
        if (hits.Count == 0) return $"No documents matched '{query}'. Try other words, synonyms, or list_documents with a name filter.";
        var sb = new StringBuilder();
        foreach (var h in hits)
        {
            sb.AppendLine($"[doc_id {h.Doc.Id}] {h.Doc.Name} — modified {h.Doc.Modified:yyyy-MM-dd}, {h.Doc.Chars:N0} chars");
            if (h.Doc.Summary is { Length: > 0 } sum) sb.AppendLine($"  summary: {Clean(sum)}");
            if (h.Snippet.Length > 0) sb.AppendLine($"  …{Clean(h.Snippet.ReplaceLineEndings(" "))}…");
        }
        return sb.ToString();
    }

    [McpServerTool(Name = "read_document", ReadOnly = true)]
    [Description("Read the text of one library document by doc_id (from search_library or list_documents). Returns up to 40,000 characters by default — most documents in one call; longer ones are paged: pass start_char to continue.")]
    public string ReadDocument(
        [Description("The doc_id.")] long doc_id,
        [Description("Character offset to start from.")] int start_char = 0,
        [Description("Max characters to return (500-60000).")] int max_chars = 40000)
    {
        var doc = index.Get(doc_id);
        if (doc is null) return $"No document with doc_id {doc_id}.";
        string? text;
        try { text = TextExtractor.Extract(doc.Path); }
        catch (Exception ex) { return $"Couldn't read {doc.Name}: {ex.Message}"; }
        if (text is null) return $"{doc.Name} has no extractable text.";

        max_chars = Math.Clamp(max_chars, 500, 60000);
        start_char = Math.Clamp(start_char, 0, Math.Max(0, text.Length));
        var slice = text.Substring(start_char, Math.Min(max_chars, text.Length - start_char));
        var end = start_char + slice.Length;
        var header = $"# {doc.Name} (doc_id {doc.Id}, modified {doc.Modified:yyyy-MM-dd}, chars {start_char:N0}–{end:N0} of {text.Length:N0})";
        var footer = end < text.Length ? $"\n\n[… {text.Length - end:N0} more characters; call again with start_char={end}]" : "";
        return header + "\n\n" + Clean(slice) + footer;
    }

    [McpServerTool(Name = "list_documents", ReadOnly = true)]
    [Description("Browse library documents by metadata rather than content: filter by file-name substring, extension, or modified date range; sort by recent, oldest, name, or size.")]
    public string ListDocuments(
        [Description("Substring of the file name (optional).")] string? name_contains = null,
        [Description("Extension like '.docx' (optional).")] string? extension = null,
        [Description("Only documents modified on/after this date, yyyy-MM-dd (optional).")] string? modified_after = null,
        [Description("Only documents modified on/before this date, yyyy-MM-dd (optional).")] string? modified_before = null,
        [Description("recent | oldest | name | size")] string sort = "recent",
        [Description("Max results (1-100).")] int limit = 40)
    {
        DateTime? after = DateTime.TryParse(modified_after, out var a) ? a : null;
        DateTime? before = DateTime.TryParse(modified_before, out var b) ? b.AddDays(1) : null;
        var docs = index.List(name_contains, extension, after, before, sort, Math.Clamp(limit, 1, 100));
        if (docs.Count == 0) return "No documents matched those filters.";
        var sb = new StringBuilder();
        foreach (var d in docs)
            sb.AppendLine($"[doc_id {d.Id}] {d.Name} — {d.Modified:yyyy-MM-dd}, {d.Chars:N0} chars{(d.Keywords is { Length: > 0 } k ? $" — keywords: {k}" : "")}");
        return sb.ToString();
    }

    [McpServerTool(Name = "library_overview", ReadOnly = true)]
    [Description("A bird's-eye view of the user's library: size, file types, date range, top folders, characteristic vocabulary, and the user's profile. Useful before broad 'what do I have about…' questions.")]
    public string LibraryOverview()
    {
        var st = index.Stats();
        var sb = new StringBuilder();
        sb.AppendLine($"{st.Documents:N0} documents, {st.Characters / 1_000_000.0:N1}M characters, modified {st.Oldest:yyyy-MM-dd} → {st.Newest:yyyy-MM-dd}.");
        sb.AppendLine("Types: " + string.Join(", ", st.ByType.Select(kv => $"{kv.Key} {kv.Value}")));
        sb.AppendLine("Top folders: " + string.Join(", ", index.Folders(15).Select(f => $"{f.folder} ({f.count})")));
        if (index.TopCorpusTerms.Count > 0) sb.AppendLine("Characteristic vocabulary: " + string.Join(", ", index.TopCorpusTerms.Take(80)));
        var p = profile.Read();
        if (!string.IsNullOrWhiteSpace(p)) sb.AppendLine("\nUser profile:\n" + p);
        return sb.ToString();
    }

    [McpServerTool(Name = "save_note", Destructive = false)]
    [Description("Save a NEW markdown note into the user's library (in the MatryoshkaMind notes folder). Use only when the user asks you to write something down. Cannot modify existing files.")]
    public async Task<string> SaveNote(
        [Description("Note title (becomes the file name).")] string title,
        [Description("Full markdown content.")] string markdown)
    {
        try
        {
            var path = await notes.SaveAsync(title, markdown, "notes");
            return $"Saved to {path}";
        }
        catch (Exception ex)
        {
            return $"Couldn't save: {ex.Message}";
        }
    }
}

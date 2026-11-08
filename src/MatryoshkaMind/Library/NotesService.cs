using System.Text.RegularExpressions;
using MatryoshkaMind.Core;
using MatryoshkaMind.Data;
using Microsoft.EntityFrameworkCore;

namespace MatryoshkaMind.Library;

/// <summary>
/// The only code path that writes into a library folder. It creates new .md files inside the
/// dedicated notes subfolder and may overwrite only files it created itself.
/// </summary>
public sealed partial class NotesService(SettingsService settings, IDbContextFactory<MmDb> dbFactory, LibraryIndexer indexer)
{
    public string? NotesFolder
    {
        get
        {
            var s = settings.Current;
            var root = s.LibraryDirectories.FirstOrDefault(Directory.Exists);
            return root is null ? null : Path.Combine(root, string.IsNullOrWhiteSpace(s.NotesFolderName) ? "MatryoshkaMind" : s.NotesFolderName);
        }
    }

    public async Task<string> SaveAsync(string title, string markdown, string subfolder = "", bool overwriteOwn = false)
    {
        var folder = NotesFolder ?? throw new InvalidOperationException("No library folder is configured, so there's nowhere to save notes.");
        if (subfolder.Length > 0) folder = Path.Combine(folder, Slug(subfolder));
        Directory.CreateDirectory(folder);

        var baseName = Slug(title);
        var path = Path.Combine(folder, baseName + ".md");
        await using var db = await dbFactory.CreateDbContextAsync();

        if (File.Exists(path))
        {
            var ours = await db.AgentFiles.AnyAsync(f => f.Path == path);
            if (!(overwriteOwn && ours))
            {
                for (var i = 2; File.Exists(path); i++)
                    path = Path.Combine(folder, $"{baseName} ({i}).md");
            }
        }

        // Defence in depth: never escape the notes folder, never write anything but markdown.
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(Path.GetFullPath(NotesFolder!), StringComparison.OrdinalIgnoreCase) || !full.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to write outside the notes folder.");

        await File.WriteAllTextAsync(full, markdown);
        if (!await db.AgentFiles.AnyAsync(f => f.Path == full))
        {
            db.AgentFiles.Add(new AgentFile { Path = full });
            await db.SaveChangesAsync();
        }
        indexer.RequestScan();
        return full;
    }

    public static string Slug(string s)
    {
        var cleaned = Invalid().Replace(s.Trim(), " ");
        cleaned = Spaces().Replace(cleaned, " ").Trim().TrimEnd('.');
        if (cleaned.Length > 80) cleaned = cleaned[..80].Trim();
        return cleaned.Length == 0 ? "Untitled" : cleaned;
    }

    [GeneratedRegex(@"[<>:""/\\|?*\x00-\x1F]")]
    private static partial Regex Invalid();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

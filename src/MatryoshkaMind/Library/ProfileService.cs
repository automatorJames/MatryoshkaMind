using System.Text;
using MatryoshkaMind.Claude;
using MatryoshkaMind.Core;

namespace MatryoshkaMind.Library;

/// <summary>The editable "About me" profile injected into every prompt so MM speaks in the user's terms.</summary>
public sealed class ProfileService(AppPaths paths, LibraryIndex index, IServiceProvider services, SettingsService settings)
{
    public string Read()
    {
        try { return File.Exists(paths.ProfileFile) ? File.ReadAllText(paths.ProfileFile) : ""; }
        catch { return ""; }
    }

    public void Write(string markdown) => File.WriteAllText(paths.ProfileFile, markdown);

    /// <summary>The library statistics the AI drafter sees: vocabulary, folders, a sample of titles. No document bodies.</summary>
    public string LibraryEvidence()
    {
        var sb = new StringBuilder();
        var st = index.Stats();
        sb.AppendLine($"Library: {st.Documents:N0} documents ({string.Join(", ", st.ByType.Select(kv => $"{kv.Key} {kv.Value}"))}), spanning {st.Oldest:yyyy} to {st.Newest:yyyy}.");
        sb.AppendLine("Top folders: " + string.Join(", ", index.Folders(25).Select(f => $"{f.folder} ({f.count})")));
        sb.AppendLine("Most widespread vocabulary: " + string.Join(", ", index.TopCorpusTerms.Take(120)));
        var titles = index.List(sort: "recent", limit: 120).Select(d => d.Title ?? d.Name)
            .Concat(index.List(sort: "size", limit: 60).Select(d => d.Title ?? d.Name)).Distinct().Take(160);
        sb.AppendLine("Sample document titles:");
        foreach (var t in titles) sb.AppendLine("- " + SecretRedactor.Redact(t));
        return sb.ToString();
    }

    public async Task<string> DraftWithAiAsync(CancellationToken ct)
    {
        var cli = services.GetRequiredService<ClaudeCli>();
        var r = await cli.RunAsync(new ClaudeRequest
        {
            Purpose = "profile",
            Model = settings.Current.UtilityModel,
            SystemPrompt = Prompts.ProfileSystem,
            Prompt = LibraryEvidence(),
        }, null, ct);
        if (r.IsError) throw new InvalidOperationException(r.Error);
        return r.Text.Trim();
    }
}

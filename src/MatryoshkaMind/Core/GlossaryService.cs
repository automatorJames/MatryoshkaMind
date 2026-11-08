using System.Text.RegularExpressions;
using MatryoshkaMind.Data;
using Microsoft.EntityFrameworkCore;

namespace MatryoshkaMind.Core;

/// <summary>
/// Every short phrase the user has unpacked becomes a personal glossary entry. Known terms are
/// (a) underlined wherever they reappear, with the user's own past gist on hover, and
/// (b) told to the model so it can use them without re-defining.
/// </summary>
public sealed partial class GlossaryService(IDbContextFactory<MmDb> dbFactory)
{
    private List<GlossaryTerm> _terms = [];
    private bool _loaded;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public event Action? Changed;

    public async Task<IReadOnlyList<GlossaryTerm>> AllAsync()
    {
        await EnsureLoadedAsync();
        return _terms;
    }

    /// <summary>Most recently learned terms, for prompts.</summary>
    public IReadOnlyList<string> KnownForPrompt(int max = 60) =>
        _terms.OrderByDescending(t => t.UpdatedUtc).Take(max).Select(t => t.Term).ToList();

    public static bool IsGlossaryCandidate(string phrase)
    {
        var words = phrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return phrase.Length is >= 2 and <= 60 && words.Length <= 6 && phrase.Count(char.IsLetter) >= 2;
    }

    public static string KeyOf(string term) =>
        Ws().Replace(Possessive().Replace(term.Trim().Trim('.', ',', ';', ':', '!', '?', '"', '\'', '(', ')', '“', '”', '‘', '’'), "").ToLowerInvariant(), " ");

    [GeneratedRegex(@"['’]s$", RegexOptions.IgnoreCase)]
    private static partial Regex Possessive();

    public async Task RecordAsync(string phrase, string gist, Guid sessionId, Guid anchorId)
    {
        if (!IsGlossaryCandidate(phrase) || string.IsNullOrWhiteSpace(gist)) return;
        await EnsureLoadedAsync();
        var key = KeyOf(phrase);
        if (key.Length < 2) return;

        await _gate.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var existing = await db.Glossary.FirstOrDefaultAsync(t => t.Key == key);
            if (existing is null)
            {
                existing = new GlossaryTerm
                {
                    Key = key, Term = Possessive().Replace(phrase.Trim().Trim('.', ',', ';', ':'), ""), Gist = gist.Trim(),
                    SessionId = sessionId, AnchorId = anchorId,
                };
                db.Glossary.Add(existing);
            }
            else
            {
                existing.Lookups++;
                existing.UpdatedUtc = DateTime.UtcNow;
            }
            await db.SaveChangesAsync();
            _terms = await db.Glossary.AsNoTracking().OrderBy(t => t.Term).ToListAsync();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    public async Task UpdateGistAsync(Guid id, string gist)
    {
        await _gate.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            await db.Glossary.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Gist, gist));
            _terms = await db.Glossary.AsNoTracking().OrderBy(t => t.Term).ToListAsync();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    public async Task DeleteAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            await db.Glossary.Where(t => t.Id == id).ExecuteDeleteAsync();
            _terms = _terms.Where(t => t.Id != id).ToList();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    private async Task EnsureLoadedAsync()
    {
        if (_loaded) return;
        await _gate.WaitAsync();
        try
        {
            if (_loaded) return;
            await using var db = await dbFactory.CreateDbContextAsync();
            _terms = await db.Glossary.AsNoTracking().OrderBy(t => t.Term).ToListAsync();
            _loaded = true;
        }
        finally { _gate.Release(); }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Ws();
}

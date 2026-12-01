using MatryoshkaMind.Code;
using MatryoshkaMind.Core;
using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;

namespace MatryoshkaMind.Data;

/// <summary>Loads sessions into cached <see cref="SessionGraph"/>s and persists entity changes.</summary>
public sealed class SessionStore(IDbContextFactory<MmDb> dbFactory, AppPaths paths, ILogger<SessionStore> log)
{
    private readonly ConcurrentDictionary<Guid, SessionGraph> _cache = new();
    private readonly SemaphoreSlim _write = new(1, 1);

    /// <summary>Raised when the session list (titles, order, membership) changes.</summary>
    public event Action? SessionsChanged;

    public void RaiseSessionsChanged() => SessionsChanged?.Invoke();

    public async Task InitializeAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var created = await db.Database.EnsureCreatedAsync();
        await SchemaUpgrade.RunAsync(db.Database.GetDbConnection(), paths.AppDb, created, log);
        // Anything that was mid-stream when the app stopped can't be resumed.
        await db.Passages
            .Where(p => p.Status == PassageStatus.Streaming || p.Status == PassageStatus.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, PassageStatus.Interrupted));
    }

    public async Task<List<Session>> ListAsync(string? search = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        IQueryable<Session> q = db.Sessions;
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            var turnHits = db.Turns.Where(t => EF.Functions.Like(t.Question, $"%{s}%")).Select(t => t.SessionId);
            q = q.Where(x => EF.Functions.Like(x.Title, $"%{s}%") || turnHits.Contains(x.Id));
        }
        return await q.OrderByDescending(x => x.Pinned).ThenByDescending(x => x.UpdatedUtc).Take(300).ToListAsync();
    }

    public async Task<SessionGraph> CreateAsync(string rootModel, string rootEffort)
    {
        var s = new Session { RootModel = rootModel, RootEffort = rootEffort };
        await AddAsync(s);
        var g = new SessionGraph(s);
        _cache[s.Id] = g;
        RaiseSessionsChanged();
        return g;
    }

    public async Task<SessionGraph?> LoadAsync(Guid id)
    {
        if (_cache.TryGetValue(id, out var cached)) return cached;

        await using var db = await dbFactory.CreateDbContextAsync();
        var s = await db.Sessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (s is null) return null;

        var g = new SessionGraph(s);
        var turns = await db.Turns.AsNoTracking().Where(t => t.SessionId == id).OrderBy(t => t.Ordinal).ToListAsync();
        var turnIds = turns.Select(t => t.Id).ToList();
        g.Turns.AddRange(turns);
        foreach (var p in await db.Passages.AsNoTracking().Where(p => turnIds.Contains(p.TurnId)).ToListAsync())
            g.Passages[p.Id] = p;
        foreach (var a in await db.Anchors.AsNoTracking().Where(a => turnIds.Contains(a.TurnId)).ToListAsync())
            g.Anchors[a.Id] = a;

        return _cache.GetOrAdd(id, g);
    }

    public SessionGraph? Cached(Guid id) => _cache.GetValueOrDefault(id);

    public async Task AddAsync<T>(T entity) where T : class
    {
        await _write.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            db.Add(entity);
            await db.SaveChangesAsync();
        }
        finally { _write.Release(); }
    }

    /// <summary>Insert-or-update by primary key.</summary>
    public async Task SaveAsync<T>(T entity) where T : class
    {
        await _write.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var key = db.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!.Properties
                .Select(p => p.PropertyInfo!.GetValue(entity)).ToArray();
            var existing = await db.FindAsync<T>(key);
            if (existing is null) db.Add(entity);
            else db.Entry(existing).CurrentValues.SetValues(entity);
            await db.SaveChangesAsync();
        }
        finally { _write.Release(); }
    }

    /// <summary>Pins exactly these repos to the chat.</summary>
    public async Task SetCodeReposAsync(SessionGraph g, IReadOnlyCollection<RepoRef> repos)
    {
        g.Session.CodeReposJson = RepoRef.Write(repos);
        await SaveAsync(g.Session);
        g.Notify();
    }

    public async Task DeleteNodesAsync(IEnumerable<Guid> anchorIds, IEnumerable<Guid> passageIds)
    {
        var a = anchorIds.ToList();
        var p = passageIds.ToList();
        await _write.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            if (a.Count > 0) await db.Anchors.Where(x => a.Contains(x.Id)).ExecuteDeleteAsync();
            if (p.Count > 0) await db.Passages.Where(x => p.Contains(x.Id)).ExecuteDeleteAsync();
        }
        finally { _write.Release(); }
    }

    public async Task DeleteTurnsAsync(SessionGraph g, IEnumerable<Turn> turns)
    {
        var list = turns.ToList();
        var ids = list.Select(t => t.Id).ToList();
        foreach (var t in list) MatryoshkaMind.Claude.ClaudeTranscripts.Delete(t.ClaudeSessionId);
        lock (g.Sync)
        {
            g.Turns.RemoveAll(t => ids.Contains(t.Id));
            foreach (var p in g.Passages.Values.Where(p => ids.Contains(p.TurnId)).ToList()) g.Passages.Remove(p.Id);
            foreach (var a in g.Anchors.Values.Where(a => ids.Contains(a.TurnId)).ToList()) g.Anchors.Remove(a.Id);
        }
        await _write.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            await db.Anchors.Where(x => ids.Contains(x.TurnId)).ExecuteDeleteAsync();
            await db.Passages.Where(x => ids.Contains(x.TurnId)).ExecuteDeleteAsync();
            await db.Turns.Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync();
        }
        finally { _write.Release(); }
    }

    public async Task DeleteSessionAsync(Guid id)
    {
        _cache.TryRemove(id, out _);
        await _write.WaitAsync();
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync();
            var turnIds = await db.Turns.Where(t => t.SessionId == id).Select(t => t.Id).ToListAsync();
            foreach (var snapshot in await db.Turns.Where(t => t.SessionId == id && t.ClaudeSessionId != null).Select(t => t.ClaudeSessionId).ToListAsync())
                MatryoshkaMind.Claude.ClaudeTranscripts.Delete(snapshot);
            await db.Anchors.Where(x => turnIds.Contains(x.TurnId)).ExecuteDeleteAsync();
            await db.Passages.Where(x => turnIds.Contains(x.TurnId)).ExecuteDeleteAsync();
            await db.Turns.Where(x => x.SessionId == id).ExecuteDeleteAsync();
            await db.Sessions.Where(x => x.Id == id).ExecuteDeleteAsync();
        }
        finally { _write.Release(); }
        RaiseSessionsChanged();
    }

    public async Task<T> ReadAsync<T>(Func<MmDb, Task<T>> query)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await query(db);
    }
}

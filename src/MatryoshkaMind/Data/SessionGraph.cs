namespace MatryoshkaMind.Data;

/// <summary>
/// In-memory explanation forest for one session. Streaming jobs mutate passages in place
/// and call <see cref="Notify"/>; the UI subscribes to <see cref="Changed"/> and re-renders.
/// </summary>
public sealed class SessionGraph(Session session)
{
    public Session Session { get; } = session;
    public List<Turn> Turns { get; } = [];
    public Dictionary<Guid, Passage> Passages { get; } = [];
    public Dictionary<Guid, Anchor> Anchors { get; } = [];
    public Lock Sync { get; } = new();

    public event Action? Changed;

    public void Notify() => Changed?.Invoke();

    public IReadOnlyList<Anchor> AnchorsOf(Guid passageId)
    {
        lock (Sync)
            return Anchors.Values.Where(a => a.ParentPassageId == passageId)
                .OrderBy(a => a.EndBlock).ThenBy(a => a.EndOffset).ThenBy(a => a.CreatedUtc).ToList();
    }

    public IReadOnlyList<Passage> TabsOf(Guid anchorId)
    {
        lock (Sync)
            return Passages.Values.Where(p => p.AnchorId == anchorId).OrderBy(p => p.CreatedUtc).ToList();
    }

    public Passage? ActiveTab(Anchor a)
    {
        var tabs = TabsOf(a.Id);
        return tabs.FirstOrDefault(t => t.Id == a.ActivePassageId) ?? tabs.LastOrDefault();
    }

    public Turn? TurnOf(Guid turnId) => Turns.FirstOrDefault(t => t.Id == turnId);

    /// <summary>1 for anchors in a root answer, 2 for anchors inside those expansions, and so on.</summary>
    public int DepthOf(Anchor a)
    {
        var depth = 1;
        var p = Passages.GetValueOrDefault(a.ParentPassageId);
        while (p?.AnchorId is Guid parentAnchorId && Anchors.TryGetValue(parentAnchorId, out var parent))
        {
            depth++;
            p = Passages.GetValueOrDefault(parent.ParentPassageId);
        }
        return depth;
    }

    /// <summary>Anchors from the outermost down to <paramref name="a"/> (inclusive).</summary>
    public List<Anchor> AncestryOf(Anchor a)
    {
        var chain = new List<Anchor> { a };
        var p = Passages.GetValueOrDefault(a.ParentPassageId);
        while (p?.AnchorId is Guid id && Anchors.TryGetValue(id, out var parent))
        {
            chain.Add(parent);
            p = Passages.GetValueOrDefault(parent.ParentPassageId);
        }
        chain.Reverse();
        return chain;
    }

    /// <summary>All anchors beneath a passage, depth-first, including descendants inside every tab.</summary>
    public IEnumerable<Anchor> DescendantAnchors(Guid passageId)
    {
        foreach (var a in AnchorsOf(passageId))
        {
            yield return a;
            foreach (var tab in TabsOf(a.Id))
            foreach (var d in DescendantAnchors(tab.Id))
                yield return d;
        }
    }

    public IEnumerable<Anchor> AnchorsInTurn(Turn t)
    {
        IEnumerable<Anchor> all = DescendantAnchors(t.AnswerPassageId);
        if (t.RefoldPassageId is Guid r) all = all.Concat(DescendantAnchors(r));
        return all;
    }

    /// <summary>Removes an anchor, all its tabs and everything nested beneath them. Returns removed ids.</summary>
    public (List<Guid> anchors, List<Guid> passages) RemoveAnchorTree(Guid anchorId)
    {
        var anchors = new List<Guid>();
        var passages = new List<Guid>();
        lock (Sync) Collect(anchorId);
        return (anchors, passages);

        void Collect(Guid aid)
        {
            foreach (var tab in Passages.Values.Where(p => p.AnchorId == aid).ToList())
                RemovePassageTreeInner(tab.Id);
            Anchors.Remove(aid);
            anchors.Add(aid);
        }

        void RemovePassageTreeInner(Guid pid)
        {
            foreach (var child in Anchors.Values.Where(x => x.ParentPassageId == pid).ToList())
                Collect(child.Id);
            Passages.Remove(pid);
            passages.Add(pid);
        }
    }

    /// <summary>Removes a passage (e.g. one tab) and everything beneath it.</summary>
    public (List<Guid> anchors, List<Guid> passages) RemovePassageTree(Guid passageId)
    {
        var anchors = new List<Guid>();
        var passages = new List<Guid>();
        lock (Sync)
        {
            foreach (var child in Anchors.Values.Where(x => x.ParentPassageId == passageId).ToList())
            {
                var (a, p) = RemoveAnchorTreeUnlocked(child.Id);
                anchors.AddRange(a);
                passages.AddRange(p);
            }
            Passages.Remove(passageId);
            passages.Add(passageId);
        }
        return (anchors, passages);
    }

    private (List<Guid>, List<Guid>) RemoveAnchorTreeUnlocked(Guid anchorId)
    {
        // Lock is re-entrant for the owning thread, so delegating is safe.
        return RemoveAnchorTree(anchorId);
    }
}

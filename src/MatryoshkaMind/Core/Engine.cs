using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatryoshkaMind.Claude;
using MatryoshkaMind.Code;
using MatryoshkaMind.Data;
using MatryoshkaMind.Library;

namespace MatryoshkaMind.Core;

public sealed record DocRef(long Id, string Name);

/// <summary>What the browser reports when the user releases a highlight.</summary>
public sealed class HighlightRequest
{
    public Guid PassageId { get; set; }
    public string Text { get; set; } = "";
    public string Context { get; set; } = "";
    public int StartBlock { get; set; }
    public int StartOffset { get; set; }
    public int EndBlock { get; set; }
    public int EndOffset { get; set; }
    /// <summary>Ids of the guidance modes whose keys were held (the "ask" id is carried by AskText instead).</summary>
    public string[] Modes { get; set; } = [];
    /// <summary>Set when the "Ask anything" binding was held: the user's own question about the phrase.</summary>
    public string? AskText { get; set; }
}

/// <param name="NewAnchor">True when this highlight created the card (so cancelling it removes the whole card).</param>
public sealed record HighlightResult(Guid AnchorId, Guid PassageId, bool Started, bool NewAnchor);


/// <summary>
/// Orchestrates every model call. Root answers run with tools on the root model; each highlight
/// spawns an independent expansion (tool-less, unless repos are pinned for it to read) on the (cheaper, faster) expansion model, in parallel
/// up to a configurable limit. Jobs run outside any UI circuit, so they survive navigation.
/// </summary>
public sealed partial class Engine(
    SessionStore store,
    ClaudeCli cli,
    SettingsService settings,
    GlossaryService glossary,
    ProfileService profile,
    RepoCatalog repoCatalog,
    ILogger<Engine> log)
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _jobs = new();
    private readonly ConcurrentDictionary<Task, byte> _running = new();
    private readonly SlotGate _expansionSlots = new(() => settings.Current.MaxConcurrentExpansions);

    public bool IsRunning(Guid passageId) => _jobs.ContainsKey(passageId);

    // ================================================================ root turns

    public async Task<Turn> AskAsync(SessionGraph g, string question, IReadOnlyList<DocRef> refs)
    {
        Turn turn;
        Passage answer;
        lock (g.Sync)
        {
            turn = new Turn
            {
                SessionId = g.Session.Id,
                Ordinal = g.Turns.Count == 0 ? 1 : g.Turns.Max(t => t.Ordinal) + 1,
                Question = question.Trim(),
                DocRefsJson = refs.Count > 0 ? JsonSerializer.Serialize(refs) : null,
            };
            answer = new Passage { TurnId = turn.Id, Kind = PassageKind.Answer, Model = g.Session.RootModel };
            turn.AnswerPassageId = answer.Id;
            g.Turns.Add(turn);
            g.Passages[answer.Id] = answer;
            if (g.Session.TitleIsAuto && g.Turns.Count == 1)
                g.Session.Title = Prompts.Truncate(question.Trim().ReplaceLineEndings(" "), 48);
            g.Session.UpdatedUtc = DateTime.UtcNow;
            g.Session.RoundTokens = 0; // a new "round" begins with each root question
        }
        await store.AddAsync(turn);
        await store.AddAsync(answer);
        await store.SaveAsync(g.Session);
        store.RaiseSessionsChanged();
        g.Notify();

        Start(answer.Id, ct => RunRootAsync(g, turn, answer, ct));
        return turn;
    }

    public async Task RegenerateAnswerAsync(SessionGraph g, Turn turn)
    {
        if (!g.Passages.TryGetValue(turn.AnswerPassageId, out var answer)) return;
        Stop(answer.Id);
        await RemoveChildrenAsync(g, answer.Id);
        answer.Markdown = "";
        answer.Status = PassageStatus.Queued;
        answer.Error = null;
        answer.Model = g.Session.RootModel;
        lock (g.Sync) g.Session.RoundTokens = 0;
        await store.SaveAsync(answer);
        g.Notify();
        Start(answer.Id, ct => RunRootAsync(g, turn, answer, ct));
    }

    /// <summary>Edit-and-resend: drops this turn and everything after it, then asks the new question.</summary>
    public async Task EditQuestionAsync(SessionGraph g, Turn turn, string newQuestion)
    {
        var doomed = g.Turns.Where(t => t.Ordinal >= turn.Ordinal).ToList();
        foreach (var t in doomed)
            foreach (var p in g.Passages.Values.Where(p => p.TurnId == t.Id).ToList()) Stop(p.Id);
        var refs = turn.DocRefsJson is { } j ? JsonSerializer.Deserialize<List<DocRef>>(j) ?? [] : [];
        await store.DeleteTurnsAsync(g, doomed);
        g.Notify();
        await AskAsync(g, newQuestion, refs);
    }

    /// <summary>
    /// Root answers are a real, continuing conversation: each turn resumes a fork of the previous turn's saved
    /// conversation (so documents read and research done stay in context) and is saved as its own snapshot (so
    /// regenerating or editing a turn forks from the turn before it). With no snapshot to continue — the first
    /// question, a turn from before snapshots existed, a deleted transcript — the earlier turns are replayed as text.
    /// </summary>
    private async Task RunRootAsync(SessionGraph g, Turn turn, Passage p, CancellationToken ct)
    {
        await glossary.AllAsync();
        var s = settings.Current;
        string? docRefs = null;
        if (turn.DocRefsJson is { } j && JsonSerializer.Deserialize<List<DocRef>>(j) is { Count: > 0 } refs)
            docRefs = string.Join(Environment.NewLine, refs.Select(r => $"- {r.Name} (doc_id {r.Id})"));

        var previous = g.Turns.Where(t => t.Ordinal < turn.Ordinal).OrderByDescending(t => t.Ordinal).FirstOrDefault();
        var resume = previous?.ClaudeSessionId is { } prevId && ClaudeTranscripts.Exists(prevId) ? prevId : null;
        var knownTerms = glossary.KnownForPrompt();
        var libraryOn = s.LibraryEnabled && s.LibraryDirectories.Count > 0;

        // The chat's chips as they are now, for a regenerate too: what's pinned is what gets read.
        var repos = PinnedRepos(g);
        if (RepoRef.Write(repos) is var reposJson && reposJson != turn.CodeReposJson)
        {
            turn.CodeReposJson = reposJson;
            await store.SaveAsync(turn);
            g.Notify();
        }

        ClaudeRequest Request(string? resumeFrom) => new()
        {
            Purpose = "root",
            Model = g.Session.RootModel,
            Effort = g.Session.RootEffort,
            SystemPrompt = Prompts.RootSystem(profile.Read(), libraryOn, s.RootCanUseWeb, s.NotesFolderName, s.Theme),
            Prompt = resumeFrom is null
                ? Prompts.RootUserMessage(g, turn, docRefs, knownTerms, repos)
                : Prompts.RootFollowUpMessage(g, turn, docRefs, knownTerms, repos),
            LibraryTools = libraryOn,
            CodeRepos = repos,
            WebTools = s.RootCanUseWeb,
            Persist = true,
            ResumeSessionId = resumeFrom,
        };

        var r = await StreamIntoAsync(g, p, Request(resume), ct);
        if (r is null) return;

        // A saved conversation that can't be continued (e.g. a Claude Code update changed the format): replay as text.
        if (r.IsError && resume is not null && r.Text.Length == 0)
        {
            log.LogWarning("Couldn't continue conversation {Session} ({Error}); replaying the earlier turns as text", resume, r.Error);
            r = await StreamIntoAsync(g, p, Request(null), ct);
            if (r is null) return;
        }

        if (p.Status == PassageStatus.Done && r.SessionId is { } sessionId)
        {
            var superseded = turn.ClaudeSessionId;
            turn.ClaudeSessionId = sessionId;
            await store.SaveAsync(turn);
            if (superseded is not null && superseded != sessionId) ClaudeTranscripts.Delete(superseded);
        }
        else if (r.SessionId is { } failed)
        {
            ClaudeTranscripts.Delete(failed); // a stopped or failed run's partial conversation is never continued
        }

        lock (g.Sync)
        {
            g.Session.LastContextTokens = r.ContextTokens;
            if (r.ContextWindow > 0) g.Session.ContextWindow = r.ContextWindow;
        }
        await store.SaveAsync(g.Session);

        if (p.Status == PassageStatus.Done && g.Session.TitleIsAuto && turn.Ordinal == g.Turns.Min(t => t.Ordinal))
            _ = Task.Run(() => AutoTitleAsync(g, turn, p));
    }

    private async Task AutoTitleAsync(SessionGraph g, Turn turn, Passage answer)
    {
        try
        {
            var r = await cli.RunAsync(new ClaudeRequest
            {
                Purpose = "title",
                Model = settings.Current.UtilityModel,
                SystemPrompt = Prompts.TitleSystem,
                Prompt = Prompts.TitleUser(turn.Question, answer.Markdown),
            }, null, CancellationToken.None);
            if (r.IsError || string.IsNullOrWhiteSpace(r.Text)) return;
            var title = r.Text.Trim().Trim('"', '\'', '.', '#', '*').Split('\n')[0].Trim();
            if (title.Length is < 2 or > 80) return;
            lock (g.Sync)
            {
                if (!g.Session.TitleIsAuto) return;
                g.Session.Title = title;
                AddUsage(g, r, countInRound: false);
            }
            await store.SaveAsync(g.Session);
            store.RaiseSessionsChanged();
            g.Notify();
        }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Auto-title failed");
        }
    }

    // ================================================================ expansions

    public async Task<HighlightResult?> HighlightAsync(SessionGraph g, HighlightRequest h)
    {
        if (!g.Passages.TryGetValue(h.PassageId, out var parent)) return null;
        var text = h.Text.Trim();
        if (text.Length == 0) return null;
        var modes = GuidanceModes.Resolve(settings.Current.Modes, h.Modes);
        var key = GuidanceModes.Key(modes.Select(m => m.Id));
        var ask = string.IsNullOrWhiteSpace(h.AskText) ? null : h.AskText.Trim();

        Anchor? anchor;
        lock (g.Sync)
        {
            anchor = g.Anchors.Values.FirstOrDefault(a => a.ParentPassageId == h.PassageId
                && a.StartBlock == h.StartBlock && a.StartOffset == h.StartOffset
                && a.EndBlock == h.EndBlock && a.EndOffset == h.EndOffset);
        }

        if (anchor is not null)
        {
            // Same span again: reopen it; a different mode adds a tab rather than a sibling card.
            anchor.Collapsed = false;
            var existing = ask is null
                ? g.TabsOf(anchor.Id).FirstOrDefault(t => t.ModeIds == key && string.IsNullOrEmpty(t.AskText))
                : null; // a typed question is always a fresh tab
            if (existing is not null)
            {
                anchor.ActivePassageId = existing.Id;
                await store.SaveAsync(anchor);
                g.Notify();
                return new HighlightResult(anchor.Id, existing.Id, false, false);
            }
            var tab = await AddTabCoreAsync(g, anchor, modes, ask);
            return new HighlightResult(anchor.Id, tab.Id, true, false);
        }

        anchor = new Anchor
        {
            TurnId = parent.TurnId,
            ParentPassageId = parent.Id,
            Text = text,
            Context = string.IsNullOrWhiteSpace(h.Context) ? $"⟦{text}⟧" : h.Context.Trim(),
            StartBlock = h.StartBlock, StartOffset = h.StartOffset,
            EndBlock = h.EndBlock, EndOffset = h.EndOffset,
        };
        lock (g.Sync) g.Anchors[anchor.Id] = anchor;
        await store.AddAsync(anchor);
        var first = await AddTabCoreAsync(g, anchor, modes, ask);
        return new HighlightResult(anchor.Id, first.Id, true, true);
    }

    public Task<Passage> AddTabAsync(SessionGraph g, Anchor anchor, IReadOnlyList<GuidanceMode> modes) => AddTabCoreAsync(g, anchor, modes, null);

    public Task<Passage> AskAboutAsync(SessionGraph g, Anchor anchor, string question) =>
        AddTabCoreAsync(g, anchor, [], question.Trim());

    private async Task<Passage> AddTabCoreAsync(SessionGraph g, Anchor anchor, IReadOnlyList<GuidanceMode> modes, string? ask)
    {
        var p = new Passage
        {
            TurnId = anchor.TurnId,
            AnchorId = anchor.Id,
            Kind = PassageKind.Expansion,
            ModeIds = GuidanceModes.Key(modes.Select(m => m.Id)),
            ModeLabel = modes.Count > 0 ? GuidanceModes.Label(modes) : null,
            ModeGlyph = modes.Count > 0 ? GuidanceModes.Glyph(modes) : null,
            AskText = ask,
            Model = settings.Current.ExpansionModel,
        };
        lock (g.Sync)
        {
            g.Passages[p.Id] = p;
            anchor.ActivePassageId = p.Id;
            anchor.Collapsed = false;
            g.Session.UpdatedUtc = DateTime.UtcNow;
        }
        await store.AddAsync(p);
        await store.SaveAsync(anchor);
        g.Notify();
        Start(p.Id, ct => RunExpansionAsync(g, anchor, p, ct));
        return p;
    }

    public async Task RetryAsync(SessionGraph g, Passage p)
    {
        Stop(p.Id);
        await RemoveChildrenAsync(g, p.Id);
        p.Markdown = "";
        p.Error = null;
        p.Gist = null;
        p.Status = PassageStatus.Queued;
        await store.SaveAsync(p);
        g.Notify();

        if (p.AnchorId is Guid aid && g.Anchors.TryGetValue(aid, out var anchor))
        {
            p.Model = settings.Current.ExpansionModel;
            Start(p.Id, ct => RunExpansionAsync(g, anchor, p, ct));
        }
        else if (p.Kind == PassageKind.Refold && g.Turns.FirstOrDefault(t => t.RefoldPassageId == p.Id) is { } rt)
        {
            Start(p.Id, ct => RunRefoldAsync(g, rt, p, ct));
        }
        else if (g.Turns.FirstOrDefault(t => t.AnswerPassageId == p.Id) is { } turn)
        {
            Start(p.Id, ct => RunRootAsync(g, turn, p, ct));
        }
    }

    /// <summary>The repos a run may read now: the chat's chips, minus any that are no longer available.</summary>
    private List<RepoRef> PinnedRepos(SessionGraph g) =>
        RepoRef.Read(g.Session.CodeReposJson).Where(repoCatalog.IsAvailable).ToList();

    private async Task RunExpansionAsync(SessionGraph g, Anchor anchor, Passage p, CancellationToken ct)
    {
        await glossary.AllAsync();
        p.Status = PassageStatus.Queued;
        g.Notify();
        IDisposable slot;
        try
        {
            slot = await _expansionSlots.AcquireAsync(ct);
        }
        catch (OperationCanceledException)
        {
            p.Status = PassageStatus.Cancelled;
            if (g.Passages.ContainsKey(p.Id)) await store.SaveAsync(p);
            g.Notify();
            return;
        }
        using var _ = slot;

        var s = settings.Current;
        var modes = GuidanceModes.Resolve(s.Modes, GuidanceModes.SplitKey(p.ModeIds));
        var repos = PinnedRepos(g);
        var req = new ClaudeRequest
        {
            Purpose = "expand",
            Model = s.ExpansionModel,
            Effort = s.ExpansionEffort,
            SystemPrompt = Prompts.ExpansionSystem(modes, p.AskText, profile.Read(), glossary.KnownForPrompt(), s.Theme),
            Prompt = Prompts.ExpansionUserMessage(g, anchor, p.AskText, repos),
            CodeRepos = repos,
        };
        var r = await StreamIntoAsync(g, p, req, ct);
        if (r is null || p.Status != PassageStatus.Done) return;

        var gist = Prompts.GistComment().Match(r.Text);
        if (gist.Success)
        {
            p.Gist = gist.Groups["g"].Value.Trim();
            await store.SaveAsync(p);
            if (string.IsNullOrEmpty(p.AskText) && modes.All(m => m.AddToGlossary))
                await glossary.RecordAsync(anchor.Text, p.Gist, g.Session.Id, anchor.Id);
        }
    }

    // ================================================================ re-fold & quiz

    public async Task RefoldAsync(SessionGraph g, Turn turn)
    {
        if (turn.RefoldPassageId is Guid old)
        {
            Stop(old);
            var (a, ps) = g.RemovePassageTree(old);
            await store.DeleteNodesAsync(a, ps);
        }
        var p = new Passage { TurnId = turn.Id, Kind = PassageKind.Refold, Model = g.Session.RootModel };
        lock (g.Sync)
        {
            g.Passages[p.Id] = p;
            turn.RefoldPassageId = p.Id;
            turn.ShowRefold = true;
        }
        await store.AddAsync(p);
        await store.SaveAsync(turn);
        g.Notify();
        Start(p.Id, ct => RunRefoldAsync(g, turn, p, ct));
    }

    private async Task RunRefoldAsync(SessionGraph g, Turn turn, Passage p, CancellationToken ct)
    {
        await glossary.AllAsync();
        await StreamIntoAsync(g, p, new ClaudeRequest
        {
            Purpose = "refold",
            Model = g.Session.RootModel,
            Effort = g.Session.RootEffort,
            SystemPrompt = Prompts.RefoldSystem(profile.Read(), glossary.KnownForPrompt(), settings.Current.Theme),
            Prompt = Prompts.RefoldUser(g, turn),
        }, ct);
    }

    public bool IsQuizzing(Turn t) => _jobs.ContainsKey(t.Id);

    /// <summary>Starts a fresh quiz of the given style on this turn (replacing any earlier one). Returns an error, or null.</summary>
    public Task<string?> QuizAsync(SessionGraph g, Turn turn, QuizStyle style) => QuizJobAsync(g, turn, async ct =>
    {
        var s = settings.Current;
        switch (style)
        {
            case QuizStyle.MultipleChoice:
            {
                var r = await QuizCallAsync(g, Prompts.QuizHtmlSystem(s.Theme), Prompts.QuizUser(g, turn), ct);
                if (r.IsError) return r.Error;
                var html = Prompts.StripFence(r.Text);
                if (!html.Contains('<')) return "The quiz came back in an unexpected format — try again.";
                new QuizState { Style = style, Html = html }.WriteTo(turn);
                return null;
            }
            case QuizStyle.ExplainBack:
            {
                var r = await QuizCallAsync(g, Prompts.QuizChatSystem(profile.Read()), Prompts.QuizChatUser(g, turn, []), ct);
                if (r.IsError) return r.Error;
                var (text, solid) = Prompts.ParseTutor(r.Text);
                new QuizState { Style = style, Chat = [new QuizMessage("tutor", text)], Solid = solid }.WriteTo(turn);
                return null;
            }
            default:
            {
                var r = await QuizCallAsync(g, Prompts.QuizSystem, Prompts.QuizUser(g, turn), ct);
                if (r.IsError) return r.Error;
                var json = JsonArray().Match(r.Text);
                if (!json.Success) return "The quiz came back in an unexpected format — try again.";
                var items = JsonSerializer.Deserialize<List<QuizItem>>(json.Value, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                if (items is not { Count: > 0 }) return "The quiz came back empty — try again.";
                new QuizState { Style = QuizStyle.Flashcards, Cards = items }.WriteTo(turn);
                return null;
            }
        }
    });

    /// <summary>Explain-it-back: the learner's next message, and the tutor's reply to it.</summary>
    public Task<string?> QuizReplyAsync(SessionGraph g, Turn turn, string message) => QuizJobAsync(g, turn, async ct =>
    {
        message = message.Trim();
        if (message.Length == 0) return null;
        if (QuizState.Read(turn) is not { Style: QuizStyle.ExplainBack, Chat: { } chat } state) return "Start an explain-it-back quiz first.";
        chat.Add(new QuizMessage("you", message));
        state.WriteTo(turn);
        g.Notify(); // show their message straight away
        var r = await QuizCallAsync(g, Prompts.QuizChatSystem(profile.Read()), Prompts.QuizChatUser(g, turn, chat), ct);
        if (r.IsError) return r.Error;
        var (text, solid) = Prompts.ParseTutor(r.Text);
        chat.Add(new QuizMessage("tutor", text));
        state.Solid |= solid;
        state.WriteTo(turn);
        return null;
    });

    private async Task<ClaudeRunResult> QuizCallAsync(SessionGraph g, string system, string prompt, CancellationToken ct)
    {
        var r = await cli.RunAsync(new ClaudeRequest
        {
            Purpose = "quiz",
            Model = settings.Current.ExpansionModel,
            Effort = settings.Current.ExpansionEffort,
            SystemPrompt = system,
            Prompt = prompt,
        }, null, ct);
        lock (g.Sync) AddUsage(g, r, countInRound: true);
        return r;
    }

    private async Task<string?> QuizJobAsync(SessionGraph g, Turn turn, Func<CancellationToken, Task<string?>> work)
    {
        var cts = new CancellationTokenSource();
        if (!_jobs.TryAdd(turn.Id, cts)) return null;
        g.Notify();
        try
        {
            var error = await work(cts.Token);
            await store.SaveAsync(turn);
            await store.SaveAsync(g.Session);
            return error;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex) { return ex.Message; }
        finally
        {
            _jobs.TryRemove(turn.Id, out _);
            g.Notify();
        }
    }

    /// <summary>The turn's flashcards, if its quiz is (or was stored as) flashcards. Used by export.</summary>
    public static List<QuizItem> ReadQuiz(Turn t) => QuizState.Read(t)?.Cards ?? [];

    // ================================================================ tree editing

    /// <summary>Undo an accidental highlight: removes the just-created tab, or the whole anchor if it was its only tab.</summary>
    public async Task CancelRecentAsync(SessionGraph g, Guid passageId)
    {
        if (!g.Passages.TryGetValue(passageId, out var p) || p.AnchorId is not Guid aid) return;
        if (g.TabsOf(aid).Count <= 1) await RemoveAnchorAsync(g, aid);
        else await RemoveTabAsync(g, passageId);
    }

    // Removal order matters for responsiveness: drop nodes from the in-memory tree and repaint
    // first, then stop the runs and delete from the database.

    public async Task RemoveAnchorAsync(SessionGraph g, Guid anchorId)
    {
        var (a, p) = g.RemoveAnchorTree(anchorId);
        g.Notify();
        foreach (var id in p) Stop(id);
        await store.DeleteNodesAsync(a, p);
    }

    public async Task RemoveTabAsync(SessionGraph g, Guid passageId)
    {
        if (!g.Passages.TryGetValue(passageId, out var tab) || tab.AnchorId is not Guid aid) return;
        var (a, p) = g.RemovePassageTree(passageId);
        var removeAnchor = false;
        if (g.Anchors.TryGetValue(aid, out var anchor))
        {
            if (anchor.ActivePassageId == passageId) anchor.ActivePassageId = g.TabsOf(aid).LastOrDefault()?.Id;
            removeAnchor = anchor.ActivePassageId is null;
        }
        g.Notify();
        foreach (var id in p) Stop(id);
        await store.DeleteNodesAsync(a, p);
        if (removeAnchor) await RemoveAnchorAsync(g, aid);
        else if (anchor is not null) await store.SaveAsync(anchor);
    }

    private async Task RemoveChildrenAsync(SessionGraph g, Guid passageId)
    {
        foreach (var child in g.AnchorsOf(passageId))
            await RemoveAnchorAsync(g, child.Id);
    }

    public async Task SaveAnchorAsync(SessionGraph g, Anchor a)
    {
        await store.SaveAsync(a);
        g.Notify();
    }

    public async Task SaveTurnAsync(SessionGraph g, Turn t)
    {
        await store.SaveAsync(t);
        g.Notify();
    }

    // ================================================================ plumbing

    public void Stop(Guid passageId)
    {
        if (_jobs.TryRemove(passageId, out var cts))
        {
            try { cts.Cancel(); } catch { /* disposed */ }
        }
    }

    public void StopAll(SessionGraph g)
    {
        foreach (var p in g.Passages.Values.Where(p => p.IsBusy)) Stop(p.Id);
    }

    /// <summary>
    /// Graceful shutdown (service stop): cancels every run, which kills its Claude process and saves
    /// its passage as stopped, and waits a little for that to finish.
    /// </summary>
    public async Task ShutdownAsync(TimeSpan timeout)
    {
        foreach (var id in _jobs.Keys.ToList()) Stop(id);
        var pending = _running.Keys.ToList();
        if (pending.Count == 0) return;
        log.LogInformation("Stopping {Count} running Claude job(s)…", pending.Count);
        await Task.WhenAny(Task.WhenAll(pending), Task.Delay(timeout));
    }

    private void Start(Guid passageId, Func<CancellationToken, Task> work)
    {
        var cts = new CancellationTokenSource();
        _jobs[passageId] = cts;
        Task task = null!;
        task = Task.Run(async () =>
        {
            try { await work(cts.Token); }
            catch (OperationCanceledException) { /* handled by StreamIntoAsync */ }
            catch (Exception ex) { log.LogError(ex, "Job {Id} crashed", passageId); }
            finally
            {
                if (_jobs.TryGetValue(passageId, out var current) && current == cts) _jobs.TryRemove(passageId, out _);
                cts.Dispose();
                _running.TryRemove(task, out _);
            }
        });
        _running[task] = 0;
    }

    /// <summary>Streams a run into a passage, then finalizes status, usage and persistence.</summary>
    private async Task<ClaudeRunResult?> StreamIntoAsync(SessionGraph g, Passage p, ClaudeRequest req, CancellationToken ct)
    {
        var sb = new StringBuilder();
        p.Status = PassageStatus.Streaming;
        p.Markdown = "";
        p.Error = null;
        p.Model = req.Model;
        p.Thinking = false;
        p.Activity = null;
        g.Notify();

        ClaudeRunResult r;
        try
        {
            r = await cli.RunAsync(req, ev =>
            {
                switch (ev)
                {
                    case TextDelta d:
                        sb.Append(d.Text);
                        p.Markdown = sb.ToString();
                        p.Thinking = false;
                        p.Activity = null;
                        break;
                    case ThinkingStarted:
                        p.Thinking = true;
                        break;
                    case ToolActivity t:
                        p.Activity = DescribeTool(t);
                        break;
                }
                g.Notify();
            }, ct);
        }
        catch (OperationCanceledException)
        {
            p.Status = PassageStatus.Cancelled;
            p.Activity = null;
            p.Thinking = false;
            if (g.Passages.ContainsKey(p.Id)) await store.SaveAsync(p);
            g.Notify();
            return null;
        }

        p.Thinking = false;
        p.Activity = null;
        if (r.IsError)
        {
            p.Status = PassageStatus.Error;
            p.Error = r.Error;
            if (r.Text.Length > 0) p.Markdown = r.Text;
        }
        else
        {
            p.Status = PassageStatus.Done;
            p.Markdown = r.Text.Length > 0 ? r.Text : sb.ToString();
        }
        p.WeightedTokens = r.WeightedTokens;
        lock (g.Sync) AddUsage(g, r, countInRound: true);

        // The passage may have been deleted (e.g. cancelled highlight) while streaming.
        if (g.Passages.ContainsKey(p.Id)) await store.SaveAsync(p);
        await store.SaveAsync(g.Session);
        g.Notify();
        return r;
    }

    private static void AddUsage(SessionGraph g, ClaudeRunResult r, bool countInRound)
    {
        g.Session.WeightedTokens += r.WeightedTokens;
        if (countInRound) g.Session.RoundTokens += r.WeightedTokens;
        g.Session.UpdatedUtc = DateTime.UtcNow;
    }

    private static string DescribeTool(ToolActivity t)
    {
        var detail = t.Detail is { Length: > 0 } d ? $" “{Prompts.Truncate(d, 60)}”" : "";
        var name = t.Name.Contains("__") ? t.Name[(t.Name.LastIndexOf("__", StringComparison.Ordinal) + 2)..] : t.Name;
        return name switch
        {
            "search_library" => $"Searching your library for{detail}",
            "read_document" => "Reading a document from your library",
            "list_documents" => "Browsing your library",
            "library_overview" => "Surveying your library",
            CodeTools.ListName => "Looking through the repo",
            CodeTools.SearchName => $"Searching the code for{detail}",
            CodeTools.ReadName => $"Reading{detail}",
            "save_note" => $"Saving a note{detail}",
            "WebSearch" or "web_search" => $"Searching the web for{detail}",
            "WebFetch" or "web_fetch" => $"Reading{detail}",
            _ => $"Using {name}{detail}",
        };
    }

    [GeneratedRegex(@"\[[\s\S]*\]")]
    private static partial Regex JsonArray();
}

/// <summary>A concurrency gate whose limit can change at runtime (read from settings on each acquire).</summary>
public sealed class SlotGate(Func<int> limit)
{
    private int _active;
    private readonly Lock _lock = new();
    private readonly LinkedList<TaskCompletionSource> _waiters = new();

    public async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        while (true)
        {
            TaskCompletionSource tcs;
            lock (_lock)
            {
                if (_active < Math.Max(1, limit()))
                {
                    _active++;
                    return new Releaser(this);
                }
                tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.AddLast(tcs);
            }
            await using (ct.Register(() => tcs.TrySetCanceled()))
                await tcs.Task;
        }
    }

    private void Release()
    {
        lock (_lock)
        {
            _active--;
            while (_waiters.First is { } first)
            {
                _waiters.RemoveFirst();
                if (first.Value.TrySetResult()) break;
            }
        }
    }

    private sealed class Releaser(SlotGate gate) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) gate.Release();
        }
    }
}

using System.ComponentModel.DataAnnotations.Schema;
using MatryoshkaMind.Core;

namespace MatryoshkaMind.Data;

// The explanation tree is modelled as alternating layers:
//
//   Turn ─ Passage (root answer)
//            └─ Anchor (a highlighted span inside that passage)
//                 ├─ Passage (tab: Explain)      ← each tab is its own passage...
//                 │    └─ Anchor ─ Passage ...   ← ...which can be highlighted in turn
//                 └─ Passage (tab: Example)
//
// Flat tables keyed by Guid keep persistence trivial; SessionGraph rebuilds the tree in memory.

public sealed class Session
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "New session";
    public bool TitleIsAuto { get; set; } = true;
    public bool Pinned { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    public string RootModel { get; set; } = "";
    public string RootEffort { get; set; } = "";

    /// <summary>JSON array of {Name,Path}: repos pinned to this chat, until the user closes their chips.</summary>
    public string? CodeReposJson { get; set; }

    // usage, mirroring the terminal status line
    public double WeightedTokens { get; set; }
    public double RoundTokens { get; set; }
    public long LastContextTokens { get; set; }
    public long ContextWindow { get; set; }
}

public sealed class Turn
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SessionId { get; set; }
    public int Ordinal { get; set; }
    public string Question { get; set; } = "";
    /// <summary>JSON array of {id,name} library documents the user @-mentioned.</summary>
    public string? DocRefsJson { get; set; }
    /// <summary>JSON array of {Name,Path}: the pinned repos this answer could read.</summary>
    public string? CodeReposJson { get; set; }
    public Guid AnswerPassageId { get; set; }
    public Guid? RefoldPassageId { get; set; }
    public bool ShowRefold { get; set; }
    public string? QuizJson { get; set; }
    /// <summary>
    /// The Claude Code conversation as it stood after this turn's answer (a saved snapshot). The next question
    /// resumes a fork of it, so everything read or worked out stays in context; regenerating or editing a later
    /// turn forks from here again.
    /// </summary>
    public string? ClaudeSessionId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public enum PassageKind { Answer, Expansion, Refold }

public enum PassageStatus { Queued, Streaming, Done, Error, Cancelled, Interrupted }

public sealed class Passage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TurnId { get; set; }
    /// <summary>Null for root answers / re-folds; otherwise the anchor this passage is a tab of.</summary>
    public Guid? AnchorId { get; set; }
    public PassageKind Kind { get; set; }
    /// <summary>Canonical comma-separated guidance-mode ids ("" = plain Explain). See <see cref="GuidanceModes.Key"/>.</summary>
    public string ModeIds { get; set; } = "";
    /// <summary>Label and glyph as they were when the tab was made, so renaming or deleting a mode never orphans it.</summary>
    public string? ModeLabel { get; set; }
    public string? ModeGlyph { get; set; }
    /// <summary>Free-form "ask about this" question, when the tab came from the ask box.</summary>
    public string? AskText { get; set; }
    public string Markdown { get; set; } = "";
    public PassageStatus Status { get; set; } = PassageStatus.Queued;
    public string? Error { get; set; }
    public string? Model { get; set; }
    /// <summary>One-line definition the expansion emits for the glossary / orchestrator digest.</summary>
    public string? Gist { get; set; }
    public double WeightedTokens { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    // live-only state
    [NotMapped] public string? Activity { get; set; }
    [NotMapped] public bool Thinking { get; set; }

    [NotMapped] public bool IsBusy => Status is PassageStatus.Queued or PassageStatus.Streaming;

    [NotMapped] public bool IsPlainExplain => ModeIds.Length == 0 && string.IsNullOrEmpty(AskText);

    public string TabLabel => AskText is { Length: > 0 } ask
        ? "“" + (ask.Length > 28 ? ask[..28] + "…" : ask) + "”" + (ModeIds.Length > 0 ? " · " + (ModeLabel ?? ModeIds) : "")
        : ModeLabel ?? GuidanceModes.ExplainLabel;

    public string TabGlyph => AskText is { Length: > 0 } ? "?" : ModeGlyph ?? GuidanceModes.ExplainGlyph;
}

public sealed class Anchor
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TurnId { get; set; }
    public Guid ParentPassageId { get; set; }
    public string Text { get; set; } = "";
    /// <summary>The sentence(s) around the highlight, with the phrase marked ⟦like this⟧.</summary>
    public string Context { get; set; } = "";
    public int StartBlock { get; set; }
    public int StartOffset { get; set; }
    public int EndBlock { get; set; }
    public int EndOffset { get; set; }
    public bool Collapsed { get; set; }
    public bool Understood { get; set; }
    public Guid? ActivePassageId { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed class GlossaryTerm
{
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>Lower-cased, whitespace-normalised term used for matching.</summary>
    public string Key { get; set; } = "";
    public string Term { get; set; } = "";
    public string Gist { get; set; } = "";
    public Guid? SessionId { get; set; }
    public Guid? AnchorId { get; set; }
    public int Lookups { get; set; } = 1;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>Files the agent created inside a library folder. Only these may ever be overwritten.</summary>
public sealed class AgentFile
{
    public string Path { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

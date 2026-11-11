using System.Security.Cryptography;

namespace MatryoshkaMind.Core;

/// <summary>
/// A highlight mode: a snippet of guidance added to the unpacker's instructions, plus how it's shown and
/// triggered. Built-in modes can be edited (and reset); custom ones can be added and deleted. Holding several
/// modes' keys at once combines their guidance.
///
/// "Explain" (no key held) isn't a mode: it's the unpacker's base instructions alone. "Ask anything" is a
/// built-in mode with special behaviour: instead of fixed guidance it prompts for the user's own question.
/// </summary>
public sealed class GuidanceMode
{
    /// <summary>Stable identifier stored on passages ("brief", or "c-1a2b3c" for custom modes).</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Glyph { get; set; } = "✦";
    /// <summary>One-line description for menus and the cursor tooltip.</summary>
    public string Description { get; set; } = "";
    /// <summary>The instruction text sent to the unpacker when this mode is active.</summary>
    public string Guidance { get; set; } = "";
    /// <summary>Key chord that picks this mode (never set for Ask, which is Esc while highlighting), e.g. "Shift", "Control+Shift", "KeyE"; empty = unbound.</summary>
    public string Hotkey { get; set; } = "";
    /// <summary>Whether a short phrase unpacked in this mode is added to the personal glossary.</summary>
    public bool AddToGlossary { get; set; } = true;
    public bool Enabled { get; set; } = true;

    public bool IsBuiltIn => GuidanceModes.Defaults.Any(d => d.Id == Id);
    public bool IsAsk => Id == GuidanceModes.AskId;

    public GuidanceMode Clone() => (GuidanceMode)MemberwiseClone();
}

public static class GuidanceModes
{
    public const string AskId = "ask";
    public const int MaxGuidanceLength = 1500;

    public const string ExplainLabel = "Explain";
    public const string ExplainGlyph = "◉";
    public const string ExplainDescription = "Unpack into simpler, more fundamental terms";

    /// <summary>The out-of-the-box modes, in their default order (which is also the order guidance is combined in).</summary>
    public static IReadOnlyList<GuidanceMode> Defaults { get; } =
    [
        new()
        {
            Id = "illustrate", Name = "Picture", Glyph = "✎", Hotkey = "Shift",
            Description = "Draw it — produce an illustration",
            Guidance = "An illustration is REQUIRED. Make the picture carry the explanation; keep surrounding text to a sentence or two of caption.",
        },
        new()
        {
            Id = "brief", Name = "Brief", Glyph = "✂", Hotkey = "Control",
            Description = "Just the gist — a quick definition",
            Guidance = "The user just wants the gist — a plain definition in 1–2 sentences (≤ 45 words). No deep dive, no caveats.",
        },
        new()
        {
            Id = "example", Name = "Example", Glyph = "◆", Hotkey = "Alt",
            Description = "A concrete toy example",
            Guidance = "Lead with one concrete toy example that makes it click — small numbers, everyday objects, or a tiny scenario. Then, in a sentence or two, map the example back to the phrase.",
        },
        new()
        {
            Id = "analogy", Name = "Analogy", Glyph = "≈", Hotkey = "KeyA",
            Description = "An everyday analogy — and where it breaks",
            Guidance = "Explain the highlighted phrase through one vivid everyday analogy (kitchens, traffic, sports, households, money). State the analogy first, then say exactly where it holds and where it breaks down. 1–2 short paragraphs.",
        },
        new()
        {
            Id = "myterms", Name = "My terms", Glyph = "⌂", Hotkey = "KeyI",
            Description = "Compared with things from your own field",
            Guidance = "Explain it through an analogy or comparison drawn from the user's own field, systems and tools, as described in <about_the_user>. Map the parts explicitly (\"X here is like Y in your work\"), then say where the comparison stops holding. If there's no profile, use the closest comparison a working software professional would recognise.",
        },
        new()
        {
            Id = "restate", Name = "Restate", Glyph = "↻", Hotkey = "Control+Shift", AddToGlossary = false,
            Description = "Say it again in fewer / different words",
            Guidance = "Say the highlighted part again in fewer, different, plainer words — a fresh paraphrase, as if to a friend. Add nothing new unless required for clarity.",
        },
        new()
        {
            Id = "steps", Name = "Step by step", Glyph = "①", Hotkey = "KeyS",
            Description = "The mechanism, one step at a time",
            Guidance = "Explain the mechanism as a short numbered sequence of what actually happens, in order (3–7 steps, one line each), from trigger to result. Name the moving parts plainly. Add one sentence after the list only if the overall effect isn't obvious from the steps.",
        },
        new()
        {
            Id = "notation", Name = "Notation", Glyph = "∑", Hotkey = "KeyO", AddToGlossary = false,
            Description = "Decode symbols and notation in plain words",
            Guidance = "Decode the notation in the highlighted text symbol by symbol (token by token for code): for each symbol, letter, operator, subscript or keyword, say in plain words what it stands for here, in reading order, as a compact list. Then give one sentence reading the whole expression aloud as plain English. Don't derive or prove anything.",
        },
        new()
        {
            Id = "code", Name = "In code", Glyph = "</>", Hotkey = "KeyC",
            Description = "A minimal code example in your stack",
            Guidance = "Make it concrete with a minimal code snippet (at most ~20 lines) in the user's main language (from <about_the_user>; C# if unknown, or SQL where data is the point) that demonstrates the idea, followed by 1–3 sentences pointing at the lines that matter. Prefer a realistic, runnable toy over pseudo-code; no boilerplate.",
        },
        new()
        {
            Id = "prereqs", Name = "Prerequisites", Glyph = "↳", Hotkey = "KeyP",
            Description = "What you need to know first",
            Guidance = "List the 2–4 ideas someone must understand first to grasp this, ordered from most fundamental, each as **name** — a one-line plain explanation. Name each concept plainly so it can be highlighted and unpacked on its own. Finish with one sentence on how those pieces combine into the highlighted idea; don't otherwise explain it.",
        },
        new()
        {
            Id = "bigpicture", Name = "Big picture", Glyph = "◎", Hotkey = "KeyZ",
            Description = "Zoom out — where this fits",
            Guidance = "Zoom out instead of in: say where this sits in its larger field — what it is a part or kind of, what problem area it belongs to — and name the 2–4 neighbouring ideas it's usually discussed alongside, one line each on how they relate. Don't go deeper into the phrase itself.",
        },
        new()
        {
            Id = "contrast", Name = "Contrast", Glyph = "⇄", Hotkey = "KeyV",
            Description = "Versus what it's most often confused with",
            Guidance = "Contrast it with the one thing it's most often confused with or compared to (name it). Give the single most important difference first, then 2–3 sharper differences (a small two-column table is fine), and finish with a one-line rule of thumb for telling them apart or choosing between them.",
        },
        new()
        {
            Id = "why", Name = "Why it matters", Glyph = "★", Hotkey = "KeyH",
            Description = "The problem it solves — why it exists",
            Guidance = "Explain why this exists and why it matters: the problem it solves, what people did (or what goes wrong) without it, and when it's worth caring about in practice. Keep 'what it is' to a single clause; spend the words on 'why'.",
        },
        new()
        {
            Id = "etymology", Name = "Origin", Glyph = "❦", Hotkey = "KeyE",
            Description = "Why is it called this? — word / name origin",
            Guidance = "Explain why it's called this — the origin of the word or phrase: its roots (language, morphemes, literal meaning), who coined it and when if known, and how the name connects to what it means now. If it's an acronym or initialism, expand it and explain each part; if it's named after a person or place, say who/what and why. 1–2 short paragraphs. If the origin is uncertain, say so rather than inventing one.",
        },
        new()
        {
            Id = "pitfalls", Name = "Pitfalls", Glyph = "⚠", Hotkey = "KeyG",
            Description = "Common misconceptions and traps",
            Guidance = "Name the 2–4 most common misconceptions, wrong intuitions or traps about this. For each: the mistaken belief in bold, then why it's wrong and what's actually true. Lead with the one that trips people up most.",
        },
        new()
        {
            Id = "precise", Name = "Precise", Glyph = "≡", Hotkey = "KeyR",
            Description = "The rigorous, specialist definition",
            Guidance = "Give the precise, rigorous version: the exact definition as a specialist would state it, including the conditions, assumptions and edge cases the simplified version glosses over. Use correct terminology (and standard notation, if any), then add one plain sentence translating it. Skip motivation.",
        },
        new()
        {
            Id = AskId, Name = "Ask", Glyph = "?", AddToGlossary = false,
            Description = "Ask anything — type your own question about it",
            Guidance = "",
        },
    ];

    /// <summary>
    /// Keys no mode may use, and why. Enter sends the question box. Two-step picks modes with Ctrl + key, and the
    /// browser keeps a few Ctrl combinations for itself — the page never even sees them.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> ReservedKeys = new Dictionary<string, string>
    {
        ["Enter"] = "Enter is reserved: it sends the question (or unpacks).",
        ["NumpadEnter"] = "Enter is reserved: it sends the question (or unpacks).",
        ["KeyW"] = BrowserKeeps("W", "closes the tab"),
        ["KeyT"] = BrowserKeeps("T", "opens a new tab"),
        ["KeyN"] = BrowserKeeps("N", "opens a new window"),
        ["Tab"] = BrowserKeeps("Tab", "switches tabs"),
    };

    private static string BrowserKeeps(string key, string what) =>
        $"{key} can't be a mode key: two-step picks modes with Ctrl + key, and the browser keeps Ctrl+{key} for itself " +
        $"(it {what}) — the page never sees it. Pick another key.";

    /// <summary>Why this binding can't be used, or null if it can.</summary>
    public static string? ReservedReason(string? hotkey) =>
        string.IsNullOrEmpty(hotkey) ? null
            : hotkey.Split('+').Select(k => ReservedKeys.GetValueOrDefault(k)).FirstOrDefault(r => r is not null);

    public static bool UsesReservedKey(string? hotkey) => ReservedReason(hotkey) is not null;

    /// <summary>Why this binding can't be used in two-step (where Ctrl on its own opens the mode list), or null.</summary>
    public static string? TwoStepReason(string? hotkey) =>
        hotkey == "Control" ? "Ctrl on its own can't be a mode key in two-step: holding it opens the mode list. Pick a letter (you'll press Ctrl + it)." : null;

    public static List<GuidanceMode> CloneDefaults() => Defaults.Select(d => d.Clone()).ToList();

    public static GuidanceMode? Default(string id) => Defaults.FirstOrDefault(d => d.Id == id);

    public static string NewId() => "c-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant();

    /// <summary>Canonical, order-independent key for a set of mode ids (how tabs are matched).</summary>
    public static string Key(IEnumerable<string> ids) =>
        string.Join(",", ids.Where(i => i.Length > 0 && i != AskId).Distinct().Order(StringComparer.Ordinal));

    public static string[] SplitKey(string? key) =>
        string.IsNullOrEmpty(key) ? [] : key.Split(',', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The enabled modes for these ids, in the user's configured order. Unknown or disabled ids are skipped.</summary>
    public static List<GuidanceMode> Resolve(IEnumerable<GuidanceMode> configured, IEnumerable<string> ids)
    {
        var wanted = ids.ToHashSet();
        return configured.Where(m => wanted.Contains(m.Id) && m.Enabled && !m.IsAsk).ToList();
    }

    public static string Label(IReadOnlyList<GuidanceMode> modes) =>
        modes.Count == 0 ? ExplainLabel : string.Join(" + ", modes.Select(m => m.Name));

    public static string Glyph(IReadOnlyList<GuidanceMode> modes) =>
        modes.Count switch { 0 => ExplainGlyph, 1 => modes[0].Glyph, _ => "✦" };
}

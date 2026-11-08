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
    /// <summary>Key chord held while releasing a highlight, e.g. "Shift", "Control+Shift", "KeyE"; empty = unbound.</summary>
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
            Id = "restate", Name = "Restate", Glyph = "↻", Hotkey = "Control+Shift", AddToGlossary = false,
            Description = "Say it again in fewer / different words",
            Guidance = "Say the highlighted part again in fewer, different, plainer words — a fresh paraphrase, as if to a friend. Add nothing new unless required for clarity.",
        },
        new()
        {
            Id = "etymology", Name = "Origin", Glyph = "❦", Hotkey = "KeyE",
            Description = "Why is it called this? — word / name origin",
            Guidance = "Explain why it's called this — the origin of the word or phrase: its roots (language, morphemes, literal meaning), who coined it and when if known, and how the name connects to what it means now. If it's an acronym or initialism, expand it and explain each part; if it's named after a person or place, say who/what and why. 1–2 short paragraphs. If the origin is uncertain, say so rather than inventing one.",
        },
        new()
        {
            Id = AskId, Name = "Ask", Glyph = "?", Hotkey = "KeyQ", AddToGlossary = false,
            Description = "Ask anything — type your own question about it",
            Guidance = "",
        },
    ];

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

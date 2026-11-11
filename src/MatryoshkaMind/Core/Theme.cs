using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MatryoshkaMind.Core;

/// <summary>
/// The ten key colours of a theme. Everything else (raised surfaces, borders, faint text, gold-leaf
/// gradients, highlight tints, the folk pattern) is derived from these, so any palette stays coherent.
/// Accent property names are historical (from the default theme); their roles are what matter.
/// </summary>
public sealed partial class ThemePalette
{
    public string Name { get; set; } = "Custom";
    public string Bg { get; set; } = "#120a10";
    public string Surface { get; set; } = "#1d111d";
    public string Text { get; set; } = "#f3e6d8";
    public string Muted { get; set; } = "#bba6aa";
    public string Vermilion { get; set; } = "#e8463a";
    public string Gold { get; set; } = "#e9b44c";
    public string Teal { get; set; } = "#2fb5a8";
    public string Rose { get; set; } = "#e86fa0";
    public string Cobalt { get; set; } = "#6f9bff";
    public string Jade { get; set; } = "#7fd18b";
    /// <summary>Film-grain strength, 0–0.15 (the overlay is drawn at 4× this opacity).</summary>
    public double Grain { get; set; } = 0.045;
    /// <summary>Whether the grain re-jitters like projected film, or stays still as plain texture.</summary>
    public bool GrainMotion { get; set; } = true;
    /// <summary>Faint repeating pattern on the background.</summary>
    public bool Pattern { get; set; } = true;
    /// <summary>Which background pattern (an id from <see cref="BackgroundPatterns.All"/>).</summary>
    public string PatternStyle { get; set; } = BackgroundPatterns.DefaultId;
    /// <summary>Background pattern opacity, 0–0.3.</summary>
    public double PatternOpacity { get; set; } = BackgroundPatterns.DefaultOpacity;

    public ThemePalette Clone() => (ThemePalette)MemberwiseClone();

    /// <summary>Colour slots shown in the editor, in order: (key, label, role description).</summary>
    public static readonly (string Key, string Label, string Role)[] Slots =
    [
        (nameof(Bg), "Background", "the lacquer behind everything"),
        (nameof(Surface), "Panels & cards", "cards, menus, panels (raised variants are derived)"),
        (nameof(Text), "Text", "main reading colour"),
        (nameof(Muted), "Secondary text", "captions, hints, quiet UI (faint text is derived)"),
        (nameof(Vermilion), "Accent 1 · primary", "buttons, send, questions, depth-1 dolls"),
        (nameof(Gold), "Accent 2 · gilt", "gold-leaf lettering, headings, icons, depth-2 dolls"),
        (nameof(Teal), "Accent 3 · links", "links, library chips, depth-3 dolls"),
        (nameof(Rose), "Accent 4 · flourish", "quotes, effort, cheeks, depth-4 dolls"),
        (nameof(Cobalt), "Accent 5 · cool", "quiz, token counts, depth-5 dolls"),
        (nameof(Jade), "Accent 6 · success", "understood ✓, limits, depth-6 dolls"),
    ];

    public string Get(string key) => key switch
    {
        nameof(Bg) => Bg, nameof(Surface) => Surface, nameof(Text) => Text, nameof(Muted) => Muted,
        nameof(Vermilion) => Vermilion, nameof(Gold) => Gold, nameof(Teal) => Teal,
        nameof(Rose) => Rose, nameof(Cobalt) => Cobalt, nameof(Jade) => Jade,
        _ => throw new ArgumentException(key),
    };

    public void Set(string key, string hex)
    {
        hex = NormalizeHex(hex) ?? throw new ArgumentException($"Not a colour: {hex}");
        switch (key)
        {
            case nameof(Bg): Bg = hex; break;
            case nameof(Surface): Surface = hex; break;
            case nameof(Text): Text = hex; break;
            case nameof(Muted): Muted = hex; break;
            case nameof(Vermilion): Vermilion = hex; break;
            case nameof(Gold): Gold = hex; break;
            case nameof(Teal): Teal = hex; break;
            case nameof(Rose): Rose = hex; break;
            case nameof(Cobalt): Cobalt = hex; break;
            case nameof(Jade): Jade = hex; break;
            default: throw new ArgumentException(key);
        }
    }

    /// <summary>Depth accents in nesting order (depth 1 → 6).</summary>
    [JsonIgnore]
    public string[] DepthColors => [Vermilion, Gold, Teal, Rose, Cobalt, Jade];

    public bool SameColors(ThemePalette o) =>
        Slots.All(s => string.Equals(Get(s.Key), o.Get(s.Key), StringComparison.OrdinalIgnoreCase));

    public static string? NormalizeHex(string? s)
    {
        if (s is null) return null;
        s = s.Trim();
        if (!s.StartsWith('#')) s = "#" + s;
        if (ShortHex().IsMatch(s)) s = $"#{s[1]}{s[1]}{s[2]}{s[2]}{s[3]}{s[3]}";
        return LongHex().IsMatch(s) ? s.ToLowerInvariant() : null;
    }

    [GeneratedRegex("^#[0-9a-fA-F]{3}$")]
    private static partial Regex ShortHex();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex LongHex();

    // ------------------------------------------------------------------ CSS

    /// <summary>The doll favicon (wwwroot/favicon.svg) in this theme's colours: primary-accent body, gilt flower.</summary>
    public string FaviconSvg() =>
        "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 100 140\">"
        + $"<path d=\"M17 80 C 12 102, 15 124, 30 135 L 70 135 C 85 124, 88 102, 83 80 Z\" fill=\"{Vermilion}\"/>"
        + $"<path d=\"M17 80 C 17 62, 25 50, 31 44 C 22 35, 23 13, 50 7 C 77 13, 78 35, 69 44 C 75 50, 83 62, 83 80 Z\" fill=\"{Vermilion}\"/>"
        + "<ellipse cx=\"50\" cy=\"31\" rx=\"16.5\" ry=\"15.5\" fill=\"#f8e3cf\"/>"
        + "<path d=\"M33.5 27 C 37 16, 63 16, 66.5 27 C 60 22.5, 40 22.5, 33.5 27 Z\" fill=\"#3a1d2c\"/>"
        + "<circle cx=\"44\" cy=\"32\" r=\"2.2\" fill=\"#2a1420\"/><circle cx=\"56\" cy=\"32\" r=\"2.2\" fill=\"#2a1420\"/>"
        + $"<circle cx=\"50\" cy=\"106\" r=\"11\" fill=\"{Gold}\"/><circle cx=\"50\" cy=\"106\" r=\"4.5\" fill=\"{Text}\"/></svg>";

    /// <summary>The themed favicon as a data: URI, for the page's &lt;link rel="icon"&gt;.</summary>
    public string FaviconDataUri() => "data:image/svg+xml," + Uri.EscapeDataString(FaviconSvg());

    /// <summary>The theme as CSS: custom properties plus the ::highlight() rules (which can't use var()).</summary>
    public string ToCss()
    {
        var c = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.Append(":root{");
        sb.Append($"--bg:{Bg};--surface:{Surface};--text:{Text};--muted:{Muted};");
        sb.Append($"--vermilion:{Vermilion};--gold:{Gold};--teal:{Teal};--rose:{Rose};--cobalt:{Cobalt};--jade:{Jade};");
        sb.Append($"--grain:{Math.Clamp(Grain, 0, 0.15).ToString("0.###", c)};");
        sb.Append(GrainMotion ? "--grain-anim:mm-grain;" : "--grain-anim:none;");
        sb.Append($"--doll-skin:{Mix(Text, "#ffd9c0", 0.5)};--doll-hair:{Mix(Bg, Text, 0.18)};--doll-ink:{Mix(Bg, "#000000", 0.4)};");
        sb.Append(Pattern ? $"--pattern:url(\"{PatternUri(PatternStyle, PatternOpacity)}\");" : "--pattern:none;");
        sb.Append(IsLight(Bg) ? "color-scheme:light;" : "color-scheme:dark;");
        sb.Append('}');

        var depth = DepthColors;
        for (var i = 0; i < depth.Length; i++)
        {
            var (r, g, b) = Rgb(depth[i]);
            // At rest a highlight is only underlined; hovering its card's question tints it (mm-h).
            sb.Append($"::highlight(mm-a{i + 1}){{text-decoration:underline 2px {depth[i]};text-underline-offset:4px}}");
            sb.Append($"::highlight(mm-c{i + 1}){{text-decoration:underline dashed 1.5px {depth[i]};text-underline-offset:4px}}");
            sb.Append($"::highlight(mm-h{i + 1}){{background-color:rgba({r},{g},{b},.3);text-decoration:underline 2px {depth[i]};text-underline-offset:4px}}");
        }
        var (gr, gg, gb) = Rgb(Gold);
        sb.Append($"::highlight(mm-known){{text-decoration:underline dotted 1.5px rgba({gr},{gg},{gb},.75);text-underline-offset:5px}}");
        sb.Append($"::highlight(mm-preview){{background-color:rgba({gr},{gg},{gb},.32);color:{Text}}}");
        return sb.ToString();
    }

    /// <summary>Base CSS for illustration iframes, so generated pictures sit on the theme.</summary>
    public string IllustrationCss() =>
        $":root{{color-scheme:{(IsLight(Bg) ? "light" : "dark")}}}html,body{{margin:0;background:transparent;color:{Text}}}text{{fill:{Text}}}";

    /// <summary>A background pattern tile in this theme's colours, as a data: URI.</summary>
    public string PatternUri(string style, double opacity) =>
        "data:image/svg+xml," + Uri.EscapeDataString(BackgroundPatterns.Svg(style, this, Math.Clamp(opacity, 0, 0.3)));

    public static (int r, int g, int b) Rgb(string hex)
    {
        hex = NormalizeHex(hex) ?? "#000000";
        return (Convert.ToInt32(hex[1..3], 16), Convert.ToInt32(hex[3..5], 16), Convert.ToInt32(hex[5..7], 16));
    }

    public static bool IsLight(string hex)
    {
        var (r, g, b) = Rgb(hex);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b > 140;
    }

    /// <summary>Linear sRGB-ish mix: t=0 → a, t=1 → b.</summary>
    public static string Mix(string a, string b, double t)
    {
        var (r1, g1, b1) = Rgb(a);
        var (r2, g2, b2) = Rgb(b);
        int L(int x, int y) => (int)Math.Round(x + (y - x) * t);
        return $"#{L(r1, r2):x2}{L(g1, g2):x2}{L(b1, b2):x2}";
    }
}

public static class ThemePresets
{
    public static readonly ThemePalette Default = new()
    {
        Name = "Lacquered Matryoshka",
        Bg = "#120a10", Surface = "#1d111d", Text = "#f3e6d8", Muted = "#bba6aa",
        Vermilion = "#e8463a", Gold = "#e9b44c", Teal = "#2fb5a8", Rose = "#e86fa0", Cobalt = "#6f9bff", Jade = "#7fd18b",
    };

    public static readonly ThemePalette[] All =
    [
        Default,
        new()
        {
            Name = "Khokhloma",
            Bg = "#0f0b08", Surface = "#1b1510", Text = "#f6ead7", Muted = "#b8a68e",
            Vermilion = "#d93a2b", Gold = "#f2b23a", Teal = "#6ea84a", Rose = "#e3814b", Cobalt = "#8c9ed9", Jade = "#b5cf5a",
        },
        new()
        {
            Name = "Gzhel Porcelain",
            Bg = "#080d1c", Surface = "#111a33", Text = "#e6ecfb", Muted = "#9fadcf",
            Vermilion = "#3f7bff", Gold = "#9cc2ff", Teal = "#44c8de", Rose = "#b28bff", Cobalt = "#f2c46d", Jade = "#78dca8",
        },
        new()
        {
            Name = "Abyssal Glow",
            Bg = "#04090f", Surface = "#0b1620", Text = "#dff6f5", Muted = "#8fb3b8",
            Vermilion = "#00d9b8", Gold = "#ffd166", Teal = "#4cc9f0", Rose = "#f72585", Cobalt = "#7b61ff", Jade = "#9ef01a",
            Grain = 0.03,
        },
        new()
        {
            Name = "Moss & Ember",
            Bg = "#0c110c", Surface = "#151d15", Text = "#ebe7d9", Muted = "#a9ad98",
            Vermilion = "#e2742d", Gold = "#d6b25e", Teal = "#5ea38b", Rose = "#c8737e", Cobalt = "#7895c9", Jade = "#a3c86a",
        },
        new()
        {
            Name = "Neon Dusk",
            Bg = "#12081d", Surface = "#1d0f2e", Text = "#f5e9ff", Muted = "#b9a2cf",
            Vermilion = "#ff3e9d", Gold = "#ffb347", Teal = "#36e2d0", Rose = "#b36bff", Cobalt = "#4d7cff", Jade = "#8dff8a",
            Grain = 0.03,
        },
        new()
        {
            Name = "Ink & Saffron",
            Bg = "#101010", Surface = "#1a1a1a", Text = "#ece9e2", Muted = "#a6a39b",
            Vermilion = "#f0a028", Gold = "#e3c48a", Teal = "#8db3c2", Rose = "#d29393", Cobalt = "#9ea7d4", Jade = "#a5c49d",
            Pattern = false, Grain = 0.02,
        },
    ];
}

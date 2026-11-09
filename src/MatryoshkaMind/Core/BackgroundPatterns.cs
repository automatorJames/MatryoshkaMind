using System.Globalization;
using System.Text;

namespace MatryoshkaMind.Core;

/// <summary>
/// The repeating background patterns, drawn as small SVG tiles in the theme's own colours. Each tile is drawn at full
/// strength inside one group whose opacity is the user's pattern-opacity setting.
/// </summary>
public static class BackgroundPatterns
{
    public const string DefaultId = "folk";
    public const double DefaultOpacity = 0.05;

    public sealed record PatternInfo(string Id, string Name);

    public static readonly PatternInfo[] All =
    [
        new("folk", "Folk flower"),
        new("dolls", "Little dolls"),
        new("stitch", "Cross-stitch"),
        new("vine", "Berry vine"),
        new("polka", "Polka dots"),
        new("lattice", "Lattice"),
        new("waves", "Waves"),
        new("chevron", "Chevron"),
        new("sparkle", "Sparkles"),
        new("graph", "Graph paper"),
    ];

    private static string F(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);

    // The matryoshka silhouette (same outline as the favicon / Doll component), 100×140 units.
    private const string DollBody = "M17 80 C 12 102, 15 124, 30 135 L 70 135 C 85 124, 88 102, 83 80 Z";
    private const string DollTop = "M17 80 C 17 62, 25 50, 31 44 C 22 35, 23 13, 50 7 C 77 13, 78 35, 69 44 C 75 50, 83 62, 83 80 Z";

    public static string Svg(string id, ThemePalette t, double opacity)
    {
        var (w, h, body) = Tile(id, t);
        return $"<svg xmlns='http://www.w3.org/2000/svg' width='{w}' height='{h}' viewBox='0 0 {w} {h}'>"
               + $"<g opacity='{F(opacity)}'>{body}</g></svg>";
    }

    private static (int w, int h, string body) Tile(string id, ThemePalette t) => id switch
    {
        "dolls" => (96, 96,
            Doll(10, 6, 0.22, t.Vermilion, t.Text) + Doll(58, 54, 0.22, t.Gold, t.Text)),
        "stitch" => (48, 48, Stitches(t)),
        "vine" => (100, 100,
            $"<path d='M0 70 C 30 40, 70 100, 100 70' fill='none' stroke='{t.Gold}' stroke-width='1.4'/>"
            + $"<g fill='{t.Jade}'><ellipse cx='26' cy='58' rx='7' ry='3' transform='rotate(-35 26 58)'/>"
            + "<ellipse cx='70' cy='82' rx='7' ry='3' transform='rotate(-35 70 82)'/></g>"
            + $"<g fill='{t.Vermilion}'><circle cx='42' cy='66' r='4'/><circle cx='49' cy='71' r='3'/><circle cx='88' cy='72' r='3.5'/></g>"),
        "polka" => (40, 40,
            $"<circle cx='10' cy='10' r='2.5' fill='{t.Gold}'/><circle cx='30' cy='30' r='2.5' fill='{t.Rose}'/>"),
        "lattice" => (40, 40,
            $"<path d='M0 20 L20 0 L40 20 L20 40 Z' fill='none' stroke='{t.Gold}'/><circle cx='20' cy='20' r='1.6' fill='{t.Vermilion}'/>"),
        "waves" => (80, 32,
            $"<path d='M0 16 Q 20 4 40 16 T 80 16' fill='none' stroke='{t.Teal}' stroke-width='1.5'/>"),
        "chevron" => (40, 24,
            $"<path d='M0 17 L10 7 L20 17 L30 7 L40 17' fill='none' stroke='{t.Rose}' stroke-width='1.5'/>"),
        "sparkle" => (110, 110,
            Sparkle(22, 26, 7, t.Gold) + Sparkle(78, 64, 5, t.Text) + Sparkle(40, 88, 3.5, t.Gold) + Sparkle(92, 14, 3, t.Rose)),
        "graph" => (24, 24,
            $"<path d='M24 0 H0 V24' fill='none' stroke='{t.Text}' stroke-width='.7'/>"),
        _ => (120, 120, // folk flower
            $"<g fill='none' stroke='{t.Gold}'><circle cx='60' cy='60' r='5'/>"
            + "<path d='M60 45c4.5 6 4.5 10 0 15-4.5-5-4.5-9 0-15zM60 75c4.5-6 4.5-10 0-15-4.5 5-4.5 9 0 15zM45 60c6 4.5 10 4.5 15 0-5-4.5-9-4.5-15 0zM75 60c-6 4.5-10 4.5-15 0 5-4.5 9-4.5 15 0z'/></g>"
            + $"<g fill='{t.Vermilion}'><circle r='3'/><circle cx='120' r='3'/><circle cy='120' r='3'/><circle cx='120' cy='120' r='3'/></g>"),
    };

    private static string Doll(double x, double y, double scale, string color, string face) =>
        $"<g transform='translate({F(x)} {F(y)}) scale({F(scale)})'>"
        + $"<path d='{DollBody}' fill='{color}'/><path d='{DollTop}' fill='{color}'/>"
        + $"<ellipse cx='50' cy='31' rx='16.5' ry='15.5' fill='{face}'/></g>";

    // A small diamond of cross-stitches, like rushnyk embroidery.
    private static string Stitches(ThemePalette t)
    {
        var sb = new StringBuilder($"<g stroke='{t.Vermilion}' stroke-width='1.6' stroke-linecap='round'>");
        foreach (var (x, y) in new[] { (24, 12), (12, 24), (24, 24), (36, 24), (24, 36) })
            sb.Append($"<path d='M{x - 3} {y - 3} l6 6 M{x + 3} {y - 3} l-6 6'/>");
        sb.Append("</g>");
        sb.Append($"<g stroke='{t.Gold}' stroke-width='1.2' stroke-linecap='round'>");
        foreach (var (x, y) in new[] { (0, 0), (48, 0), (0, 48), (48, 48) })
            sb.Append($"<path d='M{x - 2} {y - 2} l4 4 M{x + 2} {y - 2} l-4 4'/>");
        sb.Append("</g>");
        return sb.ToString();
    }

    // A four-pointed, concave-sided sparkle.
    private static string Sparkle(double x, double y, double r, string color) =>
        $"<path d='M{F(x)} {F(y - r)} Q{F(x)} {F(y)} {F(x + r)} {F(y)} Q{F(x)} {F(y)} {F(x)} {F(y + r)} Q{F(x)} {F(y)} {F(x - r)} {F(y)} Q{F(x)} {F(y)} {F(x)} {F(y - r)} Z' fill='{color}'/>";
}

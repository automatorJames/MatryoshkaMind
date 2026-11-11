using MatryoshkaMind.Core;

namespace MatryoshkaMind.Tests;

public class ThemeTests
{
    [Fact]
    public void Favicon_follows_the_palette()
    {
        // The default theme reproduces the static wwwroot/favicon.svg exactly, so the two can't drift apart.
        var dir = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(dir, "MatryoshkaMind.slnx"))) dir = Path.GetDirectoryName(dir)!;
        var file = File.ReadAllText(Path.Combine(dir, "src", "MatryoshkaMind", "wwwroot", "favicon.svg")).Trim();
        Assert.Equal(file, ThemePresets.Default.FaviconSvg());

        var gzhel = ThemePresets.All.Single(p => p.Name == "Gzhel Porcelain");
        var svg = gzhel.FaviconSvg();
        Assert.Contains($"fill=\"{gzhel.Vermilion}\"", svg);
        Assert.Contains($"fill=\"{gzhel.Gold}\"", svg);
        Assert.DoesNotContain("#e8463a", svg);
        Assert.StartsWith("data:image/svg+xml,%3Csvg", gzhel.FaviconDataUri());
    }

    [Theory]
    [InlineData("#ABC", "#aabbcc")]
    [InlineData("e8463a", "#e8463a")]
    [InlineData(" #E8463A ", "#e8463a")]
    [InlineData("red", null)]
    [InlineData("#12345", null)]
    public void Hex_normalization(string input, string? expected) =>
        Assert.Equal(expected, ThemePalette.NormalizeHex(input));

    [Fact]
    public void Css_contains_variables_and_one_highlight_rule_per_depth()
    {
        var css = ThemePresets.Default.ToCss();
        Assert.Contains("--vermilion:#e8463a", css);
        Assert.Contains("--bg:#120a10", css);
        for (var d = 1; d <= 6; d++)
        {
            Assert.Contains($"::highlight(mm-a{d})", css);
            Assert.Contains($"::highlight(mm-c{d})", css);
            Assert.Contains($"::highlight(mm-h{d})", css);
        }
        Assert.Contains("::highlight(mm-preview)", css);
        Assert.Contains("::highlight(mm-a1){text-decoration:underline 2px #e8463a", css); // at rest: underline only
        Assert.Contains("::highlight(mm-h1){background-color:rgba(232,70,58,.3)", css);    // ::highlight can't use var(), so tints are baked in
    }

    [Fact]
    public void Pattern_can_be_turned_off()
    {
        var t = ThemePresets.Default.Clone();
        t.Pattern = false;
        Assert.Contains("--pattern:none", t.ToCss());
    }

    [Fact]
    public void Presets_are_distinct_complete_and_dark()
    {
        Assert.True(ThemePresets.All.Length >= 5);
        Assert.Equal(ThemePresets.All.Length, ThemePresets.All.Select(p => p.Name).Distinct().Count());
        foreach (var p in ThemePresets.All)
        {
            foreach (var slot in ThemePalette.Slots) Assert.NotNull(ThemePalette.NormalizeHex(p.Get(slot.Key)));
            Assert.False(ThemePalette.IsLight(p.Bg), p.Name);
            Assert.True(ThemePalette.IsLight(p.Text), p.Name);
        }
    }

    [Fact]
    public void Clone_is_independent()
    {
        var a = ThemePresets.Default.Clone();
        a.Set(nameof(ThemePalette.Gold), "#000");
        Assert.Equal("#e9b44c", ThemePresets.Default.Gold);
        Assert.Equal("#000000", a.Gold);
    }
}

public class BackgroundPatternTests
{
    [Fact]
    public void Every_pattern_is_well_formed_svg_in_theme_colours()
    {
        var t = ThemePresets.All.Single(p => p.Name == "Gzhel Porcelain");
        Assert.Equal(10, BackgroundPatterns.All.Length);
        Assert.Equal(BackgroundPatterns.All.Length, BackgroundPatterns.All.Select(p => p.Id).Distinct().Count());
        foreach (var p in BackgroundPatterns.All)
        {
            var svg = BackgroundPatterns.Svg(p.Id, t, 0.05);
            var doc = System.Xml.Linq.XDocument.Parse(svg);                 // throws if malformed
            Assert.Equal("svg", doc.Root!.Name.LocalName);
            Assert.Contains("opacity='0.05'", svg);
            Assert.DoesNotContain("#e8463a", svg);                             // default-theme colours don't leak in
        }
    }

    [Fact]
    public void Pattern_settings_reach_the_css()
    {
        var t = ThemePresets.Default.Clone();
        t.PatternStyle = "waves";
        t.PatternOpacity = 0.12;
        Assert.Contains(Uri.EscapeDataString("opacity='0.12'"), t.ToCss());
        t.Pattern = false;
        Assert.Contains("--pattern:none;", t.ToCss());
        t.GrainMotion = false;
        Assert.Contains("--grain-anim:none;", t.ToCss());
    }
}

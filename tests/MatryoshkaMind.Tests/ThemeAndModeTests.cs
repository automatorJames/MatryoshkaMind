using MatryoshkaMind.Core;

namespace MatryoshkaMind.Tests;

public class ThemeTests
{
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
        }
        Assert.Contains("::highlight(mm-preview)", css);
        Assert.Contains("rgba(232,70,58,.2)", css); // ::highlight can't use var(), so tints are baked in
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

public class ModeTests
{
    [Fact]
    public void Ask_is_never_stored_as_a_mode()
    {
        Assert.Equal(ExpandMode.Illustrate, Engine.ParseModes(["Ask", "Illustrate"]));
        Assert.Equal(ExpandMode.Explain, Engine.ParseModes(["Ask"]));
    }

    [Fact]
    public void Etymology_is_a_direct_and_hotkeyable_mode()
    {
        Assert.Contains(ExpandMode.Etymology, ExpandModes.Direct);
        Assert.Contains(ExpandMode.Etymology, ExpandModes.Hotkeyable);
        Assert.DoesNotContain(ExpandMode.Ask, ExpandModes.Direct);
        Assert.Equal("Origin", ExpandModes.Label(ExpandMode.Etymology));
        Assert.True(AppSettings.DefaultHotkeys().ContainsKey(ExpandMode.Ask));
    }
}

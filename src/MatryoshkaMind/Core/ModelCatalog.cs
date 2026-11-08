namespace MatryoshkaMind.Core;

public static class ModelCatalog
{
    public static readonly (string Id, string Name, string Blurb)[] Models =
    [
        ("claude-fable-5-1", "Fable 5.1", "most capable"),
        ("claude-opus-5-5", "Opus 5.5", "deep & careful"),
        ("claude-sonnet-5-5", "Sonnet 5.5", "fast & sharp"),
        ("claude-haiku-5-5", "Haiku 5.5", "fastest, cheapest"),
    ];

    public static readonly string[] Efforts = ["low", "medium", "high", "xhigh", "max"];

    public static string Name(string? id)
    {
        if (string.IsNullOrEmpty(id)) return "—";
        foreach (var m in Models)
            if (string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)) return m.Name;
        return id.StartsWith("claude-", StringComparison.Ordinal) ? id[7..] : id;
    }
}

/// <summary>Depth → folk-paint colour. Each nesting level is a different doll.</summary>
public static class DollPalette
{
    public static readonly string[] Names = ["vermilion", "gold", "teal", "rose", "cobalt", "jade"];

    public static int Index(int depth) => ((Math.Max(1, depth) - 1) % Names.Length) + 1;
}

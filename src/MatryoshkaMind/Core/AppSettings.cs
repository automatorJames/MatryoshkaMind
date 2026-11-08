using System.Text.Json;
using System.Text.Json.Serialization;

namespace MatryoshkaMind.Core;

/// <summary>How an expansion should unpack a highlighted phrase. Flags combine (e.g. Picture + Example).</summary>
[Flags]
public enum ExpandMode
{
    Explain = 0,
    Illustrate = 1,
    Brief = 2,
    Example = 4,
    Restate = 8,
    Etymology = 16,
    /// <summary>Hotkey-only: prompts for a custom question. Stored on the passage as AskText, never as a mode.</summary>
    Ask = 32,
}

public static class ExpandModes
{
    public static readonly ExpandMode[] Hotkeyable =
        [ExpandMode.Illustrate, ExpandMode.Brief, ExpandMode.Example, ExpandMode.Restate, ExpandMode.Etymology, ExpandMode.Ask];

    /// <summary>Modes that can be requested directly (e.g. from a card's ＋ menu) — everything except Ask.</summary>
    public static readonly ExpandMode[] Direct =
        [ExpandMode.Explain, ExpandMode.Illustrate, ExpandMode.Brief, ExpandMode.Example, ExpandMode.Restate, ExpandMode.Etymology];

    public static string Label(ExpandMode m) => m switch
    {
        ExpandMode.Explain => "Explain",
        ExpandMode.Illustrate => "Picture",
        ExpandMode.Brief => "Brief",
        ExpandMode.Example => "Example",
        ExpandMode.Restate => "Restate",
        ExpandMode.Etymology => "Origin",
        ExpandMode.Ask => "Ask",
        _ => string.Join(" + ", Hotkeyable.Where(f => m.HasFlag(f)).Select(Label)),
    };

    public static string Describe(ExpandMode m) => m switch
    {
        ExpandMode.Explain => "Unpack into simpler, more fundamental terms",
        ExpandMode.Illustrate => "Draw it — produce an illustration",
        ExpandMode.Brief => "Just the gist — a quick definition",
        ExpandMode.Example => "A concrete toy example",
        ExpandMode.Restate => "Say it again in fewer / different words",
        ExpandMode.Etymology => "Why is it called this? — word / name origin",
        ExpandMode.Ask => "Ask anything — type your own question about it",
        _ => Label(m),
    };

    public static string Glyph(ExpandMode m) => m switch
    {
        ExpandMode.Explain => "◉",
        ExpandMode.Illustrate => "✎",
        ExpandMode.Brief => "✂",
        ExpandMode.Example => "◆",
        ExpandMode.Restate => "↻",
        ExpandMode.Etymology => "❦",
        ExpandMode.Ask => "?",
        _ => "✦",
    };
}

public sealed class AppSettings
{
    // ---- models -------------------------------------------------------------
    public string RootModel { get; set; } = "claude-opus-5-5";
    public string RootEffort { get; set; } = "high";
    public string ExpansionModel { get; set; } = "claude-sonnet-5-5";
    public string ExpansionEffort { get; set; } = "low";
    public string UtilityModel { get; set; } = "claude-haiku-5-5";
    public int MaxConcurrentExpansions { get; set; } = 4;
    public bool RootCanUseWeb { get; set; } = true;
    public string ClaudeExecutable { get; set; } = "claude";

    // ---- highlight hotkeys --------------------------------------------------
    /// <summary>Mode → key chord, e.g. "Shift", "Control+Shift", "KeyQ". Any held key works, not just modifiers.</summary>
    public Dictionary<ExpandMode, string> Hotkeys { get; set; } = DefaultHotkeys();

    public int CancelWindowSeconds { get; set; } = 6;

    public static Dictionary<ExpandMode, string> DefaultHotkeys() => new()
    {
        [ExpandMode.Illustrate] = "Shift",
        [ExpandMode.Brief] = "Control",
        [ExpandMode.Example] = "Alt",
        [ExpandMode.Restate] = "Control+Shift",
        [ExpandMode.Etymology] = "KeyE",
        [ExpandMode.Ask] = "KeyQ",
    };

    // ---- library ------------------------------------------------------------
    public List<string> LibraryDirectories { get; set; } = [];
    public List<string> FileExtensions { get; set; } = [".txt", ".md", ".docx", ".doc"];
    public bool IncludePdf { get; set; }
    public List<string> ExclusionPatterns { get; set; } =
        ["*credential*", "*password*", "*passwd*", "*secret*", "*.key", "*.pem", "*private key*", "node_modules", ".git"];
    public double MaxFileSizeMb { get; set; } = 8;
    public bool RedactSecrets { get; set; } = true;
    public string NotesFolderName { get; set; } = "MatryoshkaMind";
    public bool LibraryEnabled { get; set; } = true;

    // ---- opt-in AI summaries --------------------------------------------------
    public bool AiSummariesEnabled { get; set; }
    /// <summary>Cost-weighted tokens per local day (same weighting as the usage bar).</summary>
    public int AiSummaryDailyTokenBudget { get; set; } = 150_000;

    // ---- misc ---------------------------------------------------------------
    public bool SidebarCollapsed { get; set; }
    public bool TreeMapOpen { get; set; } = true;
    public bool HighlightKnownTerms { get; set; } = true;
    public bool FirstRunDone { get; set; }

    // ---- look -----------------------------------------------------------------
    public ThemePalette Theme { get; set; } = ThemePresets.Default.Clone();

    public AppSettings Clone() =>
        JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(this, SettingsService.Json), SettingsService.Json)!;
}

/// <summary>In-app settings persisted as JSON under the app data dir (no appsettings.json involvement).</summary>
public sealed class SettingsService
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly AppPaths _paths;
    private readonly Lock _gate = new();
    private AppSettings _current;

    public SettingsService(AppPaths paths)
    {
        _paths = paths;
        _current = Load();
    }

    public AppSettings Current { get { lock (_gate) return _current; } }

    public event Action<AppSettings>? Changed;

    public void Update(Action<AppSettings> mutate)
    {
        AppSettings next;
        lock (_gate)
        {
            next = _current.Clone();
            mutate(next);
            _current = next;
            File.WriteAllText(_paths.SettingsFile, JsonSerializer.Serialize(next, Json));
        }
        Changed?.Invoke(next);
    }

    private AppSettings Load()
    {
        AppSettings s;
        try
        {
            s = File.Exists(_paths.SettingsFile)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_paths.SettingsFile), Json) ?? new()
                : new();
        }
        catch
        {
            s = new();
        }

        // Settings files from older versions: add bindings for modes that didn't exist yet
        // (an empty string means the user deliberately unbound it, so leave those alone).
        var changed = false;
        foreach (var (mode, binding) in AppSettings.DefaultHotkeys())
            if (!s.Hotkeys.ContainsKey(mode)) { s.Hotkeys[mode] = binding; changed = true; }
        s.Theme ??= ThemePresets.Default.Clone();
        if (changed) File.WriteAllText(_paths.SettingsFile, JsonSerializer.Serialize(s, Json));

        if (!s.FirstRunDone)
        {
            // First run: seed the library with the conventional Google Drive mirror if it exists.
            var drive = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "My Drive");
            if (s.LibraryDirectories.Count == 0 && Directory.Exists(drive))
                s.LibraryDirectories.Add(drive);
            s.FirstRunDone = true;
            File.WriteAllText(_paths.SettingsFile, JsonSerializer.Serialize(s, Json));
        }
        return s;
    }
}

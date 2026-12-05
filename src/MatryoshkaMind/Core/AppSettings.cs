using System.Text.Json;
using System.Text.Json.Serialization;

namespace MatryoshkaMind.Core;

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

    // ---- highlight modes ------------------------------------------------------
    /// <summary>Guidance modes in display/combination order: built-ins (editable) plus the user's own.</summary>
    public List<GuidanceMode> Modes { get; set; } = GuidanceModes.CloneDefaults();

    /// <summary>Legacy (pre-configurable-modes) key bindings, read once to migrate and then dropped.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Hotkeys { get; set; }

    public int CancelWindowSeconds { get; set; } = 6;

    /// <summary>One-step: hold mode keys while releasing the drag. Two-step: release first, then toggle modes and press Enter.</summary>
    public HighlightFlow HighlightFlow { get; set; } = HighlightFlow.OneStep;

    // ---- quizzes ------------------------------------------------------------
    /// <summary>The style "Quiz me" starts (the last one picked next to the button).</summary>
    public QuizStyle QuizStyle { get; set; } = QuizStyle.MultipleChoice;
    /// <summary>Explain it back: read the tutor's messages aloud (browser speech synthesis).</summary>
    public bool QuizSpeak { get; set; } = true;
    /// <summary>Explain it back: listen after the tutor speaks and send when the learner pauses.</summary>
    public bool QuizHandsFree { get; set; }
    /// <summary>Speech-synthesis voice name; empty = automatic (a voice on this computer, in the browser's language).</summary>
    public string QuizVoice { get; set; } = "";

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
    /// <summary>If set, files last modified before this (local) date are left out of the library.</summary>
    public DateTime? LibraryModifiedAfter { get; set; }

    // ---- code ---------------------------------------------------------------
    public bool CodeEnabled { get; set; } = true;
    /// <summary>The folder that holds the user's repos; empty = not set up.</summary>
    public string CodeDirectory { get; set; } = "";
    /// <summary>Also list the folder's direct subfolders that aren't git repos.</summary>
    public bool CodeIncludeNonGit { get; set; } = true;
    /// <summary>Separate from the library's: there "*password*" hides notes, here it would hide PasswordHasher.cs.</summary>
    public List<string> CodeExclusionPatterns { get; set; } =
        [".git", ".vs", ".idea", "bin", "obj", "node_modules", ".venv", "__pycache__", ".env", ".env.*", "secrets.json", "*.key", "*.pem", "*.pfx", "*.p12", "id_rsa*", "id_ed25519*"];
    public int CodeMaxFileSizeKb { get; set; } = 1024;

    // ---- opt-in AI summaries --------------------------------------------------
    public bool AiSummariesEnabled { get; set; }
    /// <summary>Cost-weighted tokens per local day (same weighting as the usage bar).</summary>
    public int AiSummaryDailyTokenBudget { get; set; } = 150_000;

    // ---- remote access (Cloudflare Tunnel; see RemoteAccess) --------------------
    public bool RemoteAccessEnabled { get; set; }
    /// <summary>PBKDF2 hash of the remote password; empty = none set, so remote access stays shut.</summary>
    public string RemotePasswordHash { get; set; } = "";
    /// <summary>Bumped to sign every remote session out (sign-in cookies carry the value they were issued under).</summary>
    public int RemoteSessionEpoch { get; set; }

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

public enum HighlightFlow { OneStep, TwoStep }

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

        var changed = MigrateModes(s);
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

    /// <summary>
    /// Brings older settings files up to date: carries the old enum-keyed hotkeys over to the modes list,
    /// and adds any built-in mode the file doesn't know yet. Returns whether anything changed.
    /// </summary>
    internal static bool MigrateModes(AppSettings s)
    {
        var changed = false;
        if (s.Modes is null || s.Modes.Count == 0)
        {
            s.Modes = GuidanceModes.CloneDefaults();
            changed = true;
        }
        if (s.Hotkeys is { } legacy)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Illustrate"] = "illustrate", ["Brief"] = "brief", ["Example"] = "example",
                ["Restate"] = "restate", ["Etymology"] = "etymology", ["Ask"] = GuidanceModes.AskId,
            };
            foreach (var (oldKey, binding) in legacy)
                if (map.TryGetValue(oldKey, out var id) && s.Modes.FirstOrDefault(m => m.Id == id) is { } mode)
                    mode.Hotkey = binding ?? "";
            s.Hotkeys = null;
            changed = true;
        }
        // Ask has no key of its own (it's Esc while highlighting).
        if (s.Modes.FirstOrDefault(m => m.IsAsk) is { Hotkey.Length: > 0 } ask)
        {
            ask.Hotkey = "";
            changed = true;
        }
        // Reserved keys (Enter; Ctrl+W/T/N/Tab, which the browser keeps) can't be mode keys.
        foreach (var mode in s.Modes.Where(m => GuidanceModes.UsesReservedKey(m.Hotkey)))
        {
            mode.Hotkey = "";
            changed = true;
        }
        // New built-ins: slot each one in where it sits in the default order (before the next default the user
        // has), and start it unbound if its default key is already taken by one of the user's modes.
        var defaults = GuidanceModes.Defaults;
        for (var i = 0; i < defaults.Count; i++)
        {
            var d = defaults[i];
            if (s.Modes.Any(m => m.Id == d.Id)) continue;
            var mode = d.Clone();
            if (mode.Hotkey.Length > 0 && s.Modes.Any(m => m.Hotkey == mode.Hotkey)) mode.Hotkey = "";
            var next = defaults.Skip(i + 1).Select(n => s.Modes.FindIndex(m => m.Id == n.Id)).FirstOrDefault(ix => ix >= 0, -1);
            if (next >= 0) s.Modes.Insert(next, mode);
            else s.Modes.Add(mode);
            changed = true;
        }
        return changed;
    }
}

using System.Text.Json;
using MatryoshkaMind.Claude;
using MatryoshkaMind.Core;
using MatryoshkaMind.Data;
using Microsoft.Data.Sqlite;

namespace MatryoshkaMind.Tests;

public class GuidanceModeTests
{
    [Fact]
    public void Key_is_canonical_and_never_contains_ask()
    {
        Assert.Equal("brief,illustrate", GuidanceModes.Key(["illustrate", "brief", GuidanceModes.AskId, "brief"]));
        Assert.Equal("", GuidanceModes.Key([GuidanceModes.AskId]));
        Assert.Equal(["brief", "illustrate"], GuidanceModes.SplitKey("brief,illustrate"));
        Assert.Empty(GuidanceModes.SplitKey(""));
    }

    [Fact]
    public void Resolve_keeps_configured_order_and_skips_unknown_disabled_and_ask()
    {
        var modes = GuidanceModes.CloneDefaults();
        modes.Single(m => m.Id == "brief").Enabled = false;
        var resolved = GuidanceModes.Resolve(modes, ["example", "brief", "nope", GuidanceModes.AskId, "illustrate"]);
        Assert.Equal(["illustrate", "example"], resolved.Select(m => m.Id));
        Assert.Equal("Picture + Example", GuidanceModes.Label(resolved));
        Assert.Equal("✦", GuidanceModes.Glyph(resolved));
        Assert.Equal(GuidanceModes.ExplainLabel, GuidanceModes.Label([]));
    }

    [Fact]
    public void Defaults_cover_the_previous_built_ins()
    {
        var ids = GuidanceModes.Defaults.Select(d => d.Id).ToList();
        foreach (var original in new[] { "illustrate", "brief", "example", "restate", "etymology", GuidanceModes.AskId })
            Assert.Contains(original, ids);
        Assert.Equal(GuidanceModes.AskId, ids[^1]);
        Assert.Equal(17, ids.Count);
        Assert.All(GuidanceModes.Defaults, d => Assert.True(d.IsBuiltIn));
        Assert.False(GuidanceModes.Default("restate")!.AddToGlossary);
        Assert.StartsWith("c-", GuidanceModes.NewId());
    }

    [Fact]
    public void Default_keys_are_unique_and_every_mode_but_ask_has_guidance()
    {
        var keys = GuidanceModes.Defaults.Select(d => d.Hotkey).Where(k => k.Length > 0).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.All(GuidanceModes.Defaults.Where(d => !d.IsAsk), d =>
        {
            Assert.False(string.IsNullOrWhiteSpace(d.Guidance), d.Id);
            Assert.True(d.Guidance.Length <= GuidanceModes.MaxGuidanceLength, d.Id);
            Assert.InRange(d.Glyph.Length, 1, 3);
            Assert.True(d.Enabled, d.Id);
        });
    }

    [Fact]
    public void Migration_slots_new_built_ins_in_default_order_without_stealing_keys()
    {
        // A settings file from before the new modes, with a custom mode already holding A.
        var s = new AppSettings
        {
            Modes = GuidanceModes.Defaults.Where(d => d.Id is "illustrate" or "brief" or "example" or "restate" or "etymology" or GuidanceModes.AskId)
                .Select(d => d.Clone()).ToList(),
        };
        s.Modes.Insert(5, new GuidanceMode { Id = "c-mine01", Name = "Mine", Hotkey = "KeyA", Guidance = "x" });

        Assert.True(SettingsService.MigrateModes(s));
        Assert.Equal(18, s.Modes.Count);
        Assert.Equal(GuidanceModes.AskId, s.Modes[^1].Id);
        Assert.Equal("", s.Modes.Single(m => m.Id == "analogy").Hotkey);            // A was taken by the custom mode
        Assert.Equal("KeyZ", s.Modes.Single(m => m.Id == "bigpicture").Hotkey);
        var builtInOrder = s.Modes.Where(m => m.IsBuiltIn).Select(m => m.Id).ToList();
        Assert.Equal(GuidanceModes.Defaults.Select(d => d.Id), builtInOrder);           // defaults keep their relative order
        Assert.False(SettingsService.MigrateModes(s));
    }

    [Fact]
    public void Custom_mode_guidance_reaches_the_unpacker_in_configured_order()
    {
        var custom = new GuidanceMode { Id = "c-abc123", Name = "Analogy", Guidance = "Explain it through a cooking analogy." };
        var brief = GuidanceModes.Default("brief")!;
        var prompt = Prompts.ExpansionSystem([custom, brief], null, null, [], ThemePresets.Default);
        var a = prompt.IndexOf("- ANALOGY: Explain it through a cooking analogy.", StringComparison.Ordinal);
        var b = prompt.IndexOf("- BRIEF: ", StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
    }

    [Fact]
    public void Plain_explain_adds_no_mode_section()
    {
        var prompt = Prompts.ExpansionSystem([], null, null, [], ThemePresets.Default);
        Assert.DoesNotContain("Mode (overrides", prompt);
    }

    [Fact]
    public void Legacy_settings_hotkeys_migrate_onto_modes()
    {
        const string json = """{ "Hotkeys": { "Illustrate": "KeyP", "Brief": "Control", "Ask": "" }, "FirstRunDone": true }""";
        var s = JsonSerializer.Deserialize<AppSettings>(json, SettingsService.Json)!;
        Assert.True(SettingsService.MigrateModes(s));
        Assert.Null(s.Hotkeys);
        Assert.Equal("KeyP", s.Modes.Single(m => m.Id == "illustrate").Hotkey);
        Assert.Equal("", s.Modes.Single(m => m.Id == GuidanceModes.AskId).Hotkey);   // deliberately unbound stays unbound
        Assert.Equal("KeyE", s.Modes.Single(m => m.Id == "etymology").Hotkey);       // untouched default
        Assert.DoesNotContain("\"Hotkeys\"", JsonSerializer.Serialize(s, SettingsService.Json));
        Assert.False(SettingsService.MigrateModes(s));                                 // idempotent
    }

    [Fact]
    public void Enter_is_reserved_and_unbound_on_load()
    {
        var s = new AppSettings();
        s.Modes.Single(m => m.Id == "brief").Hotkey = "Control+Enter";
        s.Modes.Single(m => m.Id == "example").Hotkey = "NumpadEnter";
        Assert.True(SettingsService.MigrateModes(s));
        Assert.Equal("", s.Modes.Single(m => m.Id == "brief").Hotkey);
        Assert.Equal("", s.Modes.Single(m => m.Id == "example").Hotkey);
        Assert.Equal("Shift", s.Modes.Single(m => m.Id == "illustrate").Hotkey);
        Assert.False(GuidanceModes.UsesReservedKey("KeyE"));
        Assert.False(SettingsService.MigrateModes(s));
        Assert.Equal(HighlightFlow.OneStep, s.HighlightFlow);
    }

    [Theory]
    [InlineData("KeyW")]
    [InlineData("KeyT")]
    [InlineData("KeyN")]
    [InlineData("Shift+KeyW")]
    [InlineData("Tab")]
    public void Keys_the_browser_keeps_with_ctrl_are_reserved_with_a_reason(string binding)
    {
        Assert.Contains("browser keeps Ctrl+", GuidanceModes.ReservedReason(binding));
        var s = new AppSettings();
        s.Modes.Single(m => m.Id == "example").Hotkey = binding;
        Assert.True(SettingsService.MigrateModes(s));
        Assert.Equal("", s.Modes.Single(m => m.Id == "example").Hotkey);
    }

    [Fact]
    public void No_default_uses_a_reserved_key()
    {
        Assert.All(GuidanceModes.Defaults, d => Assert.Null(GuidanceModes.ReservedReason(d.Hotkey)));
        Assert.NotNull(GuidanceModes.TwoStepReason("Control"));   // Ctrl alone opens two-step's mode list
        Assert.Null(GuidanceModes.TwoStepReason("KeyB"));
    }

    [Fact]
    public void Ask_has_no_key()
    {
        Assert.Equal("", GuidanceModes.Default(GuidanceModes.AskId)!.Hotkey);
        var s = new AppSettings();
        s.Modes.Single(m => m.IsAsk).Hotkey = "KeyQ";                     // saved by an older version
        Assert.True(SettingsService.MigrateModes(s));
        Assert.Equal("", s.Modes.Single(m => m.IsAsk).Hotkey);
        Assert.False(SettingsService.MigrateModes(s));
    }

    [Fact]
    public void Tab_labels_come_from_the_snapshot()
    {
        Assert.Equal("Explain", new Passage().TabLabel);
        Assert.Equal("Origin", new Passage { ModeIds = "etymology", ModeLabel = "Origin", ModeGlyph = "❦" }.TabLabel);
        Assert.Equal("“why?” · Picture", new Passage { AskText = "why?", ModeIds = "illustrate", ModeLabel = "Picture" }.TabLabel);
        Assert.Equal("?", new Passage { AskText = "why?" }.TabGlyph);
    }
}

public class SchemaUpgradeTests
{
    [Theory]
    [InlineData(0, "", "Explain", "◉")]
    [InlineData(2, "brief", "Brief", "✂")]
    [InlineData(1 | 4, "example,illustrate", "Picture + Example", "✦")]
    [InlineData(16, "etymology", "Origin", "❦")]
    public void Legacy_flags_map_to_ids(long flags, string ids, string label, string glyph) =>
        Assert.Equal((ids, label, glyph), SchemaUpgrade.FromLegacyFlags(flags));

    [Fact]
    public async Task Upgrades_a_v0_database_in_place_with_a_backup()
    {
        var dir = Directory.CreateTempSubdirectory("mm-schema-");
        var db = Path.Combine(dir.FullName, "matryoshka.db");
        try
        {
            await using (var conn = new SqliteConnection($"Data Source={db};Pooling=False"))
            {
                await conn.OpenAsync();
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """
                        CREATE TABLE Passages (Id TEXT NOT NULL PRIMARY KEY, TurnId TEXT NOT NULL, Modes INTEGER NOT NULL, Markdown TEXT NOT NULL);
                        CREATE TABLE Turns (Id TEXT NOT NULL PRIMARY KEY, SessionId TEXT NOT NULL, Question TEXT NOT NULL);
                        CREATE TABLE Sessions (Id TEXT NOT NULL PRIMARY KEY);
                        INSERT INTO Passages VALUES ('a', 't', 0, 'plain'), ('b', 't', 5, 'pic+example'), ('c', 't', 8, 'restate');
                        """;
                    await cmd.ExecuteNonQueryAsync();
                }

                await SchemaUpgrade.RunAsync(conn, db, freshlyCreated: false);

                await using var q = conn.CreateCommand();
                q.CommandText = "SELECT Id, ModeIds, ModeLabel, ModeGlyph FROM Passages ORDER BY Id";
                await using var r = await q.ExecuteReaderAsync();
                var rows = new List<string>();
                while (await r.ReadAsync())
                    rows.Add($"{r.GetString(0)}|{r.GetString(1)}|{(r.IsDBNull(2) ? "" : r.GetString(2))}|{(r.IsDBNull(3) ? "" : r.GetString(3))}");
                Assert.Equal(["a|||", "b|example,illustrate|Picture + Example|✦", "c|restate|Restate|↻"], rows);
                await r.CloseAsync();

                q.CommandText = "SELECT count(*) FROM pragma_table_info('Passages') WHERE name = 'Modes'";
                Assert.Equal(0L, await q.ExecuteScalarAsync());
                q.CommandText = "SELECT count(*) FROM pragma_table_info('Turns') WHERE name = 'ClaudeSessionId'";
                Assert.Equal(1L, await q.ExecuteScalarAsync());
                q.CommandText = "SELECT (SELECT count(*) FROM pragma_table_info('Turns') WHERE name = 'CodeReposJson') + (SELECT count(*) FROM pragma_table_info('Sessions') WHERE name = 'CodeReposJson')";
                Assert.Equal(2L, await q.ExecuteScalarAsync());
                q.CommandText = "PRAGMA user_version";
                Assert.Equal((long)SchemaUpgrade.Current, await q.ExecuteScalarAsync());

                await SchemaUpgrade.RunAsync(conn, db, freshlyCreated: false); // already current: no-op
            }
            var backups = Directory.GetFiles(dir.FullName, "matryoshka.db.backup-v0-*");
            Assert.Single(backups);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { dir.Delete(true); } catch { /* temp */ }
        }
    }
}

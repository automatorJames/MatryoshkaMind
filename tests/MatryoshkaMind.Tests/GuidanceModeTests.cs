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
        Assert.Equal(["illustrate", "brief", "example", "restate", "etymology", GuidanceModes.AskId], GuidanceModes.Defaults.Select(d => d.Id));
        Assert.All(GuidanceModes.Defaults, d => Assert.True(d.IsBuiltIn));
        Assert.False(GuidanceModes.Default("restate")!.AddToGlossary);
        Assert.StartsWith("c-", GuidanceModes.NewId());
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

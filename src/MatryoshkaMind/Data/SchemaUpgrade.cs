using System.Data.Common;
using MatryoshkaMind.Core;

namespace MatryoshkaMind.Data;

/// <summary>
/// Versioned, in-place upgrades for the app database (EnsureCreated builds new databases at the current schema;
/// existing ones are brought forward here). The version lives in SQLite's <c>PRAGMA user_version</c>. Before any
/// upgrade, a consistent copy of the database is written beside it (matryoshka.db.backup-v{n}-{timestamp}).
/// </summary>
public static class SchemaUpgrade
{
    /// <summary>
    /// 1: guidance modes stored as ids (Passages.ModeIds/ModeLabel/ModeGlyph) instead of an int of flags.
    /// 2: Turns.ClaudeSessionId, the saved conversation snapshot each root turn continues from.
    /// 3: Sessions.CodeReposJson and Turns.CodeReposJson, the repos pinned to a chat and those an answer could read.
    /// </summary>
    public const int Current = 3;

    public static async Task RunAsync(DbConnection conn, string dbPath, bool freshlyCreated, ILogger? log = null)
    {
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync();
        if (freshlyCreated)
        {
            await ExecAsync(conn, $"PRAGMA user_version = {Current}");
            return;
        }

        var version = Convert.ToInt32(await ScalarAsync(conn, "PRAGMA user_version"));
        if (version >= Current) return;

        var backup = $"{dbPath}.backup-v{version}-{DateTime.Now:yyyyMMdd-HHmmss}";
        await ExecAsync(conn, $"VACUUM INTO '{backup.Replace("'", "''")}'");
        log?.LogInformation("Upgrading the database from schema {From} to {To} (backup: {Backup})", version, Current, backup);

        await using var tx = await conn.BeginTransactionAsync();
        if (version < 1) await ToV1Async(conn, tx);
        if (version < 2) await ToV2Async(conn, tx);
        if (version < 3) await ToV3Async(conn, tx);
        await tx.CommitAsync();
        await ExecAsync(conn, $"PRAGMA user_version = {Current}");
    }

    // v0 → v1: Passages.Modes (flags: 1 illustrate, 2 brief, 4 example, 8 restate, 16 etymology) → mode ids.
    private static async Task ToV1Async(DbConnection conn, DbTransaction tx)
    {
        var columns = await ColumnsAsync(conn, tx, "Passages");
        if (columns.Count == 0) return;
        if (!columns.Contains("ModeIds")) await ExecAsync(conn, "ALTER TABLE Passages ADD COLUMN ModeIds TEXT NOT NULL DEFAULT ''", tx);
        if (!columns.Contains("ModeLabel")) await ExecAsync(conn, "ALTER TABLE Passages ADD COLUMN ModeLabel TEXT NULL", tx);
        if (!columns.Contains("ModeGlyph")) await ExecAsync(conn, "ALTER TABLE Passages ADD COLUMN ModeGlyph TEXT NULL", tx);
        if (!columns.Contains("Modes")) return;

        var rows = new List<(string id, long flags)>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT Id, Modes FROM Passages WHERE Modes <> 0";
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) rows.Add((r.GetString(0), r.GetInt64(1)));
        }

        foreach (var (id, flags) in rows)
        {
            var (ids, label, glyph) = FromLegacyFlags(flags);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE Passages SET ModeIds = $ids, ModeLabel = $label, ModeGlyph = $glyph WHERE Id = $id";
            AddParam(cmd, "$ids", ids);
            AddParam(cmd, "$label", label);
            AddParam(cmd, "$glyph", glyph);
            AddParam(cmd, "$id", id);
            await cmd.ExecuteNonQueryAsync();
        }

        await ExecAsync(conn, "ALTER TABLE Passages DROP COLUMN Modes", tx);
    }

    // v1 → v2: Turns.ClaudeSessionId (null for existing turns: their next question rebuilds context from text once).
    private static async Task ToV2Async(DbConnection conn, DbTransaction tx)
    {
        var columns = await ColumnsAsync(conn, tx, "Turns");
        if (columns.Count > 0 && !columns.Contains("ClaudeSessionId"))
            await ExecAsync(conn, "ALTER TABLE Turns ADD COLUMN ClaudeSessionId TEXT NULL", tx);
    }

    // v2 → v3: pinned repos.
    private static async Task ToV3Async(DbConnection conn, DbTransaction tx)
    {
        foreach (var table in new[] { "Sessions", "Turns" })
        {
            var columns = await ColumnsAsync(conn, tx, table);
            if (columns.Count > 0 && !columns.Contains("CodeReposJson"))
                await ExecAsync(conn, $"ALTER TABLE {table} ADD COLUMN CodeReposJson TEXT NULL", tx);
        }
    }

    /// <summary>The pre-v1 flag encoding → (canonical ids, label, glyph), using the built-in mode defaults.</summary>
    public static (string ids, string label, string glyph) FromLegacyFlags(long flags)
    {
        string[] bitIds = ["illustrate", "brief", "example", "restate", "etymology"];
        var ids = bitIds.Where((_, i) => (flags & (1L << i)) != 0).ToList();
        var modes = GuidanceModes.Defaults.Where(d => ids.Contains(d.Id)).ToList();
        return (GuidanceModes.Key(ids), GuidanceModes.Label(modes), GuidanceModes.Glyph(modes));
    }

    private static async Task<HashSet<string>> ColumnsAsync(DbConnection conn, DbTransaction tx, string table)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) set.Add(r.GetString(0));
        return set;
    }

    private static void AddParam(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private static async Task ExecAsync(DbConnection conn, string sql, DbTransaction? tx = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }
}

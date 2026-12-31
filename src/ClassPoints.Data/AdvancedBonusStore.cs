namespace ClassPoints.Data;

/// <summary>
/// 高级加分工作区的本机存储。
///
/// 只读写 <c>advanced_bonus_workspaces</c> 这一张表：
/// - 不写 outbox，不进任何同步实体列表，云端与其他设备完全收不到；
/// - 不碰 user_version，旧版客户端打开同一个库会忽略这张表；
/// - 跟随本机 SQLite 库走，--db 指到临时目录时草稿也落在临时目录。
/// </summary>
public sealed class AdvancedBonusStore(Database db)
{
    private const string TableSql = """
        CREATE TABLE IF NOT EXISTS advanced_bonus_workspaces (
          class_key TEXT PRIMARY KEY, json TEXT NOT NULL, updated_at INTEGER NOT NULL
        )
        """;

    public Core.AdvancedBonusWorkspace? Load(string classKey)
    {
        using var conn = db.Open();
        EnsureTable(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT json FROM advanced_bonus_workspaces WHERE class_key = $k";
        cmd.Parameters.AddWithValue("$k", classKey ?? "");
        if (cmd.ExecuteScalar() is not string json || string.IsNullOrWhiteSpace(json)) return null;
        try { return Core.AdvancedBonusJson.Deserialize(json); }
        catch { return null; } // 草稿损坏时给空白工作台，不能把整页拖崩
    }

    public void Save(string classKey, Core.AdvancedBonusWorkspace ws)
    {
        ws.UpdatedAt = Core.Clock.NowMs();
        var json = Core.AdvancedBonusJson.Serialize(ws);
        using var conn = db.Open();
        EnsureTable(conn);
        Database.Exec(conn, null, """
            INSERT INTO advanced_bonus_workspaces (class_key, json, updated_at)
            VALUES ($k, $j, $at)
            ON CONFLICT(class_key) DO UPDATE SET json = excluded.json, updated_at = excluded.updated_at
            """, ("$k", classKey ?? ""), ("$j", json), ("$at", ws.UpdatedAt));
    }

    public void Delete(string classKey)
    {
        using var conn = db.Open();
        EnsureTable(conn);
        Database.Exec(conn, null, "DELETE FROM advanced_bonus_workspaces WHERE class_key = $k", ("$k", classKey ?? ""));
    }

    public int RowCount(string classKey)
    {
        using var conn = db.Open();
        EnsureTable(conn);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM advanced_bonus_workspaces WHERE class_key = $k";
        cmd.Parameters.AddWithValue("$k", classKey ?? "");
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static void EnsureTable(Microsoft.Data.Sqlite.SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = TableSql;
        cmd.ExecuteNonQuery();
    }
}

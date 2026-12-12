using Microsoft.Data.Sqlite;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>
/// DatabaseInitializer：启动完整性检查（quick_check）、损坏备份后重建、灌内置种子（幂等）。
/// 设计口径（4.6/4.8）：损坏则备份后重建 → 内置频道数据重新灌入 → 收藏/设置如实丢失并告知。
/// </summary>
public sealed class DatabaseInitializer(Db db, string dbPath, string? seedFilePath = null) : IDatabaseInitializer
{
    private const string SchemaResourceName = "TaoLive.Data.Schema.sql";

    public async Task<bool> EnsureDatabaseAsync(CancellationToken ct)
    {
        var isNew = !File.Exists(dbPath);
        if (isNew)
        {
            await ApplySchemaAsync(ct);
            return true;
        }

        var healthy = await QuickCheckAsync(ct);
        if (healthy)
        {
            await EnsureColumnsAsync(ct); // 旧库补列（CREATE IF NOT EXISTS 不加列）：label 等后加字段
            return false;
        }

        // 损坏：备份后重建（备份文件名带时间戳，不覆盖旧备份）。
        // 全量审核 2026-12-08：Move 失败不再直接删原库（防误删可救数据），降级改名留档后照常重建。
        var backup = dbPath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        try { File.Move(dbPath, backup); }
        catch (IOException)
        {
            try { File.Copy(dbPath, backup, overwrite: true); File.Delete(dbPath); }
            catch (IOException)
            {
                try { File.Move(dbPath, dbPath + ".locked-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss")); }
                catch (IOException) { File.Delete(dbPath); } // 保底：留档全失败才删，重建必须能走
            }
        }
        // WAL 残留一并清掉，防旧损坏页被复用。
        TryDelete(dbPath + "-wal");
        TryDelete(dbPath + "-shm");
        await ApplySchemaAsync(ct);
        return true;
    }

    public async Task SeedBuiltinAsync(CancellationToken ct)
    {
        // 幂等：种子文件不存在则跳过（素材对齐后由界面班填充 Resources/builtin_seed.json）。
        if (seedFilePath is null || !File.Exists(seedFilePath)) return;

        var json = await File.ReadAllTextAsync(seedFilePath, ct);
        await BuiltinSeed.ApplyAsync(db, json, ct);
    }

    private async Task<bool> QuickCheckAsync(CancellationToken ct)
    {
        try
        {
            return await db.WriteAsync(c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA quick_check";
                var result = cmd.ExecuteScalar() as string;
                return result == "ok";
            }, ct);
        }
        catch (SqliteException)
        {
            return false; // 连 quick_check 都抛异常视为损坏，走重建。
        }
    }

    private async Task ApplySchemaAsync(CancellationToken ct)
    {
        var schema = await ReadSchemaAsync(ct);
        await db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = schema;
            cmd.ExecuteNonQuery();
        }, ct);
    }

    /// <summary>旧库补列（老板令 12-02 19:2x 源取名批）：CREATE TABLE IF NOT EXISTS 对已存在的表不加新列，
    /// 升级安装的旧库缺列会让仓储读写炸。按 pragma table_info 逐列核对，缺哪列补哪列（幂等）。</summary>
    private async Task EnsureColumnsAsync(CancellationToken ct)
    {
        await db.WriteAsync(c =>
        {
            EnsureColumns(c, "sources",
                ("ticket_kind", "ticket_kind TEXT NOT NULL DEFAULT 'direct'"),
                ("label", "label TEXT"));
            // 测速样本列（老板 2026-12-02 令「4项马上铺开设计落码真接线」）：旧库补 speed_kbps
            EnsureColumns(c, "source_stats",
                ("speed_kbps", "speed_kbps REAL"));
            // 台号列（老板 2026-12-13 令「台号就是台号」）：旧库补 channel_no，内置台按库内
            // sort_order（=定稿清单台号，预置库同源生成）回填；订阅/手工台 0=无定稿台号。
            EnsureColumns(c, "channels",
                ("channel_no", "channel_no INTEGER NOT NULL DEFAULT 0"),
                ("seed_key", "seed_key TEXT"));
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "UPDATE channels SET channel_no=sort_order WHERE origin='builtin' AND channel_no=0 AND sort_order>0";
                cmd.ExecuteNonQuery();
            }
        }, ct);
    }

    private static void EnsureColumns(SqliteConnection c, string table, params (string Name, string Ddl)[] columns)
    {
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA table_info({table})";
            using var r = cmd.ExecuteReader();
            while (r.Read()) have.Add(r.GetString(1));
        }
        foreach (var (name, ddl) in columns)
        {
            if (have.Contains(name)) continue;
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {ddl}";
            cmd.ExecuteNonQuery();
        }
    }

    private static async Task<string> ReadSchemaAsync(CancellationToken ct)
    {
        // 嵌入资源优先（随包内置），退回源码旁路文件（开发期）。
        var asm = typeof(DatabaseInitializer).Assembly;
        var resourceName = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("Schema.sql", StringComparison.Ordinal));
        if (resourceName is not null)
        {
            using var stream = asm.GetManifestResourceStream(resourceName)!;
            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync(ct);
        }
        var path = Path.Combine(AppContext.BaseDirectory, "Schema.sql");
        if (File.Exists(path)) return await File.ReadAllTextAsync(path, ct);
        throw new TaoLiveException(ErrorCode.Internal, "建表脚本缺失：Schema.sql 未随包发布。");
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { /* 备份重建路径尽力清理 */ }
    }
}

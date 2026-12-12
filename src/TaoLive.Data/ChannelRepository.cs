using Microsoft.Data.Sqlite;
using TaoLive.Contracts;

namespace TaoLive.Data;

/// <summary>ChannelRepository：channels 表 CRUD。内置频道只停用不删（SetEnabledAsync）。</summary>
public sealed class ChannelRepository(Db db) : IChannelRepository
{
    public async Task<ChannelEntity?> GetByIdAsync(long channelId, CancellationToken ct)
    {
        return await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT channel_id,name,short_name,category,logo_path,origin,sort_order,channel_no,enabled,created_at,updated_at,seed_key FROM channels WHERE channel_id=@id";
            cmd.Parameters.AddWithValue("@id", channelId);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Map(r) : null;
        }, ct);
    }

    public async Task<IReadOnlyList<ChannelEntity>> GetByCategoryAsync(string category, CancellationToken ct)
    {
        return await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT channel_id,name,short_name,category,logo_path,origin,sort_order,channel_no,enabled,created_at,updated_at,seed_key FROM channels WHERE category=@cat ORDER BY sort_order,channel_id";
            cmd.Parameters.AddWithValue("@cat", category);
            return ReadList(cmd);
        }, ct);
    }

    /// <summary>按种子稳定键找台（整改 2026-12-13 令）：内置台身份挂 seed_key，命中即唯一（部分唯一索引兜底）。</summary>
    public async Task<ChannelEntity?> FindBySeedKeyAsync(string seedKey, CancellationToken ct)
    {
        return await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT channel_id,name,short_name,category,logo_path,origin,sort_order,channel_no,enabled,created_at,updated_at,seed_key FROM channels WHERE seed_key=@sk LIMIT 1";
            cmd.Parameters.AddWithValue("@sk", seedKey);
            using var r = cmd.ExecuteReader();
            return r.Read() ? Map(r) : null;
        }, ct);
    }

    public async Task<ChannelEntity?> FindByNameAsync(string normalizedName, CancellationToken ct)
    {
        // 并源批 2026-12-03 修：调用方传入的是归一化名（BuiltinSeed.NormalizeName：去空格+大写），
        // 原实现拿它对原始 name 列做 COLLATE NOCASE 等值匹配——带空格的台名（CCTV16 4K）永远查不中，
        // 每次灌种都重复建台（预置库重建实测 CCTV16 4K 出现两行）。改为全表读出后按同一归一口径比对
        // （入参也过一遍归一，大小写不敏感口径保持），频道表量级数百行、灌种每台一次，代价可忽略。
        var wanted = BuiltinSeed.NormalizeName(normalizedName);
        return await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT channel_id,name,short_name,category,logo_path,origin,sort_order,channel_no,enabled,created_at,updated_at,seed_key FROM channels";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var e = Map(r);
                if (BuiltinSeed.NormalizeName(e.Name) == wanted) return e;
            }
            return null;
        }, ct);
    }

    public async Task<IReadOnlyList<ChannelEntity>> GetPageAsync(int offset, int limit, CancellationToken ct)
    {
        return await db.ReadAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT channel_id,name,short_name,category,logo_path,origin,sort_order,channel_no,enabled,created_at,updated_at,seed_key FROM channels WHERE enabled=1 ORDER BY sort_order,channel_id LIMIT @l OFFSET @o";
            cmd.Parameters.AddWithValue("@l", limit);
            cmd.Parameters.AddWithValue("@o", offset);
            return ReadList(cmd);
        }, ct);
    }

    public async Task<long> InsertAsync(ChannelEntity e, CancellationToken ct)
    {
        return await db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"INSERT INTO channels(name,short_name,category,logo_path,origin,sort_order,channel_no,enabled,created_at,updated_at,seed_key)
VALUES(@name,@short,@cat,@logo,@origin,@sort,@chno,@enabled,@created,@updated,@seedkey); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("@name", e.Name);
            cmd.Parameters.AddWithValue("@short", (object?)e.ShortName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@cat", e.Category);
            cmd.Parameters.AddWithValue("@logo", (object?)e.LogoPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@origin", e.Origin);
            cmd.Parameters.AddWithValue("@sort", e.SortOrder);
            cmd.Parameters.AddWithValue("@chno", e.ChannelNo);
            cmd.Parameters.AddWithValue("@enabled", e.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@created", string.IsNullOrEmpty(e.CreatedAt) ? DbMapping.NowIso() : e.CreatedAt);
            cmd.Parameters.AddWithValue("@updated", string.IsNullOrEmpty(e.UpdatedAt) ? DbMapping.NowIso() : e.UpdatedAt);
            cmd.Parameters.AddWithValue("@seedkey", (object?)e.SeedKey ?? DBNull.Value);
            return (long)cmd.ExecuteScalar()!;
        }, ct);
    }

    public Task UpdateAsync(ChannelEntity e, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = @"UPDATE channels SET name=@name,short_name=@short,category=@cat,logo_path=@logo,origin=@origin,sort_order=@sort,channel_no=@chno,enabled=@enabled,updated_at=@updated,seed_key=@seedkey WHERE channel_id=@id";
            cmd.Parameters.AddWithValue("@id", e.ChannelId);
            cmd.Parameters.AddWithValue("@name", e.Name);
            cmd.Parameters.AddWithValue("@short", (object?)e.ShortName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@cat", e.Category);
            cmd.Parameters.AddWithValue("@logo", (object?)e.LogoPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@origin", e.Origin);
            cmd.Parameters.AddWithValue("@sort", e.SortOrder);
            cmd.Parameters.AddWithValue("@chno", e.ChannelNo);
            cmd.Parameters.AddWithValue("@enabled", e.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@updated", DbMapping.NowIso());
            cmd.Parameters.AddWithValue("@seedkey", (object?)e.SeedKey ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }, ct);

    public Task SetEnabledAsync(long channelId, bool enabled, CancellationToken ct)
        => db.WriteAsync(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE channels SET enabled=@en,updated_at=@u WHERE channel_id=@id";
            cmd.Parameters.AddWithValue("@en", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("@u", DbMapping.NowIso());
            cmd.Parameters.AddWithValue("@id", channelId);
            cmd.ExecuteNonQuery();
        }, ct);

    internal static ChannelEntity Map(SqliteDataReader r) => new()
    {
        ChannelId = r.GetInt64(0),
        Name = r.GetString(1),
        ShortName = r.IsDBNull(2) ? null : r.GetString(2),
        Category = r.GetString(3),
        LogoPath = r.IsDBNull(4) ? null : r.GetString(4),
        Origin = r.GetString(5),
        SortOrder = r.GetInt32(6),
        ChannelNo = r.GetInt32(7),
        Enabled = r.GetInt64(8) != 0,
        CreatedAt = r.GetString(9),
        UpdatedAt = r.GetString(10),
        SeedKey = r.IsDBNull(11) ? null : r.GetString(11),
    };

    internal static IReadOnlyList<ChannelEntity> ReadList(SqliteCommand cmd)
    {
        using var r = cmd.ExecuteReader();
        List<ChannelEntity> list = [];
        while (r.Read()) list.Add(Map(r));
        return list;
    }
}

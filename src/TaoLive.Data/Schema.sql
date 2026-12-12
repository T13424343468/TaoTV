-- TaoLive 新一代 · 13 张表 DDL（设计书第二部分，编码唯一依据）
-- SQLite，WAL 模式；时间统一 ISO8601 文本（带 UTC 偏移）；布尔统一 INTEGER 0/1。

PRAGMA journal_mode = WAL;

-- 2.1 channels（频道主表）
CREATE TABLE IF NOT EXISTS channels (
    channel_id   INTEGER PRIMARY KEY AUTOINCREMENT,
    name         TEXT NOT NULL,
    short_name   TEXT,
    category     TEXT NOT NULL DEFAULT '其他',
    logo_path    TEXT,
    origin       TEXT NOT NULL DEFAULT 'builtin',
    sort_order   INTEGER NOT NULL DEFAULT 0,
    channel_no   INTEGER NOT NULL DEFAULT 0,
    enabled      INTEGER NOT NULL DEFAULT 1,
    created_at   TEXT NOT NULL,
    updated_at   TEXT NOT NULL,
    seed_key     TEXT
);
CREATE INDEX IF NOT EXISTS idx_channels_category ON channels(category);
-- 种子稳定键唯一（整改 2026-12-13 令「逻辑主键与业务字段独立」）：内置台身份挂 seed_key
-- （静态表锚 c_cctv1 形态），台名只是业务数据——改名不丢身份、灌种不重号。
CREATE UNIQUE INDEX IF NOT EXISTS idx_channels_seed_key ON channels(seed_key) WHERE seed_key IS NOT NULL;
CREATE INDEX IF NOT EXISTS idx_channels_name ON channels(name);

-- 2.2 feeds（订阅源表）
CREATE TABLE IF NOT EXISTS feeds (
    feed_id              INTEGER PRIMARY KEY AUTOINCREMENT,
    name                 TEXT NOT NULL,
    url                  TEXT NOT NULL UNIQUE,
    kind                 TEXT NOT NULL DEFAULT 'user',
    format               TEXT NOT NULL DEFAULT 'auto',
    sync_interval_hours  INTEGER NOT NULL DEFAULT 24,
    last_sync_at         TEXT,
    last_sync_status     TEXT NOT NULL DEFAULT 'pending',
    fail_count           INTEGER NOT NULL DEFAULT 0,
    enabled              INTEGER NOT NULL DEFAULT 1
);

-- 2.3 sources（源主表）
CREATE TABLE IF NOT EXISTS sources (
    source_id       INTEGER PRIMARY KEY AUTOINCREMENT,
    url             TEXT NOT NULL UNIQUE,
    source_type     TEXT NOT NULL,
    headers         TEXT,
    origin_feed_id  INTEGER REFERENCES feeds(feed_id),
    status          TEXT NOT NULL DEFAULT 'unknown',
    quality_score   REAL NOT NULL DEFAULT 0,
    blacklisted     INTEGER NOT NULL DEFAULT 0,
    last_check_at   TEXT,
    created_at      TEXT NOT NULL,
    ticket_kind     TEXT NOT NULL DEFAULT 'direct',
    label           TEXT
);
CREATE INDEX IF NOT EXISTS idx_sources_status ON sources(status);
CREATE INDEX IF NOT EXISTS idx_sources_score ON sources(quality_score DESC);

-- 2.4 channel_sources（频道-源关联）
CREATE TABLE IF NOT EXISTS channel_sources (
    channel_id  INTEGER NOT NULL REFERENCES channels(channel_id),
    source_id   INTEGER NOT NULL REFERENCES sources(source_id),
    priority    INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (channel_id, source_id)
);
CREATE INDEX IF NOT EXISTS idx_cs_channel ON channel_sources(channel_id, priority);

-- 2.5 source_stats（源质量流水；仅保留每源最近 100 条）
CREATE TABLE IF NOT EXISTS source_stats (
    stat_id      INTEGER PRIMARY KEY AUTOINCREMENT,
    source_id    INTEGER NOT NULL REFERENCES sources(source_id),
    check_at     TEXT NOT NULL,
    success      INTEGER NOT NULL,
    latency_ms   INTEGER,
    fail_reason  TEXT,
    net_class    TEXT NOT NULL DEFAULT 'normal',
    speed_kbps   REAL
);
CREATE INDEX IF NOT EXISTS idx_stats_source ON source_stats(source_id, check_at);

-- 2.6 watch_stats（观看习惯表，按频道聚合不存流水）
CREATE TABLE IF NOT EXISTS watch_stats (
    channel_id       INTEGER PRIMARY KEY REFERENCES channels(channel_id),
    watch_count      INTEGER NOT NULL DEFAULT 0,
    total_seconds    INTEGER NOT NULL DEFAULT 0,
    last_watched_at  TEXT,
    habit_score      REAL NOT NULL DEFAULT 0,
    updated_at       TEXT NOT NULL
);

-- 2.7 favorites（收藏；频道清理级联删除）
CREATE TABLE IF NOT EXISTS favorites (
    channel_id  INTEGER PRIMARY KEY REFERENCES channels(channel_id) ON DELETE CASCADE,
    added_at    TEXT NOT NULL
);

-- 2.8 play_history（播放记录；每频道仅保留最新一条）
CREATE TABLE IF NOT EXISTS play_history (
    record_id         INTEGER PRIMARY KEY AUTOINCREMENT,
    channel_id        INTEGER NOT NULL REFERENCES channels(channel_id),
    played_at         TEXT NOT NULL,
    position_seconds  INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS idx_history_time ON play_history(played_at DESC);
CREATE UNIQUE INDEX IF NOT EXISTS idx_history_channel_latest ON play_history(channel_id, played_at DESC);

-- 2.9 settings（设置键值）
CREATE TABLE IF NOT EXISTS settings (
    key          TEXT PRIMARY KEY,
    value        TEXT,
    updated_at   TEXT NOT NULL
);

-- 2.10 source_probe_queue（探活队列表）
CREATE TABLE IF NOT EXISTS source_probe_queue (
    source_id    INTEGER PRIMARY KEY REFERENCES sources(source_id),
    due_at       TEXT NOT NULL,
    priority     INTEGER NOT NULL DEFAULT 0,
    fail_streak  INTEGER NOT NULL DEFAULT 0
);

-- 2.11 user_prefs（用户偏好表，JSON 结构化偏好）
CREATE TABLE IF NOT EXISTS user_prefs (
    pref_key    TEXT PRIMARY KEY,
    pref_value  TEXT NOT NULL,
    updated_at  TEXT NOT NULL
);

-- 2.12 resources（资源清单表）
CREATE TABLE IF NOT EXISTS resources (
    res_key    TEXT PRIMARY KEY,
    res_path   TEXT NOT NULL,
    res_kind   TEXT NOT NULL
);

-- 2.13 epg_programs（节目单表；UNIQUE 去重，频道清理级联删除）
CREATE TABLE IF NOT EXISTS epg_programs (
    epg_id       INTEGER PRIMARY KEY AUTOINCREMENT,
    channel_id   INTEGER NOT NULL REFERENCES channels(channel_id) ON DELETE CASCADE,
    start_time   TEXT NOT NULL,
    end_time     TEXT NOT NULL,
    title        TEXT NOT NULL,
    description  TEXT,
    updated_at   TEXT NOT NULL,
    UNIQUE(channel_id, start_time, title)
);
CREATE INDEX IF NOT EXISTS idx_epg_channel_time ON epg_programs(channel_id, start_time);

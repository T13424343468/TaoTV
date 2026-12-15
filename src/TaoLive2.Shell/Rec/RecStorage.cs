using Android.Content;
using Android.Provider;

namespace TaoLive2.Shell.Rec;

/// <summary>存储条目（合集页文件行/目录行通用）。</summary>
public sealed class RecEntry
{
    public string Name { get; init; } = "";
    public bool IsDir { get; init; }
    public long Bytes { get; init; }
    /// <summary>直连模式=完整路径；SAF 模式=文档 URI 字符串。</summary>
    public string Handle { get; init; } = "";
}

/// <summary>
/// 录制总目录存储（PRD 4.3 技术路径二选一定稿：SAF tree URI + ContentResolver 流式写入为主，
/// 直连公共目录可写时直落文件。合集=总目录下子目录；录制产物=合集目录内分片+本地 m3u8）。
/// </summary>
public sealed class RecStorage
{
    private readonly Context _ctx;
    public string? SafUri { get; }
    public string? DirectPath { get; }
    public bool IsSaf => SafUri is not null;

    private RecStorage(Context ctx, string? safUri, string? directPath)
    {
        _ctx = ctx;
        SafUri = safUri;
        DirectPath = directPath;
    }

    /// <summary>按当前配置建存储句柄（未配置返回 null；SAF 失效自动回落直连探测）。</summary>
    public static RecStorage? Open(Context ctx)
    {
        var saf = RecPrefs.RootUri;
        if (!string.IsNullOrEmpty(saf) && Android.Net.Uri.Parse(saf) is { } tree)
            return new RecStorage(ctx, saf, null);
        var direct = RecPrefs.RootPath;
        if (!string.IsNullOrEmpty(direct) && WritableDir(direct))
            return new RecStorage(ctx, null, direct);
        return null;
    }

    /// <summary>直连公共目录可写探测（Android 11+ 任意公共目录默认只读，探测失败交 SAF）。</summary>
    public static bool WritableDir(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            var probe = Path.Combine(path, ".taotv_probe");
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    // ---------- 目录与文件操作（合集管理页 + 录制引擎共用） ----------

    /// <summary>列总目录（合集）：子目录列表。</summary>
    public List<RecEntry> ListAlbums()
    {
        var list = new List<RecEntry>();
        if (IsSaf)
        {
            foreach (var (name, uri, isDir, size) in SafChildren(TreeDocUri()))
                if (isDir) list.Add(new RecEntry { Name = name, IsDir = true, Handle = uri.ToString()! });
        }
        else if (DirectPath is { } root)
        {
            foreach (var dir in Directory.EnumerateDirectories(root).OrderBy(p => p, StringComparer.Ordinal))
                list.Add(new RecEntry { Name = Path.GetFileName(dir), IsDir = true, Handle = dir });
        }
        return list;
    }

    /// <summary>列合集内文件（录制产物：.m3u8 清单与 .ts 分片；体积实算）。</summary>
    public List<RecEntry> ListFiles(string albumHandle)
    {
        var list = new List<RecEntry>();
        if (IsSaf)
        {
            if (Android.Net.Uri.Parse(albumHandle) is not { } dir)
                return list;
            foreach (var (name, uri, isDir, size) in SafChildren(dir))
                if (!isDir) list.Add(new RecEntry { Name = name, IsDir = false, Bytes = size, Handle = uri.ToString()! });
        }
        else
        {
            foreach (var f in Directory.EnumerateFiles(albumHandle).OrderBy(p => p, StringComparer.Ordinal))
            {
                var fi = new FileInfo(f);
                list.Add(new RecEntry { Name = fi.Name, IsDir = false, Bytes = fi.Length, Handle = f });
            }
        }
        return list;
    }

    /// <summary>建合集（子目录；重名自动缀序号）。</summary>
    public string CreateAlbum(string name)
    {
        var unique = UniqueName(name, n => HasAlbum(n));
        if (IsSaf)
        {
            var parent = TreeDocUri();
            var uri = DocumentsContract.CreateDocument(_ctx.ContentResolver!, parent,
                DocumentsContract.Document.MimeTypeDir, unique)
                ?? throw new IOException("SAF 建目录失败");
            return uri.ToString()!;
        }
        var dir = Path.Combine(DirectPath!, unique);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>重命名合集（PRD 5：重命名合集=重命名目录，文件不动）。</summary>
    public void RenameAlbum(string albumHandle, string newName)
    {
        if (IsSaf)
        {
            if (Android.Net.Uri.Parse(albumHandle) is not { } dirU) throw new IOException("合集句柄失效");
            var renamed = DocumentsContract.RenameDocument(_ctx.ContentResolver!, dirU, newName);
            Android.Util.Log.Info("TaoTVShell", $"RenameAlbum ok={renamed is not null}"); // 云测链路实锤用
        }
        else
        {
            var parent = Path.GetDirectoryName(albumHandle)!;
            var target = Path.Combine(parent, newName);
            if (Directory.Exists(target)) throw new IOException("同名合集已存在");
            Directory.Move(albumHandle, target);
        }
    }

    /// <summary>删除合集（PRD 5：二次确认与文件数清点交界面，这里只删）。</summary>
    public void DeleteAlbum(string albumHandle)
    {
        if (IsSaf)
        {
            if (Android.Net.Uri.Parse(albumHandle) is { } uri)
            {
                Android.Util.Log.Info("TaoTVShell", "DeleteAlbum begin: " + albumHandle); // 云测链路实锤用（Run#50：ok 日志缺失，需分辨 onPick 未触发 / Parse 失败 / DeleteDocument 抛异常）
                var ok = DocumentsContract.DeleteDocument(_ctx.ContentResolver!, uri);
                Android.Util.Log.Info("TaoTVShell", $"DeleteAlbum ok={ok}"); // 云测链路实锤用（Run#49：确认删除后合集仍在、无异常 toast）
            }
            else Android.Util.Log.Info("TaoTVShell", "DeleteAlbum SKIP: uri parse null"); // 云测链路实锤用
        }
        else if (Directory.Exists(albumHandle)) Directory.Delete(albumHandle, true);
    }

    /// <summary>
    /// 删除录制（PRD 4.2 产物形态：m3u8 清单+分片=一个录制单元）。删清单连带删其引用分片；
    /// 其余清单仍引用的共享分片保留；清单读不到时只删清单本身。返回连带删除的分片数。
    /// </summary>
    public int DeleteRecording(string albumHandle, string m3u8Handle)
    {
        var refs = ReadM3u8Refs(albumHandle, m3u8Handle);
        var files = ListFiles(albumHandle).Where(f => !f.IsDir).ToList();
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
            if (f.Name.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(f.Handle, m3u8Handle, StringComparison.Ordinal))
                foreach (var n in ReadM3u8Refs(albumHandle, f.Handle)) kept.Add(n);
        int segs = 0;
        foreach (var f in files)
            if (refs.Contains(f.Name) && !kept.Contains(f.Name))
            {
                try { DeleteFile(f.Handle); segs++; } catch { /* 单分片失败不阻断，清单仍删 */ }
            }
        DeleteFile(m3u8Handle);
        return segs;
    }

    /// <summary>读取 m3u8 清单引用的分片名（非 # 行去路径取文件名；绝对 URL/路径不属本合集不计）。</summary>
    internal HashSet<string> ReadM3u8Refs(string albumHandle, string m3u8Handle)
        => [.. ReadM3u8Segs(albumHandle, m3u8Handle).Select(s => s.Name)];

    /// <summary>
    /// 读取 m3u8 清单的分片（文件名+时长秒）：合成重试用（TsRemuxer 需逐片时长对齐时间轴）。
    /// #EXTINF 取时长；缺时长按 10 秒兜底（HLS 直播切片标称值）。
    /// </summary>
    internal List<(string Name, double DurSec)> ReadM3u8Segs(string albumHandle, string m3u8Handle)
    {
        var segs = new List<(string Name, double DurSec)>();
        try
        {
            string text;
            if (IsSaf)
            {
                if (Android.Net.Uri.Parse(m3u8Handle) is not { } uri) return segs;
                using var stream = _ctx.ContentResolver!.OpenInputStream(uri);
                if (stream is null) return segs;
                using var reader = new StreamReader(stream);
                text = reader.ReadToEnd();
            }
            else
            {
                if (!File.Exists(m3u8Handle)) return segs;
                text = File.ReadAllText(m3u8Handle);
            }
            double dur = 0;
            foreach (var raw in text.Split('\n', '\r'))
            {
                var line = raw.Trim();
                if (line.StartsWith("#EXTINF:", StringComparison.Ordinal))
                {
                    var body = line["#EXTINF:".Length..];
                    var cut = body.IndexOf(',');
                    _ = double.TryParse(cut >= 0 ? body[..cut] : body, System.Globalization.CultureInfo.InvariantCulture, out dur);
                }
                else if (line.Length > 0 && !line.StartsWith("#"))
                {
                    if (line.Contains("://") || line.StartsWith("/")) continue;
                    segs.Add((Path.GetFileName(line), dur > 0 ? dur : 10));
                    dur = 0;
                }
            }
        }
        catch { /* 清单读不到按无分片处理 */ }
        return segs;
    }

    /// <summary>删除录制文件。</summary>
    public void DeleteFile(string fileHandle)
    {
        if (IsSaf)
        {
            if (Android.Net.Uri.Parse(fileHandle) is { } uri)
            {
                var ok = DocumentsContract.DeleteDocument(_ctx.ContentResolver!, uri);
                Android.Util.Log.Info("TaoTVShell", $"DeleteFile ok={ok}"); // 云测链路实锤用
            }
        }
        else if (File.Exists(fileHandle)) File.Delete(fileHandle);
    }

    /// <summary>重命名录制文件（.m3u8 清单与 .ts 分片通用；SAF 走 RenameDocument）。返回改名后的有效句柄（SAF 提供方可能换发新 URI）。</summary>
    public string RenameFile(string fileHandle, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName)) throw new IOException("名称不能为空");
        newName = newName.Trim();
        if (IsSaf)
        {
            if (Android.Net.Uri.Parse(fileHandle) is not { } uri) throw new IOException("文件句柄失效");
            var renamed = DocumentsContract.RenameDocument(_ctx.ContentResolver!, uri, newName);
            return renamed?.ToString() ?? throw new IOException("SAF 改名失败");
        }
        if (!File.Exists(fileHandle)) throw new IOException("文件不存在");
        var target = Path.Combine(Path.GetDirectoryName(fileHandle)!, newName);
        if (File.Exists(target)) throw new IOException("同名文件已存在");
        File.Move(fileHandle, target);
        return target;
    }

    /// <summary>合集内文件总占用（字节）。</summary>
    public long AlbumBytes(string albumHandle)
        => ListFiles(albumHandle).Where(f => !f.IsDir).Sum(f => f.Bytes);

    /// <summary>总目录剩余空间（字节；PRD 4.3：StatFs 为主，SAF 路径兜底估算）。</summary>
    public long FreeBytes()
    {
        if (!IsSaf && DirectPath is { } path)
        {
            try
            {
                var stat = new Android.OS.StatFs(path);
                return stat.AvailableBlocksLong * stat.BlockSizeLong;
            }
            catch { return 0; }
        }
        // SAF：部分 ROM 下 document tree 余量查询不准，兜底按外部存储整体余量估算
        try
        {
            var ext = _ctx.GetExternalFilesDir(null)!.AbsolutePath!;
            var stat = new Android.OS.StatFs(ext);
            return stat.AvailableBlocksLong * stat.BlockSizeLong;
        }
        catch { return 0; }
    }

    // ---------- 录制引擎写入口 ----------

    /// <summary>在合集目录内建文件并开写（录制分片/清单落盘；返回可写流与提交句柄）。</summary>
    public Stream CreateWrite(string albumHandle, string fileName)
    {
        if (IsSaf)
        {
            if (Android.Net.Uri.Parse(albumHandle) is not { } dir) throw new IOException("合集句柄失效");
            var uri = DocumentsContract.CreateDocument(_ctx.ContentResolver!, dir, "application/octet-stream", fileName)
                ?? throw new IOException("SAF 建文件失败");
            return _ctx.ContentResolver!.OpenOutputStream(uri) ?? throw new IOException("SAF 打开输出流失败");
        }
        var path = Path.Combine(albumHandle, fileName);
        return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
    }

    /// <summary>合集目录句柄（录制会话建合集目录后拿句柄）。</summary>
    public string EnsureAlbum(string name)
    {
        var existing = ListAlbums().FirstOrDefault(a => a.Name == name);
        return existing?.Handle ?? CreateAlbum(name);
    }

    /// <summary>合集目录内是否已有同名文件（断点续录/重名分片判定）。</summary>
    public bool FileExists(string albumHandle, string fileName)
        => ListFiles(albumHandle).Any(f => f.Name == fileName);

    // ---------- 重封装（PRD 4.4 MP4 合成）辅助 ----------

    /// <summary>应用缓存目录（SAF 合成临时落位用）。</summary>
    public string CacheDirPath => _ctx.CacheDir!.AbsolutePath!;

    // ---------- 录制临时会话目录（2026-12-15 老板令：临时 TS 分片隐藏/隔离，成功失败都清理） ----------

    /// <summary>录制临时工作根：应用专属外部存储（Android/data 下，文件管理器不可见、媒体扫描不进
    /// 图库），外加 .nomedia 双保险。临时分片与中间清单只落这里，绝不进用户可见合集目录。</summary>
    public string TempRootPath
        => Path.Combine(_ctx.GetExternalFilesDir(null)?.AbsolutePath ?? _ctx.CacheDir!.AbsolutePath!, "rec-tmp");

    /// <summary>建录制会话临时目录（rec-tmp/&lt;sessionTag&gt;/，落 .nomedia 防个别机型扫描）。</summary>
    public string CreateTempSessionDir(string sessionTag)
    {
        var dir = Path.Combine(TempRootPath, sessionTag);
        Directory.CreateDirectory(dir);
        try { if (!File.Exists(Path.Combine(dir, ".nomedia"))) File.WriteAllText(Path.Combine(dir, ".nomedia"), ""); }
        catch { /* .nomedia 落盘失败不阻断：目录本身已在应用专属存储，扫描不可见 */ }
        return dir;
    }

    /// <summary>删录制会话临时目录（成功失败都清，老板 2026-12-15 令「临时文件必须清理」）。</summary>
    public void DeleteTempSessionDir(string sessionTag)
    {
        try { Directory.Delete(Path.Combine(TempRootPath, sessionTag), recursive: true); }
        catch { /* 清理失败不阻断收口：目录在应用专属存储，不碍用户视野 */ }
    }

    /// <summary>启动清扫：删全部临时会话目录（进程被杀的崩溃残留孤儿，临时文件必须清理口径）。</summary>
    public void SweepTempSessions()
    {
        try
        {
            if (!Directory.Exists(TempRootPath)) return;
            foreach (var d in Directory.EnumerateDirectories(TempRootPath))
                try { Directory.Delete(d, recursive: true); } catch { /* 单目录失败不挡其余 */ }
        }
        catch { /* 清扫失败不阻断启动 */ }
    }

    /// <summary>合集内按文件名解析句柄（SAF=文档 URI；直连=完整路径）。找不到返回 null。</summary>
    public string? FindFileHandle(string albumHandle, string fileName)
    {
        if (IsSaf)
            return ListFiles(albumHandle).FirstOrDefault(f => !f.IsDir && f.Name == fileName)?.Handle;
        var path = Path.Combine(albumHandle, fileName);
        return File.Exists(path) ? path : null;
    }

    /// <summary>在合集目录内建文件（重封装 MP4 落位；返回句柄，不打开流——MediaMuxer 需路径/描述符）。</summary>
    public string CreateFileHandle(string albumHandle, string fileName, string mime)
    {
        if (IsSaf)
        {
            if (Android.Net.Uri.Parse(albumHandle) is not { } dir) throw new IOException("合集句柄失效");
            var uri = DocumentsContract.CreateDocument(_ctx.ContentResolver!, dir, mime, fileName)
                ?? throw new IOException("SAF 建文件失败");
            return uri.ToString()!;
        }
        return Path.Combine(albumHandle, fileName);
    }

    /// <summary>按句柄开写（已存在的文件；SAF 走输出流，直连覆盖写）。</summary>
    public Stream OpenWriteByHandle(string fileHandle)
    {
        if (IsSaf)
        {
            if (Android.Net.Uri.Parse(fileHandle) is not { } uri) throw new IOException("文件句柄失效");
            return _ctx.ContentResolver!.OpenOutputStream(uri) ?? throw new IOException("SAF 打开输出流失败");
        }
        return new FileStream(fileHandle, FileMode.Create, FileAccess.Write, FileShare.None);
    }

    /// <summary>按句柄打开只读文件描述符（SAF=ContentResolver；直连=ParcelFileDescriptor.Open）。</summary>
    public Android.OS.ParcelFileDescriptor OpenReadDescriptor(string fileHandle)
    {
        if (IsSaf)
        {
            if (Android.Net.Uri.Parse(fileHandle) is not { } uri) throw new IOException("文件句柄失效");
            return _ctx.ContentResolver!.OpenFileDescriptor(uri, "r") ?? throw new IOException("SAF 打开文件失败");
        }
        return Android.OS.ParcelFileDescriptor.Open(new Java.IO.File(fileHandle), Android.OS.ParcelFileMode.ReadOnly)
            ?? throw new IOException("打开文件描述符失败");
    }

    // ---------- SAF 内部 ----------

    private Android.Net.Uri TreeDocUri()
    {
        var tree = Android.Net.Uri.Parse(SafUri!)!;
        return DocumentsContract.BuildDocumentUriUsingTree(tree, DocumentsContract.GetTreeDocumentId(tree))!;
    }

    private IEnumerable<(string Name, Android.Net.Uri Uri, bool IsDir, long Size)> SafChildren(Android.Net.Uri dirUri)
    {
        var children = DocumentsContract.BuildChildDocumentsUriUsingTree(dirUri, DocumentsContract.GetDocumentId(dirUri))!;
        var resolver = _ctx.ContentResolver!;
        var cursor = resolver.Query(children, null, null, null, null) ?? throw new IOException("SAF 查询失败");
        using (cursor)
        {
            while (cursor.MoveToNext())
            {
                var name = cursor.GetString(cursor.GetColumnIndex(DocumentsContract.Document.ColumnDisplayName)) ?? "";
                // 云测 Run#48 实锤：MIME 列是字符串（"vnd.android.document/directory"），GetInt 对非数字串恒返 0，
                // 与 MimeTypeDir.GetHashCode()（C# 串哈希）永不相等 → isDir 恒 false → ListAlbums 永远空、合集建了也看不见。
                // 改按字符串原值比较。
                var mime = cursor.GetString(cursor.GetColumnIndex(DocumentsContract.Document.ColumnMimeType)) ?? "";
                var isDir = mime == DocumentsContract.Document.MimeTypeDir;
                var size = cursor.GetLong(cursor.GetColumnIndex(DocumentsContract.Document.ColumnSize));
                var docId = cursor.GetString(cursor.GetColumnIndex(DocumentsContract.Document.ColumnDocumentId))!;
                var uri = DocumentsContract.BuildDocumentUriUsingTree(dirUri, docId)!;
                yield return (name, uri, isDir, size);
            }
        }
    }

    private bool HasAlbum(string name) => IsSaf
        ? ListAlbums().Any(a => a.Name == name)
        : Directory.Exists(Path.Combine(DirectPath!, name));

    /// <summary>重名自动缀序号（合集/文件通用）。</summary>
    private static string UniqueName(string name, Func<string, bool> taken)
    {
        if (!taken(name)) return name;
        for (int i = 2; i < 999; i++)
        {
            var candidate = $"{name} {i}";
            if (!taken(candidate)) return candidate;
        }
        return $"{name} {DateTime.Now:HHmmss}";
    }
}

using TaoLive.App;

// 预置库生成器（秒开即用 2026-12-02 老板令「建库建表提前建好，装好就有」）：
// 用与运行时完全同一套组合根代码（AppHost.InitAsync）现场建库+灌全部种子+落种子指纹，
// 产物 taolive.db 随安装包内置；首启直接从包内拷出（毫秒级），零建库零灌种；
// 升级装机保留用户库，指纹比对差异补灌（AppHost 条件化口径）。
// 用法：dotnet run --project tools/SeedBuilder -- <输出目录>
// 产物：<输出目录>/prebuilt_taotv.db（即 src/TaoLive.App/Resources/prebuilt_taotv.db 随包嵌入）。

var outDir = args.Length > 0 ? args[0] : ".";
Directory.CreateDirectory(outDir);
var workDir = Path.Combine(Path.GetTempPath(), "taolive-seedbuilder-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workDir);
try
{
    // 内核工厂给 null：InitAsync 只登记不解析（ISessionManager 惰性解析），生成期不触碰内核
    await AppHost.InitAsync(() => null!, workDir);
    var src = Path.Combine(workDir, "taotv.db");
    if (!File.Exists(src))
        throw new InvalidOperationException("生成失败：组合根未产出 taotv.db");
    var dst = Path.Combine(outDir, "prebuilt_taotv.db");
    File.Copy(src, dst, overwrite: true);
    var size = new FileInfo(dst).Length;
    Console.WriteLine($"预置库生成完成：{dst}（{size / 1024.0:F0} KB）");
}
finally
{
    try { Directory.Delete(workDir, recursive: true); } catch (IOException) { }
}

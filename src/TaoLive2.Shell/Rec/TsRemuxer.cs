using Android.Media;
using Java.Nio;

namespace TaoLive2.Shell.Rec;

// BufferInfo 是 MediaCodec 的嵌套类（Android.Media.MediaCodec.BufferInfo）
using BufferInfo = Android.Media.MediaCodec.BufferInfo;

/// <summary>
/// TS 分片 → 单 MP4 无损重封装（PRD 4.4 老板令 2026-12-10 修订）：封装级操作不重编码，画质零损失。
/// MediaExtractor 逐片解封装，样本原样交 MediaMuxer 写 MP4；时间戳跨片连续（PTS 逐片重置的源自动对齐）。
/// 合成失败上抛交调用方保留分片与清单待重试（PRD：合成失败不删原始录制）。
/// </summary>
public static class TsRemuxer
{
    /// <summary>
    /// 跨片时间戳对齐（纯函数，供单测）：PTS 连续直写；下片首样本时刻 ≤ 已写最大时刻
    /// （服务器逐片重置 PTS）时整体后移到最大时刻之后，保证 MP4 时间轴单调不回绕。
    /// </summary>
    public static long NextOffsetUs(long maxPtsUs, long firstSampleUs, long offsetUs)
        => firstSampleUs + offsetUs <= maxPtsUs ? maxPtsUs - firstSampleUs + 1000 : offsetUs;

    /// <summary>
    /// 重封装主流程：按序逐片解封装写 MP4。onProgressSec 每片完成回调已合成秒数（任务页进度条）。
    /// 输出落位：直连直接落目标路径；SAF 先落应用缓存临时文件，合成成功后拷入 SAF 文档
    /// （MediaMuxer 需真实路径，统一临时文件口径，API 26 以下无描述符构造）。
    /// tempDir 非空=分片在应用专属临时目录（2026-12-15 老板令隔离口径），直接按路径读；
    /// 空=旧口径按合集句柄读（历史遗留任务兼容）。
    /// </summary>
    public static void Remux(RecStorage storage, string albumHandle, string? tempDir,
        IReadOnlyList<(string Name, double DurSec)> segs, string mp4Name,
        Action<long>? onProgressSec = null, CancellationToken ct = default, Action<string>? onTrace = null)
    {
        if (segs.Count == 0) throw new IOException("无分片可合成");
        bool saf = storage.IsSaf;
        string outHandle;
        string outPath;
        string? tempPath = null;
        if (saf)
        {
            tempPath = Path.Combine(storage.CacheDirPath, $"taotv_mux_{Guid.NewGuid():N}.mp4");
            outPath = tempPath;
            outHandle = "";   // 合成成功后才建 SAF 文档（半成品不落账）
        }
        else
        {
            outPath = storage.CreateFileHandle(albumHandle, mp4Name, "video/mp4");
            outHandle = outPath;
        }
        try
        {
            Mux(storage, albumHandle, tempDir, segs, outPath, onProgressSec, onTrace, ct);
            if (saf)
            {
                outHandle = storage.CreateFileHandle(albumHandle, mp4Name, "video/mp4");
                using var src = File.OpenRead(tempPath!);
                using var dst = storage.OpenWriteByHandle(outHandle);
                src.CopyTo(dst);
            }
        }
        catch
        {
            // 半成品不落账：删输出，分片与清单原样保留待重试（PRD 4.4）
            if (outHandle.Length > 0) { try { storage.DeleteFile(outHandle); } catch { /* 删失败不掩盖原异常 */ } }
            throw;
        }
        finally
        {
            if (tempPath is not null) { try { File.Delete(tempPath); } catch { } }
        }
    }

    private static void Mux(RecStorage storage, string albumHandle, string? tempDir,
        IReadOnlyList<(string Name, double DurSec)> segs, string outPath,
        Action<long>? onProgressSec, Action<string>? onTrace, CancellationToken ct)
    {
        MediaMuxer? muxer = null;
        try
        {
            long maxPtsUs = -1;
            long offsetUs = 0;
            double doneSec = 0;
            int muxVideo = -1, muxAudio = -1;
            var buf = ByteBuffer.Allocate(4 * 1024 * 1024);   // 单样本上限（4K 帧量级余量充足）
            var info = new BufferInfo();

            foreach (var (name, durSec) in segs)
            {
                ct.ThrowIfCancellationRequested();
                string? directPath = null;
                if (tempDir is not null)
                {
                    // 临时目录口径（2026-12-15 老板令隔离）：分片按真实路径直读
                    directPath = Path.Combine(tempDir, name);
                    if (!File.Exists(directPath))
                    {
                        // 单片缺失不废整档（Run#49451162641 实锤口径不变）：跳过留痕续合成
                        onTrace?.Invoke($"[合成] 分片缺失跳过（不废整档）：{name}");
                        continue;
                    }
                }
                var handle = directPath ?? storage.FindFileHandle(albumHandle, name);
                if (handle is null)
                {
                    // 单片缺失不废整档（Run#49451162641 实锤：断续录制的清单一片异常即整档合成
                    // 永远失败、任务卡「裁剪中」）：跳过留痕续合成，全片皆缺仍走「无可写样本」收口
                    onTrace?.Invoke($"[合成] 分片缺失跳过（不废整档）：{name}");
                    continue;
                }
                try
                {
                    using var ext = new MediaExtractor();
                    if (directPath is null && handle.StartsWith("content:", StringComparison.OrdinalIgnoreCase))
                    {
                        using var pfd = storage.OpenReadDescriptor(handle);
                        ext.SetDataSource(pfd.FileDescriptor!);
                        ReadSegment(ext, ref muxer, outPath, buf, info, ref maxPtsUs, ref offsetUs,
                            ref muxVideo, ref muxAudio, ct);
                    }
                    else
                    {
                        ext.SetDataSource(handle);
                        ReadSegment(ext, ref muxer, outPath, buf, info, ref maxPtsUs, ref offsetUs,
                            ref muxVideo, ref muxAudio, ct);
                    }
                    doneSec += durSec;
                    onProgressSec?.Invoke((long)doneSec);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    // 单片坏损不废整档（Run#49451162641 实锤：一片「Failed to instantiate extractor」
                    // 令整档 MP4 合成永远失败）：跳过坏片续合成，坏片如实留痕
                    onTrace?.Invoke($"[合成] 分片解封装失败跳过（不废整档）：{name} — {ex.Message}");
                }
            }
            if (muxer is null || maxPtsUs < 0) throw new IOException("分片无可写样本");
            muxer.Stop();
        }
        finally
        {
            muxer?.Release();
        }
    }

    private static void ReadSegment(MediaExtractor ext, ref MediaMuxer? muxer, string outPath,
        ByteBuffer buf, BufferInfo info, ref long maxPtsUs, ref long offsetUs,
        ref int muxVideo, ref int muxAudio, CancellationToken ct)
    {
        int videoIdx = -1, audioIdx = -1;
        MediaFormat? videoFmt = null, audioFmt = null;
        for (int i = 0; i < ext.TrackCount; i++)
        {
            var fmt = ext.GetTrackFormat(i)!;
            var mime = fmt.GetString(MediaFormat.KeyMime) ?? "";
            if (mime.StartsWith("video/", StringComparison.Ordinal) && videoIdx < 0) { videoIdx = i; videoFmt = fmt; }
            else if (mime.StartsWith("audio/", StringComparison.Ordinal) && audioIdx < 0) { audioIdx = i; audioFmt = fmt; }
        }
        if (videoIdx < 0 && audioIdx < 0) throw new IOException("分片无可识别音视频轨");
        if (videoIdx >= 0) ext.SelectTrack(videoIdx);
        if (audioIdx >= 0) ext.SelectTrack(audioIdx);

        if (muxer is null)
        {
            // 封装器初始化失败不毒化整档（Run#50447100170 实锤：首片 AddTrack 失败后残留未启动
            // 实例，后续好片全部「muxer is not started」被跳过，收口 Stop 再炸「wrong state
            // (INITIALIZED)」——246 片好片整档归零）。原口径赋值在前、Start 在后，半初始化实例
            // 残留 ref 毒化全程；现改 Start 成功才移交，失败释放残留复位轨道账，交下一好片重新初始化
            MediaMuxer? pending = null;
            try
            {
                pending = new MediaMuxer(outPath, MuxerOutputType.Mpeg4);
                if (videoFmt is not null) muxVideo = pending.AddTrack(videoFmt);
                if (audioFmt is not null) muxAudio = pending.AddTrack(audioFmt);
                pending.Start();
                muxer = pending;
            }
            catch
            {
                muxVideo = -1;
                muxAudio = -1;
                pending?.Release();
                throw;
            }
        }

        offsetUs = NextOffsetUs(maxPtsUs, ext.SampleTime, offsetUs);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int t = ext.SampleTrackIndex;
            if (t < 0) break;
            long pts = ext.SampleTime;
            int size = ext.ReadSampleData(buf, 0);
            if (size < 0) break;
            int muxIdx = t == videoIdx ? muxVideo : muxAudio;
            if (muxIdx >= 0)
            {
                info.PresentationTimeUs = pts + offsetUs;
                info.Offset = 0;
                info.Size = size;
                info.Flags = (ext.SampleFlags & MediaExtractorSampleFlags.Sync) != 0
                    ? MediaCodecBufferFlags.KeyFrame
                    : MediaCodecBufferFlags.None;
                muxer!.WriteSampleData(muxIdx, buf, info);
            }
            if (pts + offsetUs > maxPtsUs) maxPtsUs = pts + offsetUs;
            ext.Advance();
        }
    }
}

using Android.Media;
using Java.Nio;

namespace TaoLive2.Shell.Rec;

// BufferInfo 是 MediaCodec 的嵌套类（Android.Media.MediaCodec.BufferInfo）
using BufferInfo = Android.Media.MediaCodec.BufferInfo;

/// <summary>
/// TS 分片 → 单 MP4 重封装（PRD 4.4 老板令 2026-12-10 修订）：视频样本原样直写零重编码，画质零损失。
/// MediaExtractor 逐片解封装，样本原样交 MediaMuxer 写 MP4；时间戳跨片连续（PTS 逐片重置的源自动对齐）。
/// 非 AAC 音轨（Run#50447100170 吉林台实锤：MPEG-1 Layer II 音轨 MediaMuxer 不认，AddTrack 即炸，
/// 毒化修复后也只是「每片都炸」——整档 MP4 永远合成不出）走解码→AAC 流式转码后封装，MP4 必落盘。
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
            AacTranscoder? trans = null;   // 非 AAC 音轨转码器（跨分片复用，进程内单档一个）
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
                            ref muxVideo, ref muxAudio, ref trans, onTrace, ct);
                    }
                    else
                    {
                        ext.SetDataSource(handle);
                        ReadSegment(ext, ref muxer, outPath, buf, info, ref maxPtsUs, ref offsetUs,
                            ref muxVideo, ref muxAudio, ref trans, onTrace, ct);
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
            // 收尾：转码音轨把编解码链尾量（解码器/编码器缓冲内的 AAC）排干写入，再 Stop 封装器
            if (trans is not null && muxAudio >= 0) trans.Finish(muxer!, muxAudio);
            muxer.Stop();
        }
        finally
        {
            muxer?.Release();
        }
    }

    private static void ReadSegment(MediaExtractor ext, ref MediaMuxer? muxer, string outPath,
        ByteBuffer buf, BufferInfo info, ref long maxPtsUs, ref long offsetUs,
        ref int muxVideo, ref int muxAudio, ref AacTranscoder? trans,
        Action<string>? onTrace, CancellationToken ct)
    {
        int videoIdx = -1, audioIdx = -1;
        MediaFormat? videoFmt = null, audioFmt = null;
        bool transAudio = false;
        for (int i = 0; i < ext.TrackCount; i++)
        {
            var fmt = ext.GetTrackFormat(i)!;
            var mime = fmt.GetString(MediaFormat.KeyMime) ?? "";
            if (mime.StartsWith("video/", StringComparison.Ordinal) && videoIdx < 0) { videoIdx = i; videoFmt = fmt; }
            else if (mime.StartsWith("audio/", StringComparison.Ordinal) && audioIdx < 0)
            {
                audioIdx = i; audioFmt = fmt;
                // 非 AAC 音轨（MP2/MP3 同为 audio/mpeg 家族）MediaMuxer 不认，走转码（吉林台实锤）
                transAudio = !mime.Equals(MediaFormat.MimetypeAudioAac, StringComparison.OrdinalIgnoreCase);
            }
        }
        if (videoIdx < 0 && audioIdx < 0) throw new IOException("分片无可识别音视频轨");
        if (videoIdx >= 0) ext.SelectTrack(videoIdx);
        if (audioIdx >= 0) ext.SelectTrack(audioIdx);

        if (transAudio)
        {
            try { trans ??= new AacTranscoder(audioFmt!); }
            catch (Exception tex)
            {
                // 转码器起不来（设备无 AAC 编码器等）：音轨降级为不封装，视频照录——MP4 落盘优先
                trans = null;
                transAudio = false;
                muxAudio = -1;
                onTrace?.Invoke($"[合成] 音轨转码器初始化失败，本档仅视频封装：{tex.Message}");
            }
        }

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
                if (audioFmt is not null)
                    muxAudio = pending.AddTrack(transAudio ? trans!.AacFormat : audioFmt);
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
        // 封装器已就位：落成本地量供样本循环与转码回调使用（ref 参数不进 lambda，CS1628）
        var mux = muxer;
        int audioTrack = muxAudio;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int t = ext.SampleTrackIndex;
            if (t < 0) break;
            long pts = ext.SampleTime;
            int size = ext.ReadSampleData(buf, 0);
            if (size < 0) break;
            if (t == videoIdx)
            {
                if (muxVideo >= 0)
                {
                    info.PresentationTimeUs = pts + offsetUs;
                    info.Offset = 0;
                    info.Size = size;
                    info.Flags = (ext.SampleFlags & MediaExtractorSampleFlags.Sync) != 0
                        ? MediaCodecBufferFlags.KeyFrame
                        : MediaCodecBufferFlags.None;
                    mux!.WriteSampleData(muxVideo, buf, info);
                }
            }
            else if (transAudio && trans is not null)
            {
                // 非 AAC 音轨：样本喂解码器→AAC 编码器，AAC 输出按原 PTS+对齐偏移交封装
                if (audioTrack >= 0)
                    trans.Feed(buf, size, pts + offsetUs, mux!, audioTrack);
            }
            else if (audioTrack >= 0)
            {
                info.PresentationTimeUs = pts + offsetUs;
                info.Offset = 0;
                info.Size = size;
                info.Flags = MediaCodecBufferFlags.None;
                mux!.WriteSampleData(audioTrack, buf, info);
            }
            if (pts + offsetUs > maxPtsUs) maxPtsUs = pts + offsetUs;
            ext.Advance();
        }
    }

    /// <summary>
    /// 非 AAC 音轨 → AAC 流式转码器（吉林台 MP2 实锤修复）：解码器/编码器跨分片复用，
    /// 样本级同步 API 进出（录后合成在专用线程，10ms 级轮询无争用）。
    /// AAC 封装格式 csd-0（AudioSpecificConfig）按输入采样率/声道自构，封装器初始化不必等
    /// 编码器吐首帧格式——首片即可 AddTrack+Start，与 AAC 直写路径同一时序。
    /// </summary>
    private sealed class AacTranscoder
    {
        private readonly MediaCodec _dec;
        private readonly MediaCodec _enc;

        public MediaFormat AacFormat { get; }

        public AacTranscoder(MediaFormat inFmt)
        {
            int rate = inFmt.GetInteger(MediaFormat.KeySampleRate);
            int ch = inFmt.GetInteger(MediaFormat.KeyChannelCount);
            string mime = inFmt.GetString(MediaFormat.KeyMime)
                ?? throw new IOException("音轨格式缺 MIME，无法建解码器");
            _dec = MediaCodec.CreateDecoderByType(mime)!;
            try
            {
                _dec.Configure(inFmt, null, null, MediaCodecConfigFlags.None);
                _dec.Start();
            }
            catch { try { _dec.Release(); } catch { } throw; }

            var encFmt = MediaFormat.CreateAudioFormat(MediaFormat.MimetypeAudioAac, rate, ch)!;
            encFmt.SetInteger(MediaFormat.KeyAacProfile, (int)MediaCodecProfileType.Aacobjectlc);
            encFmt.SetInteger(MediaFormat.KeyBitRate, 128_000);
            encFmt.SetInteger(MediaFormat.KeyMaxInputSize, 65_536);
            try
            {
                _enc = MediaCodec.CreateEncoderByType(MediaFormat.MimetypeAudioAac)!;
                _enc.Configure(encFmt, null, null, MediaCodecConfigFlags.Encode);
                _enc.Start();
            }
            catch
            {
                try { _dec.Stop(); } catch { }
                try { _dec.Release(); } catch { }
                throw;
            }
            AacFormat = BuildAacFormat(rate, ch);
        }

        /// <summary>喂一片压缩音频样本并抽干编解码链；AAC 输出按原 PTS 交封装。</summary>
        public void Feed(ByteBuffer sample, int size, long ptsUs, MediaMuxer mux, int audioTrack)
        {
            int idx = _dec.DequeueInputBuffer(10_000);
            if (idx < 0) { Drain(mux, audioTrack); idx = _dec.DequeueInputBuffer(10_000); }
            if (idx < 0) throw new IOException("MP2 解码输入缓冲不可用");
            var ib = _dec.GetInputBuffer(idx);
            if (ib is null) throw new IOException("MP2 解码输入缓冲取空");
            ib.Clear();
            sample.Position(0);
            sample.Limit(size);
            ib.Put(sample);
            _dec.QueueInputBuffer(idx, 0, size, ptsUs, 0);
            Drain(mux, audioTrack);
        }

        /// <summary>收尾：解码器入 EOS，排干全链到编码器出 EOS；尾量 AAC 交封装。</summary>
        public void Finish(MediaMuxer mux, int audioTrack)
        {
            try
            {
                var info = new BufferInfo();
                bool decEos = false, encEos = false;
                for (int guard = 0; guard < 2000 && !(decEos && encEos); guard++)
                {
                    if (!decEos)
                    {
                        int o = _dec.DequeueOutputBuffer(info, 1_000);
                        if (o >= 0)
                        {
                            if ((info.Flags & MediaCodecBufferFlags.EndOfStream) != 0)
                            {
                                decEos = true;
                                // 解码器出 EOS：编码器入 EOS（输入拥塞重试几轮）
                                for (int r = 0; r < 50 && !QueueEosToEncoder(); r++) { }
                            }
                            else if (info.Size > 0) FeedPcmToEncoder(o, info);
                            _dec.ReleaseOutputBuffer(o, false);
                        }
                    }
                    if (!encEos)
                    {
                        int eo = _enc.DequeueOutputBuffer(info, 1_000);
                        if (eo >= 0)
                        {
                            encEos = (info.Flags & MediaCodecBufferFlags.EndOfStream) != 0;
                            WriteAacIfSample(eo, info, mux, audioTrack);
                        }
                    }
                }
            }
            finally
            {
                try { _dec.Stop(); _dec.Release(); } catch { }
                try { _enc.Stop(); _enc.Release(); } catch { }
            }
        }

        private void Drain(MediaMuxer mux, int audioTrack)
        {
            var info = new BufferInfo();
            // 解码器出 PCM → 编码器入
            while (true)
            {
                int o = _dec.DequeueOutputBuffer(info, 0);
                if (o < 0) break;
                if ((info.Flags & MediaCodecBufferFlags.EndOfStream) == 0 && info.Size > 0) FeedPcmToEncoder(o, info);
                _dec.ReleaseOutputBuffer(o, false);
            }
            // 编码器出 AAC → 封装（csd 帧跳过：封装格式已自构）
            while (true)
            {
                int o = _enc.DequeueOutputBuffer(info, 0);
                if (o < 0) break;
                WriteAacIfSample(o, info, mux, audioTrack);
            }
        }

        private bool QueueEosToEncoder()
        {
            int ei = _enc.DequeueInputBuffer(1_000);
            if (ei < 0) return false;
            _enc.QueueInputBuffer(ei, 0, 0, 0, MediaCodecBufferFlags.EndOfStream);
            return true;
        }

        private void FeedPcmToEncoder(int decOutIdx, BufferInfo info)
        {
            var ob = _dec.GetOutputBuffer(decOutIdx);
            if (ob is null) return;
            ob.Position(info.Offset);
            ob.Limit(info.Offset + info.Size);
            int ei = _enc.DequeueInputBuffer(10_000);
            if (ei < 0) return;   // 编码器输入瞬时拥塞：丢尾量 PCM 不致命（收尾 Finish 兜全链）
            var ib = _enc.GetInputBuffer(ei);
            if (ib is null) return;
            ib.Clear();
            ib.Put(ob);
            _enc.QueueInputBuffer(ei, 0, info.Size, info.PresentationTimeUs, 0);
        }

        /// <summary>编码器输出落账：csd/EOS 帧跳过，AAC 样本按封装器要求归零偏移后写入。</summary>
        private void WriteAacIfSample(int outIdx, BufferInfo info, MediaMuxer mux, int audioTrack)
        {
            bool eos = (info.Flags & MediaCodecBufferFlags.EndOfStream) != 0;
            if (!eos && (info.Flags & MediaCodecBufferFlags.CodecConfig) == 0 && info.Size > 0)
            {
                var ob = _enc.GetOutputBuffer(outIdx);
                if (ob is not null)
                {
                    ob.Position(0);
                    ob.Limit(info.Size);
                    info.Offset = 0;
                    mux.WriteSampleData(audioTrack, ob, info);
                }
            }
            _enc.ReleaseOutputBuffer(outIdx, false);
        }

        /// <summary>自构 AAC-LC AudioSpecificConfig（2 字节 csd-0）：AOT=2 + 采样率索引 + 声道配置。</summary>
        private static MediaFormat BuildAacFormat(int rate, int ch)
        {
            var fmt = MediaFormat.CreateAudioFormat(MediaFormat.MimetypeAudioAac, rate, ch)!;
            fmt.SetInteger(MediaFormat.KeyAacProfile, (int)MediaCodecProfileType.Aacobjectlc);
            fmt.SetInteger(MediaFormat.KeyMaxInputSize, 65_536);
            int fi = rate switch
            {
                96000 => 0, 88200 => 1, 64000 => 2, 48000 => 3, 44100 => 4, 32000 => 5,
                24000 => 6, 22050 => 7, 16000 => 8, 12000 => 9, 11025 => 10, 8000 => 11, 7350 => 12,
                _ => 4,   // 非标采样率按 44100 兜底（自构 csd 仅描述用，编码器按真实配置出流）
            };
            int b0 = (2 << 3) | (fi >> 1);
            int b1 = ((fi & 1) << 7) | ((ch & 0b1111) << 3);
            fmt.SetByteBuffer("csd-0", ByteBuffer.Wrap(new byte[] { (byte)b0, (byte)b1 }));
            return fmt;
        }
    }
}

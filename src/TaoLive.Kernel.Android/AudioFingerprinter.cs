using Java.Nio;
using AndroidX.Media3.Common;
using AndroidX.Media3.Common.Audio;

namespace TaoLive.Kernel.Android;

/// <summary>
/// 音指纹采集器（对帧对音主特性，老板 2026-12-06 终版口径）：挂在内核音频链上的透传处理器——
/// PCM 照常送往扬声器，同时旁路抽样算「符号指纹」：哈希跨度 256 样本（步进取 64 符号打包 64bit），
/// 块钟每 64 样本走一格（48kHz 约 1.33ms，互相关加密批 2026-12-14 老板令「也要做」：原 256 样本
/// 一格 5.3ms，现哈希跨度不变、块钟加密 4 倍，互相关偏移分辨率 5.3ms→1.33ms）。相邻块哈希
/// 重叠 75% 属设计（滑窗特征，非独立块）。同源双路解码同一内容，符号序列几乎逐位一致（硬比对）；
/// 跨源不同编码器波形符号大体一致（互相关算偏移=感知对齐）。纯内存零落盘，异常静默降级
/// （指纹缺位=比对跳过，走兜底口径，播放永不被挡）。
/// </summary>
public sealed class FingerprintAudioProcessor : BaseAudioProcessor
{
    private const int HopSamples = 64;             // 块步进（样本）：48kHz 下约 1.33ms（互相关分辨率）
    private const int HashSpanSamples = 256;       // 哈希跨度（样本）：步进取 64 符号打包 64bit
    private const int FingerprintBits = 64;        // 块指纹位宽
    private const int SampleStride = 4;            // 每 4 样本取 1 符号 → 64bit
    private const int WindowBlocks = 1024;         // 指纹窗口：1024 块 ≈ 1.36s@48k（块钟加密后 ×4 保窗长）

    private readonly object _gate = new();
    private readonly long[] _blocks = new long[WindowBlocks]; // 环形指纹账
    private long _head;                            // 环形写指针（总块数，模窗口取位）
    private long _carry;                           // 滑窗符号寄存器（最近 64 符号）
    private long _signTotal;                       // 累计符号数（落账节拍判据）
    private int _strideCarry;                      // 取符号步进余数
    private int _channels = 1;                     // 声道数（onConfigure 记）
    private bool _active;                          // 配置成功才记账
    private byte[]? _scratch;                      // 性能刀⑥（2026-12-11 令）：跨桥搬运缓冲复用（音频线程串行调用，实例私有免池）

    /// <summary>配置：透传原格式（不改采样率/声道/位深），仅记账声道数。</summary>
    protected override AudioProcessorAudioFormat OnConfigure(AudioProcessorAudioFormat? inputAudioFormat)
    {
        try
        {
            _channels = System.Math.Max(1, inputAudioFormat!.ChannelCount);
            _active = inputAudioFormat.Encoding == C.EncodingPcm16bit
                   || inputAudioFormat.Encoding == C.EncodingPcmFloat;
            return inputAudioFormat; // 透传：指纹旁路不动音频
        }
        catch { _active = false; return inputAudioFormat!; }
    }

    /// <summary>激活判据：基类默认 false（不覆写=PCM 永不进处理器），配置成功才收流。</summary>
    public override bool IsActive => _active;

    /// <summary>入队：先旁路抽指纹，再透传（绑定契约：QueueInput 为 void，输出经 ReplaceOutputBuffer 回填）。</summary>
    public override void QueueInput(ByteBuffer? inputBuffer)
    {
        if (inputBuffer is null) return;
        try { if (_active) Feed(inputBuffer); }
        catch { /* 指纹失败不致命：静默降级 */ }
        try
        {
            var outBuf = ReplaceOutputBuffer(inputBuffer.Remaining());
            outBuf!.Put(inputBuffer);
            outBuf.Flip();
        }
        catch { /* 透传失败静默：交基类输出账 */ }
    }

    /// <summary>PCM 旁路抽样：16bit 或 Float 统一转符号位，攒块落账。
    /// 热路径修复（卡屏审查头号项，老板 2026-12-06 令）：原逐样本跨 JNI 桥读 48kHz 双声道
    /// ≈9.6 万次/秒、跑在音频播放线程，拖慢音频钟→视频跟钟一帧一帧卡；改整块一次跨桥搬运
    /// 到托管数组再算，热路径成本归零。按索引读回填位图，不动缓冲位图语义。</summary>
    private void Feed(ByteBuffer buf)
    {
        var fmt = InputAudioFormat;
        if (fmt is null) return;
        bool isFloat = fmt.Encoding == C.EncodingPcmFloat;
        int frameBytes = (isFloat ? 4 : 2) * _channels;
        int remaining = buf.Remaining();
        int samples = remaining / frameBytes;
        if (samples <= 0) return;
        int pos = buf.Position();
        byte[]? raw;
        try
        {
            // 性能刀⑥：缓冲复用（音频线程串行，实例私有即线程安全）——原每缓冲新分配，48kHz 双声道
            // 每秒几十次 MB 级以下分配全喂给 GC，音频线程被 GC 停顿拖慢=画面跟钟卡
            raw = _scratch;
            if (raw is null || raw.Length < remaining)
            {
                raw = new byte[remaining];
                _scratch = raw;
            }
            buf.Get(raw, 0, remaining);   // 一次跨桥搬运（相对读）
            buf.Position(pos);            // 位图还原：透传路径 Remaining() 语义不变
        }
        catch { try { buf.Position(pos); } catch { } return; }
        bool littleEndian = buf.Order() != Java.Nio.ByteOrder.BigEndian; // 缺省序=大端，其余按小端
        int stride = isFloat ? 4 : 2;
        int idx = 0;
        for (int s = 0; s < samples; s++)
        {
            float acc = 0;
            for (int ch = 0; ch < _channels; ch++)
            {
                float v = isFloat ? GetFloat(raw, idx, littleEndian) : GetShort(raw, idx, littleEndian) / 32768f;
                idx += stride;
                acc += v;
            }
            float mono = acc / _channels;
            // 步进取符号：每 SampleStride 个样本取 1 个进滑窗寄存器；寄存器攒满 64 符号后
            // 每 16 符号（=HopSamples 样本）落账一次——哈希恒为最近 256 样本的 64 符号，
            // 块钟 1.33ms 一格（互相关加密批 2026-12-14）。
            if (++_strideCarry >= SampleStride)
            {
                _strideCarry = 0;
                _carry = mono >= 0 ? (_carry << 1) | 1 : _carry << 1;
                _signTotal++;
                if (_signTotal >= FingerprintBits && (_signTotal - FingerprintBits) % (HopSamples / SampleStride) == 0)
                {
                    lock (_gate)
                    {
                        _blocks[_head % WindowBlocks] = _carry;
                        _head++;
                    }
                }
            }
        }
    }

    // 性能刀⑪（2026-12-11 令）：大端分支零分配——原每样本 new byte[4]（Java NIO 缺省即大端，
    // 最坏约 4.8 万次/秒小分配跑在音频线程），改手工移位换算。
    private static float GetFloat(byte[] b, int i, bool le)
    {
        if (le) return BitConverter.ToSingle(b, i);
        var bits = (b[i] << 24) | (b[i + 1] << 16) | (b[i + 2] << 8) | b[i + 3];
        return BitConverter.Int32BitsToSingle(bits);
    }

    private static float GetShort(byte[] b, int i, bool le)
        => le ? (short)(b[i] | (b[i + 1] << 8)) : (short)((b[i] << 8) | b[i + 1]);

    /// <summary>清指纹环账（备路按需解码·重新开解沿，老板 2026-12-06 拍板）：停解期间内容已过时，
    /// 重开解前清账重攒——旧账不参比对，防跨停解段错位比对。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_blocks, 0, _blocks.Length);
            _head = 0;
            _carry = 0;
            _signTotal = 0;
            _strideCarry = 0;
        }
    }

    /// <summary>取最近 n 块指纹（旧→新序）；不足返回已有全部。会话层比对用。</summary>
    public long[] SnapshotRecent(int n)
    {
        lock (_gate)
        {
            long total = _head;
            int take = (int)System.Math.Min(n, total);
            var result = new long[take];
            for (int i = 0; i < take; i++)
                result[i] = _blocks[(total - take + i) % WindowBlocks];
            return result;
        }
    }

    /// <summary>指纹块步进时长（毫秒）：偏移换算用（按实际采样率；块钟=HopSamples）。</summary>
    public double BlockMs => InputAudioFormat is { } fmt && fmt.SampleRate > 0
        ? HopSamples * 1000.0 / fmt.SampleRate
        : HopSamples * 1000.0 / 48000.0;

    /// <summary>指纹是否已就绪（攒满比对最少块数）。</summary>
    public bool HasEnough(long minBlocks) { lock (_gate) return _head >= minBlocks; }
}

﻿using System;
using System.Threading;
using Android.Graphics;
using Android.Runtime;
using Android.Views;
using Android.Opengl;


namespace TaoAura.Video;

/// <summary>
/// TaoAura 视频管线（方案 07-1 接入点）：内核渲染输出之后、上屏之前——
/// SurfaceTexture 拿到帧、经 GPU 着色器处理再合成。与内核解耦，换内核不影响引擎。
/// 结构：解码器 → 中间面（OES 纹理）→ 统计通道（16x16 FBO，每 15 帧一次，省电）
/// → 映射着色器 → 输出面（壳层 TextureView 面，热态换面同内核口径）。
/// 功耗预算（07-1）：GPU 着色器实现；统计降频；超预算由引擎看门狗降级。
/// </summary>
internal sealed class AuraVideoPipeline : IAuraVideoSink
{
    // GL/EGL 原生常量（用原始值避开绑定名差异）
    private const int GlTextureExternalOes = 0x8D65;
    private const int GlFramebuffer = 0x8D40;
    private const int GlFramebufferBinding = 0x8CA6; // v22 拆分管：保存/恢复调用方目标 FBO
    private const int GlViewportConst = 0x0BA2;      // v22 拆分管：保存/恢复调用方视口
    private const int GlColorAttachment0 = 0x8CE0;
    private const int GlColorBufferBit = 0x4000;
    private const int GlTriangleStrip = 5; // vc30热修：0x0005=GL_TRIANGLE_STRIP，旧值4=GL_TRIANGLES（4顶点只出第一个三角形=真机斜裁楔形根因）
    private const int GlRgba = 0x1908;
    private const int GlUnsignedByte = 0x1401;
    private const int GlRgba16f = 0x881A;          // 升16（老板 2026-12-08 13:4x 令）：中间纹理 RGBA16F
    private const int GlHalfFloatOes = 0x8D61;     // 升16：GLES2 半浮点类型
    private const int GlFramebufferComplete = 0x8CD5; // 升16：FBO 完整性探测（不支持 16F 自动回退）
    private const int GlArrayBuffer = 0x8892;
    private const int GlRenderer = 0x1F01;
    private const int EglSurfaceType = 0x3033;
    private const int EglPbufferBit = 0x0001;
    private const int EglWindowBit = 0x0004; // vc166 刀②：窗口位——输出面是窗口面，配置必须带窗口能力
    private const int EglNone = 0x3038;
    private const int EglRedSize = 0x3024;    // ⑫10-bit：R 分量最小尺寸
    private const int EglGreenSize = 0x3023;  // ⑫10-bit：G 分量最小尺寸
    private const int EglBlueSize = 0x3022;   // ⑫10-bit：B 分量最小尺寸
    private const int EglAlphaSize = 0x3021;  // ⑫10-bit：A 分量最小尺寸（RGBA1010102）
    private const int EglExtensions = 0x3055;                       // ⑫三级择路：扩展串查询
    private const int EglColorComponentType = 0x333B;               // ⑫16F：分量类型属性（EGL_EXT_pixel_format_float）
    private const int EglColorComponentTypeFloat = 0x333D;          // ⑫16F：浮点分量类型值
    private const int EglContextClientVersion = 0x3098;
    private const int EglWidth = 0x3057;
    private const int EglHeight = 0x3056;
    private const int EglGlColorspace = 0x309D;              // ⑬真 HDR：EGL_GL_COLORSPACE
    private const int EglGlColorspaceBt2020Pq = 0x3340;      // ⑬真 HDR：BT2020_PQ 色彩空间（EGL_EXT_gl_colorspace_bt2020_pq）
    private const int GlNearest = 0x2600;                    // ㉑MEMC：矢量网格 NEAREST 采样

    // 统计通道分辨率（短板补齐批五刀：读回链与采样链分离——局部映射采样图按档位自适应，
    // SdrEnhance 低端 64 / HdrGlobal 中端 128 / HdrFull 高端 256（顶点，纯 GPU 采样零读回）；
    // 全局参数另走 16x16 读回小图（1KB/次），读回开销与采样图分辨率解耦）
    private readonly int _statsSize;
    private const int StatsReadSize = 16;  // 全局参数读回小图（1KB/次，与采样图分辨率解耦）
    // 统计频率按档位自适应（短板补齐批六刀；vc30 热修降频解渲染线程卡堵；
    // 2026-12-13 顿感根治再降频：读回强制 GPU 同步，每 5 帧一次=渲染线程周期性被卡一下，
    // 降到 30/60/30 帧一次（0.5~1 秒一次），画质参数慢半秒无感，顿感先断）
    private int StatsEveryN => _tier switch
    {
        AuraTier.HdrFull => 30,
        AuraTier.HdrGlobal => 60,
        _ => 30,
    };

    // 加工站工作尺寸（老板 2026-12-04 令「源是多少就以多少输入」）：跟源走，宿主经引擎灌入视频真实宽高，
    // 渲染线程下一帧应用并重建加工资源；源尺寸未到账前兜底 320x180（旧口径，首帧尺寸账到手即换）。
    // OES→源尺寸 FBO 全纹理映射（纵横比守恒），站吃原生分辨率不再丢源素质。
    private const int FxFallbackW = 320, FxFallbackH = 180;
    private int _fxW = FxFallbackW, _fxH = FxFallbackH;
    private int _pendingFxW, _pendingFxH;   // 宿主线程灌入，渲染线程应用
    private bool _fxSizeDirty;
    private long _fxOutBytes;               // 内核输出缓冲字节数（源×4 口径，模型固定 4 倍上采样）
    private bool _fxOversize;               // 内存保护账：源×4 输出超限不喂站（读数注明，帧直通）
    // 加工输出目标（画质读数取数口，老板 12-04 令「显示加工后画面」）：
    // 2026-12-04 六条拍板令「加工目标跟设备屏幕真实分辨率走，系统实读、无人为上限，8K 也照追」——
    // 引擎 Initialize 实读屏幕真实分辨率落账（AuraVideoEngine.DisplayW/H），此处只留兜底初值。
    public static int StageOutW = 1280, StageOutH = 720;

    private readonly SurfaceTexture _texture;
    private readonly Surface _inputSurface;
    private readonly AuraTier _tier;
    private readonly Thread _thread;
    private readonly AutoResetEvent _frameEvent = new(false);
    private readonly ManualResetEvent _initDone = new(false);
    private readonly object _disposeLock = new();

    // ③出画节拍器（2026-12-13 老板令「出画跟屏刷新锁死、每帧固定占拍严格循环」，兼容做法不挑屏不插帧）：
    // Choreographer 独立线程每 vsync 置 _vsyncTick 并记拍点；vsync 在班时渲染循环只等 vsync 拍出画
    // （帧沿只置账不唤醒渲染，出画时刻锁死到屏刷新沿），出画判据改 PTS 槽位——同槽重复帧不出画（屏保持），
    // 新槽才真出画；PTS 不可用/无 vsync 退回原帧沿直出。
    private readonly AutoResetEvent _vsyncTick = new(false);
    private long _vsyncGen;                                // 拍新鲜度账：每真拍推进一号（滞留拍不推进，防出画相位被拽离刷新沿）
    private long _lastVsyncNs;                             // 最近 vsync 拍点（Choreographer frameTimeNanos）
    private bool _vsyncSeen;                               // 收到过 vsync 才启用槽位判据
    private long _metaAnchorPts;                           // PTS 锚点（ns）
    private long _metaLastPts;                             // 上一出画帧 PTS（帧时长平滑用）
    private double _metaLastDrawnSlot = -1;                // 已出画最大槽位
    private double _metaFrameNs = 1e9 / 60.0;              // 帧时长（PTS 差 0.9/0.1 平滑）
    private double _srcFrameNs;                            // 源帧时长平滑账（整倍匹配判据用；PTS 相邻差 0.9/0.1，账随会话）
    private long _lastPtsNs;                               // 上一帧 PTS（算相邻差；0=未入账）
    private Android.OS.HandlerThread? _vsyncThread;
    private Android.OS.Handler? _vsyncHandler;
    private Android.Views.Choreographer? _choreographer;
    private MetaFrameCallback? _vsyncCallback;
    private volatile bool _metronomeWanted;   // 渲染循环判定：锁拍态才要拍（性能优化 2026-12-16：按需启停）
    private volatile bool _metronomePosted;   // 回调在班账：在班=每 vsync 一拍，停班=不占拍

    // 整倍匹配判据（老板 2026-12-14 拍板）：源帧率×1–4 倍里找屏刷新率实有值，命中才锁拍匀节奏；
    // 源帧率未稳（账空）或刷新率无效=不锁，一律帧沿直出
    private bool IsBeatLockMatched()
    {
        double frameNs = Volatile.Read(ref _srcFrameNs);
        if (frameNs <= 0) return false;
        float refresh = AuraVideoEngine.DisplayRefresh;
        if (refresh <= 0) return false;
        double fps = 1e9 / frameNs;
        for (int mult = 1; mult <= 4; mult++)
            if (System.Math.Abs(fps * mult - refresh) < 0.5) return true;
        return false;
    }


    private Surface? _pendingTarget;   // 输出面变更（渲染线程应用）
    private bool _pendingDirty;        // 换面请求旗（vc166 刀①）：区分「无请求」与「显式摘面(null)」——
                                       // 原判据把「无请求」当「摘面」，第二轮起每轮 RecreateOutSurface(null)
                                       // 自毁窗口面且永不重建（首帧后黑屏根因，真机 vc164 实锤）
    private readonly object _faceLock = new();
    private Surface? _target;          // 当前输出面
    private volatile bool _disposed;
    private volatile bool _failed;     // 渲染线程失活旗（B15）：内核据此摘引擎真降级直出
    private bool _initOk;
    private string _initError = string.Empty;
    private readonly long _bornMs = Environment.TickCount64; // 建点时刻（首帧上屏耗时账）

    // EGL 对象（渲染线程专用，不跨线程）
    private EGLDisplay? _dpy;
    private EGLContext? _ctx;
    private EGLConfig? _config;
    private EGLSurface? _outSurface;
    private int _outW = 1, _outH = 1;
    private readonly int[] _outWq = new int[1], _outHq = new int[1]; // 出口尺寸重查缓冲（vc30横屏热修，免每帧分配）

    // GL 对象
    private int _program, _statsProgram, _oesTex, _statsTex, _statsFbo, _quadBuf;
    private int _statsSmallTex, _statsSmallFbo, _copyProgram, _copyLocTex; // 全局参数读回小图（短板补齐批五刀）
    private int _locExposure, _locContrast, _locSaturation, _locPeak, _locLocal, _locStd, _locGamma, _locShoulder, _locTex, _statsLocTex;
    private int _locLocalTex, _fxLocLocalTex;                 // 局部网格采样器 uniform（短板补齐批）
    private int _locTexMatrix, _statsLocTexMatrix; // vc167 刀④：SurfaceTexture 变换矩阵 uniform（含上下翻转）
    private int _copyLocTexMatrix; // vc30 热修 2026-12-07：拷贝通道变换矩阵（2D→2D 恒等；漏传=零矩阵 vUv 恒 0，读回单像素，全局参数乱跳）

    // 画质增强批（2026-12-08 老板令 21 项引擎层）：降噪/锐化/去色带/肤色/黑位/色温 uniform（OES 版与 2D 版各一套）
    private int _locPrev, _locTexel, _locDenoise, _locSpatial, _locSharpen, _locDeband, _locSkinProt, _locBlack, _locTemp;
    private int _fxLocPrev, _fxLocTexel, _fxLocDenoise, _fxLocSpatial, _fxLocSharpen, _fxLocDeband, _fxLocSkinProt, _fxLocBlack, _fxLocTemp;

    // ⑬真 HDR 通路：HDR 输入解码/输出编码开关 uniform（OES 版与 2D 版各一套）
    private int _locHdrIn, _locHdrOut, _fxLocHdrIn, _fxLocHdrOut;

    // 时域降噪历史帧（2026-12-08 画质增强批①）：双 FBO 乒乓——写 B 读 A，写完拷屏再交换；
    // 源质档直渲不落史（零开销），尺寸变化重建，首帧/复位后首帧 uDenoise=0 落史不混。
    private int _dnTexA, _dnFboA, _dnTexB, _dnFboB, _dnW, _dnH;
    private bool _dnFlip, _dnValid;

    // —— 设备自适应批（2026-12-08 老板令「所有依赖设备能力的都自适应」）——

    // ⑮ 帧率自适应 pacing：上次出画时刻（毫秒，0=未出过画）；出画间隔不足 1/刷新率×0.8 时消费帧不画
    private long _lastDrawMs;

    // ⑬ 真 HDR 通路：BT2020_PQ 扩展探测（InitGl 一次）+ 当前输出面是否 HDR（变化即重建窗口面）
    private bool _hdrOutSupported;
    private bool _hdrOutActive;

    // ⑳ 纯 GPU 超分：源尺寸 FBO（映射全链渲入）→ Catmull-Rom → 出口尺寸 FBO → RCAS → 降噪混算/上屏
    private int _srSrcTex, _srSrcFbo, _srMidTex, _srMidFbo, _srSrcW, _srSrcH, _srMidW, _srMidH;
    private int _srUpscaleProgram, _srRcasProgram, _srPostProgram;
    private int _srLocUpsTex, _srLocUpsSrcSize, _srLocUpsTexMatrix;
    private int _srLocRcasTex, _srLocRcasTexel, _srLocRcasSharp, _srLocRcasTexMatrix;
    private int _srLocPostTex, _srLocPostPrev, _srLocPostTexel, _srLocPostDenoise, _srLocPostDeband, _srLocPostBlack, _srLocPostTemp, _srLocPostTexMatrix;
    private bool _srDisabled;   // 超分链异常一次性收摊（回退原路径，防逐帧刷异常）
    private const bool SrChainEnabled = false; // vc45 拆轮刀：老板令超分超帧全关（还原=改 true）

    // ㉑ GPU MEMC：prev/cur 源尺寸中性帧（OES 轮换渲入 A/B 槽）→ 块网格矢量（NEAREST）→ 插值帧 → 走 RenderOutput(blend)
    private int _mcTexA, _mcFboA, _mcTexB, _mcFboB;   // prev/cur 轮换槽
    private int _mcMvTex, _mcMvFbo, _mcOutTex, _mcOutFbo;
    private int _mcW, _mcH, _mcBlockSize, _mcGridW, _mcGridH;
    private int _mcMeProgram, _mcInterpProgram;
    private int _mcNeutralProgram;        // ㉑取材帧轻降噪（2026-12-08 执行顺序调优令）
    private int _mcLocNeuTex, _mcLocNeuTexel, _mcLocNeuTexMatrix;
    private bool _mcProgramsReady;        // ㉑程序懒建旗（2026-12-08 真机 P0 二修：出站关键路径零重编译）
    private int _mcLocMeSadHalf;          // ㉑SAD 动态界半径 uniform
    private int _mcLocMeCoarseHalf, _mcLocMeRefineHalf; // ㉑搜索动态界半径（真机 P0 五修：外层循环也动态界防展开）
    private int _mcLocMePrev, _mcLocMeCur, _mcLocMeSrcSize, _mcLocMeBlockSize, _mcLocMeGridSize, _mcLocMeTexMatrix;
    private int _mcLocInPrev, _mcLocInCur, _mcLocInMv, _mcLocInSrcSize, _mcLocInT, _mcLocInRange, _mcLocInTexMatrix;
    private bool _mcWriteFlip;             // 轮换旗：false=下一真帧写 A 槽（写后翻转，cur=刚写槽）
    private bool _mcPrevValid;             // 首帧无 prev，插帧从第二帧起
    private bool _mcResReady;
    private float _mcFrameIntervalMs = 0f; // 真帧间隔 EMA（插值 t 的分母）
    private long _mcLastRealMs;            // 最近真帧时刻
    private int _mcOverBudgetStreak;       // 超预算连击账（达限降级）
    private bool _mcDisabledByBudget;      // 预算降级后本会话不再启用（防反复拉锯）
    private const bool McChainEnabled = false; // vc45 拆轮刀：老板令超分超帧全关（vc44 已关，保持；还原=改 true）

    // ⑤呼吸感对齐（2026-12-08 老板令 21 项）：加工帧更锐/直出帧偏软的清晰度呼吸感——
    // 站开且本拍落直出帧时轻锐化补偿收窄差距；常规版无站恒零开销

    // ⑭色彩空间标记核对（2026-12-08 老板令 21 项）：传输特征与色彩空间标记配对一致性（一次性落账）
    private bool _colorPairChecked;

    // ⑰丢帧策略（2026-12-08 老板令 21 项）：pacing 连续拦截计数——达限强制出画防饿死（丢积压不丢流畅度）
    private int _pacingSkipStreak;
    private bool _dropPolicyLogged;

    // 加工站插桩（帧加工站方案 12-03，老板 17:59 令：取到帧先过站加工、出来后接音画质映射、再进内核上屏）。
    // 能力独立（老板 2026-12-04 令）：加工轨+合成轨双轨并行——读回双缓冲逐帧交替（免拷贝得 prev/cur 帧对），
    // 加工轨吃 cur 出全尺寸帧；合成轨吃 prev+cur 出中间帧二次出画（30→60 帧倍增）。
    // 渲染线程专用，懒建（首帧任一轨开或到点探测才建）；双轨全关=零建零开销，帧走原 OES 路径零差异。
    private readonly IAuraFrameStage? _frameStage;
    private int _fxProgram, _fxFbo, _fxColorTex, _fxTexOut, _fxTexFi;

    // v23 两段管（真机 P0 七修 2026-12-08，取代 v22 三趟拆分管）：Output(OES) 编译失败而 Output2D 在班时，
    // OES 路径改两段渲染——统计直通（P5 同体，真机实证可编译）拷中间 2D → Output2D 全链（VA 同体）。
    // 触发构造=采样器作函数入参（v22 台账实锤），全链已改全局采样器引用，两段管仅作编译失败后的回退。
    private bool _oesTwoStage;
    // vc41 黑屏定因修复：直出改道两段管（证据链见 DrawFrame 判据处注释）。
    // 老板 2026-12-08 18:0x 令「留啊，赶紧出包 全部销账」：两段管定版保留，临时常量闸删除，OES 直出不还原。
    // 老板令 2026-12-08 10:5x「一定没问题的放一起，可能有问题的都拆开」：直出保底通道（Tier0）——
    // 统计直通/中性拷贝两个最小程序（真机实证可编译），任何上层编译失败最终都落到这里，出画永不断。
    private bool _directOnlyMode;

    // 变化帧检测账（老板 2026-12-05 令「有变化的帧才加工」）：连续跳过帧计数（诊断留痕）

    /// <summary>变化帧判定阈值（老板 00:51 令「卡严」）：SAD 均值低于此=肉眼感知不出，复用上一加工帧。
    /// 压缩噪声典型 ≤0.3、肉眼可感 ≥1.5，取 0.8 留倍余量——宁可多加工，绝不漏肉眼可感变化。</summary>
    private const float SrSkipDiffThreshold = 0.8f;
    private int _fxLocTex, _fxLocTexMatrix, _fxLocExposure, _fxLocContrast, _fxLocSaturation, _fxLocPeak, _fxLocLocal, _fxLocStd, _fxLocGamma, _fxLocShoulder;
    private IntPtr _fxInBufA, _fxInBufB, _fxOutBuf, _fxFiBuf;             // HGlobal：GL 读回与内核共享（零拷贝；A/B 交替=prev/cur）
    private Java.Nio.ByteBuffer? _fxInBbA, _fxInBbB, _fxOutBb, _fxFiBb;   // DirectBuffer 包装（GlReadPixels/GlTexImage2D 重载只认）
    private bool _fxReadFlip;      // 读回交替旗：false=本轮读 A（prev=B），true=本轮读 B（prev=A）
    private bool _fxPrevValid;     // 首帧无 prev，合成从第二帧起
    private bool _fxResReady;
    private readonly float[] _fxIdentity = { 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 1f };

    private readonly AuraRenderWatch _renderWatch = new(); // vc167 刀⑤：出口断账器（纯逻辑，控制台可模拟）
    private readonly AuraWatermark _watermark = new();     // 起播水印（2026-12-08 老板令定稿）：右下角 3 秒自动消失，纯引擎层零宿主依赖
    private readonly float[] _texMatrix = new float[16];
    private readonly int[] _prevFboScratch = new int[1];
    private readonly int[] _vpScratch = new int[4];
    // 全量审核 2026-12-08：UpdateStats 亮度统计缓冲复用（尺寸恒定，见方法内注释）
    private float[]? _lumaBuf;
    private Java.Nio.FloatBuffer? _texMatrixBuf; // vc167 刀④：矩阵上传缓冲（绑定只认 FloatBuffer 重载）
    private readonly byte[] _statsBuf;             // 统计读回缓冲（尺寸跟 _statsSize 走，构造期定）
    private readonly Java.Nio.ByteBuffer _statsBb;
    // 2026-12-16 八刀之二（老板令）：统计读回改异步——PBO 双槽+栅栏。GlReadPixels 落 PBO 队列后立即返回，
    // 渲染线程不再被强制 GPU 同步拖停；下一拍收上一拍账（栅栏就绪才收，未就绪沿用旧账），读数口径不变，
    // 统计账延迟一拍（30/60/30 帧周期下可忽略）。懒初始化（渲染线程首次 UpdateStats 建）。
    private int[]? _statsPbo;                      // 双槽 PBO（GlPixelPackBuffer，GlStreamRead）
    private long[]? _statsFence;                   // 每槽栅栏（GlFenceSync 句柄）
    private bool[]? _statsPboPending;              // 槽内账是否待收
    private int _statsPboIdx;                      // 下一拍写入槽
    private const int StatsPboBytes = StatsReadSize * StatsReadSize * 4;
    private AuraHdrUniforms _uniforms = new(1f, 1.15f, 1.1f, 0f, 0f, 0f, 2.2f);
    // 档位即时生效旗（2026-12-08 老板令「档位旋钮必须即时生效」）：切档置位，渲染线程下一帧消费——
    // 源质=立即置中性直出；加工档=立即重算统计参数，不等统计周期。
    private volatile bool _presetDirty = true;
    private int _frameCount;
    private volatile bool _realFramePending; // 真帧账（2026-12-08 老板令）：解码回调置位，渲染路径消费——水印时间线唯一锚点
    // 帧沿/首帧沿外报（2026-12-09 病根修复）：内核帧记账与首帧出画账改吃引擎沿（IAuraVideoSink 契约）
    public event Action? FrameArrived;
    public event Action? FirstFrameOut;
    private bool _firstFrameSeenLogged; // v24 探针：解码器首次出帧落账（切分「解码器喂没喂」）
    private bool _firstOutLogged; // v24 探针：引擎首次真帧出画落账（切分「画没画、走的哪条路」）
    private bool _pixelAbAutoArmed; // v24 探针：起播期自动武装逐像素 A/B 前 3 帧（老板 2026-12-08 令）
    private long _lastHeartbeatMs = Environment.TickCount64; // 渲染线程心跳（R1）：每轮循环刷新，挂起即老化
    private int _fxBusy; // 站内在班旗（2138 班甲）：1=渲染线程正跑站内推理（忙非死，探针放宽判据）

    // 逐像素 A/B 取证（2026-12-08 老板令）：同帧双渲——A=引擎加工全链路，B=中性直出拷贝——
    // 全分辨率读回逐像素比对。默认零开销（未武装不建不渲）；武装后只抓指定帧数，异常只跳过不挡播放。
    private int _abTexA, _abTexB, _abFboA, _abFboB, _abW, _abH;
    private byte[]? _abBufA, _abBufB;
    private Java.Nio.ByteBuffer? _abBbA, _abBbB; // GlReadPixels 只认直接缓冲（绑定口径同统计读回）

    public Surface InputSurface => _inputSurface;

    /// <summary>渲染线程是否已失活（B15）：内核据此摘引擎回直出，不再向死引擎出帧。</summary>
    public bool IsFailed => _failed;

    /// <summary>渲染线程心跳年龄（毫秒）（R1）：线程活着每轮 ≤100ms 刷新；EGL/Surface 阻塞挂起即持续增长，
    /// 内核探针据此识别「卡死但未抛异常」的渲染线程（IsFailed 只认异常置败，挂起期失明）。</summary>
    public long HeartbeatAgeMs => Environment.TickCount64 - Volatile.Read(ref _lastHeartbeatMs);
    public bool StageBusy => Volatile.Read(ref _fxBusy) == 1; // 2138 班甲：忙≠死，内核探针据此放宽心跳判据

    public AuraVideoPipeline(Surface target, AuraTier tier, IAuraFrameStage? frameStage = null)
    {
        _tier = tier;
        // 统计图分辨率按档位自适应（短板补齐批五刀）：低端 64 / 中端 128 / 高端 256（顶点，纯 GPU 采样）
        _statsSize = tier switch
        {
            AuraTier.SdrEnhance => 64,
            AuraTier.HdrGlobal => 128,
            AuraTier.HdrFull => 256,
            _ => 128,
        };
        _statsBuf = new byte[StatsReadSize * StatsReadSize * 4];
        _statsBb = Java.Nio.ByteBuffer.AllocateDirect(StatsReadSize * StatsReadSize * 4)!;
        _frameStage = frameStage;
        _pendingTarget = target;
        _pendingDirty = true; // 12-05 真机实锤（出音不出画+摘面期30秒未复挂）：构造只设目标不设请求旗，
                              // 渲染线程首轮 faceDirty=false 不建输出面且 pending 已被清空，永不复挂=黑屏。
                              // 修：构造即置换面请求旗，首轮照常 RecreateOutSurface(target) 出画。
        int[] tex = new int[1];
        GLES20.GlGenTextures(1, tex, 0);
        _oesTex = tex[0];
        // 中间面：外部 OES 纹理 + SurfaceTexture，解码器配到 _inputSurface
        _texture = new SurfaceTexture(_oesTex);
        _texture.SetOnFrameAvailableListener(new FrameListener(this));
        _inputSurface = new Surface(_texture);

        // 2026-12-16 八刀之四（老板令）：渲染线程提优先级 Normal→AboveNormal——出画线程抢调度
        // 优先于普通后台线程，降高负载下渲染拍被挤导致的出画抖动；仍 IsBackground 不阻退场。
        _thread = new Thread(RenderLoop) { Name = "AuraVideoPipeline", IsBackground = true, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        StartMetronome(); // ③出画节拍器：vsync 拍源（起不来自动退回帧沿直出）
        // 档位即时生效订阅（2026-12-08 老板令）：切档广播只置旗（UI 线程不碰 GL），渲染线程下一帧消费
        AuraVideoEngine.PresetChanged += OnPresetChanged;
        // 真机 P0 修（2026-12-08 04:2x 老板令「闪退+控制栏呼不起」）：挂点工厂在主线程被调（ExoPlayer 换面路径），
        // 原构造阻塞等初始化至 3 秒——v13 起着色器真编译（十来个程序含巨型 ME 着色器），真机驱动编译秒级起，
        // 主线程被卡=控制栏呼不起→ANR 闪退；且超时路径主线程 CleanupManaged 与渲染线程 InitGl 并发碰
        // SurfaceTexture/GL=原生崩溃。修：只短等 300ms 收快速失败（EGL/编译秒败仍同步降级），
        // 慢初始化立即返回挂点，成败交看门狗（B15/R1：IsFailed+心跳）收口——超时路径不再碰任何 GL/面资源。
        if (!_initDone.WaitOne(300))
        {
            return; // 慢初始化：挂点照常交付，渲染线程自会出画或置败（探针摘引擎回直出）
        }
        if (!_initOk)
        {
            _disposed = true;
            try { _thread.Join(500); } catch { }
            CleanupManaged();
            throw new InvalidOperationException($"Aura 管线初始化失败：{_initError}");
        }
    }

    public void SetOutputSurface(Surface? target)
    {
        if (_disposed) return;
        lock (_faceLock) { _pendingTarget = target; _pendingDirty = true; }
        try { Interlocked.Increment(ref _vsyncGen); _frameEvent.Set(); _vsyncTick.Set(); } // 唤醒渲染线程应用换面（gen 同步推进：换面唤醒算新拍，防被新鲜度判滞留白等一拍）
        catch (ObjectDisposedException) { }
    }

    private static int CreateOesTexture() => 0; // 兼容占位（构造内联生成）

    private sealed class FrameListener(AuraVideoPipeline owner) : Java.Lang.Object, SurfaceTexture.IOnFrameAvailableListener
    {
        public void OnFrameAvailable(SurfaceTexture? texture)
        {
            // 闪退收口（2026-12-09 真机实锤：出音一秒即闪退回桌面）：断流静默重连释放旧管线时，
            // SurfaceTexture 帧回调仍在途——回调线程 Set() 撞上已释放句柄=ObjectDisposedException
            // 未捕获即进程死。释放沿后退场不碰资源；Set() 竞态窗口再兜一层
            if (owner._disposed) return;
            if (!owner._firstFrameSeenLogged)
            {
                owner._firstFrameSeenLogged = true;
                AuraLog.Sink?.Invoke("[Aura] 引擎收到首帧（解码器有出帧）"); // v24 探针：切分解码器喂没喂
            }
            owner._realFramePending = true; // 真帧账（2026-12-08 老板令）：解码器真出新帧，水印时间线唯一锚点
            owner.FrameArrived?.Invoke(); // 帧到达沿（2026-12-09 病根修复）：内核帧记账改吃本沿，引擎路径不再失明
            try { owner._frameEvent.Set(); }
            catch (ObjectDisposedException) { } // 释放竞态兜底：回调在途时句柄恰好被释放，帧账已无主，静默退场
        }
    }

    // ③出画节拍器：Choreographer 须在 Looper 线程取，独立 HandlerThread 供拍，
    // DoFrame 内重排自己=每 vsync 一拍；拍点落账 + _vsyncTick 唤醒渲染循环。
    private sealed class MetaFrameCallback(AuraVideoPipeline owner) : Java.Lang.Object, Android.Views.Choreographer.IFrameCallback
    {
        public void DoFrame(long frameTimeNanos)
        {
            var c = owner._choreographer;
            if (c is null || owner._disposed) return;
            Volatile.Write(ref owner._lastVsyncNs, frameTimeNanos);
            Interlocked.Increment(ref owner._vsyncGen); // 真拍推进新鲜度账（处理期间到达的滞留拍不推进，循环据此甄别）
            owner._vsyncSeen = true;
            try { owner._vsyncTick.Set(); }
            catch (ObjectDisposedException) { } // 释放竞态兜底（同 FrameListener 口径）
            // 按需启停（性能优化 2026-12-16）：只在锁拍态续拍；直出态停班不重排，不每秒 60 次空发拍
            if (owner._metronomeWanted)
                c.PostFrameCallback(this); // 重排下一拍（严格跟屏刷新循环）
        }
    }

    private void StartMetronome()
    {
        try
        {
            _vsyncThread = new Android.OS.HandlerThread("AuraVsyncTick");
            _vsyncThread.Start();
            _vsyncHandler = new Android.OS.Handler(_vsyncThread.Looper!);
            _vsyncHandler.Post(() =>
            {
                try
                {
                    var choreographer = Android.Views.Choreographer.Instance;
                    if (choreographer is null)
                    {
                        AuraLog.Sink?.Invoke("[Aura] 节拍器：Choreographer 不可得，退回帧沿直出");
                        return;
                    }
                    _choreographer = choreographer;
                    _vsyncCallback = new MetaFrameCallback(this);
                    // 按需启停（性能优化 2026-12-16）：首拍只作探针（落 _vsyncSeen 账），不常驻重排——
                    // 渲染循环判整倍匹配后才经 UpdateMetronome 挂回调续拍，直出态零拍开销
                    choreographer.PostFrameCallback(_vsyncCallback);
                    AuraLog.Sink?.Invoke("[Aura] 出画节拍器上线（vsync 拍源就绪，锁拍态才续拍）");
                }
                catch (Exception ex)
                {
                    AuraLog.Sink?.Invoke($"[Aura] 节拍器起不来，退回帧沿直出：{ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            AuraLog.Sink?.Invoke($"[Aura] 节拍器线程起不来，退回帧沿直出：{ex.Message}");
        }
    }

    /// <summary>节拍器按需启停（性能优化 2026-12-16）：渲染循环每拍判定——整倍匹配才挂 Choreographer
    /// 回调续拍（每 vsync 一拍），帧沿直出态摘回调停拍（原常驻每秒 60 次发拍、只有锁拍态才用=白烧）。
    /// 挂/摘经 vsync Handler 排队（Choreographer 账在其 Looper 线程），幂等：状态未变不动。</summary>
    private void UpdateMetronome(bool active)
    {
        if (_disposed) return;
        _metronomeWanted = active;
        var handler = _vsyncHandler;
        if (handler is null) return;
        if (active && !_metronomePosted)
        {
            _metronomePosted = true;
            try { handler.Post(() =>
            {
                var c = _choreographer; var cb = _vsyncCallback;
                if (c is null || cb is null || !_metronomeWanted || _disposed) return;
                try { c.PostFrameCallback(cb); } catch { /* 排队竞态无害：下一拍重判 */ }
            }); } catch { }
        }
        else if (!active && _metronomePosted)
        {
            _metronomePosted = false;
            try { handler.Post(() =>
            {
                var c = _choreographer; var cb = _vsyncCallback;
                if (c is null || cb is null) return;
                try { c.RemoveFrameCallback(cb); } catch { }
            }); } catch { }
        }
    }

    // —— 渲染线程 ——

    /// <summary>灌源视频尺寸（宿主经引擎转接内核 VideoSizeChanged；渲染线程下一帧应用并重建加工资源）。
    /// 老板 2026-12-04 令「源是多少就以多少输入」：站吃原生分辨率，不再压 320x180 丢源素质；
    /// 同令输出封顶（屏上浮半档，1.5K→2K）：源×4 超封顶时输入等比收到封顶/4，低清源仍全尺寸跟源。</summary>
    public void SetStageSourceSize(int w, int h)
    {
        if (w < 1 || h < 1) return;
        // 老板令：源是多少就以多少输入；输出封顶（屏上浮半档）——源×4 超封顶时输入等比收到封顶/4，
        // 低清源仍全尺寸跟源。真机实锤（2026-12-05 CCTV1 闪退）：1080p 源×4=7680x4320 输出缓冲
        // GPU 出口撑不住（SwapBuffers 0x300D native 崩），封顶必须在输入端成立，不能指望显示端映射。
        int capW = AuraVideoEngine.SrCapW, capH = AuraVideoEngine.SrCapH;
        if (capW > 0 && capH > 0 && ((long)w * 4 > capW || (long)h * 4 > capH))
        {
            double scale = Math.Min((double)capW / ((long)w * 4), (double)capH / ((long)h * 4));
            w = Math.Max(1, (int)(w * scale));
            h = Math.Max(1, (int)(h * scale));
        }
        lock (_faceLock)
        {
            _pendingFxW = w;
            _pendingFxH = h;
            _fxSizeDirty = true;
        }
    }

    /// <summary>渲染线程应用源尺寸账：尺寸变化即释放旧加工资源（下一轮 EnsureStageResources 按新尺寸重建）。</summary>
    private void ApplyStageSourceSize()
    {
        bool dirty;
        lock (_faceLock)
        {
            dirty = _fxSizeDirty;
            _fxSizeDirty = false;
            if (dirty) { _fxW = _pendingFxW; _fxH = _pendingFxH; }
        }
        if (dirty && _fxResReady) FreeStageResources(); // 旧尺寸资源作废，按新源尺寸重建
        if (dirty) DestroyMcResources(); // ㉑MEMC 资源跟源尺寸走：旧尺寸作废，RecordMemcFrame 懒建重建（渲染线程内无竞态）
    }

    private void RenderLoop()
    {
        try
        {
            AuraLog.Info("[Aura] 渲染线程启动，InitGl 开始（真机取证点）");
            InitGl();
            AuraLog.Info("[Aura] InitGl 完成（真机取证点）");
            _initDone.Set();
            if (!_initOk) return;

            while (!_disposed)
            {
                // 出画节奏（老板 2026-12-14 拍板「出画回帧沿直出＋节拍器只留整倍匹配一个用处」）：
                // 默认帧沿直出——帧到即出（历史版本实锤没问题的行为），渲染循环只被帧到达唤醒；
                // 节拍器锁拍只在源帧率×屏刷新率整倍匹配时启用（25帧@50Hz 每帧整 2 拍=节奏完美匀），
                // 其余一律帧沿直出（25帧@60Hz 锁拍=2-2-3 量化顿挫，正是卡帧病根）。
                bool memcEngaged = MemcEngaged();
                int waitMs = memcEngaged ? AuraAdaptivePolicy.WaitBudgetMs(AuraVideoEngine.DisplayRefresh) : 100;
                bool beatLocked = _vsyncSeen && IsBeatLockMatched();
                UpdateMetronome(beatLocked); // 按需启停（性能优化 2026-12-16）：锁拍才续拍，直出态停拍不空烧
                if (beatLocked)
                {
                    // 锁拍态（整倍匹配）：只等 vsync 拍出画，出画锁到屏刷新沿；拍加新鲜度账（gen）——
                    // 处理期间到达的滞留拍只置信号不推进 gen，出画相位不被拽离刷新沿；拍源失灵超时兜底。
                    long gen0 = Volatile.Read(ref _vsyncGen);
                    long t0 = Environment.TickCount64;
                    while (!_disposed)
                    {
                        _vsyncTick.WaitOne(waitMs);
                        if (_disposed) break;
                        if (Volatile.Read(ref _vsyncGen) != gen0) break; // 新拍到手：出画
                        if (Environment.TickCount64 - t0 >= waitMs) break; // 超时兜底：拍源失灵按超时出画
                    }
                }
                else _frameEvent.WaitOne(waitMs); // 帧沿直出：帧到即醒即出（历史行为）
                if (_disposed) break;
                Volatile.Write(ref _lastHeartbeatMs, Environment.TickCount64); // 心跳：每轮必刷（R1）

                // 应用换面（输出面变更在渲染线程做，EGL 面与上下文同线程）
                // vc166 刀①：只认显式换面请求（_pendingDirty）——无请求不动面。
                // 原判据 Interlocked.Exchange 后拿 null 与 _target 比对，第二轮起 pending=null≠_target
                // 恒成立 → 每轮 RecreateOutSurface(null) 把窗口面销毁且永不重建（首帧后黑屏）。
                Surface? pending;
                bool faceDirty;
                lock (_faceLock)
                {
                    pending = _pendingTarget;
                    faceDirty = _pendingDirty;
                    _pendingTarget = null;
                    _pendingDirty = false;
                }
                if (faceDirty && !ReferenceEquals(pending, _target))
                {
                    RecreateOutSurface(pending);
                    _target = pending;
                }

                // ⑬真 HDR 通路：源 HDR 状态变化即按 BT2020_PQ 属性重建窗口面（SDR 源/SDR 屏维持现状）
                bool wantHdr = _hdrOutSupported && AuraAdaptivePolicy.ShouldOutputHdr(AuraVideoEngine.SourceColorTransfer, _tier);
                if (wantHdr != _hdrOutActive && _target is not null)
                {
                    _hdrOutActive = wantHdr;
                    RecreateOutSurface(_target);
                    AuraLog.Sink?.Invoke($"[Aura] 真 HDR 输出{(wantHdr ? "开（BT2020_PQ 面）" : "关（回 SDR 面）")}（⑬设备自适应）");
                }

                if (_target is null)
                {
                    // 摘面（B4）：暂停上屏但继续消费帧——SurfaceTexture 缓冲队列不堆积，
                    // 解码器 dequeueOutputBuffer 不被堵死（防「退后台回来画面卡死」）
                    try { _texture.UpdateTexImage(); } catch { /* 摘面期消费失败无害 */ }
                    // vc167 刀⑤：摘面期超 30 秒未复挂=「摘了没人再挂」的冻结模式，上报定位
                    if (_renderWatch.RecordNullLoop())
                        AuraLog.Sink?.Invoke($"[Aura] 摘面期已 {AuraRenderWatch.NullReportLoops * 100 / 1000} 秒未复挂，疑似摘后无人挂回（冻结排查账）");
                    continue;
                }
                _renderWatch.RecordTargetRestored();

                _texture.UpdateTexImage();
                _texture.GetTransformMatrix(_texMatrix);
                Volatile.Write(ref _lastHeartbeatMs, Environment.TickCount64); // 出帧后补拍心跳（R1）

                // 真帧账（2026-12-08 老板令）：只认解码回调旗（换面/退场唤醒不算），本拍真出画才通知水印锚点——
                // 黑屏起播期（首帧未真出来）水印零出现，杜绝挂点重建反复重演时间线的闪烁。
                // ③节拍器：清旗延后到真出画（held 帧/pacing 拦截帧保持 pending，补画仍算真帧，保首帧账与水印锚）
                bool newFrame = _realFramePending;

                // ③出画节拍器 PTS 槽位判据：同槽重复帧不出画（屏保持），新槽才真出画；
                // PTS 不可用（0）或无 vsync（_vsyncSeen=false）=退回原帧沿直出（兼容保底）。
                // 2026-12-13 卡死定因修复（老板令「全修」）：加时间兜底——真帧压着兜底线没出画=判据病了
                // （PTS 停走/重复时间戳会把所有真帧永判同槽，加工档插旧帧冻画面且帧停判官失明），
                // 强制重锚出画，画面最坏兜底线一跳不再冻死。
                // 2026-12-16 八刀之三（老板令）：兜底 500ms→120ms——让开 pacing 压帧上限（3拍≈60–80ms，
                // 理论下限 20ms），120ms 仍远大于正常拍间隔，判据病时画面最坏 120ms 一跳。
                long ptsNs = _texture.Timestamp;
                bool metronomeActive = beatLocked && Volatile.Read(ref _lastVsyncNs) != 0 && ptsNs > 0;
                if (metronomeActive && newFrame)
                {
                    bool slotStall = Environment.TickCount64 - _lastDrawMs > 120; // 真帧压着 120ms 没出画=兜底线
                    if (_metaLastPts == 0 || ptsNs < _metaAnchorPts || slotStall)
                    {
                        // 首帧/PTS 回退（换源、seek）/判据病兜底：重锚，本帧直接出画
                        _metaAnchorPts = ptsNs;
                        _metaLastPts = ptsNs;
                        _metaLastDrawnSlot = -1;
                    }
                    double slot = (ptsNs - _metaAnchorPts) / _metaFrameNs;
                    if (slot > _metaLastDrawnSlot)
                    {
                        if (ptsNs > _metaLastPts)
                        {
                            long deltaNs = ptsNs - _metaLastPts;
                            // 异常值护栏（2026-12-13 对齐 MEMC 间隔账口径）：≥1s 跳变不入账——
                            // 原实现 0.1 权重直接吃进跳变，帧时长被毒化到几百 ms=槽位长时间不推进
                            if (deltaNs < 1_000_000_000)
                                _metaFrameNs = _metaFrameNs * 0.9 + deltaNs * 0.1; // 帧时长平滑（0.9/0.1）
                        }
                        _metaLastPts = ptsNs;
                        _metaLastDrawnSlot = slot;
                    }
                    else
                    {
                        newFrame = false; // 同槽重复帧：屏保持，不出画（pending 保持，新槽到点补画仍算真帧）
                    }
                }
                // 源帧时长账（整倍匹配判据用，老板 12-14 拍板）：PTS 相邻差 0.9/0.1 平滑；
                // 同拍重复帧（PTS 不动）与 ≥1s 跳变不入账，账稳判据才稳
                long ptsDeltaNs = _lastPtsNs > 0 ? ptsNs - _lastPtsNs : 0;
                if (ptsDeltaNs > 0 && ptsDeltaNs < 1_000_000_000)
                    _srcFrameNs = _srcFrameNs * 0.9 + ptsDeltaNs * 0.1;
                if (ptsNs > 0) _lastPtsNs = ptsNs;
                // 没新帧的拍不碰 GPU（老板 2026-12-14 拍板）：锁拍态空拍跳过重画——上一帧在屏上本来就停着，
                // 重画是纯浪费（GPU 活直接回到历史水平）；新帧照旧锁刷新沿出画，节拍器锁沿好处一点不丢。
                // 帧沿直出态唤醒即帧到照画（历史行为）；MEMC 在班时空拍要渲插值帧不跳。
                bool drawDue = !beatLocked || newFrame || memcEngaged;

                _frameCount++;
                if (_presetDirty)
                {
                    _presetDirty = false;
                    // 档位即时生效（2026-12-08 老板令）：源质=立即直出；加工档=立即重算（渲染线程内联，下一帧即新档）
                    if (AuraVideoEngine.QualityPreset == AuraQualityPreset.Source)
                        _uniforms = NeutralizeUniforms(_uniforms);
                    else
                        UpdateStats();
                }
                if (_frameCount % StatsEveryN == 0) UpdateStats();

                // 加工站插桩（老板 12-03 17:59 令）：取到帧先过站加工，出来后接音画质映射（杜比那套），
                // 再进内核上屏。能力独立（老板 12-04 令）：双轨各自开关——任一轨开或到点探测才做读回，
                // 双轨全关=零开销走原 OES 路径。轨内异常只关那轨，帧照常走完管线（不吞帧、不绕引擎）。
                bool fxFrame = false, blendFrame = false;
                int blendTex = 0;
                var stage = _frameStage;
                ApplyStageSourceSize(); // 源尺寸账先应用（老板 2026-12-04 令「源是多少就以多少输入」）
                if (drawDue && stage is not null && (stage.StageActive || stage.BlendActive || stage.ProbeDue))
                {
                    // 站内在班旗（2138 班甲）：推理属「忙」非「死」——整帧直进后单帧耗时长（首帧含 Vulkan
                    // 编译+大分配，CPU 回退机更达数十秒），期间心跳不刷，看门狗按 5 秒线会误判线程挂起
                    // 摘引擎回直出，产出标记永不出现。置旗放宽判据 + 推理返回补拍心跳，双保险。
                    Volatile.Write(ref _fxBusy, 1);
                    try
                    {
                        if (!_fxResReady) EnsureStageResources();
                        if (_fxResReady) (fxFrame, blendFrame) = TryStageInsert(stage);
                    }
                    finally
                    {
                        Volatile.Write(ref _fxBusy, 0);
                        Volatile.Write(ref _lastHeartbeatMs, Environment.TickCount64); // 推理返回即补拍（与 242 行同式）
                    }
                }

                // ⑮帧率自适应 pacing：出画间隔不足 1/刷新率×0.8 时消费帧不画（OES 保留最新，下拍补上）
                long nowMs = Environment.TickCount64;
                bool pacingOk = AuraAdaptivePolicy.ShouldDraw(nowMs, _lastDrawMs, AuraVideoEngine.DisplayRefresh);

                // ⑰丢帧策略：pacing 连续拦截达限=渲染跟不上，强制出画防饿死（丢的是积压与插帧，不是流畅度）
                bool catchingUp = false;
                if (!pacingOk)
                {
                    _pacingSkipStreak++;
                    if (_pacingSkipStreak >= 3)
                    {
                        pacingOk = true;
                        catchingUp = true;
                        if (!_dropPolicyLogged)
                        {
                            _dropPolicyLogged = true;
                            AuraLog.Sink?.Invoke("[Aura] 丢帧策略：连续 3 拍未出画，强制出画防饿死（⑰）");
                        }
                    }
                }
                else
                {
                    _pacingSkipStreak = 0;
                }

                // ㉑GPU MEMC：真帧轮换渲入 prev/cur；无新帧拍渲插值帧顶上（同受 pacing 门与追赶让路，不抢真帧拍）
                // 真机 P0 五修（2026-12-08 10:4x 令「v18 出音不出画还是卡死」）：程序未就绪时本帧直出
                // （出画优先，出画永不被编译挡住），出画后再懒建——原逻辑首帧就进 RecordMemcFrame，
                // ME 编译若慢则首帧永出不来=出音不出画卡死（真机 MEMC 编译路径 v18 才首次到达）。
                bool mcBuildDue = false;
                if (memcEngaged)
                {
                    if (newFrame)
                    {
                        if (_mcProgramsReady) RecordMemcFrame(nowMs);
                        else mcBuildDue = true;
                    }
                    else if (pacingOk && !catchingUp && _mcPrevValid)
                        (blendFrame, blendTex) = TryRenderMemcInterp(nowMs);
                }


                // ⑭色彩空间标记核对：传输特征与色彩空间标记配对一次性落账（HDR 传输配非 BT2020 空间=标记可疑）
                if (!_colorPairChecked && AuraVideoEngine.SourceColorTransfer > 0 && AuraVideoEngine.SourceColorSpace > 0)
                {
                    _colorPairChecked = true;
                    bool hdrTransfer = AuraAdaptivePolicy.IsHdrSource(AuraVideoEngine.SourceColorTransfer);
                    bool bt2020 = AuraVideoEngine.SourceColorSpace == 6; // C.ColorStandardBt2020
                    if (hdrTransfer && !bt2020)
                        AuraLog.Sink?.Invoke($"[Aura] 色彩标记核对：传输={AuraVideoEngine.SourceColorTransfer}（HDR）但空间={AuraVideoEngine.SourceColorSpace}（非 BT2020），配对可疑（⑭）");
                }

                if ((drawDue || catchingUp) && pacingOk)
                {
                    RenderOutput(fxFrame, blendFrame, newFrame, blendTex);
                    _lastDrawMs = Environment.TickCount64; // ⑮：实际出画才记账
                    if (newFrame) _realFramePending = false; // ③节拍器：真出画才清真帧账（held/pacing 拦截帧保持，补画仍算真帧）
                }


                // 真机 P0 五修：出画之后再懒建 MEMC 程序（编译持驱动锁，绝不挡出画）
                if (mcBuildDue) EnsureMcProgramsSafe();
            }
            TeardownGl();
            CleanupManaged(); // 退场兜底：Dispose 等不到线程时由这里清（幂等，防泄漏）
        }
        catch (Exception ex)
        {
            _initError = ex.Message;
            _initOk = false;
            _failed = true; // B15：置失活旗，内核摘引擎回直出（真降级，不再假降级）
            FreeStageResources(); // 幂等：异常退场也释放加工共享内存（GL 对象随上下文销毁，尽力删）
            _initDone.Set();
            CleanupManaged(); // 异常退场同样自清（幂等）
            AuraLog.Sink?.Invoke($"[Aura] 渲染线程异常降级直出：{ex.Message}");
        }
    }

    private void InitGl()
    {
        _dpy = EGL14.EglGetDisplay(EGL14.EglDefaultDisplay);
        int[] major = new int[1], minor = new int[1];
        if (_dpy is null || !EGL14.EglInitialize(_dpy, major, 0, minor, 0))
            throw new InvalidOperationException("EGL 初始化失败");

        // vc166 刀②：配置补窗口位。原配置只选 PBUFFER_BIT，却拿它建窗口面（RecreateOutSurface）——
        // 真机驱动上窗口面创建失败/挂起（挂起=渲染线程卡死在首个窗口面，SurfaceTexture 无人消费，
        // 解码器输出队列堵死=零帧根因；模拟器 SwiftShader 宽容验不出，云测档位盲区）。
        // 统计 pbuffer 与输出窗口面共用一个双能力配置，两端都合法。
        // ⑫10-bit 输出三级择路（2026-12-08 老板令「拉到最高、设备自适应」）：逐级探测逐级验证——
        // ① RGBA16F（16bit 半浮点，需 EGL_EXT_pixel_format_float 扩展，旗舰芯片驱动暴露）→
        // ② RGBA1010102（10bit 整数，主流手机 OLED 与电视面板硬件位深）→
        // ③ RGBA8（全设备保底）。
        // EGL 分量尺寸为最小匹配条件，低级配置不满足高级下限=天然不误选；浮点配置须显式带分量类型属性，
        // 不带该属性时驱动不返回浮点配置（10bit 级天然隔离，不会误选 16F）。
        // 每级「配置→上下文→统计 pbuffer」全链验证，任一环失败销毁半成品降下一级，不挡播放。
        var configs = new EGLConfig[1];
        int[] num = new int[1];
        var extStr = EGL14.EglQueryString(_dpy, EglExtensions);
        bool floatExt = !string.IsNullOrEmpty(extStr) && extStr.Contains("EGL_EXT_pixel_format_float", StringComparison.Ordinal);
        int[] tier16F = { EglSurfaceType, EglPbufferBit | EglWindowBit, EglColorComponentType, EglColorComponentTypeFloat, EglRedSize, 16, EglGreenSize, 16, EglBlueSize, 16, EglNone };
        int[] tier10 = { EglSurfaceType, EglPbufferBit | EglWindowBit, EglRedSize, 10, EglGreenSize, 10, EglBlueSize, 10, EglAlphaSize, 2, EglNone };
        int[] tier8 = { EglSurfaceType, EglPbufferBit | EglWindowBit, EglNone };
        // 2026-12-15 晚老板令「按设备档锁，性能最好口径」：GPU 单链中低端档（无浮点扩展，TCL 50V8G 档）
        // 跳过 16F/10bit 直接锁 8bit 输出（10bit 中间链带宽照翻倍，性能不划算）；
        // 旗舰（浮点扩展可用）保持三级择路现状，画质不白丢。NPU 网络超分路径落码前全设备走 GPU 链，按浮点扩展分档。
        var tiers = floatExt ? new[] { tier16F, tier10, tier8 } : new[] { tier8 };
        // vc41 日志纠偏：名字数组与 tiers 对齐——原口径 floatExt=False 时 tiers={10bit,8bit} 而名字仍从
        // "16F" 起，vc40 真机「位深择路=16F」实为 10bit（索引错位，非黑屏根因，取证口径须真）。
        var tierNames = floatExt ? new[] { "16F", "10bit", "8bit" } : new[] { "8bit" };
        _eglFloatExt = floatExt; // 落账：中间纹理升 16F 同口径按档锁（CreateAbTarget 取数）

        int[] ctxAttribs = { EglContextClientVersion, 3, EglNone };
        int[] pbAttribs = { EglWidth, _statsSize, EglHeight, _statsSize, EglNone };
        EGLSurface? statsSurf = null;
        string tierWon = "无";
        for (int ti = 0; ti < tiers.Length; ti++)
        {
            var tier = tiers[ti];
            if (!EGL14.EglChooseConfig(_dpy, tier, 0, configs, 0, 1, num, 0) || num[0] == 0) { AuraLog.Info($"[Aura] 位深择路 {tierNames[ti]} 无配置降级（真机取证点）"); continue; }
            var cfg = configs[0];
            var ctx = EGL14.EglCreateContext(_dpy, cfg, EGL14.EglNoContext, ctxAttribs, 0);
            if (ctx is null) { AuraLog.Info($"[Aura] 位深择路 {tierNames[ti]} 建上下文失败降级（真机取证点）"); continue; }
            var pb = EGL14.EglCreatePbufferSurface(_dpy, cfg, pbAttribs, 0);
            if (pb is null) { EGL14.EglDestroyContext(_dpy, ctx); AuraLog.Info($"[Aura] 位深择路 {tierNames[ti]} 建 pbuffer 失败降级（真机取证点）"); continue; }
            _config = cfg; _ctx = ctx; statsSurf = pb; tierWon = tierNames[ti];
            break;
        }
        AuraLog.Info($"[Aura] EGL 位深择路={tierWon}（浮点扩展={floatExt}，真机取证点）");
        if (_config is null || _ctx is null || statsSurf is null)
            throw new InvalidOperationException("EGL 无可用配置");
        if (!EGL14.EglMakeCurrent(_dpy, statsSurf, statsSurf, _ctx))
            throw new InvalidOperationException("EGL makeCurrent 失败");

        // GPU 档位复核（方案 07-2：探测到不支持的项直接跳过；档位调整由看门狗管）
        _statsProgram = BuildProgram("Stats", AuraShaders.VertexSrc, AuraShaders.StatsFragSrc);
        // 老板令执行顺序令（2026-12-08 10:5x「最大效率和效果」）：Tier0 保底通道先行建齐——拷贝程序与
        // 统计直通同体量（真机实证可编译），先就位再试可能有问题的重程序，任何失败都有完整保底出口。
        _copyProgram = BuildProgram("Copy", AuraShaders.VertexSrc, AuraShaders.CopyFragSrc);
        _copyLocTex = GLES20.GlGetUniformLocation(_copyProgram, "uTex");
        _copyLocTexMatrix = GLES20.GlGetUniformLocation(_copyProgram, "uTexMatrix"); // vc30 热修：恒等矩阵必传
        // v23 两段管（真机 P0 七修 2026-12-08）：v22 台账实锤触发构造=采样器作函数入参（VA 全 2D 组合过、
        // Output(OES)/SplitPass1Oes 同炸、P5 无入参 OES 过），全链已改全局采样器引用。回退链改为：
        // Output(OES) 炸而 Output2D 在班 → OES 路径两段管（统计直通拷中间 2D → Output2D 全链，
        // 两段全为真机实证可编译体）；两者全炸 → Tier0 直出保底。组合编译成功的设备走原路零差异。
        bool oesOk = true, fxOk = true;
        try { _program = BuildProgram("Output", AuraShaders.VertexSrc, AuraShaders.OutputFragSrc); }
        catch (Exception ex)
        {
            oesOk = false;
            AuraLog.Info($"[Aura] Output 整体编译失败 → 两段管回退模式（v23）：{ex.Message}");
        }
        // 加工站程序（2D 纹理版输出片元；站关时只编译不使用，开销可忽略）
        try { _fxProgram = BuildProgram("Output2D", AuraShaders.VertexSrc, AuraShaders.OutputFragSrc2D); }
        catch (Exception ex)
        {
            fxOk = false;
            AuraLog.Info($"[Aura] Output2D 编译失败 → 2D 路径直出回退（v23）：{ex.Message}");
        }
        if (!oesOk && !fxOk)
        {
            // 老板令「一定没问题的放一起，可能有问题的都拆开」：两个全链程序都炸=连回退都不信驱动，
            // 落到 Tier0 直出保底通道（真机实证可编译的最小程序），出画永不断，画质增强全关。
            _directOnlyMode = true;
            AuraLog.Info("[Aura] 全链程序均编译失败 → 直出保底模式（v23，出画不断）");
        }
        else if (!oesOk)
        {
            _oesTwoStage = true;
            AuraLog.Info("[Aura] Output(OES) 不在班 → OES 路径两段管（统计直通→Output2D 全链，v23）");
        }
        if (oesOk && fxOk)
            AuraLog.Info("[Aura] 全链在班（OES+2D 编译过）"); // v24 探针：正常路径成功不再静默（老板 2026-12-08 令）
        if (fxOk)
        {
        _fxLocTex = GLES20.GlGetUniformLocation(_fxProgram, "uTex");
        _fxLocTexMatrix = GLES20.GlGetUniformLocation(_fxProgram, "uTexMatrix");
        _fxLocExposure = GLES20.GlGetUniformLocation(_fxProgram, "uExposure");
        _fxLocContrast = GLES20.GlGetUniformLocation(_fxProgram, "uContrast");
        _fxLocSaturation = GLES20.GlGetUniformLocation(_fxProgram, "uSaturation");
        _fxLocPeak = GLES20.GlGetUniformLocation(_fxProgram, "uPeak");
        _fxLocLocal = GLES20.GlGetUniformLocation(_fxProgram, "uLocal");
        _fxLocStd = GLES20.GlGetUniformLocation(_fxProgram, "uStd");
        _fxLocGamma = GLES20.GlGetUniformLocation(_fxProgram, "uGamma");
        _fxLocShoulder = GLES20.GlGetUniformLocation(_fxProgram, "uShoulder");   // 逐通道高光软肩（2026-12-08 肉眼调教令）
        _fxLocLocalTex = GLES20.GlGetUniformLocation(_fxProgram, "uLocalTex");   // 短板补齐批
        }
        _locTex = oesOk ? GLES20.GlGetUniformLocation(_program, "uTex") : 0;
        _locTexMatrix = oesOk ? GLES20.GlGetUniformLocation(_program, "uTexMatrix") : 0;   // vc167 刀④
        _statsLocTexMatrix = GLES20.GlGetUniformLocation(_statsProgram, "uTexMatrix"); // vc167 刀④
        if (oesOk)
        {
        _locExposure = GLES20.GlGetUniformLocation(_program, "uExposure");
        _locContrast = GLES20.GlGetUniformLocation(_program, "uContrast");
        _locSaturation = GLES20.GlGetUniformLocation(_program, "uSaturation");
        _locPeak = GLES20.GlGetUniformLocation(_program, "uPeak");
        _locLocal = GLES20.GlGetUniformLocation(_program, "uLocal");
        _locStd = GLES20.GlGetUniformLocation(_program, "uStd");
        _locGamma = GLES20.GlGetUniformLocation(_program, "uGamma");
        _locShoulder = GLES20.GlGetUniformLocation(_program, "uShoulder");       // 逐通道高光软肩（2026-12-08 肉眼调教令）
        _locLocalTex = GLES20.GlGetUniformLocation(_program, "uLocalTex");       // 短板补齐批
        // 画质增强批（2026-12-08 老板令 21 项）：降噪/锐化/去色带/肤色/黑位/色温 uniform 定位（OES 版与 2D 版）
        _locPrev = GLES20.GlGetUniformLocation(_program, "uPrevTex");
        _locTexel = GLES20.GlGetUniformLocation(_program, "uTexel");
        _locDenoise = GLES20.GlGetUniformLocation(_program, "uDenoise");
        _locSpatial = GLES20.GlGetUniformLocation(_program, "uSpatial");
        _locSharpen = GLES20.GlGetUniformLocation(_program, "uSharpen");
        _locDeband = GLES20.GlGetUniformLocation(_program, "uDeband");
        _locSkinProt = GLES20.GlGetUniformLocation(_program, "uSkinProt");
        _locBlack = GLES20.GlGetUniformLocation(_program, "uBlack");
        _locTemp = GLES20.GlGetUniformLocation(_program, "uTempShift");
        }
        if (fxOk)
        {
        _fxLocPrev = GLES20.GlGetUniformLocation(_fxProgram, "uPrevTex");
        _fxLocTexel = GLES20.GlGetUniformLocation(_fxProgram, "uTexel");
        _fxLocDenoise = GLES20.GlGetUniformLocation(_fxProgram, "uDenoise");
        _fxLocSpatial = GLES20.GlGetUniformLocation(_fxProgram, "uSpatial");
        _fxLocSharpen = GLES20.GlGetUniformLocation(_fxProgram, "uSharpen");
        _fxLocDeband = GLES20.GlGetUniformLocation(_fxProgram, "uDeband");
        _fxLocSkinProt = GLES20.GlGetUniformLocation(_fxProgram, "uSkinProt");
        _fxLocBlack = GLES20.GlGetUniformLocation(_fxProgram, "uBlack");
        _fxLocTemp = GLES20.GlGetUniformLocation(_fxProgram, "uTempShift");
        }
        _statsLocTex = GLES20.GlGetUniformLocation(_statsProgram, "uTex");

        // ⑬真 HDR 通路：BT2020_PQ 输出扩展探测（驱动不暴露=HDR 输出关，维持 SDR 现状）
        if (!string.IsNullOrEmpty(extStr) && extStr.Contains("EGL_EXT_gl_colorspace_bt2020_pq", StringComparison.Ordinal))
            _hdrOutSupported = true;

        // ⑳纯 GPU 超分程序（老板 2026-12-08 令「超分走纯 GPU 非 AI 路线」）：Catmull-Rom 放大 + RCAS 锐化 + 降噪混算收尾。
        // 老板令拆分原则（2026-12-08 10:5x）：可能有问题的独立保险丝——编译失败只关超分，不挡出画不杀初始化。
        try
        {
        _srUpscaleProgram = BuildProgram("SrUpscale", AuraShaders.VertexSrc, AuraShaders.SrUpscaleFragSrc);
        _srLocUpsTex = GLES20.GlGetUniformLocation(_srUpscaleProgram, "uTex");
        _srLocUpsSrcSize = GLES20.GlGetUniformLocation(_srUpscaleProgram, "uSrcSize");
        _srLocUpsTexMatrix = GLES20.GlGetUniformLocation(_srUpscaleProgram, "uTexMatrix");
        _srRcasProgram = BuildProgram("SrRcas", AuraShaders.VertexSrc, AuraShaders.SrRcasFragSrc);
        _srLocRcasTex = GLES20.GlGetUniformLocation(_srRcasProgram, "uTex");
        _srLocRcasTexel = GLES20.GlGetUniformLocation(_srRcasProgram, "uTexel");
        _srLocRcasSharp = GLES20.GlGetUniformLocation(_srRcasProgram, "uSharp");
        _srLocRcasTexMatrix = GLES20.GlGetUniformLocation(_srRcasProgram, "uTexMatrix");
        _srPostProgram = BuildProgram("SrPost", AuraShaders.VertexSrc, AuraShaders.SrPostFragSrc);
        _srLocPostTex = GLES20.GlGetUniformLocation(_srPostProgram, "uTex");
        _srLocPostPrev = GLES20.GlGetUniformLocation(_srPostProgram, "uPrevTex");
        _srLocPostTexel = GLES20.GlGetUniformLocation(_srPostProgram, "uTexel");
        _srLocPostDenoise = GLES20.GlGetUniformLocation(_srPostProgram, "uDenoise");
        _srLocPostDeband = GLES20.GlGetUniformLocation(_srPostProgram, "uDeband");
        _srLocPostBlack = GLES20.GlGetUniformLocation(_srPostProgram, "uBlack");
        _srLocPostTemp = GLES20.GlGetUniformLocation(_srPostProgram, "uTempShift");
        _srLocPostTexMatrix = GLES20.GlGetUniformLocation(_srPostProgram, "uTexMatrix");
        }
        catch (Exception ex)
        {
            _srDisabled = true; // 超分独立保险丝：炸了只关超分，初始化照常走完（v22）
            AuraLog.Info($"[Aura] 超分程序编译失败收摊（不挡出画，v22）：{ex.Message}");
        }

        // ㉑MEMC 程序懒建（2026-12-08 真机 P0 二修）：ME 着色器重，真机驱动编译秒级起且持驱动锁
        // 饿死 UI 线程硬件渲染=进站即卡死、控制栏呼不起（v12 编译失败整线降级反而不卡，时间线实锤）。
        // 修=出站关键路径零重编译，三个 MEMC 程序挪到首次用 MEMC 才建（EnsureMcPrograms），建失败 MEMC 收摊让路播放。

        // ⑬HDR 输入/输出开关 uniform（OES 版与 2D 版；程序不在班跳过，防对 0 程序查询刷 GL 错）
        if (oesOk)
        {
            _locHdrIn = GLES20.GlGetUniformLocation(_program, "uHdrIn");
            _locHdrOut = GLES20.GlGetUniformLocation(_program, "uHdrOut");
        }
        if (fxOk)
        {
            _fxLocHdrIn = GLES20.GlGetUniformLocation(_fxProgram, "uHdrIn");
            _fxLocHdrOut = GLES20.GlGetUniformLocation(_fxProgram, "uHdrOut");
        }

        // vc167 刀④：矩阵上传缓冲（直接内存，渲染线程专用）
        _texMatrixBuf = Java.Nio.ByteBuffer.AllocateDirect(16 * 4)!.Order(Java.Nio.ByteOrder.NativeOrder()!)!.AsFloatBuffer();

        // 统计纹理 + FBO（短板补齐批：统计图兼作局部映射亮度源，GL_LINEAR=采样平滑，CLAMP_TO_EDGE 防越界）
        int[] tex = new int[1];
        GLES20.GlGenTextures(1, tex, 0);
        _statsTex = tex[0];
        GLES20.GlBindTexture(GLES20.GlTexture2d, _statsTex);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMinFilter, GLES20.GlLinear);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMagFilter, GLES20.GlLinear);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureWrapS, GLES20.GlClampToEdge);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureWrapT, GLES20.GlClampToEdge);
        GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, _statsSize, _statsSize, 0, GlRgba, GlUnsignedByte, null);
        int[] fbo = new int[1];
        GLES20.GlGenFramebuffers(1, fbo, 0);
        _statsFbo = fbo[0];
        GLES20.GlBindFramebuffer(GlFramebuffer, _statsFbo);
        GLES20.GlFramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GLES20.GlTexture2d, _statsTex, 0);
        GLES20.GlBindFramebuffer(GlFramebuffer, 0);

        // 全局参数读回小图（短板补齐批五刀）：16x16 FBO（拷贝程序已按执行顺序令提前建齐）
        // 读回开销 1KB/次与采样图分辨率解耦——局部映射吃高清统计图，全局参数吃小图
        int[] stex = new int[1];
        GLES20.GlGenTextures(1, stex, 0);
        _statsSmallTex = stex[0];
        GLES20.GlBindTexture(GLES20.GlTexture2d, _statsSmallTex);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMinFilter, GLES20.GlLinear);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMagFilter, GLES20.GlLinear);
        GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, StatsReadSize, StatsReadSize, 0, GlRgba, GlUnsignedByte, null);
        int[] sfbo = new int[1];
        GLES20.GlGenFramebuffers(1, sfbo, 0);
        _statsSmallFbo = sfbo[0];
        GLES20.GlBindFramebuffer(GlFramebuffer, _statsSmallFbo);
        GLES20.GlFramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GLES20.GlTexture2d, _statsSmallTex, 0);
        GLES20.GlBindFramebuffer(GlFramebuffer, 0);

        InitQuadBuffer();
        _initOk = true;
    }

    // 真机 P0 四修（2026-12-08 10:3x 取证实锤）：编译失败过的片元源登记在案，不再二次送驱动编译——
    // Adreno 驱动对同一坏源第一次编译报错（可捕获降级），第二次编译可能直接段错误杀进程（真机时间线：
    // 10:34:02 首次编译失败降级直出 → 10:34:03 第二个渲染线程再编译 → 进程异常退场台账戛然而止）。
    // 全量审核 2026-12-08：多管线实例并发 BuildProgram，HashSet 无锁有竞态（漏登记=防崩失效），改并发字典。
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _failedFragSources = new();

    private static int BuildProgram(string name, string vsrc, string fsrc)
    {
        if (_failedFragSources.ContainsKey(fsrc))
            throw new InvalidOperationException($"着色器[{name}] 编译失败过（登记在案），跳过二次编译防驱动崩溃");
        int vs = GLES20.GlCreateShader(GLES20.GlVertexShader);
        GLES20.GlShaderSource(vs, vsrc);
        GLES20.GlCompileShader(vs);
        CheckShader(vs, name, "vertex");
        int fs = GLES20.GlCreateShader(GLES20.GlFragmentShader);
        GLES20.GlShaderSource(fs, fsrc);
        GLES20.GlCompileShader(fs);
        try
        {
            CheckShader(fs, name, "fragment");
        }
        catch
        {
            _failedFragSources.TryAdd(fsrc, 1); // 登记坏源：管线重建/重试不再送驱动，防第二次编译段错误
            ProbeCompileVariants(name);   // 真机 P0 五修：探针定位确切触发构造（台账说话不靠猜）
            throw;
        }
        int prog = GLES20.GlCreateProgram();
        GLES20.GlAttachShader(prog, vs);
        GLES20.GlAttachShader(prog, fs);
        GLES20.GlLinkProgram(prog);
        int[] ok = new int[1];
        GLES20.GlGetProgramiv(prog, GLES20.GlLinkStatus, ok, 0);
        if (ok[0] == 0)
        {
            // P3 收口（2026-12-08 全量审核）：链接失败路径一并回收 shader 与程序对象，不留 GL 孤儿
            var log = GLES20.GlGetProgramInfoLog(prog);
            GLES20.GlDeleteProgram(prog);
            GLES20.GlDeleteShader(vs);
            GLES20.GlDeleteShader(fs);
            throw new InvalidOperationException($"着色器[{name}] 链接失败：{log}");
        }
        GLES20.GlDeleteShader(vs);
        GLES20.GlDeleteShader(fs);
        return prog;
    }

    private static void CheckShader(int shader, string name, string what)
    {
        int[] ok = new int[1];
        GLES20.GlGetShaderiv(shader, GLES20.GlCompileStatus, ok, 0);
        if (ok[0] == 0)
            throw new InvalidOperationException($"{what} 着色器[{name}] 编译失败：{GLES20.GlGetShaderInfoLog(shader)}");
    }

    /// <summary>真机 P0 五修·编译失败探针（2026-12-08 10:4x 老板令「找到越界的数组」）：
    /// 我们的 GLSL 源零显式数组、参考编译器全绿，越界在 Adreno 编译器内部——但确切触发构造未定位
    /// （v18 按先例绕写 hash12 是猜测不是定位）。本探针把可疑构造逐类隔离成极小程序逐个编译，
    /// 结果逐条落台账（同步落盘，进程被驱动带走也留证）：哪类构造炸、哪类通过，一轮真机测试定案。</summary>
    private static void ProbeCompileVariants(string failedName)
    {
        AuraLog.Info($"[Aura] 着色器探针启动：[{failedName}] 编译失败，逐类隔离定位触发构造（真机 P0 五修）");
        foreach (var (pname, psrc) in AuraShaders.CompileProbeVariants)
        {
            if (_failedFragSources.ContainsKey(psrc))
            {
                // v22 护栏：探针变体与已登记坏源相同（如 VA=刚炸的 Output2D）不二次送驱动，防段错误杀进程
                AuraLog.Info($"[Aura] 着色器探针[{pname}] 源已登记编译失败，跳过二次编译防驱动崩溃");
                continue;
            }
            try
            {
                int vs = GLES20.GlCreateShader(GLES20.GlVertexShader);
                GLES20.GlShaderSource(vs, AuraShaders.VertexSrc);
                GLES20.GlCompileShader(vs);
                CheckShader(vs, pname, "vertex");
                int fs = GLES20.GlCreateShader(GLES20.GlFragmentShader);
                GLES20.GlShaderSource(fs, psrc);
                GLES20.GlCompileShader(fs);
                CheckShader(fs, pname, "fragment");
                int prog = GLES20.GlCreateProgram();
                GLES20.GlAttachShader(prog, vs);
                GLES20.GlAttachShader(prog, fs);
                GLES20.GlLinkProgram(prog);
                int[] ok = new int[1];
                GLES20.GlGetProgramiv(prog, GLES20.GlLinkStatus, ok, 0);
                if (ok[0] == 0)
                    throw new InvalidOperationException(GLES20.GlGetProgramInfoLog(prog));
                GLES20.GlDeleteProgram(prog);
                GLES20.GlDeleteShader(vs);
                GLES20.GlDeleteShader(fs);
                AuraLog.Info($"[Aura] 着色器探针[{pname}] 编译通过（真机 P0 五修）");
            }
            catch (Exception ex)
            {
                AuraLog.Info($"[Aura] 着色器探针[{pname}] 编译失败：{ex.Message}（真机 P0 五修）");
            }
        }
        AuraLog.Info("[Aura] 着色器探针完毕：以上矩阵定位触发构造（真机 P0 五修）");
    }

    private void RecreateOutSurface(Surface? target)
    {
        if (_dpy is null) return;
        if (_outSurface is not null)
        {
            EGL14.EglDestroySurface(_dpy, _outSurface);
            _outSurface = null;
        }
        if (target is null || _config is null) return;
        // ⑬真 HDR 通路：HDR 输出面带 BT2020_PQ 色彩空间属性（扩展探测通过且源 HDR+HDR 档才置位），
        // SDR 维持默认色彩空间（现状口径）
        int[] attribs = _hdrOutActive
            ? new[] { EglGlColorspace, EglGlColorspaceBt2020Pq, EglNone }
            : new[] { EglNone };
        _outSurface = EGL14.EglCreateWindowSurface(_dpy, _config, target, attribs, 0);
        if (_outSurface is null) throw new InvalidOperationException($"EGL 窗口面创建失败（HDR面={_hdrOutActive}，真机取证点）");
        // vc41 日志纠偏：先查后打——原口径打的是 QuerySurface 之前的旧账（初始值恒 1x1），
        // vc40 真机「窗口面重建 1x1」即此错位（A/B 取证同帧查得 1264x711 实证面尺寸正常）。
        int[] w = new int[1], h = new int[1];
        if (EGL14.EglQuerySurface(_dpy, _outSurface, EglWidth, w, 0)) _outW = Math.Max(1, w[0]);
        if (EGL14.EglQuerySurface(_dpy, _outSurface, EglHeight, h, 0)) _outH = Math.Max(1, h[0]);
        AuraLog.Info($"[Aura] 窗口面重建 查得 {_outW}x{_outH} HDR面={_hdrOutActive}（真机取证点）");
    }

    /// <summary>统计通道（短板补齐批五刀双链）：① OES → 统计图（_statsSize 高清，局部映射纯 GPU 采样，零读回）；
    /// ② 统计图 → 16x16 缩略（中性拷贝）→ CPU 读回算全局参数（1KB/次，与采样图分辨率解耦）。</summary>
    private void UpdateStats()
    {
        try
        {
            // ① 高清统计图：OES → _statsSize（局部映射采样源，不读回）
            GLES20.GlBindFramebuffer(GlFramebuffer, _statsFbo);
            GLES20.GlViewport(0, 0, _statsSize, _statsSize);
            GLES20.GlUseProgram(_statsProgram);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GlTextureExternalOes, _oesTex);
            GLES20.GlUniform1i(_statsLocTex, 0);
            UploadTexMatrix(_statsLocTexMatrix); // vc167 刀④：统计通道同套变换矩阵
            DrawQuad();

            // ② 全局参数缩略：统计图 → 16x16（中性拷贝）→ CPU 读回
            GLES20.GlBindFramebuffer(GlFramebuffer, _statsSmallFbo);
            GLES20.GlViewport(0, 0, StatsReadSize, StatsReadSize);
            GLES20.GlUseProgram(_copyProgram);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GLES20.GlTexture2d, _statsTex);
            GLES20.GlUniform1i(_copyLocTex, 0);
            UploadMatrix(_copyLocTexMatrix, _fxIdentity); // vc30 热修：2D→2D 恒等矩阵（漏传=零矩阵，读回单像素）
            DrawQuad();
            GLES20.GlBindFramebuffer(GlFramebuffer, 0);

            // ②' 八刀之二：异步读回——先收上一拍账（栅栏就绪才收，未就绪沿用旧账），再把本拍读回落 PBO 队列。
            if (_statsPbo == null)
            {
                _statsPbo = new int[2];
                _statsFence = new long[2];
                _statsPboPending = new bool[2];
                GLES20.GlGenBuffers(2, _statsPbo, 0);
                for (int i = 0; i < 2; i++)
                {
                    GLES30.GlBindBuffer(GLES30.GlPixelPackBuffer, _statsPbo[i]);
                    GLES30.GlBufferData(GLES30.GlPixelPackBuffer, StatsPboBytes, null, GLES30.GlStreamRead);
                }
                GLES30.GlBindBuffer(GLES30.GlPixelPackBuffer, 0);
            }
            int statsRead = (_statsPboIdx + 1) % 2; // 上一拍写入的槽
            if (_statsPboPending![statsRead])
            {
                var wait = GLES30.GlClientWaitSync(_statsFence![statsRead], 0, 2_000_000); // 最多等 2ms
                if (wait == GLES30.GlAlreadySignaled || wait == GLES30.GlConditionSatisfied)
                {
                    GLES30.GlBindBuffer(GLES30.GlPixelPackBuffer, _statsPbo![statsRead]);
                    var mapped = GLES30.GlMapBufferRange(GLES30.GlPixelPackBuffer, 0, StatsPboBytes, GLES30.GlMapReadBit);
                    if (mapped is Java.Nio.ByteBuffer mappedBb)
                    {
                        mappedBb.Rewind();
                        mappedBb.Get(_statsBuf);
                        GLES30.GlUnmapBuffer(GLES30.GlPixelPackBuffer);
                    }
                    GLES30.GlBindBuffer(GLES30.GlPixelPackBuffer, 0);
                    GLES30.GlDeleteSync(_statsFence[statsRead]);
                    _statsPboPending[statsRead] = false;
                }
                // 未就绪：本拍沿用旧账（_statsBuf 不动），槽保持 pending，下拍再收
            }
            GLES30.GlBindBuffer(GLES30.GlPixelPackBuffer, _statsPbo[_statsPboIdx]);
            GLES30.GlReadPixels(0, 0, StatsReadSize, StatsReadSize, GlRgba, GlUnsignedByte, 0); // 落 PBO 队列，不强制同步
            GLES30.GlBindBuffer(GLES30.GlPixelPackBuffer, 0);
            if (_statsFence![_statsPboIdx] != 0) GLES30.GlDeleteSync(_statsFence[_statsPboIdx]);
            _statsFence[_statsPboIdx] = GLES30.GlFenceSync(GLES30.GlSyncGpuCommandsComplete, 0);
            _statsPboPending[_statsPboIdx] = true;
            _statsPboIdx = (_statsPboIdx + 1) % 2;

            // 亮度分布统计（RGBA8 → 亮度）
            int px = StatsReadSize * StatsReadSize;
            float sum = 0, max = 0;
            // 全量审核 2026-12-08：每帧 new float[px]（最大 256KB）渲染线程 GC 压力，改成员缓冲复用
            //（尺寸恒定=StatsReadSize²，本方法单渲染线程调用，Sort 就地重排无跨帧残留问题）。
            var luma = _lumaBuf ??= new float[px];
            for (int i = 0; i < px; i++)
            {
                float l = (0.2126f * _statsBuf[i * 4] + 0.7152f * _statsBuf[i * 4 + 1] + 0.0722f * _statsBuf[i * 4 + 2]) / 255f;
                luma[i] = l;
                sum += l;
                max = MathF.Max(max, l);
            }

            // 局部映射改纯 GPU 直通（短板补齐批二刀）：统计图（64x64 原帧缩略）直接绑给输出着色器采样，
            // 着色器内 RGB 加权求局部亮度——零 CPU 分块、零上传，精度=统计图分辨率 64x64。
            // CPU 读回只用于全局参数（AvgLuma/MaxLuma/P95，4096 样本比旧 256 准 16 倍）。

            Array.Sort(luma);
            var stats = new AuraFrameStats(sum / px, max, luma[Math.Min(px - 1, (int)(px * 0.95))]);
            var std = _uniforms.Standard < 0.5f ? AuraHdrStandard.Hlg : AuraHdrStandard.Pq;
            // 画质四档（2026-12-08 逐帧逐像素调教令+增补源质档）：档位进映射模型（曝光钳制按档）+ 缩放按档——
            // 源质档（老板令「关，直出音画」）：加工全关，只保留信号必要通路（EOTF/峰值），等同直出
            if (AuraVideoEngine.QualityPreset == AuraQualityPreset.Source)
            {
                _uniforms = NeutralizeUniforms(_uniforms);
                return;
            }
            var u = AuraHdrModel.Compute(_tier, std, stats, AuraVideoEngine.QualityPreset);
            if (u is not null) _uniforms = AuraQualityPresets.Apply(u.Value, AuraVideoEngine.QualityPreset);
        }
        catch { /* 统计失败沿用上一次参数，不挡渲染 */ }
    }

    // —— 加工站插桩（帧加工站方案 12-03，老板 17:59 令；能力独立 12-04 双轨化；合成时间线 12-05）——
    // 流程：OES 帧 →（中性 uniform）320x180 FBO → GlReadPixels（双缓冲交替=prev/cur 帧对，免拷贝）→
    // 加工轨吃 cur → 2D 纹理；合成轨吃 prev+cur 出中间帧 → 2D 纹理。
    // 出画走合成时间线（RenderOutput）：每拍取已就绪最高质量帧，不相加不重复不空拍。
    // 音画质映射（HDR uniform）→ 输出面。任何异常返回 false=本帧跳过对应轨，帧照常走原路径，不吞帧。

    /// <summary>喂加工站一帧；返回 (加工帧就绪, 合成中间帧就绪)——加工帧渲 _fxTexOut，合成帧渲 _fxTexFi。</summary>
    private (bool fxFrame, bool blendFrame) TryStageInsert(IAuraFrameStage stage)
    {
        // 内存保护账（老板令「源是多少就以多少输入」的兜底红线）：内核输出固定源×4，
        // 4K 源输出 15360x8640 RGBA≈530MB 超限——不喂站（帧直通），读数注明，播放永不被站挤爆。
        if (_fxOversize) return (false, false);
        bool fxFrame = false, blendFrame = false;
        try
        {
            // 读回交替：本轮 cur=flip?B:A，prev=另一块（首帧无 prev，合成从第二帧起）
            bool flip = _fxReadFlip;
            IntPtr curBuf = flip ? _fxInBufB : _fxInBufA;
            IntPtr prevBuf = flip ? _fxInBufA : _fxInBufB;
            Java.Nio.ByteBuffer curBb = flip ? _fxInBbB! : _fxInBbA!;
            _fxReadFlip = !flip;

            // 第一遍：OES → 加工 FBO（320x180，中性 uniform=恒等映射，站输入吃原始帧）
            GLES20.GlBindFramebuffer(GlFramebuffer, _fxFbo);
            GLES20.GlViewport(0, 0, _fxW, _fxH);
            if (_oesTwoStage || _directOnlyMode || _fxProgram == 0)
            {
                // v23 两段管/直出模式：Output2D 不在班或 OES 走两段管，站输入第一遍改用统计直通程序
                // （OES 中性直出，恒等映射口径比原中性 uniform 链更纯，站输入差异可忽略）
                GLES20.GlUseProgram(_statsProgram);
                GLES20.GlActiveTexture(GLES20.GlTexture0);
                GLES20.GlBindTexture(GlTextureExternalOes, _oesTex);
                GLES20.GlUniform1i(_statsLocTex, 0);
                UploadTexMatrix(_statsLocTexMatrix); // 第一遍套 SurfaceTexture 变换矩阵（翻转/裁切）
            }
            else
            {
            GLES20.GlUseProgram(_fxProgram);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GlTextureExternalOes, _oesTex);
            GLES20.GlUniform1i(_fxLocTex, 0);
            UploadTexMatrix(_fxLocTexMatrix); // 第一遍套 SurfaceTexture 变换矩阵（翻转/裁切）
            GLES20.GlUniform1f(_fxLocExposure, 1f);   // 中性 uniform：站输入不做音画质加工
            GLES20.GlUniform1f(_fxLocContrast, 1f);
            GLES20.GlUniform1f(_fxLocSaturation, 1f);
            GLES20.GlUniform1f(_fxLocPeak, 0f);
            GLES20.GlUniform1f(_fxLocLocal, 0f);
            GLES20.GlUniform1f(_fxLocStd, 0f);
            GLES20.GlUniform1f(_fxLocGamma, 1f);
            GLES20.GlUniform1f(_fxLocShoulder, 0f);   // 中性 uniform：站输入不做音画质加工
            // 局部网格纹理（短板补齐批）：中性渲染 uLocal=0，但采样器必须合法绑定（未绑定纹理采样=未定义）
            GLES20.GlActiveTexture(GLES20.GlTexture1);
            GLES20.GlBindTexture(GLES20.GlTexture2d, _statsTex);
            GLES20.GlUniform1i(_fxLocLocalTex, 1);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            }
            DrawQuad();
            curBb.Rewind();
            GLES20.GlReadPixels(0, 0, _fxW, _fxH, GlRgba, GlUnsignedByte, curBb);
            GLES20.GlBindFramebuffer(GlFramebuffer, 0);

            // 变化帧检测（老板 2026-12-05 00:48 令「有变化的帧才加工」+ 00:51 令「卡严：肉眼感知不出的才算没变」）：
            // prev（=上次加工输入）与 cur 帧差低于阈值=画面没变，跳过加工推理直接复用上一加工帧
            // （_fxTexOut 纹理仍在，合成时间线照常占位出画）；合成轨联动跳过（静止帧中间帧≈相同画面）。
            // 检测在 320x180 缩略图上算逐字节绝对差均值（SAD，0-255 尺度），微秒级零负担。
            // 阈值口径（老板 00:51 拍板从严）：压缩噪声典型 ≤0.3，肉眼可感变化 ≥1.5，
            // 取 0.8 留倍余量——宁可多加工，绝不漏肉眼可感变化。首帧必加工（无参照）。
            bool sceneChanged = !_fxPrevValid
                || FrameDiffSad(prevBuf, curBuf, _fxW * _fxH * 4) > SrSkipDiffThreshold;

            // 加工轨（独立开关：轨关且未到探测点时站内快速返回，帧走原路径）
            if (sceneChanged && stage.EnhanceFrame(curBuf, _fxW * _fxH * 4, _fxW, _fxH,
                    _fxOutBuf, (int)_fxOutBytes, out var outW, out var outH))
            {
                if (outW > 0 && outH > 0)
                {
                    // 加工输出 → 2D 纹理（按内核实际输出尺寸上传）
                    _fxOutBb!.Rewind();
                    GLES20.GlActiveTexture(GLES20.GlTexture0);
                    GLES20.GlBindTexture(GLES20.GlTexture2d, _fxTexOut);
                    GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, outW, outH, 0, GlRgba, GlUnsignedByte, _fxOutBb);
                    fxFrame = true;
                }
            }
            else if (!sceneChanged)
            {
                // 静止帧复用上一加工帧：不推理、不重传纹理，合成时间线直接占位（不空拍）；
                // 产出账照记（NotifyFrameReused）——屏上仍是加工后值，产出标记不得虚掉（显示准确性口径）
                fxFrame = _fxTexOut != 0;
                if (fxFrame) stage.NotifyFrameReused();
            }

            // 合成轨（独立开关：prev+cur 帧对喂内核合成口，中间帧入合成时间线；静止帧联动跳过）
            if (sceneChanged && _fxPrevValid && stage.BlendFrames(prevBuf, curBuf, _fxW, _fxH,
                    _fxFiBuf, _fxW * _fxH * 4))
            {
                _fxFiBb!.Rewind();
                GLES20.GlActiveTexture(GLES20.GlTexture0);
                GLES20.GlBindTexture(GLES20.GlTexture2d, _fxTexFi);
                GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, _fxW, _fxH, 0, GlRgba, GlUnsignedByte, _fxFiBb);
                blendFrame = true;
            }
            _fxPrevValid = true;
        }
        catch (Exception ex)
        {
            // 红线：站挂了跳过这一站，帧照常走引擎管线（不吞帧、不置失活旗——引擎本身没坏）
            AuraLog.Sink?.Invoke($"[Aura] 加工站插桩异常本帧跳过（帧直通引擎）：{ex.Message}");
        }
        return (fxFrame, blendFrame);
    }

    /// <summary>帧差检测（老板 2026-12-05 令）：两帧 RGBA 缓冲逐字节绝对差均值（0-255 尺度）。
    /// unsafe 指针直读（320x180x4≈230KB，一次线性扫约 0.1ms）；长度不齐或空指针=按「有变化」处理（从严）。</summary>
    private static unsafe float FrameDiffSad(IntPtr a, IntPtr b, int bytes)
    {
        if (a == IntPtr.Zero || b == IntPtr.Zero || bytes <= 0) return float.MaxValue; // 从严：异常按有变化
        byte* pa = (byte*)a, pb = (byte*)b;
        long acc = 0;
        // 8 字节步进快扫 + 尾部逐字节：绝对差按字节算（SaturatingSub 语义手写），RGBA 各通道同权足够判变化
        int i = 0;
        int end8 = bytes - (bytes % 8);
        for (; i < end8; i += 8)
        {
            for (int j = 0; j < 8; j++)
            {
                int d = pa[i + j] - pb[i + j];
                acc += d < 0 ? -d : d;
            }
        }
        for (; i < bytes; i++)
        {
            int d = pa[i] - pb[i];
            acc += d < 0 ? -d : d;
        }
        return (float)((double)acc / bytes);
    }

    /// <summary>加工资源懒建（渲染线程一次）：FBO+工作纹理+输出纹理+共享内存（HGlobal+DirectBuffer 包装）。</summary>
    private void EnsureStageResources()
    {
        try
        {
            // 加工 FBO + 320x180 颜色纹理（第一遍渲染目标）
            int[] tex = new int[1];
            GLES20.GlGenTextures(1, tex, 0);
            _fxColorTex = tex[0];
            GLES20.GlBindTexture(GLES20.GlTexture2d, _fxColorTex);
            GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, _fxW, _fxH, 0, GlRgba, GlUnsignedByte, null);
            int[] fbo = new int[1];
            GLES20.GlGenFramebuffers(1, fbo, 0);
            _fxFbo = fbo[0];
            GLES20.GlBindFramebuffer(GlFramebuffer, _fxFbo);
            GLES20.GlFramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GLES20.GlTexture2d, _fxColorTex, 0);
            GLES20.GlBindFramebuffer(GlFramebuffer, 0);

            // 内核输出纹理（2D，尺寸按内核实际输出在 TryStageInsert 上传）
            int[] outTex = new int[1];
            GLES20.GlGenTextures(1, outTex, 0);
            _fxTexOut = outTex[0];
            GLES20.GlBindTexture(GLES20.GlTexture2d, _fxTexOut);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMinFilter, GLES20.GlLinear);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMagFilter, GLES20.GlLinear);

            // 合成中间帧纹理（2D，320x180 同尺寸；能力独立 12-04）
            int[] fiTex = new int[1];
            GLES20.GlGenTextures(1, fiTex, 0);
            _fxTexFi = fiTex[0];
            GLES20.GlBindTexture(GLES20.GlTexture2d, _fxTexFi);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMinFilter, GLES20.GlLinear);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMagFilter, GLES20.GlLinear);

            // 共享内存：GL 读回与内核共用同一块（HGlobal + DirectBuffer 包装，零拷贝）。
            // 读回双缓冲 A/B 逐帧交替=prev/cur 帧对（免拷贝，能力独立 12-04）；加工输出与合成中间帧各一块。
            // 输出缓冲按内核实际输出（源×4，模型固定 4 倍上采样）分配；超限走内存保护账不建
            long outW4 = (long)_fxW * 4, outH4 = (long)_fxH * 4;
            _fxOutBytes = outW4 * outH4 * 4;
            if (_fxOutBytes > 384L * 1024 * 1024)
            {
                _fxOversize = true;
                AuraLog.Sink?.Invoke($"[Aura] 加工站内存保护：源 {_fxW}x{_fxH} 输出 {outW4}x{outH4} 超限（{_fxOutBytes / 1024 / 1024}MB），加工/合成不喂帧直通");
                return;
            }
            _fxInBufA = System.Runtime.InteropServices.Marshal.AllocHGlobal((nint)((long)_fxW * _fxH * 4));
            _fxInBufB = System.Runtime.InteropServices.Marshal.AllocHGlobal((nint)((long)_fxW * _fxH * 4));
            _fxOutBuf = System.Runtime.InteropServices.Marshal.AllocHGlobal((nint)_fxOutBytes);
            _fxFiBuf = System.Runtime.InteropServices.Marshal.AllocHGlobal((nint)((long)_fxW * _fxH * 4));
            _fxInBbA = WrapDirectBuffer(_fxInBufA, (int)((long)_fxW * _fxH * 4));
            _fxInBbB = WrapDirectBuffer(_fxInBufB, (int)((long)_fxW * _fxH * 4));
            _fxOutBb = WrapDirectBuffer(_fxOutBuf, (int)_fxOutBytes);
            _fxFiBb = WrapDirectBuffer(_fxFiBuf, (int)((long)_fxW * _fxH * 4));
            _fxPrevValid = false;
            _fxReadFlip = false;
            _fxResReady = true;
            // 整帧预热（乙令 2026-12-04 拍板）：建站后立即空跑一帧内核，把模型首帧初始化（算子编译/内存池等）
            // 摊在这里，不落到用户第一帧。复用已分配的 _fxInBufA（内容无所谓，只为触发初始化）作输入、_fxOutBuf 作输出；
            // 计时落日志作首帧耗时基线数据点。非致命：预热失败不关站，后续真实帧照常走 TryStageInsert。
            // 本方法在渲染循环站在班旗 try 块内被调（看门狗已按站在班旗放宽），预热耗时不会误摘挂点。
            // 2026-12-05 真机实锤收口：预热改小尺寸（≤320x180 等比）——预热目的只是模型初始化，小帧同样达成；
            // 全尺寸预热在真机=首帧前先冻几秒到几十秒（Sd320 落地前 1080P 预热=几十块切块推理），出音不出画同根。
            try
            {
                int pw = Math.Min(_fxW, 320), ph = Math.Min(_fxH, Math.Max(1, _fxH * 320 / Math.Max(1, _fxW)));
                var sw = System.Diagnostics.Stopwatch.StartNew();
                if (_frameStage?.EnhanceFrame(_fxInBufA, (int)((long)_fxW * _fxH * 4), pw, ph,
                        _fxOutBuf, (int)_fxOutBytes, out var ow, out var oh) == true)
                {
                }
                else
                {
                    AuraLog.Sink?.Invoke("[Aura] 加工站预热未过（内核返回 false），不关站，真实帧照常尝试");
                }
            }
            catch (Exception preheatEx)
            {
                AuraLog.Sink?.Invoke($"[Aura] 加工站预热异常不致命，帧直通兜底：{preheatEx.Message}");
            }
        }
        catch (Exception ex)
        {
            FreeStageResources();
            AuraLog.Sink?.Invoke($"[Aura] 加工站资源创建失败，帧直通引擎：{ex.Message}");
        }
    }

    /// <summary>把原生内存包成 DirectBuffer（JNIEnv.NewDirectByteBuffer 返回本地引用 nint，
    /// 转托管包装交 GC 托管生命周期；包装失败抛异常交加工站关站兜底）。</summary>
    private static Java.Nio.ByteBuffer WrapDirectBuffer(IntPtr buf, int len)
    {
        nint h = JNIEnv.NewDirectByteBuffer(buf, len);
        if (h == 0) throw new InvalidOperationException("DirectBuffer 包装失败（JNIEnv.NewDirectByteBuffer 不可用）");
        return Java.Lang.Object.GetObject<Java.Nio.ByteBuffer>(h, JniHandleOwnership.TransferLocalRef)
            ?? throw new InvalidOperationException("DirectBuffer 包装转换失败");
    }

    /// <summary>释放加工站资源（GL 对象仅渲染线程调；HGlobal 幂等，异常路径与退场路径都安全）。</summary>
    private void FreeStageResources()
    {
        _fxResReady = false;
        try
        {
            if (_fxFbo != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _fxFbo }, 0); _fxFbo = 0; }
            if (_fxColorTex != 0) { GLES20.GlDeleteTextures(1, new[] { _fxColorTex }, 0); _fxColorTex = 0; }
            if (_fxTexOut != 0) { GLES20.GlDeleteTextures(1, new[] { _fxTexOut }, 0); _fxTexOut = 0; }
            if (_fxTexFi != 0) { GLES20.GlDeleteTextures(1, new[] { _fxTexFi }, 0); _fxTexFi = 0; }
        }
        catch { /* GL 上下文已失等边界：HGlobal 释放不依赖 GL */ }
        foreach (var p in new[] { _fxInBufA, _fxInBufB, _fxOutBuf, _fxFiBuf })
        {
            if (p != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeHGlobal(p);
        }
        _fxInBufA = IntPtr.Zero;
        _fxInBufB = IntPtr.Zero;
        _fxOutBuf = IntPtr.Zero;
        _fxFiBuf = IntPtr.Zero;
        _fxInBbA = null;
        _fxInBbB = null;
        _fxOutBb = null;
        _fxFiBb = null;
        _fxPrevValid = false;
    }

    /// <summary>把任意 4x4 矩阵灌入上传缓冲并喂给着色器（加工第二遍恒等矩阵用）。</summary>
    private void UploadMatrix(int location, float[] m)
    {
        if (location < 0 || _texMatrixBuf is null) return;
        _texMatrixBuf.Clear();
        _texMatrixBuf.Put(m);
        _texMatrixBuf.Position(0);
        GLES20.GlUniformMatrix4fv(location, 1, false, _texMatrixBuf);
    }

    private void RenderOutput(bool fxFrame = false, bool blendFrame = false, bool realFrame = false, int blendTex = 0)
    {
        if (_dpy is null || _ctx is null || _outSurface is null) return;
        // vc167 刀⑤：EGL 出口失败不再静默——MakeCurrent/SwapBuffers 任一失败连续超阈值即置失活旗，
        // 内核看门狗（B15/R1）摘引擎回直出。原实现吞掉失败：首帧后出口失效=引擎活着却永不出画，
        // 心跳照跳看门狗失明，真机 vc166 实锤「只出一帧冻住」。
        if (!EGL14.EglMakeCurrent(_dpy, _outSurface, _outSurface, _ctx))
        {
            MarkEglFailure("MakeCurrent");
            return;
        }
        // 合成时间线（老板 2026-12-05 00:2x 令「合」定稿）：加工帧与直出帧按时间戳合成同一条流——
        // 每一拍取「该时刻已就绪的最高质量帧」：加工帧就绪则占位，未就绪由合成中间帧顶上，
        // 再未就绪由直出帧顶上；不相加、不重复、不空拍（旧「加工一次+合成二次出画」相加模式退位）。
        // 已知代价：加工帧锐利/直出帧偏软的「清晰度呼吸感」，缓解=直出帧轻处理对齐 + 高算力机型直出占比趋零。
        // ㉑MEMC：blendTex 非 0=插值帧纹理（精简版无 _fxTexFi，插值帧自带出口）
        bool fxPath;
        int tex;
        if (fxFrame) { fxPath = true; tex = _fxTexOut; }        // 加工帧：最高质量，占位
        else if (blendFrame) { fxPath = true; tex = blendTex != 0 ? blendTex : _fxTexFi; }    // 加工未就绪：合成中间帧顶上
        else { fxPath = false; tex = 0; }                        // 双未就绪：直出帧顶上（不空拍）
        // vc30横屏热修 2026-12-08：出口尺寸每帧重查——转屏/布局变化时 TextureView 缓冲随视图变，
        // EGL 窗口面跟窗走，但旧口径只在挂面时查一次，视口停留旧尺寸=画面按旧尺寸画在视图左上角、
        // 其余全黑（真机横屏实锤：竖屏挂面后转横屏，画面缩成竖屏尺寸一小块）。EglQuerySurface 读
        // 驱动缓存值，每帧两查开销可忽略；查询失败沿用旧值不挡渲染。
        if (EGL14.EglQuerySurface(_dpy, _outSurface, EglWidth, _outWq, 0) && _outWq[0] > 0) _outW = _outWq[0];
        if (EGL14.EglQuerySurface(_dpy, _outSurface, EglHeight, _outHq, 0) && _outHq[0] > 0) _outH = _outHq[0];
        GLES20.GlViewport(0, 0, _outW, _outH);
        DrawOutputDenoised(fxPath, tex);
        _watermark.Draw(_outW, _outH); // 起播水印叠画在正片之后、上屏之前（3 秒自动消失，异常退场不挡播放）
        if (!EGL14.EglSwapBuffers(_dpy, _outSurface))
        {
            MarkEglFailure("SwapBuffers");
            return;
        }
        _renderWatch.RecordSuccess(); // 出口恢复：清失败账，间歇失败不误伤
        // v25 频闪探针已收摊（老板 12-08 20:1x 令「把刷屏去掉」）：5 秒一次的路径分布日志删除，
        // 频闪定案早已收口，探针历史使命完成；首帧出画与 A/B 取证为一次性打点，保留。
        if (realFrame && !_firstOutLogged)
        {
            _firstOutLogged = true;
            // v24 探针：首帧出画落账——切分「画没画、走的哪条路」（fxFrame=全链加工，blendFrame=合成中间帧，否则直出）
            string path = fxFrame ? "全链" : blendFrame ? "合成中间帧" : "直出";
            AuraLog.Sink?.Invoke($"[Aura] 首帧出画（路径={path}）");
            FirstFrameOut?.Invoke(); // 首帧出画沿（2026-12-09 病根修复）：内核进出画账、壳层撤遮罩改吃本沿
            if (!_pixelAbAutoArmed)
            {
                _pixelAbAutoArmed = true;
                AuraPixelAb.Begin(3); // 老板 2026-12-08 令：起播期自动武装前 3 帧拿像素级证据（画了但黑定案工具）
                AuraLog.Sink?.Invoke("[Aura] 逐像素A/B 起播期自动武装 3 帧");
            }
        }
        if (realFrame) _watermark.NotifyRealFrame(); // 真帧实际上屏才锚定水印时间线（2026-12-08 老板令：稳定出画 3 秒后起版）
        AuraVideoEngine.NoteFirstFrameOnScreen(); // 首帧上屏信号（12-05 音画同出令：音频闸门据此放行）
        if (realFrame && AuraPixelAb.Remaining > 0 && AuraPixelAb.Take())
            CapturePixelAb(fxPath, tex); // 逐像素 A/B 取证（2026-12-08 老板令）：真帧同帧双渲比对，异常只跳过
    }

    /// <summary>画一帧到当前出口：fxPath=true 走 2D 纹理（加工/合成输出，恒等矩阵——翻转已在第一遍处理），
    /// false 走原 OES 直渲（站关=零差异零开销）。texelW/H&gt;0 时 uTexel 按指定尺寸算（⑳超分映射链按源尺寸）；
    /// denoiseOff=true 时 uDenoise 强制 0 且不挂历史帧（⑳超分映射链降噪收尾后置）。</summary>
    private void DrawFrame(bool fxPath, int fxTex, int texelW = 0, int texelH = 0, bool denoiseOff = false)
    {
        if (_directOnlyMode) { DrawFrameDirect(fxPath, fxTex); return; } // Tier0 直出保底（v23）
        // vc41 黑屏定因修复（老板 2026-12-08 13:3x 令「快点」）：真机 A/B 取证跨版本对表实锤——OES 全链程序
        // 直出输出黑帧（vc40 A/B 最大差 255 vs 正常版本 65-82；vc38 每 5s 40 帧 OES 直出黑=频闪真因，错记插帧；
        // vc39/40 停插帧后 100% 直出=常黑）。直出整体改走两段管（OES→统计直通中间 2D→Output2D 全链上屏），
        // 两段均在本机实证出画（vc40 B 渲染=统计直通、vc38 插值帧=2D 全链）。
        // 老板 2026-12-08 18:0x 令「留啊」：两段管定版保留，OES 直出不还原，本判据即定版路径。
        // 2026-12-13 探针定案（vc38 真机实锤）：Output(OES) 全链程序在该驱动编译过但执行输出黑，
        // 参数层四项嫌疑全豁免、离屏同黑=纯程序体病。老板令「砍掉轻锐化，全部都只一段」：
        // 直出（无映射语义）统一走统计直通一段上屏（真机反复实证出画），两段管与 OES 全链退役。
        if (!fxPath) { DrawFrameDirect(fxPath, fxTex); return; }
        if (fxPath && _fxProgram == 0) { DrawFrameDirect(fxPath, fxTex); return; } // Output2D 不在班：2D 路径 Tier0（v23）
        if (!fxPath && _program == 0) { DrawFrameDirect(fxPath, fxTex); return; }  // 护栏：OES 程序不在班走 Tier0
        if (fxPath)
        {
            // 加工帧路径：2D 纹理走同一套音画质映射（OutputFragSrc2D 与 OES 版逐字一致）。
            GLES20.GlUseProgram(_fxProgram);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GLES20.GlTexture2d, fxTex);
            GLES20.GlUniform1i(_fxLocTex, 0);
            // 局部网格纹理（短板补齐批）：texture1 挂 4x4 块均亮度网格
            GLES20.GlActiveTexture(GLES20.GlTexture1);
            GLES20.GlBindTexture(GLES20.GlTexture2d, _statsTex);
            GLES20.GlUniform1i(_fxLocLocalTex, 1);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            UploadMatrix(_fxLocTexMatrix, _fxIdentity);
        }
        else
        {
            // 原路径：外部 OES 纹理直渲（站关=零差异零开销）
            GLES20.GlUseProgram(_program);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GlTextureExternalOes, _oesTex);
            GLES20.GlUniform1i(_locTex, 0);
            // 局部网格纹理（短板补齐批）：texture1 挂 4x4 块均亮度网格
            GLES20.GlActiveTexture(GLES20.GlTexture1);
            GLES20.GlBindTexture(GLES20.GlTexture2d, _statsTex);
            GLES20.GlUniform1i(_locLocalTex, 1);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            UploadTexMatrix(_locTexMatrix); // vc167 刀④：套变换矩阵，画面正立
        }
        int locExposure = fxPath ? _fxLocExposure : _locExposure;
        int locContrast = fxPath ? _fxLocContrast : _locContrast;
        int locSaturation = fxPath ? _fxLocSaturation : _locSaturation;
        int locPeak = fxPath ? _fxLocPeak : _locPeak;
        int locLocal = fxPath ? _fxLocLocal : _locLocal;
        int locStd = fxPath ? _fxLocStd : _locStd;
        int locGamma = fxPath ? _fxLocGamma : _locGamma;
        int locShoulder = fxPath ? _fxLocShoulder : _locShoulder;
        GLES20.GlUniform1f(locExposure, _uniforms.Exposure);
        GLES20.GlUniform1f(locContrast, _uniforms.Contrast);
        GLES20.GlUniform1f(locSaturation, _uniforms.Saturation);
        GLES20.GlUniform1f(locPeak, _uniforms.PeakNits);
        GLES20.GlUniform1f(locLocal, _uniforms.LocalStrength);
        GLES20.GlUniform1f(locStd, _uniforms.Standard);
        GLES20.GlUniform1f(locGamma, _uniforms.Gamma);
        GLES20.GlUniform1f(locShoulder, _uniforms.Shoulder);   // 逐通道高光软肩（2026-12-08 肉眼调教令）
        // 画质增强批（2026-12-08 老板令 21 项）：降噪/锐化/去色带/肤色/黑位/色温按档位灌入（源质档全 0=直出）；
        // ⑲按源码率自适应力度：宿主灌码率后低码率上调/高码率下调，未灌入=原值
        var ep = AuraQualityPresets.EnhanceScaledOf(AuraVideoEngine.QualityPreset);
        int locPrev = fxPath ? _fxLocPrev : _locPrev;
        int locTexel = fxPath ? _fxLocTexel : _locTexel;
        // ⑳超分映射链：texel 按调用方指定尺寸（源尺寸），未指定=出口尺寸（原口径）
        GLES20.GlUniform2f(locTexel, 1f / Math.Max(texelW > 0 ? texelW : _outW, 1), 1f / Math.Max(texelH > 0 ? texelH : _outH, 1));
        GLES20.GlUniform1f(fxPath ? _fxLocDenoise : _locDenoise, denoiseOff ? 0f : (_dnValid ? ep.Denoise : 0f)); // 历史无效首帧不混（落史帧）；denoiseOff=映射链降噪后置
        // ⑬真 HDR 通路：输入解码开关跟源色彩传输走（PQ/HLG=标准 EOTF），输出编码开关跟 BT2020_PQ 面走
        GLES20.GlUniform1f(fxPath ? _fxLocHdrIn : _locHdrIn, AuraAdaptivePolicy.IsHdrSource(AuraVideoEngine.SourceColorTransfer) ? 1f : 0f);
        GLES20.GlUniform1f(fxPath ? _fxLocHdrOut : _locHdrOut, _hdrOutActive ? 1f : 0f);
        GLES20.GlUniform1f(fxPath ? _fxLocSpatial : _locSpatial, ep.Spatial);
        // ⑤呼吸感对齐：直出帧轻锐化补偿收窄与加工帧的清晰度差距（仅直出路径生效）
        GLES20.GlUniform1f(fxPath ? _fxLocSharpen : _locSharpen, ep.Sharpen);
        GLES20.GlUniform1f(fxPath ? _fxLocDeband : _locDeband, ep.Deband);
        GLES20.GlUniform1f(fxPath ? _fxLocSkinProt : _locSkinProt, ep.SkinProt);
        GLES20.GlUniform1f(fxPath ? _fxLocBlack : _locBlack, ep.Black);
        GLES20.GlUniform1f(fxPath ? _fxLocTemp : _locTemp, ep.TempShift);
        if (!denoiseOff && ep.Denoise > 0f && _dnValid)
        {
            // 历史帧挂 texture2（uPrevTex）；未绑纹理采样=未定义，历史无效帧上方已置 Denoise=0 不采样
            GLES20.GlActiveTexture(GLES20.GlTexture2);
            GLES20.GlBindTexture(GLES20.GlTexture2d, _dnFlip ? _dnTexA : _dnTexB);
            GLES20.GlUniform1i(locPrev, 2);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
        }
        DrawQuad();
    }

    /// <summary>直出主路径（2026-12-13 老板令「全部都只一段」）：OES 走统计直通一段上屏（真机反复实证出画），
    /// 2D 走中性拷贝。vc38 探针定案后直出不再碰全链程序，两段管退役。</summary>
    private void DrawFrameDirect(bool fxPath, int fxTex)
    {
        GLES20.GlUseProgram(fxPath ? _copyProgram : _statsProgram);
        GLES20.GlActiveTexture(GLES20.GlTexture0);
        if (fxPath)
        {
            GLES20.GlBindTexture(GLES20.GlTexture2d, fxTex);
            GLES20.GlUniform1i(_copyLocTex, 0);
            UploadMatrix(_copyLocTexMatrix, _fxIdentity);
        }
        else
        {
            GLES20.GlBindTexture(GlTextureExternalOes, _oesTex);
            GLES20.GlUniform1i(_statsLocTex, 0);
            UploadTexMatrix(_statsLocTexMatrix); // 套 SurfaceTexture 变换矩阵（画面正立）
        }
        DrawQuad();
    }

    /// <summary>出画（画质增强批 2026-12-08 老板令①时域降噪）：降噪开=渲入历史 FBO 乒乓再拷屏（写 B 读 A 免反馈环）；
    /// 关（源质档/历史无效首帧）=直渲上屏零开销。水印仍叠画在正片后、上屏前，顺序不变。
    /// ⑳纯 GPU 超分（老板令「超分走纯 GPU 非 AI 路线」）：出口长边超源 1.25 倍先走超分链
    /// （映射全链→Catmull-Rom→RCAS→降噪收尾），异常一次性收摊回原路径，播放永不被挡。</summary>
    private void DrawOutputDenoised(bool fxPath, int tex)
    {
        if (_directOnlyMode) { DrawFrameDirect(fxPath, tex); return; } // Tier0 直出保底：不进超分/降噪链（v22）
        var ep = AuraQualityPresets.EnhanceScaledOf(AuraVideoEngine.QualityPreset);
        // 老板 2026-12-08 14:0x 令「超分超帧全关」（vc45 拆轮刀）：vc44 开超分关插帧未复验即改判——
        // 超分整链关（SrChainEnabled 常量闸），插帧保持关（McChainEnabled），升16 保持。还原各自改 true。
        bool srEngage = SrChainEnabled && !_srDisabled && AuraAdaptivePolicy.ShouldEngageSr(_outW, _outH, _fxW, _fxH);
        if (srEngage)
        {
            try
            {
                DrawOutputSr(fxPath, tex, ep);
                return;
            }
            catch (Exception ex)
            {
                _srDisabled = true; // 超分链异常一次性收摊（回退原路径，防逐帧刷异常）
                AuraLog.Sink?.Invoke($"[Aura] 超分链异常收摊回原路径：{ex.Message}");
            }
        }
        if (ep.Denoise <= 0f)
        {
            _dnValid = false;   // 源质档直出：不落史（重开档位后首帧重建历史，杜绝跨档残影）
            DrawFrame(fxPath, tex);
            return;
        }
        EnsureDnTargets(_outW, _outH);
        int writeFbo = _dnFlip ? _dnFboB : _dnFboA;
        int writeTex = _dnFlip ? _dnTexB : _dnTexA;
        GLES20.GlBindFramebuffer(GlFramebuffer, writeFbo);
        GLES20.GlViewport(0, 0, _outW, _outH);
        DrawFrame(fxPath, tex);          // 写入历史帧（首帧 _dnValid=false 时 uDenoise=0 纯落史不混）
        GLES20.GlBindFramebuffer(GlFramebuffer, 0);
        // 拷屏：历史帧纹理 → 默认出口（拷贝程序恒等矩阵，vc30 热修口径）
        GLES20.GlViewport(0, 0, _outW, _outH);
        GLES20.GlUseProgram(_copyProgram);
        GLES20.GlActiveTexture(GLES20.GlTexture0);
        GLES20.GlBindTexture(GLES20.GlTexture2d, writeTex);
        GLES20.GlUniform1i(_copyLocTex, 0);
        UploadMatrix(_copyLocTexMatrix, _fxIdentity);
        DrawQuad();
        _dnValid = true;
        _dnFlip = !_dnFlip;              // 乒乓交换：本轮写者成下轮读者
    }

    /// <summary>⑳纯 GPU 超分链（老板 2026-12-08 令）：①映射全链（音画质映射+档位参数，降噪后置）渲入源尺寸 FBO；
    /// ②Catmull-Rom 负三瓣 16-tap 放大到出口尺寸；③RCAS 锐化（锐度跟档位）；④降噪开=再过 SrPost
    /// （时域降噪+去色带+黑位+色温收尾）上屏并落史，关=RCAS 直出上屏。渲染线程串行调用。</summary>
    private void DrawOutputSr(bool fxPath, int tex, AuraQualityPresets.EnhanceParams ep)
    {
        EnsureSrResources(_fxW, _fxH, _outW, _outH);
        // ①映射全链 → 源尺寸 FBO（降噪后置：uDenoise=0，历史帧不在此挂）
        GLES20.GlBindFramebuffer(GlFramebuffer, _srSrcFbo);
        GLES20.GlViewport(0, 0, _srSrcW, _srSrcH);
        DrawFrame(fxPath, tex, _fxW, _fxH, denoiseOff: true);
        // ②Catmull-Rom 放大 → 出口尺寸 FBO
        GLES20.GlBindFramebuffer(GlFramebuffer, _srMidFbo);
        GLES20.GlViewport(0, 0, _srMidW, _srMidH);
        GLES20.GlUseProgram(_srUpscaleProgram);
        GLES20.GlActiveTexture(GLES20.GlTexture0);
        GLES20.GlBindTexture(GLES20.GlTexture2d, _srSrcTex);
        GLES20.GlUniform1i(_srLocUpsTex, 0);
        GLES20.GlUniform2f(_srLocUpsSrcSize, _srSrcW, _srSrcH);
        UploadMatrix(_srLocUpsTexMatrix, _fxIdentity);
        DrawQuad();
        // ③RCAS 锐化 → 降噪开=渲入历史写槽，关=直接默认出口
        bool dnOn = ep.Denoise > 0f;
        int rcasTex;
        if (dnOn)
        {
            EnsureDnTargets(_outW, _outH);
            int writeFbo = _dnFlip ? _dnFboB : _dnFboA;
            rcasTex = _dnFlip ? _dnTexB : _dnTexA;
            GLES20.GlBindFramebuffer(GlFramebuffer, writeFbo);
        }
        else
        {
            rcasTex = _srMidTex;
            GLES20.GlBindFramebuffer(GlFramebuffer, 0);
        }
        GLES20.GlViewport(0, 0, _outW, _outH);
        GLES20.GlUseProgram(_srRcasProgram);
        GLES20.GlActiveTexture(GLES20.GlTexture0);
        GLES20.GlBindTexture(GLES20.GlTexture2d, _srMidTex);
        GLES20.GlUniform1i(_srLocRcasTex, 0);
        GLES20.GlUniform2f(_srLocRcasTexel, 1f / Math.Max(_outW, 1), 1f / Math.Max(_outH, 1));
        GLES20.GlUniform1f(_srLocRcasSharp, ep.Sharpen);
        UploadMatrix(_srLocRcasTexMatrix, _fxIdentity);
        DrawQuad();
        if (!dnOn)
        {
            _dnValid = false; // 降噪关：不落史（重开档位后首帧重建历史，杜绝跨档残影）
            return;
        }
        // ④SrPost 收尾：RCAS 帧 + 历史帧时域降噪 + 去色带/黑位/色温 → 默认出口上屏
        int readTex = _dnFlip ? _dnTexA : _dnTexB; // 历史读槽（本轮写者对面）
        GLES20.GlBindFramebuffer(GlFramebuffer, 0);
        GLES20.GlViewport(0, 0, _outW, _outH);
        GLES20.GlUseProgram(_srPostProgram);
        GLES20.GlActiveTexture(GLES20.GlTexture0);
        GLES20.GlBindTexture(GLES20.GlTexture2d, rcasTex);
        GLES20.GlUniform1i(_srLocPostTex, 0);
        GLES20.GlActiveTexture(GLES20.GlTexture2);
        GLES20.GlBindTexture(GLES20.GlTexture2d, readTex);
        GLES20.GlUniform1i(_srLocPostPrev, 2);
        GLES20.GlActiveTexture(GLES20.GlTexture0);
        GLES20.GlUniform2f(_srLocPostTexel, 1f / Math.Max(_outW, 1), 1f / Math.Max(_outH, 1));
        GLES20.GlUniform1f(_srLocPostDenoise, _dnValid ? ep.Denoise : 0f); // 历史无效首帧不混（落史帧）
        GLES20.GlUniform1f(_srLocPostDeband, ep.Deband);
        GLES20.GlUniform1f(_srLocPostBlack, ep.Black);
        GLES20.GlUniform1f(_srLocPostTemp, ep.TempShift);
        UploadMatrix(_srLocPostTexMatrix, _fxIdentity);
        DrawQuad();
        _dnValid = true;
        _dnFlip = !_dnFlip;              // 乒乓交换：本轮写者成下轮读者
    }

    /// <summary>⑳超分链目标懒建/尺寸变化重建（源尺寸对+出口尺寸对，渲染线程专用）。</summary>
    private void EnsureSrResources(int srcW, int srcH, int outW, int outH)
    {
        if (_srSrcFbo != 0 && _srSrcW == srcW && _srSrcH == srcH && _srMidW == outW && _srMidH == outH) return;
        DestroySrResources();
        (_srSrcTex, _srSrcFbo) = CreateAbTarget(srcW, srcH);
        (_srMidTex, _srMidFbo) = CreateAbTarget(outW, outH);
        _srSrcW = srcW; _srSrcH = srcH;
        _srMidW = outW; _srMidH = outH;
    }

    /// <summary>⑳超分链目标销毁（尺寸变化/引擎退场，幂等）。</summary>
    private void DestroySrResources()
    {
        if (_srSrcTex != 0) { GLES20.GlDeleteTextures(1, new[] { _srSrcTex }, 0); _srSrcTex = 0; }
        if (_srSrcFbo != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _srSrcFbo }, 0); _srSrcFbo = 0; }
        if (_srMidTex != 0) { GLES20.GlDeleteTextures(1, new[] { _srMidTex }, 0); _srMidTex = 0; }
        if (_srMidFbo != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _srMidFbo }, 0); _srMidFbo = 0; }
        _srSrcW = 0; _srSrcH = 0; _srMidW = 0; _srMidH = 0;
    }

    /// <summary>㉑MEMC 是否在班：老板 2026-12-08 13:5x 令「开超分，关超帧」——vc43 只关超分未复验即改判，
    /// 本刀超分恢复、插帧整链关（McChainEnabled 常量闸，四条件判据保留，还原=改 true）。</summary>
    private bool MemcEngaged()
        => McChainEnabled
           && !_mcDisabledByBudget
           && !AuraAdaptivePolicy.SourceBitrateLow(AuraVideoEngine.SourceBitrateMbps)
           && !AuraAdaptivePolicy.BufferLow(AuraVideoEngine.BufferLevelMs)
           && AuraAdaptivePolicy.ShouldEngageMemc(_tier, AuraVideoEngine.StageInputCap is null, AuraVideoEngine.QualityPreset);

    /// <summary>㉑真帧记账：真帧间隔 EMA（插值 t 分母）+ OES 经统计程序中性渲入写槽（prev/cur 轮换）。
    /// 资源懒建（首帧建，源尺寸变化由 ApplyStageSourceSize 作废重建）；异常一次性收摊不挡播放。</summary>
    private void RecordMemcFrame(long nowMs)
    {
        try
        {
            EnsureMcPrograms(); // ㉑程序懒建（真机 P0 二修）：首次用 MEMC 才编译，出站关键路径零重编译
            EnsureMcResources();
            if (!_mcResReady) return;
            // 真帧间隔 EMA：首帧只记时刻；异常值（≤0 或 ≥1s，换台/卡顿）不入账
            if (_mcLastRealMs > 0)
            {
                long delta = nowMs - _mcLastRealMs;
                if (delta > 0 && delta < 1000)
                    _mcFrameIntervalMs = _mcFrameIntervalMs <= 0f ? delta : 0.8f * _mcFrameIntervalMs + 0.2f * delta;
            }
            _mcLastRealMs = nowMs;
            // OES 中性渲入写槽（_mcNeutralProgram 轻降噪直出——噪声不进运动估计/插值；写 A 后 flip=true → cur=A、prev=B）
            int writeFbo = _mcWriteFlip ? _mcFboB : _mcFboA;
            GLES20.GlBindFramebuffer(GlFramebuffer, writeFbo);
            GLES20.GlViewport(0, 0, _mcW, _mcH);
            GLES20.GlUseProgram(_mcNeutralProgram);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GlTextureExternalOes, _oesTex);
            GLES20.GlUniform1i(_mcLocNeuTex, 0);
            GLES20.GlUniform2f(_mcLocNeuTexel, 1f / Math.Max(_mcW, 1), 1f / Math.Max(_mcH, 1));
            UploadTexMatrix(_mcLocNeuTexMatrix);
            DrawQuad();
            GLES20.GlBindFramebuffer(GlFramebuffer, 0);
            _mcWriteFlip = !_mcWriteFlip;
            _mcPrevValid = true;
        }
        catch (Exception ex)
        {
            DestroyMcResources();
            _mcDisabledByBudget = true;
            AuraLog.Sink?.Invoke($"[Aura] MEMC 真帧记账异常收摊：{ex.Message}");
        }
    }

    /// <summary>㉑插值帧渲染：块 SAD 运动估计（prev/cur → 矢量网格）+ 矢量插值（prev/cur/mv → 中间帧），
    /// t=距最近真帧的归一化时刻。秒表计账，超档位预算连续达限降级（ReportOverBudget 交引擎让路）。
    /// 返回 (是否出帧, 插值帧纹理)；异常返回不出帧。</summary>
    private (bool ok, int tex) TryRenderMemcInterp(long nowMs)
    {
        try
        {
            if (!_mcResReady || _mcFrameIntervalMs <= 0f) return (false, 0);
            EnsureMcPrograms(); // ㉑程序懒建（真机 P0 二修）：首次用 MEMC 才编译，出站关键路径零重编译
            float t = Math.Clamp((nowMs - _mcLastRealMs) / _mcFrameIntervalMs, 0f, 1f);
            int prevTex = _mcWriteFlip ? _mcTexB : _mcTexA;
            int curTex = _mcWriteFlip ? _mcTexA : _mcTexB;
            long startMs = Environment.TickCount64;
            // ME pass：prev/cur → 矢量网格（NEAREST，块粒度）
            GLES20.GlBindFramebuffer(GlFramebuffer, _mcMvFbo);
            GLES20.GlViewport(0, 0, _mcGridW, _mcGridH);
            GLES20.GlUseProgram(_mcMeProgram);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GLES20.GlTexture2d, prevTex);
            GLES20.GlUniform1i(_mcLocMePrev, 0);
            GLES20.GlActiveTexture(GLES20.GlTexture1);
            GLES20.GlBindTexture(GLES20.GlTexture2d, curTex);
            GLES20.GlUniform1i(_mcLocMeCur, 1);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlUniform2f(_mcLocMeSrcSize, _mcW, _mcH);
            GLES20.GlUniform1f(_mcLocMeBlockSize, _mcBlockSize);
            GLES20.GlUniform1f(_mcLocMeSadHalf, _mcBlockSize / 8f); // SAD 动态界半径（4x4 步块/4 覆盖整块）
            GLES20.GlUniform1f(_mcLocMeCoarseHalf, 2f); // 粗搜 ±2 步 4（动态界，真机 P0 五修）
            GLES20.GlUniform1f(_mcLocMeRefineHalf, 2f); // 细化 ±2 步 1（动态界，真机 P0 五修）
            GLES20.GlUniform2f(_mcLocMeGridSize, _mcGridW, _mcGridH);
            UploadMatrix(_mcLocMeTexMatrix, _fxIdentity);
            DrawQuad();
            // 插值 pass：prev/cur/mv → 中间帧
            GLES20.GlBindFramebuffer(GlFramebuffer, _mcOutFbo);
            GLES20.GlViewport(0, 0, _mcW, _mcH);
            GLES20.GlUseProgram(_mcInterpProgram);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GLES20.GlTexture2d, prevTex);
            GLES20.GlUniform1i(_mcLocInPrev, 0);
            GLES20.GlActiveTexture(GLES20.GlTexture1);
            GLES20.GlBindTexture(GLES20.GlTexture2d, curTex);
            GLES20.GlUniform1i(_mcLocInCur, 1);
            GLES20.GlActiveTexture(GLES20.GlTexture2);
            GLES20.GlBindTexture(GLES20.GlTexture2d, _mcMvTex);
            GLES20.GlUniform1i(_mcLocInMv, 2);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlUniform2f(_mcLocInSrcSize, _mcW, _mcH);
            GLES20.GlUniform1f(_mcLocInT, t);
            GLES20.GlUniform1f(_mcLocInRange, AuraAdaptivePolicy.MemcSearchRange);
            UploadMatrix(_mcLocInTexMatrix, _fxIdentity);
            DrawQuad();
            GLES20.GlBindFramebuffer(GlFramebuffer, 0);
            // 预算计账：超预算连击达限降级（瞬时毛刺不清零不误伤，快帧清零）
            long cost = Environment.TickCount64 - startMs;
            float budget = AuraAdaptivePolicy.MemcFrameBudgetMs(_tier);
            if (cost > budget)
            {
                _mcOverBudgetStreak++;
                if (_mcOverBudgetStreak >= AuraAdaptivePolicy.OverBudgetStrikes)
                {
                    _mcDisabledByBudget = true;
                    AuraVideoEngine.Current.ReportOverBudget();
                    AuraLog.Sink?.Invoke($"[Aura] MEMC 连续 {_mcOverBudgetStreak} 帧超预算（{cost}ms > {budget:F0}ms），降级停用让路播放（㉑）");
                }
            }
            else
            {
                _mcOverBudgetStreak = 0;
            }
            return (true, _mcOutTex);
        }
        catch (Exception ex)
        {
            DestroyMcResources();
            _mcDisabledByBudget = true;
            AuraLog.Sink?.Invoke($"[Aura] MEMC 插帧异常收摊：{ex.Message}");
            return (false, 0);
        }
    }

    /// <summary>㉑MEMC 程序懒建（2026-12-08 真机 P0 二修）：ME 着色器重，真机驱动编译秒级起且持驱动锁
    /// 饿死 UI 线程硬件渲染=进站即卡死、控制栏呼不起（v12 编译失败整线降级反而不卡，时间线实锤）。
    /// 修=出站关键路径零重编译，程序挪到首次用 MEMC 才建；建失败抛给调用方 catch（MEMC 收摊让路播放）。
    /// 渲染线程专用（RecordMemcFrame/TryRenderMemcInterp 均在渲染循环 try 块内）。
    /// 真机 P0 五修（2026-12-08 10:4x 令）：①探针闸——McNeutral 轻程序先建并计时，超 300ms=驱动编译慢，
    /// 本会话收摊不再碰 ME 重程序（防卡死）；②逐程序编译耗时落账（台账可定位卡在哪）。</summary>
    private void EnsureMcPrograms()
    {
        if (_mcProgramsReady) return;
        if (_oesTwoStage || _directOnlyMode)
        {
            // 老板令「可能有问题的都拆开」（2026-12-08 10:5x）：编译器已被证实挑食的设备，
            // 不再喂重着色器——MEMC 本会话直接收摊，零编译零风险，出画照常。
            _mcDisabledByBudget = true;
            AuraLog.Info("[Aura] 两段管/直出模式设备：MEMC 本会话不建不碰（防再喂编译器重着色器，v23）");
            return;
        }
        AuraLog.Info("[Aura] MEMC 程序懒建开始（真机取证点：此处编译持驱动锁，若卡死卡在这）");
        long t0 = Environment.TickCount64;
        _mcNeutralProgram = BuildProgram("McNeutral", AuraShaders.VertexSrc, AuraShaders.McNeutralFragSrc);
        long neutralMs = Environment.TickCount64 - t0;
        AuraLog.Info($"[Aura] MEMC 探针：McNeutral 编译 {neutralMs}ms（真机取证点）");
        if (neutralMs > 300)
        {
            _mcDisabledByBudget = true;
            AuraLog.Sink?.Invoke($"[Aura] MEMC 探针：轻程序编译 {neutralMs}ms 超 300ms，驱动编译慢，本会话收摊让路播放（防卡死，真机 P0 五修）");
            return;
        }
        _mcLocNeuTex = GLES20.GlGetUniformLocation(_mcNeutralProgram, "uTex");
        _mcLocNeuTexel = GLES20.GlGetUniformLocation(_mcNeutralProgram, "uTexel");
        _mcLocNeuTexMatrix = GLES20.GlGetUniformLocation(_mcNeutralProgram, "uTexMatrix");
        long t1 = Environment.TickCount64;
        _mcMeProgram = BuildProgram("McMotionEst", AuraShaders.VertexSrc, AuraShaders.McMotionEstFragSrc);
        AuraLog.Info($"[Aura] MEMC 探针：McMotionEst 编译 {Environment.TickCount64 - t1}ms（真机取证点）");
        _mcLocMePrev = GLES20.GlGetUniformLocation(_mcMeProgram, "uPrev");
        _mcLocMeCur = GLES20.GlGetUniformLocation(_mcMeProgram, "uCur");
        _mcLocMeSrcSize = GLES20.GlGetUniformLocation(_mcMeProgram, "uSrcSize");
        _mcLocMeBlockSize = GLES20.GlGetUniformLocation(_mcMeProgram, "uBlockSize");
        _mcLocMeGridSize = GLES20.GlGetUniformLocation(_mcMeProgram, "uGridSize");
        _mcLocMeSadHalf = GLES20.GlGetUniformLocation(_mcMeProgram, "uSadHalf");
        _mcLocMeCoarseHalf = GLES20.GlGetUniformLocation(_mcMeProgram, "uCoarseHalf");   // 真机 P0 五修：外层搜索动态界
        _mcLocMeRefineHalf = GLES20.GlGetUniformLocation(_mcMeProgram, "uRefineHalf");
        _mcLocMeTexMatrix = GLES20.GlGetUniformLocation(_mcMeProgram, "uTexMatrix");     // 顶点着色器共用 uTexMatrix，不传=零矩阵 vUv 恒 0
        long t2 = Environment.TickCount64;
        _mcInterpProgram = BuildProgram("McInterp", AuraShaders.VertexSrc, AuraShaders.McInterpFragSrc);
        AuraLog.Info($"[Aura] MEMC 探针：McInterp 编译 {Environment.TickCount64 - t2}ms（真机取证点）");
        _mcLocInPrev = GLES20.GlGetUniformLocation(_mcInterpProgram, "uPrev");
        _mcLocInCur = GLES20.GlGetUniformLocation(_mcInterpProgram, "uCur");
        _mcLocInMv = GLES20.GlGetUniformLocation(_mcInterpProgram, "uMv");
        _mcLocInSrcSize = GLES20.GlGetUniformLocation(_mcInterpProgram, "uSrcSize");
        _mcLocInT = GLES20.GlGetUniformLocation(_mcInterpProgram, "uT");
        _mcLocInRange = GLES20.GlGetUniformLocation(_mcInterpProgram, "uRange");
        _mcLocInTexMatrix = GLES20.GlGetUniformLocation(_mcInterpProgram, "uTexMatrix");
        _mcProgramsReady = true;
        AuraLog.Info($"[Aura] MEMC 程序懒建完成（真机取证点，总耗时 {Environment.TickCount64 - t0}ms）");
    }

    /// <summary>㉑MEMC 程序懒建安全壳（真机 P0 五修）：渲染循环出画后调用，任何异常收摊 MEMC 不上抛
    /// （外层 catch 会杀渲染循环，懒建失败只该收摊 MEMC 让路播放）。</summary>
    private void EnsureMcProgramsSafe()
    {
        try { EnsureMcPrograms(); }
        catch (Exception ex)
        {
            DestroyMcResources();
            _mcDisabledByBudget = true;
            AuraLog.Sink?.Invoke($"[Aura] MEMC 程序懒建异常收摊：{ex.Message}");
        }
    }

    /// <summary>㉑MEMC 资源懒建（渲染线程专用）：prev/cur 轮换槽 + 插值出口跟源尺寸走，
    /// 矢量网格跟块网格走（RGBA8+NEAREST+ClampToEdge）；失败一次性收摊。</summary>
    private void EnsureMcResources()
    {
        if (_mcResReady && _mcW == _fxW && _mcH == _fxH) return;
        DestroyMcResources();
        _mcW = _fxW; _mcH = _fxH;
        _mcBlockSize = AuraAdaptivePolicy.MemcBlockSize(_mcW, _mcH);
        _mcGridW = Math.Max(1, (_mcW + _mcBlockSize - 1) / _mcBlockSize);
        _mcGridH = Math.Max(1, (_mcH + _mcBlockSize - 1) / _mcBlockSize);
        try
        {
            (_mcTexA, _mcFboA) = CreateAbTarget(_mcW, _mcH);
            (_mcTexB, _mcFboB) = CreateAbTarget(_mcW, _mcH);
            (_mcOutTex, _mcOutFbo) = CreateAbTarget(_mcW, _mcH);
            // 矢量网格：NEAREST 采样（块粒度矢量不做插值模糊）
            int[] t = new int[1];
            GLES20.GlGenTextures(1, t, 0);
            _mcMvTex = t[0];
            GLES20.GlBindTexture(GLES20.GlTexture2d, _mcMvTex);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMinFilter, GlNearest);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMagFilter, GlNearest);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureWrapS, GLES20.GlClampToEdge);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureWrapT, GLES20.GlClampToEdge);
            GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, _mcGridW, _mcGridH, 0, GlRgba, GlUnsignedByte, null);
            int[] f = new int[1];
            GLES20.GlGenFramebuffers(1, f, 0);
            _mcMvFbo = f[0];
            GLES20.GlBindFramebuffer(GlFramebuffer, _mcMvFbo);
            GLES20.GlFramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GLES20.GlTexture2d, _mcMvTex, 0);
            GLES20.GlBindFramebuffer(GlFramebuffer, 0);
            _mcResReady = true;
        }
        catch (Exception ex)
        {
            DestroyMcResources();
            _mcDisabledByBudget = true;
            AuraLog.Sink?.Invoke($"[Aura] MEMC 资源创建失败收摊：{ex.Message}");
        }
    }

    /// <summary>㉑MEMC 资源销毁（源尺寸变化/引擎退场/异常收摊，幂等）。</summary>
    private void DestroyMcResources()
    {
        if (_mcTexA != 0) { GLES20.GlDeleteTextures(1, new[] { _mcTexA }, 0); _mcTexA = 0; }
        if (_mcTexB != 0) { GLES20.GlDeleteTextures(1, new[] { _mcTexB }, 0); _mcTexB = 0; }
        if (_mcFboA != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _mcFboA }, 0); _mcFboA = 0; }
        if (_mcFboB != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _mcFboB }, 0); _mcFboB = 0; }
        if (_mcMvTex != 0) { GLES20.GlDeleteTextures(1, new[] { _mcMvTex }, 0); _mcMvTex = 0; }
        if (_mcMvFbo != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _mcMvFbo }, 0); _mcMvFbo = 0; }
        if (_mcOutTex != 0) { GLES20.GlDeleteTextures(1, new[] { _mcOutTex }, 0); _mcOutTex = 0; }
        if (_mcOutFbo != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _mcOutFbo }, 0); _mcOutFbo = 0; }
        _mcW = 0; _mcH = 0; _mcBlockSize = 0; _mcGridW = 0; _mcGridH = 0;
        _mcResReady = false;
        _mcPrevValid = false;
        _mcWriteFlip = false;
        _mcFrameIntervalMs = 0f;
        _mcLastRealMs = 0;
    }

    /// <summary>历史帧目标懒建/尺寸变化重建（渲染线程专用，复用 A/B 取证目标创建口径）。</summary>
    private void EnsureDnTargets(int w, int h)
    {
        if (_dnFboA != 0 && _dnW == w && _dnH == h) return;
        DestroyDnTargets();
        (_dnTexA, _dnFboA) = CreateAbTarget(w, h);
        (_dnTexB, _dnFboB) = CreateAbTarget(w, h);
        _dnW = w; _dnH = h;
        _dnValid = false;
    }

    /// <summary>历史帧目标销毁（尺寸变化/引擎退场，幂等）。</summary>
    private void DestroyDnTargets()
    {
        if (_dnTexA != 0) { GLES20.GlDeleteTextures(1, new[] { _dnTexA }, 0); _dnTexA = 0; }
        if (_dnTexB != 0) { GLES20.GlDeleteTextures(1, new[] { _dnTexB }, 0); _dnTexB = 0; }
        if (_dnFboA != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _dnFboA }, 0); _dnFboA = 0; }
        if (_dnFboB != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _dnFboB }, 0); _dnFboB = 0; }
        _dnValid = false;
    }

    private void CapturePixelAb(bool fxPath, int tex)
    {
        try
        {
            if (_abW != _outW || _abH != _outH) { DestroyAbTargets(); _abW = _outW; _abH = _outH; }
            if (_abFboA == 0)
            {
                (_abTexA, _abFboA) = CreateAbTarget(_abW, _abH, halfFloat: false); // 取证读数口径跨版本可比，保持 RGBA8
                (_abTexB, _abFboB) = CreateAbTarget(_abW, _abH, halfFloat: false);
                _abBufA = new byte[_abW * _abH * 4];
                _abBufB = new byte[_abW * _abH * 4];
                _abBbA = Java.Nio.ByteBuffer.AllocateDirect(_abW * _abH * 4)!.Order(Java.Nio.ByteOrder.NativeOrder()!);
                _abBbB = Java.Nio.ByteBuffer.AllocateDirect(_abW * _abH * 4)!.Order(Java.Nio.ByteOrder.NativeOrder()!);
            }

            // A：引擎加工帧（当前 uniforms 全链路，与上屏同一套参数）
            GLES20.GlBindFramebuffer(GlFramebuffer, _abFboA);
            GLES20.GlViewport(0, 0, _abW, _abH);
            DrawFrame(fxPath, tex);

            // B：中性直出（无映射拷贝）：2D 加工帧走拷贝程序，OES 原帧走统计直通程序（同为无映射直出）
            GLES20.GlBindFramebuffer(GlFramebuffer, _abFboB);
            GLES20.GlViewport(0, 0, _abW, _abH);
            if (fxPath)
            {
                GLES20.GlUseProgram(_copyProgram);
                GLES20.GlActiveTexture(GLES20.GlTexture0);
                GLES20.GlBindTexture(GLES20.GlTexture2d, tex);
                GLES20.GlUniform1i(_copyLocTex, 0);
                UploadMatrix(_copyLocTexMatrix, _fxIdentity);
            }
            else
            {
                GLES20.GlUseProgram(_statsProgram);
                GLES20.GlActiveTexture(GLES20.GlTexture0);
                GLES20.GlBindTexture(GlTextureExternalOes, _oesTex);
                GLES20.GlUniform1i(_statsLocTex, 0);
                UploadTexMatrix(_statsLocTexMatrix);
            }
            DrawQuad();

            // 读回 + 逐像素比对（GL 原点在下，A/B 同向翻转，差值不受影响）
            var bufA = _abBufA!; var bufB = _abBufB!;
            GLES20.GlBindFramebuffer(GlFramebuffer, _abFboA);
            _abBbA!.Clear(); GLES20.GlReadPixels(0, 0, _abW, _abH, GlRgba, GlUnsignedByte, _abBbA);
            _abBbA.Rewind(); _abBbA.Get(bufA);
            GLES20.GlBindFramebuffer(GlFramebuffer, _abFboB);
            _abBbB!.Clear(); GLES20.GlReadPixels(0, 0, _abW, _abH, GlRgba, GlUnsignedByte, _abBbB);
            _abBbB.Rewind(); _abBbB.Get(bufB);
            var rep = AuraPixelAb.Compare(bufA, bufB);
            int idx = AuraPixelAb.Captured;
            AuraLog.Sink?.Invoke(
                $"[Aura] 逐像素A/B #{idx}（{_abW}x{_abH}，{(fxPath ? "加工帧" : "直出帧")}源）：均差 {rep.MeanAbsDiff:F2}/255，" +
                $"最大差 {rep.MaxDiff:F0}，PSNR {(double.IsPositiveInfinity(rep.Psnr) ? "∞" : rep.Psnr.ToString("F1"))}dB，" +
                $"变化像素 {rep.PctChanged:F2}%（A=引擎加工 B=直出）");
            if (AuraPixelAb.DumpDir is { } dir)
            {
                DumpAbPng(dir, idx, _abW, _abH, bufA, bufB);
                AuraLog.Sink?.Invoke($"[Aura] 逐像素A/B #{idx} 成对取证已存：{dir}");
            }
            if (AuraPixelAb.Remaining == 0)
                AuraLog.Sink?.Invoke("[Aura] 逐像素A/B 取证完毕收摊");
        }
        catch (Exception ex)
        {
            AuraLog.Sink?.Invoke($"[Aura] 逐像素A/B 抓取失败收摊：{ex.Message}");
            AuraPixelAb.Reset();
        }
        finally
        {
            GLES20.GlBindFramebuffer(GlFramebuffer, 0); // 回默认出口，不污染后续出画
        }
    }

    /// <summary>建 A/B 目标（纹理 + FBO，渲染线程一次）。老板 2026-12-08 13:4x 令「升16」：
    /// 中间纹理全链 RGBA8→RGBA16F（暗场低码率源反复过 8-bit 中间反复量化放大块纹，老板已核实方向）；
    /// 设备不支持（FBO 不完整）自动退回 RGBA8 并一次性落账，出画永不被挡。
    /// 2026-12-15 晚老板令「按设备档锁」：中低端档（无浮点扩展）中间纹理保持 RGBA8 不升 16F，
    /// 与输出 8bit 同档省一半带宽；旗舰档维持升 16 现状。
    /// halfFloat=false 供 A/B 取证目标保持 RGBA8（取证读数口径跨版本可比）。</summary>
    private (int tex, int fbo) CreateAbTarget(int w, int h, bool halfFloat = true)
    {
        if (halfFloat && AbHalfFloatEnabled && !_eglFloatExt)
        {
            // 中低端档锁 8bit（2026-12-15 晚老板令）：跳过升 16，一次性落账留取证。
            if (!_tierLockLogged)
            {
                _tierLockLogged = true;
                AuraLog.Sink?.Invoke("[Aura] 中低端档锁 8bit：中间纹理保持 RGBA8（浮点扩展=否，2026-12-15 晚老板令）");
            }
        }
        else if (halfFloat && AbHalfFloatEnabled) // vc45 拆轮刀：老板令全关（单关超分/插帧马赛克均在，升16 为 vc42 后唯一共同在场项，还原=改 true）
        {
            var (tex, fbo) = CreateAbTargetInner(w, h, halfFloat: true);
            if (tex != 0) return (tex, fbo);
            if (!_halfFloatFallbackLogged)
            {
                _halfFloatFallbackLogged = true;
                AuraLog.Sink?.Invoke("[Aura] 设备不支持 RGBA16F 中间纹理（FBO 不完整），全链退回 RGBA8（升16 自动回退）");
            }
        }
        return CreateAbTargetInner(w, h, halfFloat: false);
    }

    private bool _halfFloatFallbackLogged; // 升16 回退一次性落账旗
    private const bool AbHalfFloatEnabled = true; // vc46 拆轮刀：老板令升16保留（vc45 全关对照后拍板；单关轮马赛克均在，本刀=升16单独在场的定罪/豁免轮）
    private bool _eglFloatExt; // EGL 浮点扩展在位（InitGl 择路落账）：真=旗舰档，假=中低端档锁 8bit
    private bool _tierLockLogged; // 中低端档锁 8bit 一次性落账旗

    private (int tex, int fbo) CreateAbTargetInner(int w, int h, bool halfFloat)
    {
        int[] t = new int[1];
        GLES20.GlGenTextures(1, t, 0);
        int tex = t[0];
        GLES20.GlBindTexture(GLES20.GlTexture2d, tex);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMinFilter, GLES20.GlLinear);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMagFilter, GLES20.GlLinear);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureWrapS, GLES20.GlClampToEdge);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureWrapT, GLES20.GlClampToEdge);
        if (halfFloat)
            GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GlRgba16f, w, h, 0, GlRgba, GlHalfFloatOes, null);
        else
            GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, w, h, 0, GlRgba, GlUnsignedByte, null);
        int[] f = new int[1];
        GLES20.GlGenFramebuffers(1, f, 0);
        int fbo = f[0];
        GLES20.GlBindFramebuffer(GlFramebuffer, fbo);
        GLES20.GlFramebufferTexture2D(GlFramebuffer, GlColorAttachment0, GLES20.GlTexture2d, tex, 0);
        if (halfFloat)
        {
            GLES20.GlGetError(); // 清 16F 不支持时挂起的 GL 错误位，防污染后续调用
            if (GLES20.GlCheckFramebufferStatus(GlFramebuffer) != GlFramebufferComplete)
            {
                GLES20.GlDeleteTextures(1, new[] { tex }, 0);
                GLES20.GlDeleteFramebuffers(1, new[] { fbo }, 0);
                GLES20.GlBindFramebuffer(GlFramebuffer, 0);
                return (0, 0); // 16F 不完整：交外层退回 RGBA8 重建
            }
        }
        GLES20.GlBindFramebuffer(GlFramebuffer, 0);
        return (tex, fbo);
    }

    /// <summary>拆 A/B 取证目标（出口尺寸变化/换挂点时重建）。</summary>
    private void DestroyAbTargets()
    {
        if (_abTexA != 0) { GLES20.GlDeleteTextures(1, new[] { _abTexA }, 0); _abTexA = 0; }
        if (_abTexB != 0) { GLES20.GlDeleteTextures(1, new[] { _abTexB }, 0); _abTexB = 0; }
        if (_abFboA != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _abFboA }, 0); _abFboA = 0; }
        if (_abFboB != 0) { GLES20.GlDeleteFramebuffers(1, new[] { _abFboB }, 0); _abFboB = 0; }
        _abBufA = null; _abBufB = null;
        _abBbA = null; _abBbB = null;
        _abW = 0; _abH = 0;
    }

    /// <summary>PNG 成对取证落盘（A=引擎加工 / B=直出，GL 行序自下而上，A/B 同向不影响比对）。</summary>
    private void DumpAbPng(string dir, int idx, int w, int h, byte[] bufA, byte[] bufB)
    {
        System.IO.Directory.CreateDirectory(dir);
        DumpAbOne(System.IO.Path.Combine(dir, $"ab{idx}_A_引擎加工.png"), w, h, bufA);
        DumpAbOne(System.IO.Path.Combine(dir, $"ab{idx}_B_直出.png"), w, h, bufB);
    }

    private static void DumpAbOne(string path, int w, int h, byte[] buf)
    {
        using var bmp = Android.Graphics.Bitmap.CreateBitmap(w, h, Android.Graphics.Bitmap.Config.Argb8888!);
        var bb = Java.Nio.ByteBuffer.Wrap(buf);
        bmp.CopyPixelsFromBuffer(bb);
        using var fs = System.IO.File.Create(path);
        bmp.Compress(Android.Graphics.Bitmap.CompressFormat.Png!, 100, fs);
    }

    /// <summary>vc167 刀⑤：EGL 出口失败计账（断账器纯逻辑见 AuraRenderWatch，控制台可模拟）。
    /// 首败与达限都上报并带 eglGetError 错误码——真机日志据此定位断因（窗口面失效/分配失败/上下文丢失各不同码）。</summary>
    private void MarkEglFailure(string what)
    {
        var err = EGL14.EglGetError();
        if (_renderWatch.RecordFailure())
        {
            _failed = true;
            AuraLog.Sink?.Invoke($"[Aura] EGL 出口连续失败 {_renderWatch.FailStreak} 次（{what}，eglError=0x{err:X}），置失活旗交看门狗回直出");
        }
        else if (_renderWatch.FailStreak == 1)
        {
            AuraLog.Sink?.Invoke($"[Aura] EGL 出口首次失败（{what}，eglError=0x{err:X}）");
        }
    }

    /// <summary>vc167 刀④：把 SurfaceTexture 变换矩阵灌入上传缓冲并喂给着色器（绑定只认 FloatBuffer 重载）。</summary>
    private void UploadTexMatrix(int location)
    {
        if (location < 0 || _texMatrixBuf is null) return;
        _texMatrixBuf.Clear();
        _texMatrixBuf.Put(_texMatrix);
        _texMatrixBuf.Position(0);
        GLES20.GlUniformMatrix4fv(location, 1, false, _texMatrixBuf);
    }

    private void DrawQuad()
    {
        if (_quadBuf == 0) return;
        GLES20.GlClearColor(0f, 0f, 0f, 1f);
        GLES20.GlClear(GlColorBufferBit);
        GLES20.GlBindBuffer(GlArrayBuffer, _quadBuf);
        // stride=16：pos.xy + uv.xy
        GLES20.GlVertexAttribPointer(0, 2, GLES20.GlFloat, false, 16, 0);
        GLES20.GlEnableVertexAttribArray(0);
        GLES20.GlVertexAttribPointer(1, 2, GLES20.GlFloat, false, 16, 8);
        GLES20.GlEnableVertexAttribArray(1);
        GLES20.GlDrawArrays(GlTriangleStrip, 0, 4);
        GLES20.GlBindBuffer(GlArrayBuffer, 0);
    }

    private void InitQuadBuffer()
    {
        // 全屏四边形：pos(±1) + uv(0..1)，三角带 4 顶点
        float[] verts = {
            -1f, -1f, 0f, 0f,
             1f, -1f, 1f, 0f,
            -1f,  1f, 0f, 1f,
             1f,  1f, 1f, 1f,
        };
        int[] buf = new int[1];
        GLES20.GlGenBuffers(1, buf, 0);
        _quadBuf = buf[0];
        GLES20.GlBindBuffer(GlArrayBuffer, _quadBuf);
        var bb = Java.Nio.ByteBuffer.AllocateDirect(verts.Length * 4)!.Order(Java.Nio.ByteOrder.NativeOrder()!);
        var fb = bb.AsFloatBuffer();
        fb.Put(verts);
        fb.Position(0);
        GLES20.GlBufferData(GlArrayBuffer, verts.Length * 4, fb, GLES20.GlStaticDraw);
        GLES20.GlBindBuffer(GlArrayBuffer, 0);
    }

    private void TeardownGl()
    {
        try
        {
            FreeStageResources(); // 加工共享内存与 GL 对象（幂等，异常路径已释放则空跑）
            _watermark.Shutdown(); // 水印 GL 对象退场（幂等）
            DestroyDnTargets();    // 时域降噪历史帧退场（画质增强批 2026-12-08，幂等）
            DestroySrResources();  // ⑳超分链目标退场（设备自适应批，幂等）
            DestroyMcResources();  // ㉑MEMC 资源退场（设备自适应批，幂等）
            if (_dpy is null) return;
            if (_outSurface is not null) EGL14.EglDestroySurface(_dpy, _outSurface);
            if (_ctx is not null) EGL14.EglDestroyContext(_dpy, _ctx);
            EGL14.EglTerminate(_dpy);
        }
        catch { /* 退场竞态无害 */ }
        _outSurface = null;
        _ctx = null;
        _dpy = null;
    }

    public void Dispose()
    {
        lock (_disposeLock)
        {
            if (_disposed) return;
            _disposed = true;
            AuraVideoEngine.PresetChanged -= OnPresetChanged; // 静态事件退订（防泄漏）
            _frameEvent.Set();
            _vsyncTick.Set(); // vsync 在班时渲染线程只等拍，退场须同时给拍防 Join 超时
            bool exited = false;
            try { exited = _thread.Join(1000); } catch { }
            // 真机 P0 修（同构造函数竞态）：线程没退场绝不在别的线程碰 SurfaceTexture/GL——
            // 清理交渲染线程自身退场路径（RenderLoop 尾部）兜底，双线程并发进 GL=原生崩溃。
            if (exited)
            {
                CleanupManaged();
                // P3 收口（2026-12-08 全量审核）：渲染线程已退场才释放事件句柄；
                // 未退场时渲染线程仍在 WaitOne，提前释放=句柄失效异常，交 finalizer 兜底
                _frameEvent.Dispose();
                _vsyncTick.Dispose();
            }
            // ③节拍器退场：摘回调停拍，HandlerThread 退出（回调内 _disposed 守卫已挡在途拍）
            try { if (_choreographer is not null && _vsyncCallback is not null) _choreographer.RemoveFrameCallback(_vsyncCallback); } catch { }
            try { _vsyncThread?.QuitSafely(); } catch { }
        }
    }

    /// <summary>档位变更旗（UI 线程回调只置位，GL 全在渲染线程）。</summary>
    private void OnPresetChanged(AuraQualityPreset preset) => _presetDirty = true;

    /// <summary>源质档中性参数（2026-12-08 老板令「关，直出音画」）：加工全关，只保留信号必要通路
    /// （EOTF 标准/显示峰值随模型，HDR 源不糊）；与逐像素取证 B 路（中性直出）同口径。</summary>
    private static AuraHdrUniforms NeutralizeUniforms(AuraHdrUniforms u) => u with
    {
        Exposure = 1f,
        Contrast = 1f,
        Saturation = 1f,
        LocalStrength = 0f,
        Gamma = 1f,
        Shoulder = 0f,
    };

    private void CleanupManaged()
    {
        // 摘帧监听先行（2026-12-09 闪退收口）：先摘回调再放纹理，缩掉「纹理已放、回调在途」的竞态窗
        try { _texture.SetOnFrameAvailableListener(null); } catch { }
        try { _inputSurface.Release(); _inputSurface.Dispose(); } catch { }
        try { _texture.Release(); _texture.Dispose(); } catch { }
    }
}

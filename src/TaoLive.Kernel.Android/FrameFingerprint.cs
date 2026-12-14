using Android.Graphics;
using Android.Opengl;
using Android.OS;

namespace TaoLive.Kernel.Android;

/// <summary>
/// 帧指纹采集器（对帧对音主特性，老板 2026-12-06 终版口径）：预装载实例的离屏解码面升级——
/// SurfaceTexture 挂专用 GL 线程（EGL pbuffer 上下文），帧到即 updateTexImage 渲染到 8x8 FBO
/// 读像素算 pHash（64bit 汉明窗）。任何一步失败=降级现状口径（只报首帧，不挡预装不挡播放）。
/// 专用线程自管生命周期：Start 建、Release 撤（quitSafely+EGL 释放），幂等无害。
/// </summary>
public sealed class FrameFingerprint : Java.Lang.Object, global::Android.Graphics.SurfaceTexture.IOnFrameAvailableListener
{
    private const int TexSize = 8;           // FBO 尺寸=指纹尺寸（pHash 8x8）
    private const int WindowFrames = 128;    // 指纹窗口：最近 128 帧

    private HandlerThread? _thread;          // GL 专用线程
    private Handler? _handler;               // GL 线程派发
    private readonly object _gate = new();
    private readonly long[] _hashes = new long[WindowFrames]; // 环形指纹账
    private long _head;                      // 总帧数
    private bool _glReady;                   // EGL/纹理就绪
    private bool _failed;                    // 一次失败即降级（不再重试，防循环报错）
    private bool _firstFrameSeen;            // 首帧沿（预装就绪信号，与现状口径同）

    private int _oesTex = -1;
    private int _fbo = -1;
    private int _renderTex = -1;
    private int _program = -1;
    private Java.Nio.FloatBuffer? _quadBuf;
    private SurfaceTexture? _texture;        // 预装实例的视频输出面

    private EGLDisplay _eglDisplay = EGL14.EglNoDisplay!;
    private EGLContext _eglContext = EGL14.EglNoContext!;
    private EGLSurface _eglSurface = EGL14.EglNoSurface!;

    /// <summary>预装实例应挂的视频面（GL 管线就绪时返回真面；失败降级返回 null=调用方走现状口径）。</summary>
    public SurfaceTexture? Texture { get; private set; }

    /// <summary>首帧沿：第一帧指纹落账即真（预装就绪信号，与现状 SurfaceTexture 首帧同口径）。</summary>
    public bool FirstFrameSeen { get { lock (_gate) return _firstFrameSeen; } }

    /// <summary>建线程与 GL 资产：失败静默降级，Texture=null 走现状。</summary>
    public void Start()
    {
        try
        {
            _thread = new HandlerThread("tao-frame-fp");
            _thread.Start();
            _handler = new Handler(_thread.Looper!);
            var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _handler.Post(() =>
            {
                try
                {
                    if (InitEgl()) { _glReady = true; ready.TrySetResult(true); }
                    else ready.TrySetResult(false);
                }
                catch { ready.TrySetResult(false); }
            });
            var ok = ready.Task.Wait(TimeSpan.FromSeconds(2));
            if (ok && _glReady)
            {
                _texture = new SurfaceTexture(_oesTex);
                _texture.SetOnFrameAvailableListener(this, _handler);
                Texture = _texture;
            }
            else
            {
                Release(); // GL 没起来：整路降级，Texture 保持 null
            }
        }
        catch
        {
            Release();
        }
    }

    /// <summary>帧到（GL 线程回调）：updateTexImage → 渲染 8x8 → readPixels → pHash 落账。</summary>
    public void OnFrameAvailable(SurfaceTexture? surfaceTexture)
    {
        try
        {
            if (!_glReady || _failed || _texture is null) return;
            _texture.UpdateTexImage();
            long hash = RenderAndHash();
            if (hash == long.MinValue) { _failed = true; return; } // GL 异常：整路降级
            lock (_gate)
            {
                _hashes[_head % WindowFrames] = hash;
                _head++;
                _firstFrameSeen = true;
            }
            // 一次性帧闩（激活沿空窗修复批 2026-12-14）：寻位后等下一帧解出来再换屏用；
            // 有闩先触发再清，幂等无害
            var latch = _nextFrameLatch;
            if (latch is not null)
            {
                _nextFrameLatch = null;
                try { latch(); } catch { }
            }
        }
        catch
        {
            _failed = true; // 一次失败即降级：帧指纹缺位走兜底，不循环报错
        }
    }

    private Action? _nextFrameLatch;   // 一次性帧闩（寻位就绪等待用）

    /// <summary>挂一次性帧闩：下一帧解出来（GL 管线在班）时触发。寻位就绪等待用，管线缺位=闩不触发交超时兜底。</summary>
    public void ArmNextFrameLatch(Action latch) => _nextFrameLatch = latch;

    /// <summary>取最近 n 帧指纹（旧→新序）。</summary>
    public long[] SnapshotRecent(int n)
    {
        lock (_gate)
        {
            long total = _head;
            int take = (int)Math.Min(n, total);
            var result = new long[take];
            for (int i = 0; i < take; i++)
                result[i] = _hashes[(total - take + i) % WindowFrames];
            return result;
        }
    }

    /// <summary>帧指纹是否就绪（首帧已见且攒够 minFrames 帧）。</summary>
    public bool HasEnough(int minFrames) { lock (_gate) return _firstFrameSeen && _head >= minFrames; }

    /// <summary>清指纹环账（备路按需解码·重新开解沿，老板 2026-12-06 拍板）：停解期间内容已过时，
    /// 重开解前清账重攒——旧账不参比对。首帧沿一并清，重解新帧重新落账。</summary>
    public void Reset()
    {
        lock (_gate)
        {
            Array.Clear(_hashes, 0, _hashes.Length);
            _head = 0;
            _firstFrameSeen = false;
        }
    }

    /// <summary>首帧是否疑似黑帧/静帧：激活前健康校验用（误判由音指纹硬比对兜底）。</summary>
    public bool LooksBlankOrFrozen()
    {
        lock (_gate)
        {
            if (_head == 0) return true;                       // 一帧都没到：黑
            if (_head >= 8)
            {
                long h = _hashes[(_head - 1) % WindowFrames];
                bool allSame = true;
                for (int i = 1; i < 8; i++)
                    if (_hashes[(_head - 1 - i) % WindowFrames] != h) { allSame = false; break; }
                if (allSame) return true;                      // 最近 8 帧全同=静帧
            }
            return _hashes[(_head - 1) % WindowFrames] == 0;   // pHash 全 0=黑帧
        }
    }

    /// <summary>撤（幂等）：GL 资产、线程、面全收，降级回现状口径。</summary>
    public void Release()
    {
        Texture = null;
        var thread = _thread;
        var handler = _handler;
        _thread = null;
        _handler = null;
        _glReady = false;
        if (handler is null || thread is null)
        {
            try { _texture?.Release(); } catch { }
            _texture = null;
            return;
        }
        try
        {
            handler.Post(() =>
            {
                try { TeardownGl(); } catch { }
                try { _texture?.Release(); } catch { }
                _texture = null;
                try { thread.QuitSafely(); } catch { }
            });
        }
        catch
        {
            try { thread.QuitSafely(); } catch { }
        }
    }

    // ———— GL 内部（全部在 GL 线程跑） ————

    private bool InitEgl()
    {
        var display = EGL14.EglGetDisplay(EGL14.EglDefaultDisplay);
        if (display == EGL14.EglNoDisplay) return false;
        int[] version = new int[2];
        if (!EGL14.EglInitialize(display, version, 0, version, 1)) return false;
        int[] attribs = { EGL14.EglRedSize, 8, EGL14.EglGreenSize, 8, EGL14.EglBlueSize, 8,
                          EGL14.EglSurfaceType, EGL14.EglPbufferBit, EGL14.EglRenderableType, EGL14.EglOpenglEs2Bit,
                          EGL14.EglNone };
        var configs = new EGLConfig[1];
        int[] num = new int[1];
        if (!EGL14.EglChooseConfig(display, attribs, 0, configs, 0, 1, num, 0) || num[0] == 0) return false;
        int[] ctxAttribs = { EGL14.EglContextClientVersion, 2, EGL14.EglNone };
        var context = EGL14.EglCreateContext(display, configs[0], EGL14.EglNoContext, ctxAttribs, 0);
        if (context == EGL14.EglNoContext) return false;
        int[] pbAttribs = { EGL14.EglWidth, TexSize, EGL14.EglHeight, TexSize, EGL14.EglNone };
        var surface = EGL14.EglCreatePbufferSurface(display, configs[0], pbAttribs, 0);
        if (surface == EGL14.EglNoSurface) return false;
        if (!EGL14.EglMakeCurrent(display, surface, surface, context)) return false;
        _eglDisplay = display!; _eglContext = context!; _eglSurface = surface!;

        // P3 收口（2026-12-08 全量审核）：MakeCurrent 之后任何一步失败都走统一清理，
        // 已编译 shader/已建程序不留 GL 孤儿（TeardownGl 幂等，重复释放无害）
        try
        {
        // OES 纹理（SurfaceTexture 挂靠用）
        int[] tex = new int[1];
        GLES20.GlGenTextures(1, tex, 0);
        _oesTex = tex[0];

        // 着色器：OES 纹理 → 8x8 FBO 直通采样（硬件采样近似均值，pHash 抗噪够用）
        int vs = Compile(GLES20.GlVertexShader, "attribute vec4 aPos;void main(){gl_Position=aPos;}");
        int fs = Compile(GLES20.GlFragmentShader,
            "#extension GL_OES_EGL_image_external : require\n" +
            "uniform samplerExternalOES uTex;uniform vec2 uStep;" +
            "void main(){gl_FragColor=texture2D(uTex,gl_FragCoord.xy*uStep);}");
        if (vs < 0 || fs < 0)
        {
            // P3 收口：编译失败路径回收已成功的那个 shader，不留孤儿
            if (vs >= 0) GLES20.GlDeleteShader(vs);
            if (fs >= 0) GLES20.GlDeleteShader(fs);
            return false;
        }
        _program = GLES20.GlCreateProgram();
        GLES20.GlAttachShader(_program, vs);
        GLES20.GlAttachShader(_program, fs);
        GLES20.GlLinkProgram(_program);
        int[] linked = new int[1];
        GLES20.GlGetProgramiv(_program, GLES20.GlLinkStatus, linked, 0);
        if (linked[0] == 0)
        {
            GLES20.GlDeleteShader(vs); // P3 收口：链接失败路径回收 shader（程序对象交 TeardownGl）
            GLES20.GlDeleteShader(fs);
            return false;
        }

        // 全屏四边形
        float[] quad = { -1, -1, 1, -1, -1, 1, 1, 1 };
        _quadBuf = Java.Nio.ByteBuffer.AllocateDirect(quad.Length * 4)
            .Order(Java.Nio.ByteOrder.NativeOrder()!)!.AsFloatBuffer()!;
        _quadBuf!.Put(quad)!.Position(0);

        // FBO 8x8
        int[] fbo = new int[1];
        GLES20.GlGenFramebuffers(1, fbo, 0);
        _fbo = fbo[0];
        int[] rt = new int[1];
        GLES20.GlGenTextures(1, rt, 0);
        _renderTex = rt[0];
        GLES20.GlBindTexture(GLES20.GlTexture2d, _renderTex);
        GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba,
            TexSize, TexSize, 0, GLES20.GlRgba, GLES20.GlUnsignedByte, null);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMinFilter, GLES20.GlLinear);
        GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMagFilter, GLES20.GlLinear);
        GLES20.GlBindFramebuffer(GLES20.GlFramebuffer, _fbo);
        GLES20.GlFramebufferTexture2D(GLES20.GlFramebuffer, GLES20.GlColorAttachment0,
            GLES20.GlTexture2d, _renderTex, 0);
        GLES20.GlBindFramebuffer(GLES20.GlFramebuffer, 0);
        return true;
        }
        catch
        {
            TeardownGl(); // 中途失败：已建 GL 对象就地回收，降级现状口径
            return false;
        }
    }

    private static int Compile(int type, string src)
    {
        int sh = GLES20.GlCreateShader(type);
        GLES20.GlShaderSource(sh, src);
        GLES20.GlCompileShader(sh);
        int[] ok = new int[1];
        GLES20.GlGetShaderiv(sh, GLES20.GlCompileStatus, ok, 0);
        return ok[0] != 0 ? sh : -1;
    }

    /// <summary>渲染当前帧到 8x8 FBO 并读出算 pHash；失败返回 long.MinValue。</summary>
    private long RenderAndHash()
    {
        try
        {
            GLES20.GlBindFramebuffer(GLES20.GlFramebuffer, _fbo);
            GLES20.GlViewport(0, 0, TexSize, TexSize);
            GLES20.GlUseProgram(_program);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GLES11Ext.GlTextureExternalOes, _oesTex);
            int uTex = GLES20.GlGetUniformLocation(_program, "uTex");
            GLES20.GlUniform1i(uTex, 0);
            int uStep = GLES20.GlGetUniformLocation(_program, "uStep");
            GLES20.GlUniform2f(uStep, 1f / TexSize, 1f / TexSize);
            _quadBuf!.Position(0);
            int aPos = GLES20.GlGetAttribLocation(_program, "aPos");
            GLES20.GlEnableVertexAttribArray(aPos);
            GLES20.GlVertexAttribPointer(aPos, 2, GLES20.GlFloat, false, 0, _quadBuf);
            GLES20.GlDrawArrays(GLES20.GlTriangleStrip, 0, 4);
            GLES20.GlDisableVertexAttribArray(aPos);

            var px = Java.Nio.ByteBuffer.AllocateDirect(TexSize * TexSize * 4)
                .Order(Java.Nio.ByteOrder.NativeOrder()!);
            GLES20.GlReadPixels(0, 0, TexSize, TexSize, GLES20.GlRgba, GLES20.GlUnsignedByte, px);
            GLES20.GlBindFramebuffer(GLES20.GlFramebuffer, 0);
            px.Position(0);
            return ComputeHash(px, TexSize, TexSize);
        }
        catch
        {
            return long.MinValue;
        }
    }

    /// <summary>pHash：8x8 灰度均值二值化 → 64bit。</summary>
    internal static long ComputeHash(Java.Nio.ByteBuffer rgba, int w, int h)
    {
        long hash = 0;
        long sum = 0;
        var lum = new byte[w * h];
        int p = rgba.Position();
        for (int i = 0; i < w * h; i++)
        {
            int idx = p + i * 4;
            int b = rgba.Get(idx) & 0xFF, g = rgba.Get(idx + 1) & 0xFF, r = rgba.Get(idx + 2) & 0xFF;
            byte l = (byte)((r * 299 + g * 587 + b * 114) / 1000);
            lum[i] = l;
            sum += l;
        }
        long mean = sum / (w * h);
        for (int i = 0; i < w * h; i++)
            if (lum[i] > mean) hash |= 1L << i;
        return hash;
    }

    private void TeardownGl()
    {
        try
        {
            if (_program >= 0) GLES20.GlDeleteProgram(_program);
            if (_fbo >= 0) GLES20.GlDeleteFramebuffers(1, new int[] { _fbo }, 0);
            if (_renderTex >= 0) GLES20.GlDeleteTextures(1, new int[] { _renderTex }, 0);
            if (_oesTex >= 0) GLES20.GlDeleteTextures(1, new int[] { _oesTex }, 0);
        }
        catch { }
        try
        {
            if (_eglDisplay != EGL14.EglNoDisplay)
            {
                EGL14.EglMakeCurrent(_eglDisplay, EGL14.EglNoSurface, EGL14.EglNoSurface, EGL14.EglNoContext);
                if (_eglSurface != EGL14.EglNoSurface) EGL14.EglDestroySurface(_eglDisplay, _eglSurface);
                if (_eglContext != EGL14.EglNoContext) EGL14.EglDestroyContext(_eglDisplay, _eglContext);
                EGL14.EglReleaseThread();
            }
        }
        catch { }
        _program = -1; _fbo = -1; _renderTex = -1; _oesTex = -1;
        _eglDisplay = EGL14.EglNoDisplay!;
        _eglContext = EGL14.EglNoContext!;
        _eglSurface = EGL14.EglNoSurface!;
    }
}

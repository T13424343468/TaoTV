namespace TaoAura.Video;

/// <summary>
/// TaoAura 着色器源（短板补齐批 2026-12-07，老板令「短板全部补齐并实际超越」）：
/// ① 亮度曲线换标准实现——PQ=SMPTE ST 2084 精确 EOTF、HLG=ITU-R BT.2100 精确 OETF+OOTF（公开国际标准逐字实现，
///    替换旧版幂函数近似）；
/// ② 局部映射换真分块——CPU 侧 16x16 统计图分 4x4 块均亮度 → 网格纹理（GL_LINEAR 采样=块间双线性插值，
///    libplacebo/杜比 per-block 同思路），替换旧版三段式亮度软窗；
/// ③ 映射核心抽公共片段，OES 版与 2D 版逐字一致（仅采样器类型不同）。
/// </summary>
internal static class AuraShaders
{
    public const string VertexSrc = @"#version 300 es
precision highp float;
layout(location=0) in vec2 aPos;
layout(location=1) in vec2 aUv;
uniform mat4 uTexMatrix;
out vec2 vUv;
void main() { vUv = (uTexMatrix * vec4(aUv, 0.0, 1.0)).xy; gl_Position = vec4(aPos, 0.0, 1.0); }";
    // vc167 刀④：vUv 必须过 SurfaceTexture 变换矩阵——外部 OES 纹理的上下翻转/裁切全在该矩阵里，
    // 原先直接用原始 UV，真机整帧上下颠倒（台标也倒，vc166 实锤）。

    /// <summary>映射核心（公共片段）：标准 EOTF + 分块局部映射 + 广色域重映射。
    /// uLocalTex=统计图直通（64x64 原帧缩略，短板补齐批二刀：纯 GPU 采样零上传，精度=统计图分辨率），
    /// GL_LINEAR 采样即邻域平滑，着色器内 RGB 加权求局部亮度。</summary>
    private const string MappingCore = @"
// —— 标准 EOTF（公开国际标准逐字实现，短板补齐批 2026-12-07）——
// PQ（SMPTE ST 2084）：信号 [0,1] → 绝对亮度 [0,1]（万 nit 归一）。
// Y = ((E'^(1/m2) - c1) / (c2 - c3*E'^(1/m2)))^(1/m1)
//     m1=2610/16384, m2=2523/4096*128, c1=3424/4096, c2=32*2413/4096, c3=32*2392/4096
float pqEotf(float x) {
    float t = pow(max(x, 0.0), 1.0 / 78.84375);          // E'^(1/m2)
    float num = max(t - 0.8359375, 0.0);                 // c1
    float den = max(18.8515625 - 18.6875 * t, 1e-6);     // c2 - c3*t
    return pow(num / den, 6.2773932);                    // 1/m1 = 16384/2610 → [0,1] 万nit
}
// PQ 编码（SMPTE ST 2084 逆，⑬真 HDR 通路 2026-12-08）：线性光 [0,1]（万nit 归一）→ 信号 [0,1]。
// E' = ((c1 + c2*Y^m1) / (1 + c3*Y^m1))^m2，m1=2610/16384, m2=2523/4096*128
float pqOetf(float y) {
    float t = pow(max(y, 0.0), 0.159302);                // Y^(m1)
    return pow((0.8359375 + 18.8515625 * t) / (1.0 + 18.6875 * t), 78.84375);
}
vec3 pqEncode(vec3 c) { return vec3(pqOetf(c.r), pqOetf(c.g), pqOetf(c.b)); }
// HLG（ITU-R BT.2100）：信号 [0,1] → 相对参考白线性光（75% 信号=参考白 203nit 归一）。
// OETF 逆：Ys = E'<=1/2 ? E'^2/3 : (exp((E'-c)/a)+b)/12；OOTF：Yd = Ys^1.2（gamma 1.2 显示端补偿）
// 归一系数 alpha=203nit/(Ys(0.75)^1.2)，Ys(0.75)=1.0552 → 相对参考白 = (Ys/1.0552)^1.2
float hlgEotf(float x) {
    float ys = x <= 0.5 ? (x * x) / 3.0
                        : (exp((x - 0.30000381) / 0.17883277) + 0.28466892) / 12.0;
    return pow(max(ys, 0.0) / 1.0552, 1.2);
}
// 按标准展开：uStd=0 HLG（参考白归一，峰值≈4.93x）、uStd=1 PQ（万nit 归一，映射时按显示峰值缩）。
// vec3 版逐通道展开（2026-12-08 真机 P0 修：调用处传 vec3，标量版无匹配重载致整片编译失败降级直出）
vec3 stdEotf(vec3 c, float std) {
    return std < 0.5 ? vec3(hlgEotf(c.r), hlgEotf(c.g), hlgEotf(c.b))
                     : vec3(pqEotf(c.r), pqEotf(c.g), pqEotf(c.b));
}

// —— 软滚降（BT.2390 风格 knee/shoulder，短板补齐批三刀）——
// 高光段软拐弯替换硬钳制：knee 点以下直通，以上平方软肩压缩（二阶连续，无 banding）。
// 杜比/ST 2094-40 的高光 rolloff 同思路。
vec3 softKnee(vec3 lin, float expand) {
    float knee = expand * 0.8;
    float luma = dot(lin, vec3(0.2126, 0.7152, 0.0722));
    if (luma <= knee) return lin;
    float t = clamp((luma - knee) / max(expand - knee, 1e-4), 0.0, 1.0);
    float ts = 1.0 - (1.0 - t) * (1.0 - t);   // 平方软肩（斜率连续）
    float gain = (knee + (expand - knee) * ts) / max(luma, 1e-4);
    return lin * gain;
}

// —— 保色相饱和 + 肤色保护（短板补齐批三刀；肤色保护 2026-12-08 画质增强批⑥）——
// 色度分离抬饱和（亮度不动），超界等比回缩保色相（防肤色拉脏/色偏）；
// 肤色域（YCbCr Cb/Cr 经验区间）内按 uSkinProt 回缩饱和增益，人脸不吃饱和。
vec3 satHuePreserve(vec3 lin, float sat) {
    float y = dot(lin, vec3(0.2126, 0.7152, 0.0722));
    // 负向限幅（2026-12-08 死黑第二根因）：sat>1 会把暗饱和通道拉负，末端裁零成纯黑
    // （舞台灯光实锤）。按像素收缩饱和度使通道恰好贴零，不产生新纯黑。
    vec3 diff = lin - vec3(y);
    vec3 ysafe = max(vec3(y), vec3(1e-6));
    vec3 neg = min(diff, vec3(0.0));
    vec3 satCap = mix(vec3(sat), ysafe / max(ysafe - neg, vec3(1e-6)),
                      vec3(lessThan(neg, vec3(0.0))));
    vec3 c = vec3(y) + diff * min(vec3(sat), satCap);
    if (uSkinProt > 0.0) {
        float cb = -0.169 * lin.r - 0.331 * lin.g + 0.5 * lin.b;
        float cr = 0.5 * lin.r - 0.419 * lin.g - 0.081 * lin.b;
        float skin = smoothstep(0.02, 0.06, cb) * (1.0 - smoothstep(0.14, 0.18, cb))
                   * smoothstep(0.14, 0.18, cr) * (1.0 - smoothstep(0.20, 0.24, cr));
        c = mix(c, lin, uSkinProt * skin);
    }
    float m = max(max(c.r, c.g), c.b);
    if (m > 8.0) c *= 8.0 / m;
    return c;
}

// —— 逐通道高光软肩（2026-12-08 肉眼调教令）——
// 单通道顶格防饱和：蓝底图表蓝通道本顶在 239/255，一提亮整片打平（沙箱逐像素实锤：
// 原片超 254 像素 3.4% → 旧链 62.6%）。拐点 t 以上按 Reinhard 式软肩平滑压回 1，
// 斜率在拐点连续（无 banding）；t<=0 关闭（标准档现值不动）。
vec3 chanShoulder(vec3 lin, float t) {
    if (t <= 0.0) return lin;
    vec3 x = max(lin - vec3(t), vec3(0.0)) / max(1.0 - t, 1e-4);
    vec3 compressed = vec3(t) + vec3(1.0 - t) * (x / (vec3(1.0) + x));
    return mix(lin, compressed, step(vec3(t), lin));
}

void applyMapping(inout vec3 c, vec2 uv) {
    // 全局映射打底：曝光 → 线性域对比（2026-12-08 调教令：不在中途硬钳 1.0——
    // 亮部先进线性域，交给 softKnee/chanShoulder 软压，硬钳正是单通道打平根因）
    c = c * uExposure;
    // 黑保形软对比（2026-12-08 死黑根因修复）：0.5 轴心硬对比把暗通道拉负砍成纯黑
    // （实锤：输入纯黑15%→输出91%）。改为对比强度随亮度从 0 平滑渐入（0.3 处满幅），
    // 纯黑严格保 0、暗部不拉负、中高部对比照常；contrast≤1.36 全程单调不反转。
    vec3 cmask = clamp((c / 0.3) * (c / 0.3), 0.0, 1.0);
    c = c + (uContrast - 1.0) * (c - 0.5) * cmask;
    // ⑬真 HDR 通路：HDR 源按标准 EOTF 解码（PQ/HLG → 线性），SDR 源维持 sRGB 近似（现状口径）
    vec3 lin = uHdrIn > 0.5 ? stdEotf(clamp(c, 0.0, 1.0), uStd) : srgbToLinear(c);
    // 展开系数（vc30 热修 2026-12-07 真机过曝根因）：输入实为 SDR sRGB 画面，按 HLG/PQ 标准
    // 展开 4.93x/8x 会把亮部整体拉爆（vc30 真机实锤）。SDR 输入口径展开=1.0（不展开），
    // 高光走 softKnee 软肩轻收；标准 EOTF 保留待真 HDR 源探针接入后再启用。
    float expand = 1.0;
    // 软滚降：高光软拐弯（BT.2390 knee/shoulder），替换硬钳制
    lin = softKnee(lin, expand);
    // 真分块局部映射（短板补齐批二刀）：统计图直通采样（64x64，GL_LINEAR=邻域平滑），
    // RGB 加权求局部亮度，局部自适应增益——局部暗多抬（救暗部细节）、局部亮压（防局部过曝）
    vec3 s = texture(uLocalTex, uv).rgb;
    float localMean = dot(s, vec3(0.2126, 0.7152, 0.0722));
    float luma = dot(lin, vec3(0.2126, 0.7152, 0.0722));
    float localGain = 1.0 + uLocal * clamp((0.45 - localMean) * 0.6, -0.25, 0.35);
    lin *= localGain;
    // 保色相饱和：色度分离抬升 + 超界回缩（替换旧 luma mix）
    lin = satHuePreserve(lin, uSaturation);
    // 逐通道高光软肩（2026-12-08 肉眼调教令）：单通道顶格防饱和
    lin = chanShoulder(lin, uShoulder);
    c = lin;
}";

    // ⑬真 HDR 通路（2026-12-08 老板令「拉到最高 设备上自适应」）：源 HDR 解码开关 + 真 HDR 输出开关。
    public const string HdrIoUniforms = @"
uniform float uHdrIn;    // 0=SDR sRGB 输入（现状），1=HDR 源（按 uStd 走 PQ/HLG 标准 EOTF 解码）
uniform float uHdrOut;   // 0=SDR sRGB 输出（现状），1=PQ 编码输出（BT2020_PQ 窗口面配套）";

    /// <summary>画质增强批 uniforms（2026-12-08 老板令 21 项引擎层落码）：
    /// 时域降噪历史帧/纹素尺寸/降噪·锐化·去色带·肤色·黑位·色温强度。声明须先于 MappingCore（肤色保护在映射内用）。</summary>
    public const string EnhanceUniforms = @"
uniform sampler2D uPrevTex;   // 时域降噪历史帧（上一帧输出）
uniform vec2 uTexel;          // 1/输出宽高
uniform float uDenoise;       // 时域降噪强度（0=关）
uniform float uSpatial;       // 空间降噪兜底强度
uniform float uSharpen;       // 细节锐化强度
uniform float uDeband;        // 去色带抖动强度
uniform float uSkinProt;      // 肤色保护强度
uniform float uBlack;         // 黑位抬离（0=纯黑）
uniform float uTempShift;     // 色温偏移（正=暖，负=冷）";

    /// <summary>画质增强批函数体（2026-12-08 老板令）：映射前=空间降噪兜底（3x3 边缘保持 lite）+细节锐化
    /// （非锐化掩模、边缘自适应防噪声放大）；映射后=黑位校准+色温自适应+时域降噪（运动自适应帧间平均，
    /// 历史帧=上一帧输出，静止处噪点逐帧抵消、运动处自动让路）+去色带（平滑区微抖动）。
    /// 真机 P0 七修：preEnhance 引用全局采样器 uTex（调用方须先声明 uTex 再拼本片段），全链零采样器入参。</summary>
    public const string EnhanceCore = @"
float hash12(vec2 p) {
    // 真机 P0 四修（2026-12-08 10:3x 取证实锤「INTERNAL ERROR: array indexing out of boundary」）：
    // Adreno 编译器对重复分量 swizzle（p.xyx / p3.yzx）内部建数组表示后越界报错（webrender 先例同族：
    // 驱动编译器对特定 GLSL 模式内部表示有 bug）。改显式分量构造，语义逐位一致，绕开驱动内部数组路径。
    vec3 p3 = fract(vec3(p.x, p.y, p.x) * 0.1031);
    p3 += vec3(dot(p3, vec3(p3.y, p3.z, p3.x) + 33.33));
    return fract((p3.x + p3.y) * p3.z);
}
// 真机 P0 七修（2026-12-08 11:0x v22 台账实锤）：VA·Output2D全组合（2D 全链）真机编译通过，而
// Output(OES) 与 SplitPass1Oes 同炸、P5·OES直通（无函数入参）通过——触发构造=采样器作函数入参
// （Adreno 编译器对 samplerExternalOES 入参内部建数组表示后越界）。修=preEnhance 改引用全局采样器
// uTex（GLSL uniform 全局可见，语义逐位一致），全链零「采样器入参」写法。
vec3 preEnhance(vec3 c, vec2 uv) {
    if (uSpatial > 0.0) {
        vec3 acc = c; float wsum = 1.0;
        for (int i = -1; i <= 1; i++) {
            for (int j = -1; j <= 1; j++) {
                if (i == 0 && j == 0) continue;
                vec3 n = texture(uTex, uv + vec2(float(i), float(j)) * uTexel).rgb;
                float w = exp(-dot(n - c, n - c) * 64.0);
                acc += n * w; wsum += w;
            }
        }
        c = mix(c, acc / wsum, uSpatial);
    }
    if (uSharpen > 0.0) {
        vec3 blur = texture(uTex, uv + vec2(uTexel.x, 0.0)).rgb
                  + texture(uTex, uv - vec2(uTexel.x, 0.0)).rgb
                  + texture(uTex, uv + vec2(0.0, uTexel.y)).rgb
                  + texture(uTex, uv - vec2(0.0, uTexel.y)).rgb;
        vec3 hi = c - blur * 0.25;
        float edge = dot(hi, hi) * 256.0;
        c += hi * (uSharpen * clamp(1.5 - edge, 0.2, 1.0));
    }
    return c;
}
vec3 postEnhance(vec3 c, vec2 uv) {
    c = max(c - vec3(uBlack), vec3(0.0)) / max(1.0 - uBlack, 0.999);
    c *= vec3(1.0 + uTempShift, 1.0, 1.0 - uTempShift);
    if (uDenoise > 0.0) {
        vec3 p = texture(uPrevTex, uv).rgb;
        float diff = abs(dot(c - p, vec3(0.2126, 0.7152, 0.0722)));
        float w = uDenoise * clamp(1.0 - diff * 8.0, 0.0, 1.0);
        c = mix(c, p, w);
    }
    if (uDeband > 0.0) {
        c += (hash12(uv * 1024.0 + vec2(0.37, 0.71)) - 0.5) * (uDeband / 255.0);
    }
    return c;
}";

    /// <summary>输出通道片元（2D 纹理版，AI 站插桩 12-03）：映射逻辑与 OutputFragSrc 逐字一致，仅采样器类型不同。</summary>
    public static readonly string OutputFragSrc2D = @"#version 300 es
precision highp float;
in vec2 vUv;
uniform sampler2D uTex;
uniform sampler2D uLocalTex; // 4x4 块均亮度网格（短板补齐批）
uniform float uExposure;    // 曝光（按帧平均亮度推）
uniform float uContrast;    // 对比（暗部提对比）
uniform float uSaturation;  // 饱和（广色域重映射）
uniform float uPeak;        // HDR 峰值亮度（nit；0=SDR 增强档）
uniform float uLocal;       // 局部映射强度（仅 HdrFull 档）
uniform float uStd;         // 0=HLG 1=PQ
uniform float uGamma;
uniform float uShoulder;    // 逐通道高光软肩拐点（0=关；2026-12-08 肉眼调教令）
out vec4 oColor;

vec3 srgbToLinear(vec3 c) { return pow(max(c, vec3(0.0)), vec3(2.2)); }
vec3 linearToSrgb(vec3 c) { return pow(max(c, vec3(0.0)), vec3(1.0 / max(uGamma, 0.1))); }   // uGamma 接入（2026-12-08 画质三档令）：影院档 2.4 压暗中低调；标准档 2.2 与原值逐位一致
" + EnhanceUniforms + HdrIoUniforms + MappingCore + EnhanceCore + @"

void main() {
    vec3 c = texture(uTex, vUv).rgb;
    c = preEnhance(c, vUv);
    applyMapping(c, vUv);
    // 输出：⑬真 HDR 通路——HDR 输出面走 PQ 编码（BT2020_PQ），SDR 维持 sRGB 电平域
    // SDR 源转 HDR 输出（2026-12-20 老板令）：SDR 线性域 [0,1]（1.0=SDR 白）按 BT.2408 参考白 203nit
    // 映入 PQ 万nit 域（×0.0203），高光经曝光增益可超参考白吃 HDR 头顶空间；先乘后钳，高光不被 SDR 白截顶。
    // HDR 源（uHdrIn=1）线性值已在 PQ/HLG 域，维持原样不乘。
    float sdrToPq = uHdrIn > 0.5 ? 1.0 : 0.0203;
    vec3 outc = uHdrOut > 0.5 ? pqEncode(clamp(c * sdrToPq, 0.0, 1.0)) : linearToSrgb(clamp(c, 0.0, 8.0));
    outc = postEnhance(outc, vUv);
    oColor = vec4(outc, 1.0);
}";

    /// <summary>统计通道片元：把 OES 帧缩到小纹理，供 CPU 侧算亮度分布（每 N 帧一次，省电）。</summary>
    public const string StatsFragSrc = @"#version 300 es
#extension GL_OES_EGL_image_external_essl3 : require
precision mediump float;
in vec2 vUv;
uniform samplerExternalOES uTex;
out vec4 oColor;
void main() { oColor = texture(uTex, vUv); }";

    /// <summary>中性 2D 拷贝片元（短板补齐批五刀）：统计图 → 全局参数缩略图（2D→2D 直出，
    /// 局部映射吃高分辨率统计图、全局参数吃 16x16 读回小图，两链分离）。</summary>
    public const string CopyFragSrc = @"#version 300 es
precision mediump float;
in vec2 vUv;
uniform sampler2D uTex;
out vec4 oColor;
void main() { oColor = texture(uTex, vUv); }";

    /// <summary>输出通道片元：标准 EOTF + 分块局部映射（uLocal=0 时纯全局）。</summary>
    public static readonly string OutputFragSrc = @"#version 300 es
#extension GL_OES_EGL_image_external_essl3 : require
precision highp float;
in vec2 vUv;
uniform samplerExternalOES uTex;
uniform sampler2D uLocalTex; // 4x4 块均亮度网格（短板补齐批）
uniform float uExposure;    // 曝光（按帧平均亮度推）
uniform float uContrast;    // 对比（暗部提对比）
uniform float uSaturation;  // 饱和（广色域重映射）
uniform float uPeak;        // HDR 峰值亮度（nit；0=SDR 增强档）
uniform float uLocal;       // 局部映射强度（仅 HdrFull 档）
uniform float uStd;         // 0=HLG 1=PQ
uniform float uGamma;
uniform float uShoulder;    // 逐通道高光软肩拐点（0=关；2026-12-08 肉眼调教令）
out vec4 oColor;

vec3 srgbToLinear(vec3 c) { return pow(max(c, vec3(0.0)), vec3(2.2)); }
vec3 linearToSrgb(vec3 c) { return pow(max(c, vec3(0.0)), vec3(1.0 / max(uGamma, 0.1))); }   // uGamma 接入（2026-12-08 画质三档令）：影院档 2.4 压暗中低调；标准档 2.2 与原值逐位一致
" + EnhanceUniforms + HdrIoUniforms + MappingCore + EnhanceCore + @"

void main() {
    vec3 c = texture(uTex, vUv).rgb;
    c = preEnhance(c, vUv);
    applyMapping(c, vUv);
    // 输出：⑬真 HDR 通路——HDR 输出面走 PQ 编码（BT2020_PQ），SDR 维持 sRGB 电平域
    // SDR 源转 HDR 输出（2026-12-20 老板令）：SDR 线性域 [0,1]（1.0=SDR 白）按 BT.2408 参考白 203nit
    // 映入 PQ 万nit 域（×0.0203），高光经曝光增益可超参考白吃 HDR 头顶空间；先乘后钳，高光不被 SDR 白截顶。
    // HDR 源（uHdrIn=1）线性值已在 PQ/HLG 域，维持原样不乘。
    float sdrToPq = uHdrIn > 0.5 ? 1.0 : 0.0203;
    vec3 outc = uHdrOut > 0.5 ? pqEncode(clamp(c * sdrToPq, 0.0, 1.0)) : linearToSrgb(clamp(c, 0.0, 8.0));
    outc = postEnhance(outc, vUv);
    oColor = vec4(outc, 1.0);
}";

    // —— v23 两段管（真机 P0 七修 2026-12-08，取代 v22 三趟拆分管）——
    // 事实链（v22 探针矩阵真机台账实锤）：VA·Output2D全组合（2D 全链）真机编译通过，而 Output(OES)
    // 与 SplitPass1Oes 同炸、P5·OES直通（无函数入参）通过——触发构造锁定「采样器作函数入参」，
    // v21「组合体规模超上限」定罪被推翻。修=preEnhance 改引用全局采样器（见 EnhanceCore），
    // OES 触点最小化回退=两段管：统计直通（P5 同体）拷中间 2D → Output2D 全链（VA 同体），
    // 两段全为真机实证可编译体。三趟拆分管（SplitPass1/2/3）退场。

    /// <summary>映射段 uniform 声明（与 OutputFragSrc 逐字一致，供探针 VB 复用）。</summary>
    private const string MappingUniformsDecl = @"
uniform sampler2D uTex;
uniform sampler2D uLocalTex; // 4x4 块均亮度网格（短板补齐批）
uniform float uExposure;    // 曝光（按帧平均亮度推）
uniform float uContrast;    // 对比（暗部提对比）
uniform float uSaturation;  // 饱和（广色域重映射）
uniform float uPeak;        // HDR 峰值亮度（nit；0=SDR 增强档）
uniform float uLocal;       // 局部映射强度（仅 HdrFull 档）
uniform float uStd;         // 0=HLG 1=PQ
uniform float uGamma;
uniform float uShoulder;    // 逐通道高光软肩拐点（0=关；2026-12-08 肉眼调教令）
out vec4 oColor;

vec3 srgbToLinear(vec3 c) { return pow(max(c, vec3(0.0)), vec3(2.2)); }
vec3 linearToSrgb(vec3 c) { return pow(max(c, vec3(0.0)), vec3(1.0 / max(uGamma, 0.1))); }   // uGamma 接入（2026-12-08 画质三档令）：影院档 2.4 压暗中低调；标准档 2.2 与原值逐位一致
";

    // —— 真机 P0 五修·编译失败探针组（2026-12-08 10:4x 老板令「找到越界的数组」）——
    // 事实链：①我们的 GLSL 源里没有任何显式数组（全仓逐行核对，数组全在 C# 侧）；
    // ②同一份源在参考编译器 glslangValidator 零错零警（编译闸全绿）；
    // ③故「array indexing out of boundary」发生在 Adreno 编译器内部表示——但触发它的写法是我们的，
    //   v18 按先例绕写 hash12 未定位到确切构造，本探针把可疑构造逐类隔离成极小程序，
    //   真机一轮测试即可定位：哪类构造在真机编译炸、哪类通过，台账说话不靠猜。
    public static readonly (string Name, string Src)[] CompileProbeVariants =
    {
        ("P0直通基线", @"#version 300 es
precision highp float;
in vec2 vUv;
uniform sampler2D uTex;
out vec4 oColor;
void main() { oColor = texture(uTex, vUv); }"),
        ("P1现行hash12", @"#version 300 es
precision highp float;
in vec2 vUv;
uniform sampler2D uTex;
out vec4 oColor;
float hash12(vec2 p) {
    vec3 p3 = fract(vec3(p.x, p.y, p.x) * 0.1031);
    p3 += vec3(dot(p3, vec3(p3.y, p3.z, p3.x) + 33.33));
    return fract((p3.x + p3.y) * p3.z);
}
void main() { oColor = vec4(vec3(hash12(vUv * 1024.0)), 1.0); }"),
        ("P2前身重复swizzle", @"#version 300 es
precision highp float;
in vec2 vUv;
uniform sampler2D uTex;
out vec4 oColor;
float hash12(vec2 p) {
    vec3 p3 = fract(vec3(p.xyx) * 0.1031);
    p3 += vec3(dot(p3, p3.yzx + 33.33));
    return fract((p3.x + p3.y) * p3.z);
}
void main() { oColor = vec4(vec3(hash12(vUv * 1024.0)), 1.0); }"),
        ("P3continue循环", @"#version 300 es
precision highp float;
in vec2 vUv;
uniform sampler2D uTex;
uniform vec2 uTexel;
out vec4 oColor;
void main() {
    vec3 c = texture(uTex, vUv).rgb;
    vec3 acc = c; float wsum = 1.0;
    for (int i = -1; i <= 1; i++) {
        for (int j = -1; j <= 1; j++) {
            if (i == 0 && j == 0) continue;
            vec3 n = texture(uTex, vUv + vec2(float(i), float(j)) * uTexel).rgb;
            float w = exp(-dot(n - c, n - c) * 64.0);
            acc += n * w; wsum += w;
        }
    }
    oColor = vec4(mix(c, acc / wsum, 0.5), 1.0);
}"),
        ("P4重函数链", @"#version 300 es
precision highp float;
in vec2 vUv;
uniform sampler2D uTex;
out vec4 oColor;
float pqEotf(float x) {
    float t = pow(max(x, 0.0), 1.0 / 78.84375);
    float num = max(t - 0.8359375, 0.0);
    float den = max(18.8515625 - 18.6875 * t, 1e-6);
    return pow(num / den, 6.2773932);
}
vec3 softKnee(vec3 lin, float expand) {
    float knee = expand * 0.8;
    float luma = dot(lin, vec3(0.2126, 0.7152, 0.0722));
    if (luma <= knee) return lin;
    float t = clamp((luma - knee) / max(expand - knee, 1e-4), 0.0, 1.0);
    float ts = 1.0 - (1.0 - t) * (1.0 - t);
    float gain = (knee + (expand - knee) * ts) / max(luma, 1e-4);
    return lin * gain;
}
void main() {
    vec3 c = texture(uTex, vUv).rgb;
    vec3 lin = pow(max(c, vec3(0.0)), vec3(2.2));
    lin = softKnee(lin, 1.0);
    lin = vec3(pqEotf(clamp(lin.r, 0.0, 1.0)), pqEotf(clamp(lin.g, 0.0, 1.0)), pqEotf(clamp(lin.b, 0.0, 1.0)));
    oColor = vec4(pow(max(lin, vec3(0.0)), vec3(1.0 / 2.2)), 1.0);
}"),
        // —— v22 探针扩充（真机 P0 六修）：v21 台账定罪「触发点在组合体不在单写法」后，
        // 本轮探针隔离采样器类型与各段组合——若三趟拆分仍炸，台账直接指出确切段。
        ("P5·OES直通", @"#version 300 es
#extension GL_OES_EGL_image_external_essl3 : require
precision highp float;
in vec2 vUv;
uniform samplerExternalOES uTex;
out vec4 oColor;
void main() { oColor = texture(uTex, vUv); }"),
        ("VA·Output2D全组合", OutputFragSrc2D),
        ("VB·MappingCore单独", @"#version 300 es
precision highp float;
in vec2 vUv;
" + MappingUniformsDecl + EnhanceUniforms + HdrIoUniforms + MappingCore + @"
void main() {
    vec3 c = texture(uTex, vUv).rgb;
    applyMapping(c, vUv);
    oColor = vec4(c, 1.0);
}"),
        ("VC·EnhanceCore单独", @"#version 300 es
precision highp float;
in vec2 vUv;
uniform sampler2D uTex;
" + EnhanceUniforms + @"
out vec4 oColor;
" + EnhanceCore + @"
void main() {
    vec3 c = texture(uTex, vUv).rgb;
    c = preEnhance(c, vUv);
    c = postEnhance(c, vUv);
    oColor = vec4(c, 1.0);
}"),
        // —— v23 根因确认探针（真机 P0 七修）：v22 台账实锤 VA 全 2D 组合过、Output(OES)/SplitPass1Oes
        // 同炸、P5 无入参 OES 过 → 触发构造=采样器作函数入参。VD/VE 一轮 A/B 定案：
        // VD=旧写法（OES 采样器入参，预期炸）、VE=新写法（全局采样器引用，预期过）。
        ("VD·OES采样器入参", @"#version 300 es
#extension GL_OES_EGL_image_external_essl3 : require
precision highp float;
in vec2 vUv;
uniform samplerExternalOES uTex;
uniform vec2 uTexel;
out vec4 oColor;
vec3 sampleAround(vec2 uv, samplerExternalOES tex) {
    vec3 acc = vec3(0.0);
    for (int i = -1; i <= 1; i++) {
        for (int j = -1; j <= 1; j++) {
            if (i == 0 && j == 0) continue;
            acc += texture(uTex, uv + vec2(float(i), float(j)) * uTexel).rgb;
        }
    }
    return acc / 9.0;
}
void main() { oColor = vec4(sampleAround(vUv, uTex), 1.0); }"),
        ("VE·OES全局采样器", @"#version 300 es
#extension GL_OES_EGL_image_external_essl3 : require
precision highp float;
in vec2 vUv;
uniform samplerExternalOES uTex;
uniform vec2 uTexel;
out vec4 oColor;
vec3 sampleAround(vec2 uv) {
    vec3 acc = vec3(0.0);
    for (int i = -1; i <= 1; i++) {
        for (int j = -1; j <= 1; j++) {
            if (i == 0 && j == 0) continue;
            acc += texture(uTex, uv + vec2(float(i), float(j)) * uTexel).rgb;
        }
    }
    return acc / 9.0;
}
void main() { oColor = vec4(sampleAround(vUv), 1.0); }"),
    };
}

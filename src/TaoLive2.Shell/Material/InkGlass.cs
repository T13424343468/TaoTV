using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;

namespace TaoLive2.Shell.Material;

/// <summary>
/// 水玻璃·瓷釉材质系统（原型 v3.3 口径，2026-12-08 老板令「要的是水玻璃和陶瓷的质感」）：
/// 浅色壳页面统一材质——瓷底环境光、玻璃卡片（半透白渐变+釉面顶光+浮起投影）、玻璃胶囊按钮。
/// 深色播放页面板（水墨玻璃）随直播播放整体搬入，不在壳层重复实现。
/// 双主题（2026-12-09 老板令「主题直接用图标和软件名切换，黑色主题软件名白白字，白色主题软件名变黑字」）：
/// 壳页面浅色=瓷釉黑字、深色=水墨深底白字；顶栏 TaoTV 名字+图标点击切换，偏好落盘，重建即全套换装。
/// 播放页三区原则（2026-12-14 配色规范定稿，权威口径=TaoTV配色规范定稿页）：面板区（控制条/
/// 抽屉/画质弹层）跟 shell_dark 换装；黑区（视频 letterbox、常驻读数、跑马灯、页头读数、加载态、
/// 失败终态、toast）永远深色口径——纸白 #F2F2F0 文字+暗影，由播放侧 TextOnVideoDark/
/// ApplyReadabilityShadowOnVideo 令牌收口，不随 shell_dark 翻转。
/// </summary>
public static class InkGlass
{
    // —— 双主题账（壳 OnCreate 装载，顶栏切换落盘；页面建树时取色，重建即换装） ——
    private static bool _dark;

    /// <summary>当前是否深色主题（水墨深底白字）。</summary>
    public static bool IsDark => _dark;

    /// <summary>主题装载（壳 OnCreate 先于一切界面构建调用）：读偏好落主题账。</summary>
    public static void LoadTheme(Context c) =>
        _dark = c.GetSharedPreferences("taolive_prefs", FileCreationMode.Private)!.GetBoolean("shell_dark", false);

    /// <summary>主题切换落盘（调用方随后 Recreate 整体重建生效）。</summary>
    public static void SetDark(Context c, bool dark)
    {
        _dark = dark;
        c.GetSharedPreferences("taolive_prefs", FileCreationMode.Private)!.Edit()!.PutBoolean("shell_dark", dark)!.Apply();
    }

    // 固定品牌色（不随主题）：主蓝/深蓝/金/纸白（纸白只用在主色底与角标上的文字，两主题同白）
    public const int Azure = unchecked((int)0xFF0A6CFF);
    public const int AzureDeep = unchecked((int)0xFF004BB8);
    public const int Gold = unchecked((int)0xFF8F6B1F);
    public const int Paper = unchecked((int)0xFFFFFFFF);

    // 主题随动色：浅色=瓷釉黑字（原型口径），深色=水墨白字（老板令「黑色主题软件名白白字」）
    public static int Ink => _dark ? unchecked((int)0xFFF2F2F0) : unchecked((int)0xFF1A1A1A);
    public static int Ink2 => _dark ? unchecked((int)0xFFC2C2BE) : unchecked((int)0xFF5C5C5C);
    public static int Ink3 => _dark ? unchecked((int)0xFF8E8E8A) : unchecked((int)0xFF767676);
    public static int Line => _dark ? unchecked((int)0xFF3A3F46) : unchecked((int)0xFFE8E8E8);

    /// <summary>ARGB int → Color（本绑定无 int 隐式转换，统一走此助手）。</summary>
    public static Color Col(int argb) => new(
        (byte)((argb >> 16) & 0xFF), (byte)((argb >> 8) & 0xFF),
        (byte)(argb & 0xFF), (byte)((argb >> 24) & 0xFF));

    /// <summary>dp→px（2026-12-08 老板令「尺寸不能写死，按设备屏幕尺寸换算」）：密度 × UiScale.ScreenScale
    /// 屏幕比例项（常规版 vc117 口径：短边px/(390×密度)），全元素统一随屏换算，390dp 宽=1.0 原值直出。</summary>
    public static float Dp(Context c, float v) => v * c.Resources!.DisplayMetrics!.Density * UiScale.ScreenScale;

    /// <summary>瓷底：环境光色晕 + 纵向渐变（原型 .phone 背景）。</summary>
    public static void ApplyPorcelainBackdrop(ViewGroup root)
    {
        root.Background = PorcelainBackdrop(root.Context!);
    }

    public static Drawable PorcelainBackdrop(Context c)
    {
        // 瓷底两层：纵向渐变打底 + 三向径向环境光晕（原型 .phone 口径：左上冷蓝/右上暖杏/底部青瓷绿）；
        // 深色主题=水墨深底（同构三段渐变，环境光晕原样透出成暗房微光）
        var base_ = _dark
            ? new GradientDrawable(GradientDrawable.Orientation.TopBottom, new int[]
            {
                unchecked((int)0xFF17191D), unchecked((int)0xFF101216), unchecked((int)0xFF14161A)
            })
            : new GradientDrawable(GradientDrawable.Orientation.TopBottom, new int[]
            {
                unchecked((int)0xFFF7F6F2), unchecked((int)0xFFEFF2F6), unchecked((int)0xFFF4F1EA)
            });
        return new LayerDrawable(new Drawable[] { base_, new AmbientGlowDrawable() });
    }

    /// <summary>三向径向环境光晕（画布直绘 RadialGradient，圆心锚在左上/右上/底中）。</summary>
    private sealed class AmbientGlowDrawable : Drawable
    {
        public override void Draw(Canvas canvas)
        {
            var b = Bounds;
            float short_ = Math.Min(b.Width(), b.Height());
            Paint p = new() { AntiAlias = true };
            // (圆心x比例, 圆心y比例, 半径比例, 颜色)
            (float, float, float, int)[] glows =
            {
                (0.08f, 0.04f, 0.72f, unchecked((int)0x339EC5FF)),   // 左上冷蓝
                (0.94f, 0.06f, 0.66f, unchecked((int)0x2EFFD9A8)),   // 右上暖杏
                (0.50f, 1.02f, 0.78f, unchecked((int)0x29A8D8C0)),   // 底部青瓷绿
            };
            foreach (var (fx, fy, fr, argb) in glows)
            {
                float cx = b.Left + b.Width() * fx, cy = b.Top + b.Height() * fy, r = short_ * fr;
                using var shader = new RadialGradient(cx, cy, r, new int[] { argb, argb & 0x00FFFFFF }, null, Shader.TileMode.Clamp!);
                p.SetShader(shader);
                canvas.DrawCircle(cx, cy, r, p);
                p.SetShader(null!);
            }
        }
        public override void SetAlpha(int alpha) { }
        public override void SetColorFilter(ColorFilter? cf) { }
        public override int Opacity => (int)Android.Graphics.Format.Transparent;
    }

    /// <summary>玻璃卡片：半透白渐变 + 釉面顶光内圈 + 浮起投影（原型 .scard/.task/.folder 口径）；
    /// 深色主题=水墨玻璃（深底半透渐变+淡白包边）。</summary>
    public static Drawable GlassCard(Context c, float cornerDp = 14f)
    {
        var d = _dark
            ? new GradientDrawable(GradientDrawable.Orientation.TopBottom, new int[]
            {
                unchecked((int)0xB31E2126), unchecked((int)0x801E2126)
            })
            : new GradientDrawable(GradientDrawable.Orientation.TopBottom, new int[]
            {
                unchecked((int)0xCCFFFFFF), unchecked((int)0x94FFFFFF)
            });
        d.SetCornerRadius(Dp(c, cornerDp));
        d.SetStroke(Math.Max(1, (int)(UiScale.ScreenScale + 0.5f)),
            Col(_dark ? unchecked((int)0x26FFFFFF) : unchecked((int)0x80FFFFFF))); // 内圈亮边（釉面包边）
        return d;
    }

    /// <summary>玻璃胶囊按钮：白渐变 + 顶光（原型 .btn/.tbtn 口径）；深色主题=水墨玻璃胶囊。
    /// stroke 传 0=随主题取线色（历史调用全走默认，显式色仅破坏性朱红场景）。</summary>
    public static Drawable GlassPill(Context c, float cornerDp = 8f, int stroke = 0)
    {
        if (stroke == 0) stroke = Line;
        var d = _dark
            ? new GradientDrawable(GradientDrawable.Orientation.TopBottom, new int[]
            {
                unchecked((int)0xD91E2126), unchecked((int)0x8C1E2126)
            })
            : new GradientDrawable(GradientDrawable.Orientation.TopBottom, new int[]
            {
                unchecked((int)0xE0FFFFFF), unchecked((int)0x9EFFFFFF)
            });
        d.SetCornerRadius(Dp(c, cornerDp));
        d.SetStroke(Math.Max(1, (int)(UiScale.ScreenScale + 0.5f)), Col(stroke));
        return d;
    }

    /// <summary>主选胶囊：蓝渐变 + 釉光（原型 .btn.pri/.c.on 口径）。</summary>
    public static Drawable PrimaryPill(Context c, float cornerDp = 8f)
    {
        var d = new GradientDrawable(GradientDrawable.Orientation.TopBottom, new int[]
        {
            unchecked((int)0xFF2E82FF), unchecked((int)0xFF0A6CFF)
        });
        d.SetCornerRadius(Dp(c, cornerDp));
        return d;
    }

    /// <summary>录制进度胶囊：绿渐变（任务页双层进度条的录制层，2026-12-15 老板令；与录制中状态标同色系）。</summary>
    public static Drawable GreenPill(Context c, float cornerDp = 8f)
    {
        var d = new GradientDrawable(GradientDrawable.Orientation.TopBottom, new int[]
        {
            unchecked((int)0xFF3B9E4F), unchecked((int)0xFF2E7D32)
        });
        d.SetCornerRadius(Dp(c, cornerDp));
        return d;
    }

    /// <summary>玻璃顶栏：半透白（原型 .home-top/.phead/.menubar 口径）；深色主题=水墨半透深底。</summary>
    public static Drawable GlassBar(Context c)
    {
        var d = _dark
            ? new GradientDrawable(GradientDrawable.Orientation.TopBottom, new int[]
            {
                unchecked((int)0x991E2126), unchecked((int)0x8C181B20)
            })
            : new GradientDrawable(GradientDrawable.Orientation.TopBottom, new int[]
            {
                unchecked((int)0x9EFFFFFF), unchecked((int)0x8CFFFFFF)
            });
        return d;
    }

    /// <summary>卡片浮起投影（原型 8/24 投影口径）。</summary>
    public static void Elevate(View v, float dp = 8f) => v.Elevation = Dp(v.Context!, dp);

    /// <summary>按压涟漪：玻璃面加淡蓝涟漪（圆角矩形遮罩，界面打磨 2026-12-08）。</summary>
    public static Drawable Rippled(Context c, Drawable content, float cornerDp)
    {
        var mask = new GradientDrawable();
        mask.SetShape(ShapeType.Rectangle);
        mask.SetCornerRadius(Dp(c, cornerDp));
        mask.SetColor(Color.White);
        return new RippleDrawable(Android.Content.Res.ColorStateList.ValueOf(Col(unchecked((int)0x2E1A6CFF))), content, mask);
    }

    /// <summary>无底纹按压涟漪（列表行/入口：透明内容+圆角遮罩，按压才显）。</summary>
    public static Drawable RippleOnly(Context c, float cornerDp)
    {
        var content = new ColorDrawable(Color.Transparent);
        return Rippled(c, content, cornerDp);
    }
}

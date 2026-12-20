using System;
using System.Diagnostics;
using System.IO;
using TaoAura.Video;
using Xunit;

namespace TaoAura.Video.Tests;

/// <summary>
/// 着色器编译闸（2026-12-08 真机 P0 修后落闸）：vc30 真机实锤 stdEotf 标量/向量重载不匹配
/// 致 fragment 编译失败整线降级直出，而纯逻辑全测不编译 GLSL 完全漏检。
/// 本闸把 AuraShaders 全部拼接源逐个喂 glslangValidator 硬编译；校验器不在（非沙箱环境）则跳过。
/// OES 采样器（samplerExternalOES）桌面校验器不识别，按引擎口径（OES 版与 2D 版逐字一致仅采样器不同）
/// 文本替换为 sampler2D 后校验。
/// </summary>
public class AuraShaderCompileTests
{
    private static string? FindValidator()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':'))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var p = Path.Combine(dir, "glslangValidator");
            if (File.Exists(p) && !Directory.Exists(p)) return p;
        }
        return null;
    }

    private static void Validate(string validator, string name, string src, string stage)
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"aura_{name}.{stage}");
        // OES 采样器替换（引擎口径：OES 版与 2D 版逐字一致仅采样器不同）
        File.WriteAllText(tmp, src.Replace("samplerExternalOES", "sampler2D"));
        var psi = new ProcessStartInfo(validator, tmp)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        using var proc = Process.Start(psi)!;
        var err = proc.StandardError.ReadToEnd() + proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(15000);
        Assert.True(proc.ExitCode == 0,
            $"着色器 {name} 编译失败（真机将整线降级直出）：\n{err}");
        File.Delete(tmp);
    }

    [Fact]
    public void All_Shader_Sources_Compile()
    {
        var validator = FindValidator();
        if (validator == null)
        {
            // 沙箱外环境无校验器：跳过（本闸在沙箱全测必跑）
            return;
        }

        Validate(validator, "vertex", AuraShaders.VertexSrc, "vert");
        Validate(validator, "output_2d", AuraShaders.OutputFragSrc2D, "frag");
        Validate(validator, "output_oes", AuraShaders.OutputFragSrc, "frag");
        Validate(validator, "stats", AuraShaders.StatsFragSrc, "frag");
        Validate(validator, "copy", AuraShaders.CopyFragSrc, "frag");
    }
}

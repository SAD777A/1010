using System;
using System.IO;

namespace HMSync.Services;

// 8.0（Evercold）抢先体验地图：从跑分包提取的 4 张 ex6 场景，经 Penumbra 挂载后按过场舞台的 bg 替换方式加载。
// 纯逻辑，不依赖 Dalamud / Lumina，主插件与 xUnit 单测共用。
public static class EarlyAccessEx6
{
    public const string DefaultExportPath = @"C:\Users\SAD7\.gemini\antigravity\scratch\evercold-unpacker\ex6_hmap_export";
    public const string DefaultPmpPath = @"C:\Users\SAD7\.gemini\antigravity\scratch\evercold-unpacker\FFXIV-8.0-Evercold-ex6-Maps-v0.2.0.pmp";

    public sealed record Ex6ZoneSpec(
        string Name,
        string DisplayNameZh,
        string Bg,
        string AreaSummary,
        float SpawnX,
        float SpawnY,
        float SpawnZ,
        float Facing,
        byte DefaultWeather,
        byte[] NativeWeathers)
    {
        /// <summary>区域码，即 Bg 的最后一段（v7t1 / v7f1 / v7f3 / q7f2）。</summary>
        public string Code => Bg[(Bg.LastIndexOf('/') + 1)..];
    }

    // 天气列表来自各图 .lvb 实测，首项为默认天气。
    public static readonly Ex6ZoneSpec[] Zones =
    {
        new("8.0 New City (v7t1)", "8.0 新主城（v7t1）", "ex6/01_vsl_v7/twn/v7t1/level/v7t1",
            "8.0 新主城 · 2,523+ 资产 · 默认晴朗", 0.1f, 0.5f, 65.0f, 3.14f, 2,
            new byte[] { 2, 1, 3, 4, 59, 211, 222, 223, 230 }),
        new("8.0 Field 1 (v7f1)", "8.0 新野外 1（v7f1）", "ex6/01_vsl_v7/fld/v7f1/level/v7f1",
            "8.0 新野外 · 1,311+ 资产 · 默认晴朗", -59.6f, 1.5f, 326.5f, 0f, 2,
            new byte[] { 2, 1, 3, 4, 59, 211, 222, 223, 230 }),
        new("8.0 Volcanic Highlands (v7f3)", "8.0 火山高地（v7f3）", "ex6/01_vsl_v7/fld/v7f3/level/v7f3",
            "8.0 火山高地 · 1,712+ 资产 · 默认晴朗", 254.8f, 207.0f, 169.0f, 0f, 2,
            new byte[] { 2, 1, 3, 4, 59, 211, 223, 230 }),
        new("8.0 Frozen Snowfield (q7f2)", "8.0 极寒雪原（q7f2）", "ex6/02_qts_q7/fld/q7f2/level/q7f2",
            "8.0 极寒雪原 · 1,234+ 资产 · 默认小雪", -807.3f, 27.5f, 791.2f, 0f, 15,
            new byte[] { 15, 16, 1, 2, 3, 59, 212, 213, 214, 146 }),
    };

    /// <summary>是否为 ex6 舞台路径（忽略大小写，容忍前导 <c>/</c>、<c>bg/</c> 与反斜杠）。</summary>
    public static bool IsEx6StageBg(string? bg)
        => NormalizeStageBg(bg).StartsWith("ex6/", StringComparison.Ordinal);

    /// <summary>
    /// 把用户输入或旧格式路径规范化为 CreateScene 所需的舞台路径：小写、<c>/</c> 分隔，去掉前导 <c>/</c>、<c>bg/</c>
    /// 与尾随 <c>.lvb</c>、<c>/</c>。以 <c>/level</c> 结尾时按惯例补齐末尾区域码；裸区域码（v7t1 等）返回对应 Bg。
    /// </summary>
    public static string NormalizeStageBg(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var s = input.Trim().Replace('\\', '/').ToLowerInvariant();
        while (s.Contains("//", StringComparison.Ordinal)) s = s.Replace("//", "/", StringComparison.Ordinal);
        s = s.TrimStart('/');
        if (s.StartsWith("bg/", StringComparison.Ordinal)) s = s[3..];
        if (s.EndsWith(".lvb", StringComparison.Ordinal)) s = s[..^4];
        s = s.TrimEnd('/');
        if (s.Length == 0) return "";

        if (!s.Contains('/'))
        {
            foreach (var z in Zones)
                if (z.Code == s) return z.Bg;
            return s;
        }

        // ".../<code>/level" → ".../<code>/level/<code>"（舞台路径末尾必须带区域码）
        var segs = s.Split('/');
        if (segs.Length >= 2 && segs[^1] == "level" && segs[^2].Length > 0)
            s = s + "/" + segs[^2];
        return s;
    }

    /// <summary>Penumbra 需要重定向的 .lvb 游戏路径：<c>bg/&lt;stage&gt;.lvb</c>（小写）。</summary>
    public static string RequiredLvbGamePath(string stageBg) => "bg/" + NormalizeStageBg(stageBg) + ".lvb";

    public static Ex6ZoneSpec? FindByBg(string? bg)
    {
        var n = NormalizeStageBg(bg);
        if (n.Length == 0) return null;
        foreach (var z in Zones)
            if (z.Bg == n) return z;
        return null;
    }

    public static byte GetDefaultWeather(string? bg) => FindByBg(bg)?.DefaultWeather ?? 0;

    public static byte[] GetNativeWeathers(string? bg) => FindByBg(bg)?.NativeWeathers ?? Array.Empty<byte>();

    /// <summary>
    /// Penumbra ResolveDefaultPath 的返回值是否指向磁盘上真实存在的文件。未重定向时 Penumbra 原样返回游戏路径（相对路径），
    /// 判为未挂载。会先去掉 Penumbra 可能带的 <c>|标记|</c> 前缀。<paramref name="fileExists"/> 供单测替换。
    /// </summary>
    public static bool IsResolvedToExistingFile(string? resolvedPath, Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrWhiteSpace(resolvedPath)) return false;
        var p = resolvedPath.Trim();
        if (p.StartsWith('|'))
        {
            int close = p.IndexOf('|', 1);
            p = close > 0 ? p[(close + 1)..] : p.TrimStart('|');
        }
        if (p.Length == 0 || !Path.IsPathRooted(p)) return false;
        try { return (fileExists ?? File.Exists)(p); }
        catch { return false; }
    }
}

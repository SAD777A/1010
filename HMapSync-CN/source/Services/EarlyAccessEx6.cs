using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace HMSync.Services;

// 8.0（Evercold）抢先体验地图：从跑分包提取的 4 张 ex6 场景，由 Ex6ResourceRedirectService 读取磁盘散装文件，按过场舞台的 bg 替换方式加载。
// 纯逻辑，不依赖 Dalamud / Lumina，主插件与 xUnit 单测共用。
public static class EarlyAccessEx6
{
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

    /// <summary>舞台的 .lvb 游戏路径：<c>bg/&lt;stage&gt;.lvb</c>（小写）。</summary>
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

    // ── 散装资产的路径与重定向规则 ───────────────────────────────────────────────

    /// <summary>规范化游戏资源路径：去首尾空白、反斜杠转正斜杠、去前导斜杠、转小写。</summary>
    public static string NormalizeGamePath(string raw)
        => raw.Trim().Replace('\\', '/').TrimStart('/').ToLowerInvariant();

    /// <summary>
    /// 把用户给的目录解析为资产根目录（即 <c>bg/ex6</c> 的上一级）：目录本身含 <c>bg/ex6</c> 返回它，
    /// 其 <c>files</c> 子目录含 <c>bg/ex6</c> 返回 <c>files</c>，否则返回 null。容忍资源管理器「复制为路径」带的引号。
    /// </summary>
    public static string? ResolveAssetsRoot(string? inputPath)
    {
        var input = CleanDirectoryInput(inputPath);
        if (input.Length == 0) return null;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
            if (Directory.Exists(Path.Combine(full, "bg", "ex6"))) return full;
            var files = Path.Combine(full, "files");
            return Directory.Exists(Path.Combine(files, "bg", "ex6")) ? files : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 在 <paramref name="parentDir"/>、其 <c>files</c>、一级子目录及子目录的 <c>files</c> 中，找首个含任一 8.0 地图
    /// .lvb 的资产根目录（适配 Penumbra Mod 根目录下的合体包或解包文件夹）。找不到返回 null。
    /// </summary>
    public static string? FindAssetsRootUnderParent(string? parentDir)
    {
        var input = CleanDirectoryInput(parentDir);
        if (input.Length == 0) return null;
        try
        {
            var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(input));
            if (!Directory.Exists(parent)) return null;
            if (ProbeAssetsRoot(parent) is { } direct) return direct;

            var children = Directory.GetDirectories(parent);
            Array.Sort(children, StringComparer.OrdinalIgnoreCase);   // 多个候选时结果稳定
            foreach (var child in children)
                if (ProbeAssetsRoot(child) is { } found) return found;
        }
        catch { /* 目录不可读时按找不到处理 */ }
        return null;
    }

    private static string CleanDirectoryInput(string? input) => input?.Trim().Trim('"').Trim() ?? "";

    private static string? ProbeAssetsRoot(string dir)
    {
        if (HasAnyStageLvb(dir)) return dir;
        var files = Path.Combine(dir, "files");
        return HasAnyStageLvb(files) ? files : null;
    }

    private static bool HasAnyStageLvb(string root)
    {
        foreach (var z in Zones)
            if (File.Exists(Path.Combine(root, "bg", z.Bg + ".lvb"))) return true;
        return false;
    }

    /// <summary>
    /// 已规范化的游戏路径是否应改读散装文件。<c>bg/ex6/</c> 在 7.x 客户端里不存在，始终重定向；
    /// <c>bgcommon/</c> 与老地图共用，只在 8.0 地图内且开关打开时重定向。
    /// </summary>
    public static bool ShouldRedirect(string normalizedGamePath, bool inEx6Stage, bool redirectBgCommon)
    {
        if (normalizedGamePath.StartsWith("bg/ex6/", StringComparison.Ordinal)) return true;
        return inEx6Stage && redirectBgCommon && normalizedGamePath.StartsWith("bgcommon/", StringComparison.Ordinal);
    }

    /// <summary>游戏 SeFileDescriptor 里的路径缓冲固定为 260 字符，超长路径不能交给游戏。</summary>
    public static bool IsSafeWindowsPathLength(string? diskPath)
        => !string.IsNullOrEmpty(diskPath) && diskPath.Length < 256;

    // ── 资源哈希 ────────────────────────────────────────────────────────────────

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint c = i;
            for (int bit = 0; bit < 8; bit++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    // 与 Lumina.Misc.Crc32.Get 一致：IEEE 802.3 反射多项式，初值 0xFFFFFFFF，末尾不取反（单测逐一对照）。
    private static uint UpdateCrc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
            crc = CrcTable[(byte)(crc ^ b)] ^ (crc >> 8);
        return crc;
    }

    /// <summary>
    /// 游戏资源管理器使用的路径哈希。分段读取（<paramref name="segmentLength"/> 非 0）时，
    /// 哈希对象是 <c>路径.偏移.长度</c>（小写十六进制）。<paramref name="utf8LowerPath"/> 不含结尾的 NUL 字节。
    /// </summary>
    public static int ComputeResourceHash(ReadOnlySpan<byte> utf8LowerPath, uint segmentOffset, uint segmentLength)
    {
        uint crc = UpdateCrc(0xFFFFFFFFu, utf8LowerPath);
        if (segmentLength != 0)
        {
            var suffix = string.Create(CultureInfo.InvariantCulture, $".{segmentOffset:x}.{segmentLength:x}");
            crc = UpdateCrc(crc, Encoding.ASCII.GetBytes(suffix));
        }
        return unchecked((int)crc);
    }
}

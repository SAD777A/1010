using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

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

    // ── 8.0 BGM ────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Benchmark 的 8.0 曲子借用的客户端 BGM 路径（BenchmarkCutSceneTable 的 BGM 列：过场 00810~00840 → BGM 8~12），
    /// 以及角色创建曲（BGM 4）。资产包里放同名文件，只在 8.0 地图内改读，离开后恢复客户端原曲。
    /// </summary>
    public sealed record Ex6Track(uint BgmId, string GamePath, string TitleZh);

    /// <summary>音乐浏览器里列出 <see cref="Tracks"/> 的分类键（与地图分类同名，标签为「8.0 抢先」）。</summary>
    public const string BgmChip = "Evercold";

    public static readonly Ex6Track[] Tracks =
    {
        new(8, "music/ffxiv/bgm_field_gri_01.scd", "Benchmark 过场 1（benchm00810）"),
        new(9, "music/ffxiv/bgm_field_gri_02.scd", "Benchmark 过场 2（benchm00815）"),
        new(10, "music/ffxiv/bgm_field_gri_03.scd", "Benchmark 过场 3（benchm00820）"),
        new(11, "music/ffxiv/bgm_field_gri_04.scd", "Benchmark 过场 4（benchm00830）"),
        new(12, "music/ffxiv/bgm_field_gri_05.scd", "Benchmark 过场 5（benchm00840）"),
        new(4, "music/ffxiv/bgm_system_chara.scd", "Benchmark 角色创建"),
    };

    /// <summary>已规范化的游戏路径是否为 <see cref="Tracks"/> 中的 8.0 曲子。</summary>
    public static bool IsEx6MusicPath(string normalizedGamePath)
    {
        if (!normalizedGamePath.StartsWith("music/", StringComparison.Ordinal)) return false;
        foreach (var t in Tracks)
            if (t.GamePath == normalizedGamePath) return true;
        return false;
    }

    /// <summary>
    /// 已规范化的游戏路径是否应改读散装文件。<c>bg/ex6/</c> 在 7.x 客户端里不存在，始终重定向。
    /// <c>bgcommon/</c> 与老地图共用，只在 8.0 地图内重定向：客户端里没有的（<paramref name="missingFromGame"/>，
    /// 8.0 新增的环境、部件等）总是重定向，缺了它们游戏会崩溃；客户端已有的同名文件只在开关打开时替换。
    /// 8.0 曲子（<see cref="IsEx6MusicPath"/>）顶替的是客户端原曲，只在 8.0 地图内重定向，不受开关影响。
    /// </summary>
    public static bool ShouldRedirect(string normalizedGamePath, bool inEx6Stage, bool redirectBgCommon, bool missingFromGame = false)
    {
        if (normalizedGamePath.StartsWith("bg/ex6/", StringComparison.Ordinal)) return true;
        if (IsEx6MusicPath(normalizedGamePath)) return inEx6Stage;
        return inEx6Stage && (redirectBgCommon || missingFromGame)
            && normalizedGamePath.StartsWith("bgcommon/", StringComparison.Ordinal);
    }

    /// <summary>客户端自带的空草地分区（0 种草、0 个分区，124 字节），7.0 起国服 / 国际服都有。</summary>
    public const string EmptyGrassZoneGamePath = "bg/ex5/02_ykt_y6/dun/y6d1/grass/grass_zone_data.gzd";

    /// <summary>
    /// 资产包里缺的 <c>bg/ex6/</c> 文件改读哪个客户端游戏路径；不是 <c>bg/ex6/</c> 时返回 null。
    /// 7.x 客户端没有 ex6 的 SqPack，这类请求原样放行会去开 <c>sqpack/ex6/020601.win32.index</c>，失败即弹 20601 退出。
    /// 野外图的 <c>grass/grass_zone_data.gzd</c>（Evercold 只导出了草贴图）换成客户端的空分区（不长草）；
    /// 其余换到 ex5 下不存在的同名路径，游戏按普通的“文件不存在”处理，只是这一项加载失败。
    /// </summary>
    public static string? MissingFileSubstitute(string normalizedGamePath)
    {
        if (!normalizedGamePath.StartsWith("bg/ex6/", StringComparison.Ordinal)) return null;
        if (normalizedGamePath.EndsWith("/grass/grass_zone_data.gzd", StringComparison.Ordinal)) return EmptyGrassZoneGamePath;
        return "bg/ex5/" + normalizedGamePath["bg/ex6/".Length..];
    }

    /// <summary>
    /// 按游戏路径改写资源分类 ID 的扩展号（第 4 字节）与分块号（第 3 字节），读取时据此找 SqPack 文件。
    /// <c>bg/exN/</c> 的扩展号为 N，分块号取第三段开头的两位数字（如 <c>02_ykt_y6</c> → 2）；
    /// <c>bg/ffxiv/</c> 等其余路径扩展号为 0、分块号不变。只改路径不改分类时，读取仍按原 SqPack 找文件：
    /// v7f1（分块 1）的草地分区换成 <c>02_ykt_y6</c> 下的空分区后，若分块仍是 1 就会去 020501 里找而加载失败。
    /// </summary>
    public static uint WithExpansionOf(uint categoryId, string normalizedGamePath)
    {
        uint expansion = 0;
        uint chunk = (categoryId >> 16) & 0xFF;
        if (normalizedGamePath.Length > 6 && normalizedGamePath.StartsWith("bg/ex", StringComparison.Ordinal)
            && char.IsAsciiDigit(normalizedGamePath[5]) && normalizedGamePath[6] == '/')
        {
            expansion = (uint)(normalizedGamePath[5] - '0');
            if (normalizedGamePath.Length > 10 && char.IsAsciiDigit(normalizedGamePath[7]) && char.IsAsciiDigit(normalizedGamePath[8])
                && normalizedGamePath[9] == '_')
                chunk = (uint)((normalizedGamePath[7] - '0') * 10 + (normalizedGamePath[8] - '0'));
        }
        return (categoryId & 0x0000FFFFu) | (chunk << 16) | (expansion << 24);
    }

    /// <summary>
    /// 从 Penumbra Mod 描述（新格式 <c>meta.json</c> 的 DefaultData / Groups，旧格式 <c>default_mod.json</c> 与
    /// <c>group_*.json</c>）收集“游戏路径 → Mod 内相对路径”映射，所有分组选项都计入，后出现的覆盖先出现的。
    /// 只保留 <c>bg/ex6/</c>、<c>bgcommon/</c> 与 8.0 曲子（<see cref="Tracks"/>）。返回已规范化的游戏路径；一条映射都没有时返回空字典。
    /// </summary>
    public static Dictionary<string, string> CollectPenumbraFileMap(IEnumerable<string> jsonTexts)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var options = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
        foreach (var text in jsonTexts)
        {
            using var doc = JsonDocument.Parse(text, options);
            CollectFiles(doc.RootElement, map);
        }
        return map;
    }

    private static void CollectFiles(JsonElement node, Dictionary<string, string> map)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in node.EnumerateArray()) CollectFiles(item, map);
            return;
        }
        if (node.ValueKind != JsonValueKind.Object) return;

        foreach (var prop in node.EnumerateObject())
        {
            if (prop.NameEquals("Files") && prop.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var file in prop.Value.EnumerateObject())
                {
                    if (file.Value.ValueKind != JsonValueKind.String) continue;
                    var gamePath = NormalizeGamePath(file.Name);
                    if (!gamePath.StartsWith("bg/ex6/", StringComparison.Ordinal)
                        && !gamePath.StartsWith("bgcommon/", StringComparison.Ordinal)
                        && !IsEx6MusicPath(gamePath)) continue;
                    var relative = file.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(relative)) map[gamePath] = relative.Replace('\\', '/');
                }
            }
            else
            {
                CollectFiles(prop.Value, map);
            }
        }
    }

    /// <summary>Mod 根目录下的 Penumbra 描述文件：meta.json、default_mod.json、group_*.json（按文件名排序）。</summary>
    public static List<string> FindPenumbraDescriptorFiles(string modRoot)
    {
        var list = new List<string>();
        foreach (var name in new[] { "meta.json", "default_mod.json" })
        {
            var path = Path.Combine(modRoot, name);
            if (File.Exists(path)) list.Add(path);
        }
        var groups = Directory.GetFiles(modRoot, "group_*.json");
        Array.Sort(groups, StringComparer.OrdinalIgnoreCase);
        list.AddRange(groups);
        return list;
    }

    // ── Benchmark SqPack ────────────────────────────────────────────────────────

    /// <summary>
    /// 把用户给的 Benchmark 位置解析为其 <c>game/sqpack</c> 目录。可以是安装目录、<c>game</c>、<c>sqpack</c>、
    /// <c>sqpack/ffxiv</c> 或 exe 本身。要求带 <c>ex6</c> 子目录，避免误把 7.x 客户端的同名原曲当成 8.0 曲子。
    /// </summary>
    public static string? ResolveBenchmarkSqpack(string? inputPath)
    {
        if (string.IsNullOrWhiteSpace(inputPath)) return null;
        var path = inputPath.Trim().Trim('"').TrimEnd('\\', '/');
        if (path.Length == 0) return null;
        try
        {
            var dir = File.Exists(path) ? Path.GetDirectoryName(path) : path;
            if (string.IsNullOrEmpty(dir)) return null;
            var candidates = new[]
            {
                dir, Path.Combine(dir, "sqpack"), Path.Combine(dir, "game", "sqpack"), Path.GetDirectoryName(dir) ?? "",
            };
            foreach (var c in candidates)
            {
                if (c.Length == 0) continue;
                if (File.Exists(Path.Combine(c, "ffxiv", "0c0000.win32.index2")) && Directory.Exists(Path.Combine(c, "ex6")))
                    return Path.GetFullPath(c);
            }
        }
        catch (Exception) { }   // 非法路径字符、无权限等，按“未找到”处理
        return null;
    }

    /// <summary>
    /// 在 <paramref name="searchRoots"/> 下按层（最多 <paramref name="maxDepth"/> 层、共 <paramref name="maxDirectories"/> 个目录）
    /// 找 Benchmark，返回第一个解析出的 sqpack 目录。跳过系统目录与隐藏目录，读不了的目录直接忽略。
    /// </summary>
    public static string? FindBenchmarkSqpack(IEnumerable<string> searchRoots, int maxDepth = 3, int maxDirectories = 20000)
    {
        var queue = new Queue<(string Dir, int Depth)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in searchRoots)
            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root) && seen.Add(Path.GetFullPath(root)))
                queue.Enqueue((Path.GetFullPath(root), 0));

        int visited = 0;
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System };
        while (queue.Count > 0 && visited < maxDirectories)
        {
            var (dir, depth) = queue.Dequeue();
            visited++;
            if (ResolveBenchmarkSqpack(dir) is { } found) return found;
            if (depth >= maxDepth) continue;
            IEnumerable<string> children;
            try { children = new List<string>(Directory.EnumerateDirectories(dir, "*", options)); }
            catch (Exception) { continue; }
            foreach (var child in children)
            {
                var name = Path.GetFileName(child);
                if (SkippedSearchFolders.Contains(name) || !seen.Add(child)) continue;
                queue.Enqueue((child, depth + 1));
            }
        }
        return null;
    }

    private static readonly HashSet<string> SkippedSearchFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "$Recycle.Bin", "System Volume Information", "ProgramData", "Recovery", "PerfLogs",
        "node_modules", ".git", "AppData", "WinSxS", "sqpack",
    };

    /// <summary>
    /// 把单声音 SCD 的声音条目音量（混音系数，位于条目 +8 的 float）乘以 <paramref name="gain"/>，结果限制在 0~8，
    /// 原地修改并返回是否改动。只处理 <c>offsets 头 +0x20</c> 处恰好一个条目指针、原音量在 (0, 4] 的文件，其余原样不动。
    /// 8.0 曲子的音频块按文件绝对偏移加扰，改头部这 4 字节不影响音频数据。
    /// </summary>
    public static bool ScaleScdVolume(byte[] scd, float gain)
    {
        if (scd.Length < 0x40 || gain <= 0f || float.IsNaN(gain) || Math.Abs(gain - 1f) < 0.001f) return false;
        if (!scd.AsSpan(0, 8).SequenceEqual("SEDBSSCF"u8)) return false;
        int offsetsHeader = BitConverter.ToUInt16(scd, 0x0E);
        if (offsetsHeader + 0x24 > scd.Length || BitConverter.ToUInt16(scd, offsetsHeader) != 1) return false;
        int entry = BitConverter.ToInt32(scd, offsetsHeader + 0x20);
        if (entry <= 0 || entry + 12 > scd.Length) return false;
        float volume = BitConverter.ToSingle(scd, entry + 8);
        if (!(volume > 0f && volume <= 4f)) return false;
        var scaled = Math.Clamp(volume * gain, 0f, 8f);
        BitConverter.TryWriteBytes(scd.AsSpan(entry + 8, 4), scaled);
        return true;
    }

    // ── LGB 实例过滤 ────────────────────────────────────────────────────────────

    /// <summary>LGB 实例类型：事件 NPC（基础 ID 指向 ENpcBase）。</summary>
    public const int LgbEventNpc = 8;
    /// <summary>LGB 实例类型：事件物体（基础 ID 指向 EObj）。</summary>
    public const int LgbEventObject = 45;

    /// <summary>
    /// 从 LGB 的各图层实例列表里去掉基础 ID 在当前客户端表里不存在的事件 NPC / 事件物体，原地修改，返回去掉的个数。
    /// 有的资产包带回了 8.0 新增的 NPC（ENpcBase 1060149 起），7.x 客户端没有这些行，NPC 进入生成范围时
    /// StandObjectManager 读到空行即崩溃。只改图层的实例偏移表与数量，实例数据原样留在文件里；结构不符时不做任何修改。
    /// </summary>
    public static int StripMissingLgbInstances(byte[] lgb, Func<int, uint, bool> rowExists)
    {
        // 文件头 LGB1(4) + 大小(4) + 块数(4)，随后 LGP1 块头(8)，块内：组 ID、名称偏移、图层表偏移、图层数。
        if (lgb.Length < 0x24 || !lgb.AsSpan(0, 4).SequenceEqual("LGB1"u8) || !lgb.AsSpan(12, 4).SequenceEqual("LGP1"u8)) return 0;
        const int chunk = 20;
        int layersOffset = BitConverter.ToInt32(lgb, chunk + 8);
        int layerCount = BitConverter.ToInt32(lgb, chunk + 12);
        long layerTable = chunk + (long)layersOffset;
        if (layerCount < 0 || layerTable < 0 || layerTable + layerCount * 4L > lgb.Length) return 0;

        // 先只读检查并记下要改的图层，全部合法后再写回，避免改到一半。
        var edits = new List<(int CountAt, long Table, List<int> Kept)>();
        int removed = 0;
        for (int i = 0; i < layerCount; i++)
        {
            long layer = layerTable + BitConverter.ToInt32(lgb, (int)(layerTable + i * 4));
            if (layer < 0 || layer + 0x10 > lgb.Length) return 0;
            int instancesOffset = BitConverter.ToInt32(lgb, (int)layer + 8);
            int instanceCount = BitConverter.ToInt32(lgb, (int)layer + 12);
            long table = layer + instancesOffset;
            if (instanceCount < 0 || table < 0 || table + instanceCount * 4L > lgb.Length) return 0;

            List<int>? kept = null;
            for (int j = 0; j < instanceCount; j++)
            {
                int relative = BitConverter.ToInt32(lgb, (int)(table + j * 4));
                long instance = table + relative;
                if (instance < 0 || instance + 0x34 > lgb.Length) return 0;
                int type = BitConverter.ToInt32(lgb, (int)instance);
                bool drop = (type == LgbEventNpc || type == LgbEventObject)
                            && !rowExists(type, BitConverter.ToUInt32(lgb, (int)instance + 0x30));
                if (drop && kept == null)
                {
                    kept = new List<int>(instanceCount);
                    for (int k = 0; k < j; k++) kept.Add(BitConverter.ToInt32(lgb, (int)(table + k * 4)));
                }
                if (drop) removed++;
                else kept?.Add(relative);
            }
            if (kept != null) edits.Add(((int)layer + 12, table, kept));
        }

        foreach (var (countAt, table, kept) in edits)
        {
            for (int k = 0; k < kept.Count; k++)
                BitConverter.TryWriteBytes(lgb.AsSpan((int)(table + k * 4), 4), kept[k]);
            BitConverter.TryWriteBytes(lgb.AsSpan(countAt, 4), kept.Count);
        }
        return removed;
    }

    private static readonly Dictionary<string, byte> SqPackCategories = new(StringComparer.Ordinal)
    {
        ["common"] = 0x00, ["bgcommon"] = 0x01, ["bg"] = 0x02, ["cut"] = 0x03, ["chara"] = 0x04, ["shader"] = 0x05,
        ["ui"] = 0x06, ["sound"] = 0x07, ["vfx"] = 0x08, ["exd"] = 0x0A, ["game_script"] = 0x0B, ["music"] = 0x0C,
    };

    /// <summary>
    /// 已规范化游戏路径所在的 SqPack 文件（相对 sqpack 目录、不带 .index2/.datN），如
    /// <c>music/ex2/x.scd</c> → <c>ex2/0c0200.win32</c>。只处理第 0 分块，未知分类返回 null。
    /// </summary>
    public static string? SqPackFileStem(string normalizedGamePath)
    {
        var parts = normalizedGamePath.Split('/');
        if (parts.Length < 2 || !SqPackCategories.TryGetValue(parts[0], out var category)) return null;
        int expansion = 0;
        if (parts.Length > 2 && parts[1].Length > 2 && parts[1].StartsWith("ex", StringComparison.Ordinal)
            && int.TryParse(parts[1].AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var ex) && ex is > 0 and < 100)
            expansion = ex;
        var folder = expansion == 0 ? "ffxiv" : "ex" + expansion.ToString(CultureInfo.InvariantCulture);
        return folder + "/" + string.Create(CultureInfo.InvariantCulture, $"{category:x2}{expansion:x2}00") + ".win32";
    }

    /// <summary>index2 用的整路径哈希（与 <see cref="ComputeResourceHash"/> 同一算法，不带分段后缀）。</summary>
    public static uint ComputeIndex2Hash(string normalizedGamePath)
        => UpdateCrc(0xFFFFFFFFu, Encoding.UTF8.GetBytes(normalizedGamePath));

    /// <summary>在 index2 文件内容里查路径哈希，命中时给出 dat 编号与文件在 dat 内的偏移。</summary>
    public static bool TryFindIndex2Entry(ReadOnlySpan<byte> index2, uint hash, out int datId, out long offset)
    {
        datId = 0;
        offset = 0;
        if (index2.Length < 0x10) return false;
        int headerSize = BitConverter.ToInt32(index2[0x0C..]);
        if (headerSize < 0x10 || headerSize + 0x10 > index2.Length) return false;
        uint dataOffset = BitConverter.ToUInt32(index2[(headerSize + 8)..]);
        uint dataSize = BitConverter.ToUInt32(index2[(headerSize + 12)..]);
        if (dataOffset > (uint)index2.Length || dataSize > (uint)index2.Length - dataOffset) return false;
        for (uint at = dataOffset; at + 8 <= dataOffset + dataSize; at += 8)
        {
            if (BitConverter.ToUInt32(index2[(int)at..]) != hash) continue;
            uint value = BitConverter.ToUInt32(index2[(int)(at + 4)..]);
            datId = (int)((value >> 1) & 7);
            offset = (long)(value & ~0xFu) * 8;
            return true;
        }
        return false;
    }

    private const int SqPackStandardFile = 2;
    private const int SqPackUncompressedBlock = 32000;
    private const int MaxSqPackFileBytes = 64 << 20;

    /// <summary>从 dat 流的 <paramref name="offset"/> 处读出一个标准类型（type 2，音效、表格等）文件并解压；格式不符返回 null。</summary>
    public static byte[]? ReadStandardFile(Stream dat, long offset)
    {
        var reader = new BinaryReader(dat, Encoding.UTF8, leaveOpen: true);
        dat.Position = offset;
        int headerSize = reader.ReadInt32();
        int type = reader.ReadInt32();
        int rawSize = reader.ReadInt32();
        dat.Position = offset + 0x14;
        int blockCount = reader.ReadInt32();
        if (type != SqPackStandardFile || rawSize < 0 || rawSize > MaxSqPackFileBytes || blockCount < 0
            || blockCount > MaxSqPackFileBytes / 1024 || headerSize < 0x18 + blockCount * 8)
            return null;

        var blockOffsets = new uint[blockCount];
        for (int i = 0; i < blockCount; i++)
        {
            blockOffsets[i] = reader.ReadUInt32();
            reader.ReadUInt32();   // 压缩后 / 解压后大小，块头里还有一份
        }

        var output = new MemoryStream(rawSize);
        foreach (var blockOffset in blockOffsets)
        {
            dat.Position = offset + headerSize + blockOffset;
            reader.ReadInt32();   // 块头大小
            reader.ReadInt32();   // 版本
            int compressed = reader.ReadInt32();
            int decompressed = reader.ReadInt32();
            if (decompressed < 0 || output.Length + decompressed > rawSize) return null;
            if (compressed == SqPackUncompressedBlock)
            {
                var raw = reader.ReadBytes(decompressed);
                if (raw.Length != decompressed) return null;
                output.Write(raw);
            }
            else
            {
                if (compressed < 0 || compressed > MaxSqPackFileBytes) return null;
                using var deflate = new DeflateStream(new MemoryStream(reader.ReadBytes(compressed)), CompressionMode.Decompress);
                long before = output.Length;
                deflate.CopyTo(output);
                if (output.Length - before != decompressed) return null;
            }
        }
        return output.Length == rawSize ? output.ToArray() : null;
    }

    /// <summary>从 sqpack 目录读出一个标准类型文件；文件不在包内或格式不符返回 null，IO 异常照常抛出。</summary>
    public static byte[]? ReadSqPackFile(string sqpackDir, string normalizedGamePath)
    {
        var stem = SqPackFileStem(normalizedGamePath);
        if (stem == null) return null;
        var indexPath = Path.Combine(sqpackDir, stem + ".index2");
        if (!File.Exists(indexPath)) return null;
        if (!TryFindIndex2Entry(File.ReadAllBytes(indexPath), ComputeIndex2Hash(normalizedGamePath), out var datId, out var offset))
            return null;
        var datPath = Path.Combine(sqpackDir, stem + ".dat" + datId.ToString(CultureInfo.InvariantCulture));
        if (!File.Exists(datPath)) return null;
        using var dat = File.OpenRead(datPath);
        return offset < dat.Length ? ReadStandardFile(dat, offset) : null;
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

    /// <summary>
    /// 游戏 CheckFileState 使用的 CRC64：高 32 位是最后一个 / 之前部分的 CRC32，低 32 位是文件名的 CRC32。
    /// <paramref name="utf8LowerPath"/> 须为小写、/ 分隔，不含结尾的 NUL 字节。
    /// </summary>
    public static ulong ComputeFileCrc64(ReadOnlySpan<byte> utf8LowerPath)
    {
        if (utf8LowerPath.IsEmpty) return 0;
        int slash = utf8LowerPath.LastIndexOf((byte)'/');
        if (slash < 0) return UpdateCrc(0xFFFFFFFFu, utf8LowerPath);
        ulong folder = UpdateCrc(0xFFFFFFFFu, utf8LowerPath[..slash]);
        ulong file = UpdateCrc(0xFFFFFFFFu, utf8LowerPath[(slash + 1)..]);
        return (folder << 32) | file;
    }
}

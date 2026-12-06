using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace HMSync.Services;

/// <summary>
/// 拍照收藏夹的纯逻辑：分享码编解码（JSON → GZip → Base64，前缀 HMS1:）、导入清洗、筛选排序与去重合并。
/// 不依赖 Dalamud / Lumina / unsafe，测试项目直接链接本文件编译。
/// </summary>
public static class PhotoBookmarkCodec
{
    public const string SharePrefix = "HMS1:";
    public const string DefaultTag = "默认收藏";
    public const string AllTag = "全部";
    public const string UnnamedScene = "未命名场景";
    public static readonly string[] DefaultTags = ["绝本圣地", "夜景室内", "过场舞台", "自然风光", "暗黑氛围", "日常打卡"];

    public const int MaxNameLength = 64;
    public const int MaxTagLength = 24;
    public const int MaxNoteLength = 200;
    public const int MaxCodeLength = 128_000;          // 解码前的分享码字符上限
    public const int MaxDecompressedBytes = 512_000;   // 解压后 JSON 字节上限（防 gzip 炸弹）
    public const int MaxItemsPerCode = 500;
    private const int MaxListItems = 1024;              // 单条收藏里机关/节日/图层列表的上限
    private const int MaxStageBgLength = 260;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // 中文按原样写出，不转成 \uXXXX，分享码更短。
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // 只省略 null：bool 默认值不能省，否则 ApplyPosition=false 读回来会变成属性初始值 true。
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>把收藏集合编码为分享码。编码前先复制并清洗，无效项不会进入分享码，原集合不受影响。</summary>
    public static string EncodeShareCode(IReadOnlyList<PhotoBookmark> items)
    {
        var clean = new List<PhotoBookmark>(items.Count);
        foreach (var bm in items)
        {
            if (bm == null) continue;
            var copy = Clone(bm);
            if (Sanitize(copy)) clean.Add(copy);
        }

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(clean, JsonOptions);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            gz.Write(json, 0, json.Length);
        return SharePrefix + Convert.ToBase64String(ms.ToArray());
    }

    /// <summary>解码分享码。逐条清洗，丢弃无效项；一条有效项都没有时返回 false，并在 error 里给出中文原因。</summary>
    public static bool TryDecodeShareCode(string? raw, out List<PhotoBookmark> items, out string error)
    {
        items = new List<PhotoBookmark>();
        error = "";

        var code = (raw ?? "").Trim();
        if (code.Length == 0) { error = "剪贴板为空。"; return false; }
        if (code.Length > MaxCodeLength) { error = "分享码过长。"; return false; }
        if (!code.StartsWith(SharePrefix, StringComparison.Ordinal)) { error = "不是 HMS1 分享码。"; return false; }

        // 从聊天框或网页复制时可能夹带换行和空格，Base64 部分去掉所有空白再解码。
        var b64 = new StringBuilder(code.Length - SharePrefix.Length);
        for (int i = SharePrefix.Length; i < code.Length; i++)
            if (!char.IsWhiteSpace(code[i])) b64.Append(code[i]);
        if (b64.Length == 0) { error = "分享码内容为空。"; return false; }

        byte[] compressed;
        try { compressed = Convert.FromBase64String(b64.ToString()); }
        catch (FormatException) { error = "分享码已损坏（Base64 无效）。"; return false; }

        byte[] json;
        try
        {
            if (!TryDecompress(compressed, out json)) { error = "分享码内容过大。"; return false; }
        }
        catch (InvalidDataException) { error = "分享码已损坏（无法解压）。"; return false; }

        List<PhotoBookmark?>? parsed;
        try { parsed = JsonSerializer.Deserialize<List<PhotoBookmark?>>(json, JsonOptions); }
        catch (JsonException) { error = "分享码已损坏（内容无法解析）。"; return false; }
        catch (NotSupportedException) { error = "分享码已损坏（内容无法解析）。"; return false; }

        if (parsed == null || parsed.Count == 0) { error = "分享码里没有收藏场景。"; return false; }
        if (parsed.Count > MaxItemsPerCode) { error = "分享码里的收藏数量超过上限 " + MaxItemsPerCode + "。"; return false; }

        foreach (var bm in parsed)
            if (bm != null && Sanitize(bm)) items.Add(bm);

        if (items.Count == 0) { error = "分享码里没有有效的收藏场景。"; return false; }
        return true;
    }

    /// <summary>
    /// 规范化一条收藏，返回是否有效。无地图也无过场舞台的条目无效；名称/标签/备注补默认并截断；坐标不合法时清空并关闭机位还原；
    /// 时间夹紧到合法范围；缺失 Id 时生成新 Id。
    /// </summary>
    public static bool Sanitize(PhotoBookmark bm)
    {
        bm.StageBg = string.IsNullOrWhiteSpace(bm.StageBg) ? null : Truncate(bm.StageBg.Trim(), MaxStageBgLength);
        if (bm.TerritoryId == 0 && bm.StageBg == null) return false;

        bm.ZoneDisplayName = (bm.ZoneDisplayName ?? "").Trim();
        var name = (bm.Name ?? "").Trim();
        if (name.Length == 0) name = bm.ZoneDisplayName.Length > 0 ? bm.ZoneDisplayName : UnnamedScene;
        bm.Name = Truncate(name, MaxNameLength);

        var tag = (bm.Tag ?? "").Trim();
        bm.Tag = Truncate(tag.Length == 0 ? DefaultTag : tag, MaxTagLength);
        bm.Note = Truncate((bm.Note ?? "").Trim(), MaxNoteLength);

        if (bm.Position != null && (bm.Position.Length < 3 || bm.Position.Any(v => !float.IsFinite(v))))
        {
            bm.Position = null;
            bm.ApplyPosition = false;
        }
        if (bm.Position == null) bm.ApplyPosition = false;
        else if (bm.Position.Length > 4) bm.Position = bm.Position[..4];

        if (bm.EorzeaHour > 23) bm.EorzeaHour = 23;
        if (bm.EorzeaMinute > 59) bm.EorzeaMinute = 59;

        bm.Effects = CapList(bm.Effects?.Where(e => e != null).ToList());
        bm.Festivals = CapList(bm.Festivals?.Where(f => f != null).ToList());
        bm.HiddenLayers = CapList(bm.HiddenLayers);
        bm.ShownSlotObjects = CapList(bm.ShownSlotObjects);

        if (string.IsNullOrWhiteSpace(bm.Id) || bm.Id.Length > 32) bm.Id = NewId();
        if (bm.CreatedAtUnix < 0) bm.CreatedAtUnix = 0;
        if (bm.UpdatedAtUnix < 0) bm.UpdatedAtUnix = 0;
        return true;
    }

    /// <summary>
    /// 按标签、置顶和关键词筛选，再排序：置顶优先，其次按更新时间、创建时间降序。
    /// activeTag 为空或“全部”时不筛标签；关键词不区分大小写，匹配名称、地图名、标签、备注、地图 ID 和过场舞台。
    /// </summary>
    public static List<PhotoBookmark> FilterAndSort(IReadOnlyList<PhotoBookmark> all, string? search, string? activeTag, bool onlyPinned)
    {
        var q = (search ?? "").Trim();
        bool tagFilter = !string.IsNullOrEmpty(activeTag) && activeTag != AllTag;

        bool Has(string? s) => !string.IsNullOrEmpty(s) && s.Contains(q, StringComparison.OrdinalIgnoreCase);

        return all
            .Where(b => b != null)
            .Where(b => !tagFilter || b.Tag == activeTag)
            .Where(b => !onlyPinned || b.Pinned)
            .Where(b => q.Length == 0 || Has(b.Name) || Has(b.ZoneDisplayName) || Has(b.Tag) || Has(b.Note)
                        || Has(b.TerritoryId.ToString()) || Has(b.StageBg))
            .OrderByDescending(b => b.Pinned)
            .ThenByDescending(b => b.UpdatedAtUnix)
            .ThenByDescending(b => b.CreatedAtUnix)
            .ToList();
    }

    /// <summary>
    /// 把导入的收藏合并进 target：按 (名称, 地图 ID, 过场舞台, 布局版本) 判重，已存在的跳过；
    /// 新条目分配全新 Id，按导入顺序插到列表头部。返回新增条数。
    /// </summary>
    public static int MergeImported(List<PhotoBookmark> target, IReadOnlyList<PhotoBookmark> incoming)
    {
        var seen = new HashSet<(string, uint, string, uint)>(target.Where(b => b != null).Select(Identity));
        int added = 0;
        foreach (var bm in incoming)
        {
            if (bm == null || !seen.Add(Identity(bm))) continue;
            bm.Id = NewId();
            target.Insert(added, bm);
            added++;
        }
        return added;
    }

    /// <summary>收集已有标签（去重，保持首次出现顺序）。</summary>
    public static List<string> DistinctTags(IReadOnlyList<PhotoBookmark> all)
    {
        var tags = new List<string>();
        foreach (var b in all)
            if (b != null && !string.IsNullOrEmpty(b.Tag) && !tags.Contains(b.Tag)) tags.Add(b.Tag);
        return tags;
    }

    public static string NewId() => Guid.NewGuid().ToString("N")[..10];

    private static (string, uint, string, uint) Identity(PhotoBookmark b) => (b.Name ?? "", b.TerritoryId, b.StageBg ?? "", b.LayoutKey);

    private static PhotoBookmark Clone(PhotoBookmark bm) =>
        JsonSerializer.Deserialize<PhotoBookmark>(JsonSerializer.SerializeToUtf8Bytes(bm, JsonOptions), JsonOptions)!;

    private static List<T> CapList<T>(List<T>? list)
    {
        if (list == null) return new List<T>();
        if (list.Count > MaxListItems) list.RemoveRange(MaxListItems, list.Count - MaxListItems);
        return list;
    }

    // 截断时不把代理对拆成半个字符。
    private static string Truncate(string s, int max)
    {
        if (s.Length <= max) return s;
        int cut = max;
        if (char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut];
    }

    private static bool TryDecompress(byte[] compressed, out byte[] result)
    {
        using var input = new MemoryStream(compressed);
        using var gz = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = gz.Read(buf, 0, buf.Length)) > 0)
        {
            if (output.Length + n > MaxDecompressedBytes) { result = Array.Empty<byte>(); return false; }
            output.Write(buf, 0, n);
        }
        result = output.ToArray();
        return true;
    }
}

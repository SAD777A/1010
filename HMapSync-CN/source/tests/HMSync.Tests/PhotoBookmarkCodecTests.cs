using System.IO.Compression;
using System.Text;
using HMSync.Services;
using Xunit;

namespace HMSync.Tests;

public class PhotoBookmarkCodecTests
{
    private static PhotoBookmark Zone(string name, uint tt, long updated = 0, bool pinned = false, string tag = "默认收藏") => new()
    {
        Name = name,
        TerritoryId = tt,
        Tag = tag,
        Pinned = pinned,
        UpdatedAtUnix = updated,
        CreatedAtUnix = updated,
        Position = new[] { 1f, 2f, 3f },
    };

    private static PhotoBookmark FullStage() => new()
    {
        Id = "abc123def0",
        Name = "光暗未来 P5 · 极光",
        Tag = "绝本圣地",
        Note = "黄昏时分拍剪影，记得关 NPC",
        Pinned = true,
        CreatedAtUnix = 1_700_000_000,
        UpdatedAtUnix = 1_700_000_500,
        TerritoryId = 1238,
        StageBg = "ex5/02_ykt_y6/evt/y6e1/level/y6e1#3346",
        DressingRow = 3346,
        LayoutKey = 257010,
        ZoneDisplayName = "光暗未来绝境战",
        ApplyPosition = true,
        Position = new[] { 100.25f, -0.5f, 99.75f, 1.5708f },
        ApplyWeather = true,
        WeatherId = 149,
        WeatherDonor = 129,
        WeatherNative = false,
        ApplyTime = true,
        TimeFrozen = true,
        EorzeaHour = 18,
        EorzeaMinute = 30,
        ApplyAtmosphere = true,
        BgmId = 855,
        StageLightsOut = true,
        HideVfx = true,
        RemoveNpcs = true,
        HideQuestSigns = true,
        ApplyMapEffects = true,
        Effects = { new MapPhaseEffect { Slot = 1, State = 2 }, new MapPhaseEffect { Slot = 4, State = 32 } },
        Festivals = { new MapPhaseFestival { Id = 101, Phase = 2 } },
        HiddenLayers = { 7001, 7002, 7003 },
        ShownSlotObjects = { 1, 4 },
    };

    private static string ShareCodeFromJson(string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) gz.Write(bytes, 0, bytes.Length);
        return PhotoBookmarkCodec.SharePrefix + Convert.ToBase64String(ms.ToArray());
    }

    // ── 1. 往返保真 ─────────────────────────────────────────────────────────────

    [Fact]
    public void RoundTrip_Single_PreservesEveryField()
    {
        var src = FullStage();
        var code = PhotoBookmarkCodec.EncodeShareCode(new[] { src });

        Assert.StartsWith("HMS1:", code);
        Assert.True(PhotoBookmarkCodec.TryDecodeShareCode(code, out var items, out var err), err);
        var bm = Assert.Single(items);

        Assert.Equal(src.Id, bm.Id);
        Assert.Equal(src.Name, bm.Name);
        Assert.Equal(src.Tag, bm.Tag);
        Assert.Equal(src.Note, bm.Note);
        Assert.True(bm.Pinned);
        Assert.Equal(src.CreatedAtUnix, bm.CreatedAtUnix);
        Assert.Equal(src.UpdatedAtUnix, bm.UpdatedAtUnix);
        Assert.Equal(src.TerritoryId, bm.TerritoryId);
        Assert.Equal(src.StageBg, bm.StageBg);
        Assert.Equal(src.DressingRow, bm.DressingRow);
        Assert.Equal(src.LayoutKey, bm.LayoutKey);
        Assert.Equal(src.ZoneDisplayName, bm.ZoneDisplayName);
        Assert.True(bm.ApplyPosition);
        Assert.Equal(src.Position, bm.Position);
        Assert.Equal(src.WeatherId, bm.WeatherId);
        Assert.Equal(src.WeatherDonor, bm.WeatherDonor);
        Assert.False(bm.WeatherNative);
        Assert.True(bm.TimeFrozen);
        Assert.Equal(18, bm.EorzeaHour);
        Assert.Equal(30, bm.EorzeaMinute);
        Assert.True(bm.ApplyAtmosphere);
        Assert.Equal(855u, bm.BgmId);
        Assert.True(bm.StageLightsOut && bm.HideVfx && bm.RemoveNpcs && bm.HideQuestSigns);
        Assert.True(bm.ApplyMapEffects);
        Assert.Equal(new[] { (1, 2), (4, 32) }, bm.Effects.Select(e => ((int)e.Slot, (int)e.State)));
        Assert.Equal(new[] { (101, 2) }, bm.Festivals.Select(f => ((int)f.Id, (int)f.Phase)));
        Assert.Equal(new uint[] { 7001, 7002, 7003 }, bm.HiddenLayers);
        Assert.Equal(new ushort[] { 1, 4 }, bm.ShownSlotObjects);
    }

    [Fact]
    public void RoundTrip_FalseFlags_AreNotResetToDefaults()
    {
        // ApplyPosition / ApplyWeather / ApplyTime 的属性初始值是 true，序列化必须保留显式的 false。
        var src = Zone("室内夜景", 177);
        src.ApplyWeather = false;
        src.ApplyTime = false;
        src.WeatherNative = true;

        Assert.True(PhotoBookmarkCodec.TryDecodeShareCode(PhotoBookmarkCodec.EncodeShareCode(new[] { src }), out var items, out _));
        var bm = Assert.Single(items);
        Assert.False(bm.ApplyWeather);
        Assert.False(bm.ApplyTime);
        Assert.True(bm.WeatherNative);
        Assert.Null(bm.StageBg);
    }

    [Fact]
    public void RoundTrip_Multiple_KeepsOrderAndChineseText()
    {
        var list = new[] { Zone("利姆萨·罗敏萨", 128), FullStage(), Zone("Ul'dah Night", 130) };
        Assert.True(PhotoBookmarkCodec.TryDecodeShareCode(PhotoBookmarkCodec.EncodeShareCode(list), out var items, out _));
        Assert.Equal(new[] { "利姆萨·罗敏萨", "光暗未来 P5 · 极光", "Ul'dah Night" }, items.Select(b => b.Name));
    }

    [Fact]
    public void Encode_DropsInvalidItems_AndLeavesSourceUntouched()
    {
        var bad = new PhotoBookmark { Name = "  ", TerritoryId = 0, StageBg = null };
        var good = Zone("", 132);
        good.ZoneDisplayName = "格里达尼亚新街";

        var code = PhotoBookmarkCodec.EncodeShareCode(new[] { bad, good });
        Assert.True(PhotoBookmarkCodec.TryDecodeShareCode(code, out var items, out _));
        Assert.Equal("格里达尼亚新街", Assert.Single(items).Name);
        Assert.Equal("", good.Name);   // 编码时清洗的是副本
    }

    [Fact]
    public void Decode_ToleratesWhitespaceInsideCode()
    {
        var code = PhotoBookmarkCodec.EncodeShareCode(new[] { Zone("海都", 128) });
        var spaced = "  " + code.Insert(12, "\r\n ").Insert(30, " ") + "\n";
        Assert.True(PhotoBookmarkCodec.TryDecodeShareCode(spaced, out var items, out _));
        Assert.Equal("海都", Assert.Single(items).Name);
    }

    // ── 2. 非法输入的拒绝 ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("HMS2:H4sIAAAAAAAA")]
    [InlineData("hms1:abc")]
    [InlineData("HMS1:")]
    [InlineData("HMS1:@@@not-base64@@@")]
    [InlineData("HMS1:aGVsbG8gd29ybGQ=")]   // 合法 Base64，但不是 gzip
    public void Decode_RejectsMalformedCodes(string? raw)
    {
        Assert.False(PhotoBookmarkCodec.TryDecodeShareCode(raw, out var items, out var err));
        Assert.Empty(items);
        Assert.False(string.IsNullOrEmpty(err));
    }

    [Fact]
    public void Decode_RejectsOverlongCode()
    {
        var raw = PhotoBookmarkCodec.SharePrefix + new string('A', PhotoBookmarkCodec.MaxCodeLength);
        Assert.False(PhotoBookmarkCodec.TryDecodeShareCode(raw, out _, out var err));
        Assert.Contains("过长", err);
    }

    [Fact]
    public void Decode_RejectsGzipBomb()
    {
        var json = "[" + new string(' ', PhotoBookmarkCodec.MaxDecompressedBytes + 10) + "]";
        Assert.False(PhotoBookmarkCodec.TryDecodeShareCode(ShareCodeFromJson(json), out _, out var err));
        Assert.Contains("过大", err);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{\"Name\":\"空\",\"TerritoryId\":0}]")]
    [InlineData("[{\"Name\":\"空\",\"TerritoryId\":0,\"StageBg\":\"   \"}]")]
    [InlineData("{\"not\":\"a list\"}")]
    [InlineData("[1,2,3]")]
    public void Decode_RejectsCodesWithoutValidItems(string json)
    {
        Assert.False(PhotoBookmarkCodec.TryDecodeShareCode(ShareCodeFromJson(json), out var items, out var err));
        Assert.Empty(items);
        Assert.False(string.IsNullOrEmpty(err));
    }

    [Fact]
    public void Decode_KeepsValidItems_WhenSomeAreInvalid()
    {
        var json = "[{\"Name\":\"坏\",\"TerritoryId\":0},null,{\"Name\":\"好\",\"TerritoryId\":132}]";
        Assert.True(PhotoBookmarkCodec.TryDecodeShareCode(ShareCodeFromJson(json), out var items, out _));
        Assert.Equal("好", Assert.Single(items).Name);
    }

    // ── 3. 清洗 ─────────────────────────────────────────────────────────────────

    [Fact]
    public void Sanitize_ClampsTime_AndFillsDefaults()
    {
        var json = "[{\"Id\":\"\",\"Name\":null,\"Tag\":\"\",\"Note\":null,\"TerritoryId\":0,\"StageBg\":\" ffxiv/zon_z1/evt/z1e1/level/z1e1 \","
                 + "\"EorzeaHour\":99,\"EorzeaMinute\":250,\"Effects\":null,\"HiddenLayers\":null}]";
        Assert.True(PhotoBookmarkCodec.TryDecodeShareCode(ShareCodeFromJson(json), out var items, out _));
        var bm = Assert.Single(items);
        Assert.Equal(PhotoBookmarkCodec.UnnamedScene, bm.Name);
        Assert.Equal(PhotoBookmarkCodec.DefaultTag, bm.Tag);
        Assert.Equal("", bm.Note);
        Assert.Equal("ffxiv/zon_z1/evt/z1e1/level/z1e1", bm.StageBg);
        Assert.Equal(23, bm.EorzeaHour);
        Assert.Equal(59, bm.EorzeaMinute);
        Assert.False(string.IsNullOrWhiteSpace(bm.Id));
        Assert.NotNull(bm.Effects);
        Assert.NotNull(bm.HiddenLayers);
    }

    [Fact]
    public void Sanitize_TruncatesLongText()
    {
        var bm = Zone(new string('名', 100), 128);
        bm.Tag = new string('签', 40);
        bm.Note = new string('注', 500);
        Assert.True(PhotoBookmarkCodec.Sanitize(bm));
        Assert.Equal(PhotoBookmarkCodec.MaxNameLength, bm.Name.Length);
        Assert.Equal(PhotoBookmarkCodec.MaxTagLength, bm.Tag.Length);
        Assert.Equal(PhotoBookmarkCodec.MaxNoteLength, bm.Note.Length);
    }

    [Theory]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    public void Sanitize_NonFinitePosition_IsDropped(float bad)
    {
        var bm = Zone("坐标坏了", 128);
        bm.Position = new[] { 1f, bad, 3f, 0f };
        Assert.True(PhotoBookmarkCodec.Sanitize(bm));
        Assert.Null(bm.Position);
        Assert.False(bm.ApplyPosition);
    }

    [Fact]
    public void Sanitize_ShortPosition_IsDropped()
    {
        var bm = Zone("坐标太短", 128);
        bm.Position = new[] { 1f, 2f };
        Assert.True(PhotoBookmarkCodec.Sanitize(bm));
        Assert.Null(bm.Position);
        Assert.False(bm.ApplyPosition);
    }

    [Fact]
    public void Decode_NaNPositionInJson_IsDropped()
    {
        var json = "[{\"Name\":\"N\",\"TerritoryId\":128,\"ApplyPosition\":true,\"Position\":[1,2]}]";
        Assert.True(PhotoBookmarkCodec.TryDecodeShareCode(ShareCodeFromJson(json), out var items, out _));
        var bm = Assert.Single(items);
        Assert.Null(bm.Position);
        Assert.False(bm.ApplyPosition);
    }

    // ── 4. 筛选与排序 ───────────────────────────────────────────────────────────

    private static List<PhotoBookmark> Library()
    {
        var a = Zone("Limsa Sunset", 128, updated: 300, tag: "自然风光");
        var b = Zone("夜之都", 130, updated: 500, tag: "夜景室内");
        b.Note = "适合拍 Neon 灯光";
        var c = Zone("绝本 P5", 1238, updated: 100, pinned: true, tag: "绝本圣地");
        c.ZoneDisplayName = "光暗未来绝境战";
        var d = new PhotoBookmark { Name = "飞艇甲板", StageBg = "ffxiv/air_a1/evt/a1e1/level/a1e1", UpdatedAtUnix = 400, Tag = "过场舞台" };
        var e = Zone("旧照片", 132, updated: 50, pinned: true, tag: "自然风光");
        return new List<PhotoBookmark> { a, b, c, d, e };
    }

    [Fact]
    public void FilterAndSort_PinnedFirst_ThenUpdatedDesc()
    {
        var r = PhotoBookmarkCodec.FilterAndSort(Library(), null, null, false);
        Assert.Equal(new[] { "绝本 P5", "旧照片", "夜之都", "飞艇甲板", "Limsa Sunset" }, r.Select(b => b.Name));
    }

    [Fact]
    public void FilterAndSort_TiesBrokenByCreatedDesc()
    {
        var x = Zone("早", 1, updated: 10); x.CreatedAtUnix = 1;
        var y = Zone("晚", 2, updated: 10); y.CreatedAtUnix = 9;
        var r = PhotoBookmarkCodec.FilterAndSort(new[] { x, y }, "", PhotoBookmarkCodec.AllTag, false);
        Assert.Equal(new[] { "晚", "早" }, r.Select(b => b.Name));
    }

    [Theory]
    [InlineData("limsa", "Limsa Sunset")]       // 英文不区分大小写
    [InlineData("夜之", "夜之都")]              // 中文名称
    [InlineData("neon", "夜之都")]              // 备注
    [InlineData("光暗未来", "绝本 P5")]          // 地图显示名
    [InlineData("1238", "绝本 P5")]             // 地图 ID
    [InlineData("a1e1", "飞艇甲板")]            // 过场舞台
    [InlineData("过场舞台", "飞艇甲板")]          // 标签
    public void FilterAndSort_SearchMatchesFields(string q, string expected)
    {
        var r = PhotoBookmarkCodec.FilterAndSort(Library(), "  " + q + " ", null, false);
        Assert.Equal(expected, Assert.Single(r).Name);
    }

    [Fact]
    public void FilterAndSort_TagFilter()
    {
        var r = PhotoBookmarkCodec.FilterAndSort(Library(), null, "自然风光", false);
        Assert.Equal(new[] { "旧照片", "Limsa Sunset" }, r.Select(b => b.Name));
    }

    [Fact]
    public void FilterAndSort_OnlyPinned_CombinesWithTag()
    {
        Assert.Equal(new[] { "绝本 P5", "旧照片" }, PhotoBookmarkCodec.FilterAndSort(Library(), null, "全部", true).Select(b => b.Name));
        Assert.Equal(new[] { "旧照片" }, PhotoBookmarkCodec.FilterAndSort(Library(), null, "自然风光", true).Select(b => b.Name));
    }

    [Fact]
    public void FilterAndSort_NoMatch_ReturnsEmpty()
    {
        Assert.Empty(PhotoBookmarkCodec.FilterAndSort(Library(), "不存在的地方", null, false));
    }

    [Fact]
    public void DistinctTags_KeepsFirstSeenOrder()
    {
        Assert.Equal(new[] { "自然风光", "夜景室内", "绝本圣地", "过场舞台" }, PhotoBookmarkCodec.DistinctTags(Library()));
    }

    // ── 5. 导入合并 ─────────────────────────────────────────────────────────────

    [Fact]
    public void MergeImported_SkipsDuplicates_AndAssignsNewIds()
    {
        var existing = Zone("海都黄昏", 128);
        existing.Id = "keepme0001";
        var target = new List<PhotoBookmark> { existing };

        var dup = Zone("海都黄昏", 128);          // 同名同图 → 跳过
        dup.Id = "keepme0001";
        var sameNameOtherLayout = Zone("海都黄昏", 128);
        sameNameOtherLayout.LayoutKey = 5;       // 布局版本不同 → 新增
        var fresh = Zone("沙都夜景", 130);
        fresh.Id = "keepme0001";                 // 导入的 Id 与本地冲突也会被替换
        var freshAgain = Zone("沙都夜景", 130);   // 同一批里的重复 → 只加一次

        int added = PhotoBookmarkCodec.MergeImported(target, new[] { dup, sameNameOtherLayout, fresh, freshAgain });

        Assert.Equal(2, added);
        Assert.Equal(3, target.Count);
        Assert.Same(sameNameOtherLayout, target[0]);   // 按导入顺序插到头部
        Assert.Same(fresh, target[1]);
        Assert.Same(existing, target[2]);
        Assert.Equal("keepme0001", existing.Id);
        Assert.Equal(3, target.Select(b => b.Id).Distinct().Count());
        Assert.All(target.Take(2), b => Assert.False(string.IsNullOrWhiteSpace(b.Id)));
    }

    [Fact]
    public void MergeImported_StageAndZoneWithSameName_AreDistinct()
    {
        var target = new List<PhotoBookmark> { Zone("甲板", 1) };
        var stage = new PhotoBookmark { Name = "甲板", TerritoryId = 1, StageBg = "ffxiv/air_a1/evt/a1e1/level/a1e1" };
        Assert.Equal(1, PhotoBookmarkCodec.MergeImported(target, new[] { stage }));
        Assert.Equal(0, PhotoBookmarkCodec.MergeImported(target, new[] { new PhotoBookmark { Name = "甲板", TerritoryId = 1, StageBg = stage.StageBg } }));
    }

    [Fact]
    public void ShareImport_EndToEnd()
    {
        var library = Library();
        var code = PhotoBookmarkCodec.EncodeShareCode(library);
        Assert.True(PhotoBookmarkCodec.TryDecodeShareCode(code, out var incoming, out _));

        var mine = new List<PhotoBookmark> { Zone("Limsa Sunset", 128) };
        Assert.Equal(library.Count - 1, PhotoBookmarkCodec.MergeImported(mine, incoming));
        Assert.Equal(library.Count, mine.Count);
    }
}

using HMSync.Services;
using Xunit;

namespace HMSync.Tests;

public class EarlyAccessEx6Tests
{
    private const string V7t1 = "ex6/01_vsl_v7/twn/v7t1/level/v7t1";
    private const string Q7f2 = "ex6/02_qts_q7/fld/q7f2/level/q7f2";

    // ── IsEx6StageBg ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(V7t1)]
    [InlineData("bg/ex6/01_vsl_v7/twn/v7t1/level/v7t1.lvb")]
    [InlineData("/BG/EX6/01_VSL_V7/FLD/V7F1/LEVEL/V7F1")]
    [InlineData(@"ex6\02_qts_q7\fld\q7f2\level\q7f2")]
    [InlineData("v7f3")]
    public void IsEx6StageBg_RecognisesEx6Paths(string bg) => Assert.True(EarlyAccessEx6.IsEx6StageBg(bg));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ex5/01_xkt_x6/evt/x6e3/level/x6e3")]
    [InlineData("ffxiv/sea_s1/evt/s1e7/level/s1e7")]
    [InlineData("bg/ex60/foo/level/foo")]
    [InlineData("ex6")]
    public void IsEx6StageBg_RejectsOtherPaths(string? bg) => Assert.False(EarlyAccessEx6.IsEx6StageBg(bg));

    // ── NormalizeStageBg ───────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(V7t1, V7t1)]
    [InlineData("bg/" + V7t1, V7t1)]
    [InlineData("bg/" + V7t1 + ".lvb", V7t1)]
    [InlineData("/" + V7t1 + "/", V7t1)]
    [InlineData("  BG/EX6/01_VSL_V7/TWN/V7T1/LEVEL/V7T1.LVB  ", V7t1)]
    [InlineData(@"bg\ex6\01_vsl_v7\twn\v7t1\level\v7t1.lvb", V7t1)]
    [InlineData("bg//ex6//01_vsl_v7/twn/v7t1/level/v7t1", V7t1)]
    public void NormalizeStageBg_StripsPrefixSuffixAndCase(string input, string expected)
        => Assert.Equal(expected, EarlyAccessEx6.NormalizeStageBg(input));

    [Theory]
    [InlineData("ex6/01_vsl_v7/twn/v7t1/level", V7t1)]
    [InlineData("bg/ex6/02_qts_q7/fld/q7f2/level/", Q7f2)]
    [InlineData("ex5/01_xkt_x6/evt/x6e3/level", "ex5/01_xkt_x6/evt/x6e3/level/x6e3")]
    public void NormalizeStageBg_CompletesTrailingLevelWithZoneCode(string input, string expected)
        => Assert.Equal(expected, EarlyAccessEx6.NormalizeStageBg(input));

    [Theory]
    [InlineData("v7t1", V7t1)]
    [InlineData("V7F1", "ex6/01_vsl_v7/fld/v7f1/level/v7f1")]
    [InlineData("v7f3", "ex6/01_vsl_v7/fld/v7f3/level/v7f3")]
    [InlineData(" q7f2 ", Q7f2)]
    public void NormalizeStageBg_ExpandsBareZoneCode(string input, string expected)
        => Assert.Equal(expected, EarlyAccessEx6.NormalizeStageBg(input));

    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("bg/", "")]
    [InlineData("/.lvb", "")]
    [InlineData("x6e3", "x6e3")]
    public void NormalizeStageBg_EmptyAndUnknownBareCode(string? input, string expected)
        => Assert.Equal(expected, EarlyAccessEx6.NormalizeStageBg(input));

    [Fact]
    public void RequiredLvbGamePath_IsLowercaseBgPathWithLvb()
    {
        Assert.Equal("bg/" + V7t1 + ".lvb", EarlyAccessEx6.RequiredLvbGamePath(V7t1));
        Assert.Equal("bg/" + Q7f2 + ".lvb", EarlyAccessEx6.RequiredLvbGamePath("BG/EX6/02_QTS_Q7/FLD/Q7F2/LEVEL"));
        Assert.Equal("bg/" + V7t1 + ".lvb", EarlyAccessEx6.RequiredLvbGamePath("v7t1"));
    }

    // ── 4 张地图的元数据 ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Zones_HasFourDistinctEx6Stages()
    {
        Assert.Equal(4, EarlyAccessEx6.Zones.Length);
        Assert.Equal(4, EarlyAccessEx6.Zones.Select(z => z.Bg).Distinct().Count());
        Assert.Equal(new[] { "v7t1", "v7f1", "v7f3", "q7f2" }, EarlyAccessEx6.Zones.Select(z => z.Code));
    }

    [Fact]
    public void Zones_BgIsAlreadyNormalisedAndEndsWithCode()
    {
        foreach (var z in EarlyAccessEx6.Zones)
        {
            Assert.Equal(z.Bg, EarlyAccessEx6.NormalizeStageBg(z.Bg));
            Assert.StartsWith("ex6/", z.Bg);
            Assert.EndsWith("/level/" + z.Code, z.Bg);
            Assert.Contains("(" + z.Code + ")", z.Name);
            Assert.Contains("（" + z.Code + "）", z.DisplayNameZh);
            Assert.False(string.IsNullOrWhiteSpace(z.AreaSummary));
        }
    }

    [Fact]
    public void Zones_SpawnAndFacingMatchMeasuredValues()
    {
        var v7t1 = EarlyAccessEx6.FindByBg("v7t1")!;
        Assert.Equal((0.1f, 0.5f, 65.0f, 3.14f), (v7t1.SpawnX, v7t1.SpawnY, v7t1.SpawnZ, v7t1.Facing));
        var q7f2 = EarlyAccessEx6.FindByBg("q7f2")!;
        Assert.Equal((-807.3f, 27.5f, 791.2f, 0f), (q7f2.SpawnX, q7f2.SpawnY, q7f2.SpawnZ, q7f2.Facing));
        foreach (var z in EarlyAccessEx6.Zones)
            Assert.True(float.IsFinite(z.SpawnX) && float.IsFinite(z.SpawnY) && float.IsFinite(z.SpawnZ) && float.IsFinite(z.Facing));
    }

    [Fact]
    public void Zones_NativeWeathersNonEmptyDistinctAndLeadWithDefault()
    {
        foreach (var z in EarlyAccessEx6.Zones)
        {
            Assert.NotEmpty(z.NativeWeathers);
            Assert.DoesNotContain((byte)0, z.NativeWeathers);
            Assert.Equal(z.NativeWeathers.Length, z.NativeWeathers.Distinct().Count());
            Assert.Equal(z.DefaultWeather, z.NativeWeathers[0]);
        }
    }

    // ── FindByBg / 默认天气 / 原生天气 ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("bg/ex6/01_vsl_v7/fld/v7f1/level/v7f1.lvb", "v7f1")]
    [InlineData("ex6/01_vsl_v7/fld/v7f3/level", "v7f3")]
    [InlineData("Q7F2", "q7f2")]
    public void FindByBg_AcceptsAnyNormalisableForm(string input, string code)
        => Assert.Equal(code, EarlyAccessEx6.FindByBg(input)?.Code);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ex5/01_xkt_x6/evt/x6e3/level/x6e3")]
    [InlineData("ex6/01_vsl_v7/twn/v7t9/level/v7t9")]
    public void FindByBg_ReturnsNullForUnknown(string? input) => Assert.Null(EarlyAccessEx6.FindByBg(input));

    [Theory]
    [InlineData(V7t1, 2)]
    [InlineData("v7f1", 2)]
    [InlineData("v7f3", 2)]
    [InlineData(Q7f2, 15)]
    [InlineData("ex5/01_xkt_x6/evt/x6e3/level/x6e3", 0)]
    [InlineData(null, 0)]
    public void GetDefaultWeather_ReturnsMeasuredDefaultOrZero(string? bg, int expected)
        => Assert.Equal((byte)expected, EarlyAccessEx6.GetDefaultWeather(bg));

    [Fact]
    public void GetNativeWeathers_ReturnsMeasuredListOrEmpty()
    {
        Assert.Equal(new byte[] { 15, 16, 1, 2, 3, 59, 212, 213, 214, 146 }, EarlyAccessEx6.GetNativeWeathers("q7f2"));
        Assert.Equal(new byte[] { 2, 1, 3, 4, 59, 211, 223, 230 }, EarlyAccessEx6.GetNativeWeathers("bg/ex6/01_vsl_v7/fld/v7f3/level/v7f3.lvb"));
        Assert.Empty(EarlyAccessEx6.GetNativeWeathers("ex5/01_xkt_x6/evt/x6e3/level/x6e3"));
        Assert.Empty(EarlyAccessEx6.GetNativeWeathers(null));
    }

    // ── IsResolvedToExistingFile ─────────────────────────────────────────────────────────────

    private const string DiskLvb = @"C:\mods\ex6_hmap_export\bg\ex6\01_vsl_v7\twn\v7t1\level\v7t1.lvb";

    [Fact]
    public void IsResolved_AbsoluteExistingPath_True()
        => Assert.True(EarlyAccessEx6.IsResolvedToExistingFile(DiskLvb, p => p == DiskLvb));

    [Fact]
    public void IsResolved_AbsolutePathMissingOnDisk_False()
        => Assert.False(EarlyAccessEx6.IsResolvedToExistingFile(DiskLvb, _ => false));

    [Fact]
    public void IsResolved_StripsPenumbraPipePrefix()
    {
        string? seen = null;
        Assert.True(EarlyAccessEx6.IsResolvedToExistingFile("|0_1|" + DiskLvb, p => { seen = p; return true; }));
        Assert.Equal(DiskLvb, seen);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bg/ex6/01_vsl_v7/twn/v7t1/level/v7t1.lvb")]   // 未重定向：Penumbra 原样返回游戏路径
    [InlineData("|0_1|bg/ex6/01_vsl_v7/twn/v7t1/level/v7t1.lvb")]
    [InlineData("|")]
    [InlineData("||")]
    public void IsResolved_RelativeOrEmpty_FalseWithoutTouchingDisk(string? resolved)
        => Assert.False(EarlyAccessEx6.IsResolvedToExistingFile(resolved, _ => throw new InvalidOperationException("不应检查磁盘")));

    [Fact]
    public void IsResolved_FileCheckThrows_False()
        => Assert.False(EarlyAccessEx6.IsResolvedToExistingFile(DiskLvb, _ => throw new UnauthorizedAccessException()));

    [Fact]
    public void IsResolved_DefaultFileExists_FindsRealTempFile()
    {
        var path = Path.GetTempFileName();
        try
        {
            Assert.True(EarlyAccessEx6.IsResolvedToExistingFile(path));
            Assert.False(EarlyAccessEx6.IsResolvedToExistingFile(path + ".missing"));
        }
        finally { File.Delete(path); }
    }
}

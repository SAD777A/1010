using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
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

    // ── NormalizeGamePath / ShouldRedirect / IsSafeWindowsPathLength ─────────────────────────

    [Theory]
    [InlineData("  BG\\EX6\\Foo\\A.LVB  ", "bg/ex6/foo/a.lvb")]
    [InlineData("//bgcommon/Hou/a.sgb", "bgcommon/hou/a.sgb")]
    [InlineData("bg/ex6/a.mdl", "bg/ex6/a.mdl")]
    [InlineData("   ", "")]
    public void NormalizeGamePath_TrimsSlashesAndLowercases(string raw, string expected)
        => Assert.Equal(expected, EarlyAccessEx6.NormalizeGamePath(raw));

    [Theory]
    [InlineData("bg/ex6/a.lvb", false, false, true)]
    [InlineData("bg/ex6/a.lvb", true, true, true)]
    [InlineData("bgcommon/a.mdl", true, true, true)]
    [InlineData("bgcommon/a.mdl", false, true, false)]
    [InlineData("bgcommon/a.mdl", true, false, false)]
    [InlineData("bg/ex5/a.lvb", true, true, false)]
    [InlineData("bg/ex60/a.lvb", true, true, false)]
    [InlineData("bg/ffxiv/a.lvb", true, true, false)]
    [InlineData("chara/a.mdl", true, true, false)]
    [InlineData("", true, true, false)]
    public void ShouldRedirect_Ex6AlwaysBgCommonOnlyInsideEx6(string path, bool inStage, bool bgCommon, bool expected)
        => Assert.Equal(expected, EarlyAccessEx6.ShouldRedirect(path, inStage, bgCommon));

    // 客户端里没有的 bgcommon 文件（8.0 新增的环境等）在 8.0 地图内不看开关，缺了会崩溃。
    [Theory]
    [InlineData("bgcommon/env/global/a.envb", true, false, true)]
    [InlineData("bgcommon/env/global/a.envb", false, false, false)]
    [InlineData("bgcommon/env/global/a.envb", false, true, false)]
    [InlineData("bg/ffxiv/a.lvb", true, false, false)]
    public void ShouldRedirect_MissingBgCommonIgnoresToggle(string path, bool inStage, bool bgCommon, bool expected)
        => Assert.Equal(expected, EarlyAccessEx6.ShouldRedirect(path, inStage, bgCommon, missingFromGame: true));

    // 8.0 曲子顶替客户端原曲：只在 8.0 地图内重定向，与 bgcommon 开关无关；清单外的 music/ 路径不动。
    [Theory]
    [InlineData("music/ffxiv/bgm_field_gri_01.scd", true, false, true)]
    [InlineData("music/ffxiv/bgm_system_chara.scd", true, true, true)]
    [InlineData("music/ffxiv/bgm_field_gri_01.scd", false, true, false)]
    [InlineData("music/ffxiv/bgm_field_gri_06.scd", true, true, false)]
    [InlineData("music/ex5/bgm_ex5_field_01.scd", true, true, false)]
    public void ShouldRedirect_Ex6MusicOnlyInsideEx6(string path, bool inStage, bool bgCommon, bool expected)
        => Assert.Equal(expected, EarlyAccessEx6.ShouldRedirect(path, inStage, bgCommon));

    // ── Benchmark SqPack ───────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("music/ffxiv/bgm_field_gri_01.scd", "ffxiv/0c0000.win32")]
    [InlineData("music/ex2/bgm_ex2_field_01.scd", "ex2/0c0200.win32")]
    [InlineData("bg/ex6/01_vsl_v7/twn/v7t1/level/v7t1.lvb", "ex6/020600.win32")]
    [InlineData("exd/root.exl", "ffxiv/0a0000.win32")]
    [InlineData("unknown/a.bin", null)]
    [InlineData("music", null)]
    public void SqPackFileStem_MapsCategoryAndExpansion(string path, string? expected)
        => Assert.Equal(expected, EarlyAccessEx6.SqPackFileStem(path));

    [Fact]
    public void ComputeIndex2Hash_MatchesLuminaCrc()
    {
        const string path = "music/ffxiv/bgm_field_gri_01.scd";
        Assert.Equal(Lumina.Misc.Crc32.Get(Encoding.UTF8.GetBytes(path)), EarlyAccessEx6.ComputeIndex2Hash(path));
    }

    // 合成一个最小 SqPack：一个文件由“未压缩块 + deflate 块”组成，按 index2 → dat 读回。
    [Fact]
    public void ReadSqPackFile_ReadsStandardFileAcrossBlocks()
    {
        const string gamePath = "music/ffxiv/bgm_test.scd";
        var part1 = Enumerable.Range(0, 300).Select(i => (byte)i).ToArray();
        var part2 = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("SEDBSSCF", 200)));
        var dir = Directory.CreateTempSubdirectory("hms-sqpack-");
        try
        {
            Directory.CreateDirectory(Path.Combine(dir.FullName, "ffxiv"));
            const int fileOffset = 0x80;   // index2 里的偏移按 128 字节对齐
            byte[] compressed;
            using (var ms = new MemoryStream())
            {
                using (var deflate = new System.IO.Compression.DeflateStream(ms, System.IO.Compression.CompressionLevel.Optimal, true))
                    deflate.Write(part2);
                compressed = ms.ToArray();
            }

            var dat = new MemoryStream();
            var w = new BinaryWriter(dat);
            dat.Position = fileOffset;
            const int headerSize = 0x80;
            int block1Offset = 16 + part1.Length;
            w.Write(headerSize); w.Write(2); w.Write(part1.Length + part2.Length); w.Write(0); w.Write(0); w.Write(2);
            w.Write(0u); w.Write((ushort)part1.Length); w.Write((ushort)part1.Length);
            w.Write((uint)block1Offset); w.Write((ushort)compressed.Length); w.Write((ushort)part2.Length);
            dat.Position = fileOffset + headerSize;
            w.Write(16); w.Write(0); w.Write(32000); w.Write(part1.Length); w.Write(part1);
            w.Write(16); w.Write(0); w.Write(compressed.Length); w.Write(part2.Length); w.Write(compressed);
            File.WriteAllBytes(Path.Combine(dir.FullName, "ffxiv", "0c0000.win32.dat1"), dat.ToArray());

            var index = new byte[0x400 + 0x20 + 16];
            BitConverter.TryWriteBytes(index.AsSpan(0x0C), 0x400);
            BitConverter.TryWriteBytes(index.AsSpan(0x400 + 8), 0x420);
            BitConverter.TryWriteBytes(index.AsSpan(0x400 + 12), 16);
            BitConverter.TryWriteBytes(index.AsSpan(0x420), 0x12345678u);   // 无关条目
            BitConverter.TryWriteBytes(index.AsSpan(0x428), EarlyAccessEx6.ComputeIndex2Hash(gamePath));
            BitConverter.TryWriteBytes(index.AsSpan(0x42C), (uint)(fileOffset / 8) | (1u << 1));
            File.WriteAllBytes(Path.Combine(dir.FullName, "ffxiv", "0c0000.win32.index2"), index);

            var data = EarlyAccessEx6.ReadSqPackFile(dir.FullName, gamePath);
            Assert.NotNull(data);
            Assert.Equal(part1.Concat(part2).ToArray(), data);
            Assert.Null(EarlyAccessEx6.ReadSqPackFile(dir.FullName, "music/ffxiv/missing.scd"));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    // 最小单声音 SCD：offsets 头在 0x30，+0x20 处是唯一声音条目的指针，条目 +8 是音量。
    private static byte[] MakeScd(float volume, ushort soundCount = 1)
    {
        var scd = new byte[0x200];
        "SEDBSSCF"u8.CopyTo(scd);
        BitConverter.TryWriteBytes(scd.AsSpan(0x0E), (ushort)0x30);
        BitConverter.TryWriteBytes(scd.AsSpan(0x30), soundCount);
        BitConverter.TryWriteBytes(scd.AsSpan(0x50), 0x120);
        BitConverter.TryWriteBytes(scd.AsSpan(0x128), volume);
        return scd;
    }

    [Fact]
    public void ScaleScdVolume_MultipliesAndClamps()
    {
        var scd = MakeScd(0.615f);
        Assert.True(EarlyAccessEx6.ScaleScdVolume(scd, 2f));
        Assert.Equal(1.23f, BitConverter.ToSingle(scd, 0x128), 3);

        var loud = MakeScd(3f);
        Assert.True(EarlyAccessEx6.ScaleScdVolume(loud, 4f));
        Assert.Equal(8f, BitConverter.ToSingle(loud, 0x128));
    }

    [Fact]
    public void ScaleScdVolume_LeavesUnexpectedFilesAlone()
    {
        var unity = MakeScd(0.5f);
        Assert.False(EarlyAccessEx6.ScaleScdVolume(unity, 1f));
        var multi = MakeScd(0.5f, soundCount: 2);
        Assert.False(EarlyAccessEx6.ScaleScdVolume(multi, 2f));
        var odd = MakeScd(12f);
        Assert.False(EarlyAccessEx6.ScaleScdVolume(odd, 2f));
        var notScd = MakeScd(0.5f);
        notScd[0] = (byte)'X';
        Assert.False(EarlyAccessEx6.ScaleScdVolume(notScd, 2f));
        Assert.Equal(0.5f, BitConverter.ToSingle(multi, 0x128));
    }

    // 最小 LGB：一个 LGP1 块，每个图层一张实例偏移表，实例 +0 为类型、+0x30 为基础 ID。
    private static byte[] MakeLgb(params (int Type, uint BaseId)[][] layers)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write("LGB1"u8); w.Write(0); w.Write(1);
        w.Write("LGP1"u8); w.Write(0);
        w.Write(0); w.Write(0); w.Write(0x10); w.Write(layers.Length);   // 图层表在块内 +0x10 = 文件 0x24
        long layerTable = ms.Position;
        long cursor = layerTable + layers.Length * 4;
        var layerStarts = new long[layers.Length];
        foreach (var (layer, i) in layers.Select((l, i) => (l, i)))
        {
            layerStarts[i] = cursor;
            cursor += 0x20 + layer.Length * 4 + layer.Length * 0x40;
        }
        for (int i = 0; i < layers.Length; i++) w.Write((int)(layerStarts[i] - layerTable));
        for (int i = 0; i < layers.Length; i++)
        {
            var layer = layers[i];
            ms.Position = layerStarts[i];
            w.Write(i + 1); w.Write(0); w.Write(0x20); w.Write(layer.Length);
            long table = layerStarts[i] + 0x20;
            for (int j = 0; j < layer.Length; j++)
            {
                ms.Position = table + j * 4;
                w.Write((int)(layer.Length * 4 + j * 0x40));
                ms.Position = table + layer.Length * 4 + j * 0x40;
                w.Write(layer[j].Type); w.Write(j); w.Write(0);
                ms.Position = table + layer.Length * 4 + j * 0x40 + 0x30;
                w.Write(layer[j].BaseId); w.Write(new byte[12]);
            }
        }
        return ms.ToArray();
    }

    private static List<List<(int, uint)>> ReadLgb(byte[] lgb)
    {
        var result = new List<List<(int, uint)>>();
        long layerTable = 20 + BitConverter.ToInt32(lgb, 28);
        for (int i = 0; i < BitConverter.ToInt32(lgb, 32); i++)
        {
            long layer = layerTable + BitConverter.ToInt32(lgb, (int)(layerTable + i * 4));
            long table = layer + BitConverter.ToInt32(lgb, (int)layer + 8);
            var list = new List<(int, uint)>();
            for (int j = 0; j < BitConverter.ToInt32(lgb, (int)layer + 12); j++)
            {
                long instance = table + BitConverter.ToInt32(lgb, (int)(table + j * 4));
                list.Add((BitConverter.ToInt32(lgb, (int)instance), BitConverter.ToUInt32(lgb, (int)instance + 0x30)));
            }
            result.Add(list);
        }
        return result;
    }

    [Fact]
    public void StripMissingLgbInstances_DropsOnlyMissingNpcAndEventObjects()
    {
        var lgb = MakeLgb(
            new[] { (1, 5u), (8, 1060149u), (8, 1000100u), (45, 2015714u), (45, 2000001u), (9, 9999999u) },
            new[] { (1, 6u), (6, 7u) });
        bool Exists(int type, uint id) => type == EarlyAccessEx6.LgbEventNpc ? id < 1060000u : id != 2015714u;
        Assert.Equal(2, EarlyAccessEx6.StripMissingLgbInstances(lgb, Exists));
        var layers = ReadLgb(lgb);
        Assert.Equal(new List<(int, uint)> { (1, 5u), (8, 1000100u), (45, 2000001u), (9, 9999999u) }, layers[0]);   // 战斗 NPC 不检查
        Assert.Equal(new List<(int, uint)> { (1, 6u), (6, 7u) }, layers[1]);
        Assert.Equal(0, EarlyAccessEx6.StripMissingLgbInstances(lgb, Exists));
    }

    [Fact]
    public void StripMissingLgbInstances_LeavesMalformedFilesUntouched()
    {
        var lgb = MakeLgb(new[] { (8, 1060149u) });
        var broken = lgb.ToArray();
        BitConverter.TryWriteBytes(broken.AsSpan(32), 50);   // 图层数超出文件
        var copy = broken.ToArray();
        Assert.Equal(0, EarlyAccessEx6.StripMissingLgbInstances(broken, (_, _) => false));
        Assert.Equal(copy, broken);
        Assert.Equal(0, EarlyAccessEx6.StripMissingLgbInstances("NOPE"u8.ToArray(), (_, _) => false));
    }

    [Fact]
    public void ResolveBenchmarkSqpack_AcceptsAnyLevelButRequiresEx6()
    {
        var dir = Directory.CreateTempSubdirectory("hms-bench-");
        try
        {
            var sqpack = Path.Combine(dir.FullName, "game", "sqpack");
            Directory.CreateDirectory(Path.Combine(sqpack, "ffxiv"));
            File.WriteAllBytes(Path.Combine(sqpack, "ffxiv", "0c0000.win32.index2"), new byte[16]);
            var exe = Path.Combine(dir.FullName, "bench.exe");
            File.WriteAllBytes(exe, Array.Empty<byte>());

            Assert.Null(EarlyAccessEx6.ResolveBenchmarkSqpack(dir.FullName));   // 没有 ex6：7.x 客户端
            Directory.CreateDirectory(Path.Combine(sqpack, "ex6"));

            var expected = Path.GetFullPath(sqpack);
            Assert.Equal(expected, EarlyAccessEx6.ResolveBenchmarkSqpack(dir.FullName));
            Assert.Equal(expected, EarlyAccessEx6.ResolveBenchmarkSqpack("\"" + dir.FullName + "\\\""));
            Assert.Equal(expected, EarlyAccessEx6.ResolveBenchmarkSqpack(Path.Combine(dir.FullName, "game")));
            Assert.Equal(expected, EarlyAccessEx6.ResolveBenchmarkSqpack(sqpack));
            Assert.Equal(expected, EarlyAccessEx6.ResolveBenchmarkSqpack(Path.Combine(sqpack, "ffxiv")));
            Assert.Equal(expected, EarlyAccessEx6.ResolveBenchmarkSqpack(exe));
            Assert.Null(EarlyAccessEx6.ResolveBenchmarkSqpack("  "));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public void IsEx6MusicPath_MatchesTrackListOnly()
    {
        foreach (var t in EarlyAccessEx6.Tracks) Assert.True(EarlyAccessEx6.IsEx6MusicPath(t.GamePath));
        Assert.False(EarlyAccessEx6.IsEx6MusicPath("music/ffxiv/BGM_Field_Gri_01.scd"));   // 需已规范化（小写）
        Assert.False(EarlyAccessEx6.IsEx6MusicPath("bg/ex6/music/ffxiv/bgm_field_gri_01.scd"));
        Assert.Equal(EarlyAccessEx6.Tracks.Length, EarlyAccessEx6.Tracks.Select(t => t.BgmId).Distinct().Count());
    }

    [Fact]
    public void CollectPenumbraFileMap_KeepsEx6MusicOnly()
    {
        const string meta = """
            { "FileVersion": 4, "DefaultData": { "Files": {
              "music/ffxiv/BGM_Field_Gri_02.scd": "files\\music\\ffxiv\\bgm_field_gri_02.scd",
              "music/ffxiv/bgm_town_01.scd": "files\\music\\ffxiv\\bgm_town_01.scd"
            } } }
            """;
        var map = EarlyAccessEx6.CollectPenumbraFileMap(new[] { meta });
        Assert.Single(map);
        Assert.Equal("files/music/ffxiv/bgm_field_gri_02.scd", map["music/ffxiv/bgm_field_gri_02.scd"]);
    }

    // Penumbra 新格式：DefaultData 与各分组选项的 Files 都计入，后出现的覆盖先出现的；替代项保留映射目标。
    [Fact]
    public void CollectPenumbraFileMap_ReadsMetaV4DefaultAndGroups()
    {
        const string meta = """
            {
              "FileVersion": 4,
              "DefaultData": { "Files": {
                "bg/ex6/01_vsl_v7/twn/v7t1/level/v7t1.lvb": "files\\bg\\ex6\\01_vsl_v7\\twn\\v7t1\\level\\v7t1.lvb",
                "bgcommon/env/local/a_indr02.envb": "files\\bgcommon\\env\\global\\a.envb",
                "chara/human/c0101/x.mdl": "files\\chara\\x.mdl"
              }, "FileSwaps": {}, "Manipulations": [] },
              "Groups": [ { "Name": "公共资源", "Options": [ { "Name": "启用", "Files": {
                "BGCommon/Env/Local/A_INDR02.envb": "files/bgcommon/env/local/a_indr02.envb"
              } } ] } ]
            }
            """;
        var map = EarlyAccessEx6.CollectPenumbraFileMap(new[] { meta });
        Assert.Equal(2, map.Count);
        Assert.Equal("files/bg/ex6/01_vsl_v7/twn/v7t1/level/v7t1.lvb", map["bg/ex6/01_vsl_v7/twn/v7t1/level/v7t1.lvb"]);
        Assert.Equal("files/bgcommon/env/local/a_indr02.envb", map["bgcommon/env/local/a_indr02.envb"]);
    }

    // Penumbra 旧格式：meta.json 无 Files，映射在 default_mod.json 与 group_*.json；按传入顺序覆盖。
    [Fact]
    public void CollectPenumbraFileMap_ReadsLegacyDefaultModAndGroupFiles()
    {
        const string metaV3 = """{ "FileVersion": 3, "Name": "x" }""";
        const string defaultMod = """{ "Version": 0, "Files": { "bg/ex6/a.mdl": "files\\bg\\ex6\\a.mdl" }, "FileSwaps": {} }""";
        const string group = """{ "Name": "g", "Options": [ { "Name": "o", "Files": { "bg/ex6/a.mdl": "files\\bg\\ex6\\b.mdl" } } ] }""";
        var map = EarlyAccessEx6.CollectPenumbraFileMap(new[] { metaV3, defaultMod, group });
        Assert.Single(map);
        Assert.Equal("files/bg/ex6/b.mdl", map["bg/ex6/a.mdl"]);
    }

    [Fact]
    public void CollectPenumbraFileMap_NoFilesYieldsEmpty()
        => Assert.Empty(EarlyAccessEx6.CollectPenumbraFileMap(new[] { """{ "FileVersion": 3 }""" }));

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(255, true)]
    [InlineData(256, false)]
    [InlineData(300, false)]
    public void IsSafeWindowsPathLength_Below256(int length, bool expected)
        => Assert.Equal(expected, EarlyAccessEx6.IsSafeWindowsPathLength(new string('a', length)));

    [Fact]
    public void IsSafeWindowsPathLength_NullIsUnsafe() => Assert.False(EarlyAccessEx6.IsSafeWindowsPathLength(null));

    // ── ComputeResourceHash ──────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("123456789")]
    [InlineData("bg/ex6/01_vsl_v7/twn/v7t1/level/v7t1.lvb")]
    [InlineData("d:/ffxiv-assets/资产/bgcommon/a b.sgb")]
    public void ComputeResourceHash_MatchesLumina(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(path);
        Assert.Equal(unchecked((int)Lumina.Misc.Crc32.Get(bytes)), EarlyAccessEx6.ComputeResourceHash(bytes, 0, 0));
    }

    [Fact]
    public void ComputeResourceHash_MatchesLuminaForEveryByteValueAndRandomInput()
    {
        var random = new Random(80);
        for (int i = 0; i < 256; i++)
        {
            var single = new[] { (byte)i };
            Assert.Equal(unchecked((int)Lumina.Misc.Crc32.Get(single)), EarlyAccessEx6.ComputeResourceHash(single, 0, 0));
        }
        for (int length = 0; length <= 512; length++)
        {
            var data = new byte[length];
            random.NextBytes(data);
            Assert.Equal(unchecked((int)Lumina.Misc.Crc32.Get(data)), EarlyAccessEx6.ComputeResourceHash(data, 0, 0));
        }
    }

    [Theory]
    [InlineData(0u, 0x1Au, ".0.1a")]
    [InlineData(0xABCDu, 0x10000u, ".abcd.10000")]
    [InlineData(uint.MaxValue, uint.MaxValue, ".ffffffff.ffffffff")]
    public void ComputeResourceHash_PartialReadAppendsHexSegment(uint offset, uint length, string suffix)
    {
        var path = Encoding.UTF8.GetBytes("d:/x/bg/ex6/a.tex");
        var joined = Encoding.UTF8.GetBytes("d:/x/bg/ex6/a.tex" + suffix);
        Assert.Equal(unchecked((int)Lumina.Misc.Crc32.Get(joined)), EarlyAccessEx6.ComputeResourceHash(path, offset, length));
    }

    [Fact]
    public void ComputeResourceHash_ZeroLengthIgnoresOffset()
    {
        var path = Encoding.UTF8.GetBytes("bg/ex6/a.tex");
        Assert.Equal(EarlyAccessEx6.ComputeResourceHash(path, 0, 0), EarlyAccessEx6.ComputeResourceHash(path, 128, 0));
    }

    // ── ComputeFileCrc64 ─────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("d:/ffxiv-assets/evercold/files/bg/ex6/02_qts_q7/fld/q7f2/bgplate/0000.mdl")]
    [InlineData("bg/ex6/a.tex")]
    [InlineData("/a.tex")]
    public void ComputeFileCrc64_FolderHighFileLow(string path)
    {
        int slash = path.LastIndexOf('/');
        ulong folder = Lumina.Misc.Crc32.Get(Encoding.UTF8.GetBytes(path[..slash]));
        ulong file = Lumina.Misc.Crc32.Get(Encoding.UTF8.GetBytes(path[(slash + 1)..]));
        Assert.Equal((folder << 32) | file, EarlyAccessEx6.ComputeFileCrc64(Encoding.UTF8.GetBytes(path)));
    }

    [Fact]
    public void ComputeFileCrc64_NoSlashUsesWholeNameAndEmptyIsZero()
    {
        Assert.Equal((ulong)Lumina.Misc.Crc32.Get(Encoding.UTF8.GetBytes("a.mdl")),
            EarlyAccessEx6.ComputeFileCrc64(Encoding.UTF8.GetBytes("a.mdl")));
        Assert.Equal(0ul, EarlyAccessEx6.ComputeFileCrc64(ReadOnlySpan<byte>.Empty));
    }

    [Theory]
    [InlineData("bg/ex6/01_vsl_v7/fld/v7f1/grass/grass_zone_data.gzd", EarlyAccessEx6.EmptyGrassZoneGamePath)]
    [InlineData("bg/ex6/02_qts_q7/fld/q7f2/grass/grass_zone_data.gzd", EarlyAccessEx6.EmptyGrassZoneGamePath)]
    [InlineData("bg/ex6/01_vsl_v7/fld/v7f1/material/v7f1_tz_004b.mtrl", "bg/ex5/01_vsl_v7/fld/v7f1/material/v7f1_tz_004b.mtrl")]
    [InlineData("bg/ex5/02_ykt_y6/fld/y6f1/grass/grass_zone_data.gzd", null)]
    [InlineData("bgcommon/world/aet/016/bgparts/w_aet_016_01e.mdl", null)]
    public void MissingFileSubstitute_OnlyEx6(string gamePath, string? expected)
        => Assert.Equal(expected, EarlyAccessEx6.MissingFileSubstitute(gamePath));

    [Theory]
    [InlineData(0x06010002u, "bg/ex5/02_ykt_y6/dun/y6d1/grass/grass_zone_data.gzd", 0x05020002u)]   // v7f1 草地分区，分块 1 → 2
    [InlineData(0x06020002u, "bg/ex5/02_ykt_y6/dun/y6d1/grass/grass_zone_data.gzd", 0x05020002u)]
    [InlineData(0x06AB0002u, "bg/ffxiv/sea_s1/fld/s1f1/level/s1f1.lvb", 0x00AB0002u)]   // 非 exN：分块不变
    [InlineData(0x06AB0002u, "bg/ex1/01_roc_r2/fld/r2f1/x.gzd", 0x01010002u)]
    [InlineData(0x06AB0002u, "bg/ex3/x.gzd", 0x03AB0002u)]                             // 没有 NN_ 段：分块不变
    public void WithExpansionOf_SetsExpansionAndChunk(uint category, string path, uint expected)
        => Assert.Equal(expected, EarlyAccessEx6.WithExpansionOf(category, path));

    // ── ResolveAssetsRoot / FindAssetsRootUnderParent ────────────────────────────────────────

    private static void WithTempDir(Action<string> test)
    {
        var dir = Directory.CreateTempSubdirectory("hms-ex6-").FullName;
        try { test(dir); }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static string MakeLvb(string root, string stageBg = V7t1)
    {
        var path = Path.Combine(root, "bg", stageBg.Replace('/', Path.DirectorySeparatorChar) + ".lvb");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Array.Empty<byte>());
        return root;
    }

    [Fact]
    public void ResolveAssetsRoot_AcceptsRootOrItsParentOfFiles() => WithTempDir(dir =>
    {
        var root = Path.Combine(dir, "plain");
        Directory.CreateDirectory(Path.Combine(root, "bg", "ex6"));
        Assert.Equal(root, EarlyAccessEx6.ResolveAssetsRoot(root));
        Assert.Equal(root, EarlyAccessEx6.ResolveAssetsRoot("  \"" + root + Path.DirectorySeparatorChar + "\"  "));

        var mod = Path.Combine(dir, "mod");
        Directory.CreateDirectory(Path.Combine(mod, "files", "bg", "ex6"));
        Assert.Equal(Path.Combine(mod, "files"), EarlyAccessEx6.ResolveAssetsRoot(mod));
    });

    [Fact]
    public void ResolveAssetsRoot_NullForUnusableInput() => WithTempDir(dir =>
    {
        Assert.Null(EarlyAccessEx6.ResolveAssetsRoot(null));
        Assert.Null(EarlyAccessEx6.ResolveAssetsRoot("   "));
        Assert.Null(EarlyAccessEx6.ResolveAssetsRoot(dir));
        Assert.Null(EarlyAccessEx6.ResolveAssetsRoot(Path.Combine(dir, "missing")));
    });

    [Theory]
    [InlineData("")]
    [InlineData("files")]
    [InlineData("pack")]
    [InlineData("pack/files")]
    public void FindAssetsRootUnderParent_FindsEverySupportedLayout(string relative) => WithTempDir(dir =>
    {
        var root = relative.Length == 0 ? dir : Path.Combine(dir, relative.Replace('/', Path.DirectorySeparatorChar));
        MakeLvb(root);
        Assert.Equal(root, EarlyAccessEx6.FindAssetsRootUnderParent(dir));
    });

    [Fact]
    public void FindAssetsRootUnderParent_AcceptsAnyZoneLvb() => WithTempDir(dir =>
    {
        foreach (var zone in EarlyAccessEx6.Zones)
        {
            var parent = Path.Combine(dir, zone.Code);
            var root = MakeLvb(Path.Combine(parent, "pack"), zone.Bg);
            Assert.Equal(root, EarlyAccessEx6.FindAssetsRootUnderParent(parent));
        }
    });

    [Fact]
    public void FindAssetsRootUnderParent_NullWithoutStageLvbOrTooDeep() => WithTempDir(dir =>
    {
        Directory.CreateDirectory(Path.Combine(dir, "other-mod", "bg", "ex6"));   // 只有目录、没有地图 .lvb
        MakeLvb(Path.Combine(dir, "a", "b"));                                       // 超出一级子目录
        Assert.Null(EarlyAccessEx6.FindAssetsRootUnderParent(dir));
        Assert.Null(EarlyAccessEx6.FindAssetsRootUnderParent(null));
        Assert.Null(EarlyAccessEx6.FindAssetsRootUnderParent(""));
        Assert.Null(EarlyAccessEx6.FindAssetsRootUnderParent(Path.Combine(dir, "missing")));
    });

    // ── 源码中不得写死开发机路径 ─────────────────────────────────────────────────────────────

    [Fact]
    public void Sources_ContainNoUserProfilePaths() => AssertNoUserProfilePaths();

    private static void AssertNoUserProfilePaths([CallerFilePath] string thisFile = "")
    {
        var repo = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));
        var userProfile = new Regex(@"[A-Za-z]:[\\/]+Users[\\/]+", RegexOptions.IgnoreCase);
        var skipped = new[] { "bin", "obj", ".git", ".vs" };
        var extensions = new[] { ".cs", ".csproj", ".props", ".json", ".md" };

        var offenders = Directory.EnumerateFiles(repo, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(repo, f))
            .Where(f => !f.Split(Path.DirectorySeparatorChar).Any(skipped.Contains))
            .Where(f => extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
            .Where(f => userProfile.IsMatch(File.ReadAllText(Path.Combine(repo, f))))
            .ToList();

        Assert.True(offenders.Count == 0, "含用户目录路径的文件：" + string.Join(", ", offenders));
    }
}

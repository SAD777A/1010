using HMSync.Services;
using Xunit;

namespace HMSync.Tests;

public class WeatherRoutingTests
{
    // ── 1. 参数解析 ─────────────────────────────────────────────────────────────

    [Fact]
    public void Parse_SingleId_IsAuto()
    {
        Assert.True(WeatherRouting.TryParseMapWeatherArgs("7", out var cmd));
        Assert.Equal(new MapWeatherCommand(7, 0, WeatherApplyMode.Auto), cmd);
    }

    [Fact]
    public void Parse_ZeroId_IsAuto()
    {
        Assert.True(WeatherRouting.TryParseMapWeatherArgs("0", out var cmd));
        Assert.Equal(new MapWeatherCommand(0, 0, WeatherApplyMode.Auto), cmd);
    }

    [Fact]
    public void Parse_IdAndDonor_IsGraft()
    {
        Assert.True(WeatherRouting.TryParseMapWeatherArgs("  2   129 ", out var cmd));
        Assert.Equal(new MapWeatherCommand(2, 129, WeatherApplyMode.Graft), cmd);
    }

    [Fact]
    public void Parse_IdAndZeroDonor_IsAuto()
    {
        Assert.True(WeatherRouting.TryParseMapWeatherArgs("2 0", out var cmd));
        Assert.Equal(new MapWeatherCommand(2, 0, WeatherApplyMode.Auto), cmd);
    }

    [Theory]
    [InlineData("3 0 native", 3, 0u, WeatherApplyMode.Native)]
    [InlineData("3 0 PRESET", 3, 0u, WeatherApplyMode.Preset)]
    [InlineData("3 0 Graft", 3, 0u, WeatherApplyMode.Graft)]
    [InlineData("3 132 graft", 3, 132u, WeatherApplyMode.Graft)]
    [InlineData("3 132 native", 3, 132u, WeatherApplyMode.Native)]
    public void Parse_IdDonorMode(string arg, byte id, uint donor, WeatherApplyMode mode)
    {
        Assert.True(WeatherRouting.TryParseMapWeatherArgs(arg, out var cmd));
        Assert.Equal(new MapWeatherCommand(id, donor, mode), cmd);
    }

    [Theory]
    [InlineData("4 native", WeatherApplyMode.Native)]
    [InlineData("4 Preset", WeatherApplyMode.Preset)]
    [InlineData("4 GRAFT", WeatherApplyMode.Graft)]
    public void Parse_IdAndMode(string arg, WeatherApplyMode mode)
    {
        Assert.True(WeatherRouting.TryParseMapWeatherArgs(arg, out var cmd));
        Assert.Equal(new MapWeatherCommand(4, 0, mode), cmd);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("256")]
    [InlineData("-1")]
    [InlineData("3 abc")]
    [InlineData("3 0 bogus")]
    [InlineData("3 native graft")]
    [InlineData("3 0 native extra")]
    public void Parse_Invalid_ReturnsFalse(string? arg)
    {
        Assert.False(WeatherRouting.TryParseMapWeatherArgs(arg, out _));
    }

    // ── 2. 本图原生天气不被昼夜表劫持 ─────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Route_NativeMode_IsNativeOnly_EvenWithTimeMarching(bool inBank)
    {
        Assert.Equal(WeatherRouteAction.NativeOnly,
            WeatherRouting.ResolveApplyAction(2, 0, WeatherApplyMode.Native, inBank, hasTimeMarching: true));
    }

    [Fact]
    public void Route_AutoInLoadedBank_IsNativeOnly_EvenWithTimeMarching()
    {
        Assert.Equal(WeatherRouteAction.NativeOnly,
            WeatherRouting.ResolveApplyAction(2, 0, WeatherApplyMode.Auto, inLoadedBank: true, hasTimeMarching: true));
    }

    // ── 3. 无天气始终原生写入 ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(WeatherApplyMode.Auto, 0u, false, true)]
    [InlineData(WeatherApplyMode.Native, 0u, true, false)]
    [InlineData(WeatherApplyMode.Preset, 0u, false, false)]
    [InlineData(WeatherApplyMode.Graft, 0u, false, true)]
    [InlineData(WeatherApplyMode.Graft, 129u, false, true)]
    [InlineData(WeatherApplyMode.Auto, 129u, true, true)]
    public void Route_WeatherZero_IsAlwaysNativeOnly(WeatherApplyMode mode, uint donor, bool inBank, bool marching)
    {
        Assert.Equal(WeatherRouteAction.NativeOnly, WeatherRouting.ResolveApplyAction(0, donor, mode, inBank, marching));
    }

    // ── 4. 外来天气分派 ───────────────────────────────────────────────────────────

    [Fact]
    public void Route_AutoForeignWithTimeMarching_IsGraft()
    {
        Assert.Equal(WeatherRouteAction.KeyframeGraft,
            WeatherRouting.ResolveApplyAction(15, 0, WeatherApplyMode.Auto, inLoadedBank: false, hasTimeMarching: true));
    }

    [Fact]
    public void Route_AutoForeignWithoutTimeMarching_IsUnifiedStatic()
    {
        Assert.Equal(WeatherRouteAction.UnifiedStatic,
            WeatherRouting.ResolveApplyAction(15, 0, WeatherApplyMode.Auto, inLoadedBank: false, hasTimeMarching: false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Route_PresetMode_IsUnifiedStatic(bool marching)
    {
        Assert.Equal(WeatherRouteAction.UnifiedStatic,
            WeatherRouting.ResolveApplyAction(15, 0, WeatherApplyMode.Preset, inLoadedBank: false, marching));
    }

    [Theory]
    [InlineData(WeatherApplyMode.Graft, 0u, false)]
    [InlineData(WeatherApplyMode.Graft, 0u, true)]
    [InlineData(WeatherApplyMode.Auto, 129u, false)]
    [InlineData(WeatherApplyMode.Auto, 129u, true)]
    public void Route_GraftOrDonor_IsGraft(WeatherApplyMode mode, uint donor, bool inBank)
    {
        Assert.Equal(WeatherRouteAction.KeyframeGraft, WeatherRouting.ResolveApplyAction(1, donor, mode, inBank, hasTimeMarching: false));
    }

    // ── 5. 广播天气 ───────────────────────────────────────────────────────────────

    private static byte Push(byte? over = null, uint donor = 0, byte cfgId = 0, bool cfgForced = false, bool loaded = true,
        bool overridden = false, byte display = 0, byte active = 0, byte def = 0)
        => WeatherRouting.ResolveEffectivePushWeather(over, donor, cfgId, cfgForced, loaded, overridden, display, active, def);

    [Fact]
    public void Push_Override_WinsVerbatim()
    {
        Assert.Equal(0, Push(over: 0, donor: 129, cfgId: 9, overridden: true, display: 9, active: 2));
        Assert.Equal(48, Push(over: 48, cfgId: 9, active: 2));
    }

    [Fact]
    public void Push_Donor_UsesConfigWeather()
    {
        Assert.Equal(9, Push(donor: 129, cfgId: 9, display: 9, active: 2));
    }

    [Fact]
    public void Push_ForeignCramWithoutDonor_KeepsDisplayWeather()
    {
        // 外来预设生效（ReplayActive）且 donor == 0：引擎字节仍是本图默认 2，必须广播显示中的 48。
        Assert.Equal(48, Push(cfgId: 48, cfgForced: true, overridden: true, display: 48, active: 2, def: 2));
        Assert.Equal(48, Push(cfgId: 0, cfgForced: false, overridden: true, display: 48, active: 2, def: 2));
    }

    [Fact]
    public void Push_ExplicitNone_StaysZero()
    {
        Assert.Equal(0, Push(cfgId: 0, cfgForced: true, active: 2, def: 2));
    }

    [Fact]
    public void Push_LoadedNotForced_ReadsActiveWeather()
    {
        Assert.Equal(3, Push(cfgId: 0, cfgForced: false, active: 3, def: 2));
        Assert.Equal(3, Push(cfgId: 7, cfgForced: true, active: 3, def: 2));
    }

    [Fact]
    public void Push_OverriddenButDisplayZero_FallsThrough()
    {
        Assert.Equal(0, Push(cfgId: 0, cfgForced: true, overridden: true, display: 0, active: 2));
        Assert.Equal(2, Push(cfgId: 0, cfgForced: false, overridden: true, display: 0, active: 2));
    }

    [Fact]
    public void Push_NotLoaded_UsesConfigThenDefault()
    {
        Assert.Equal(7, Push(cfgId: 7, loaded: false, active: 3, def: 2));
        Assert.Equal(2, Push(cfgId: 0, loaded: false, active: 3, def: 2));
    }

    // ── 6. Reassert 保留判定 ──────────────────────────────────────────────────────

    [Fact]
    public void Keep_EnvBankWeather()
    {
        Assert.True(WeatherRouting.ShouldReassertKeepHeldWeather(true, 120, 1010, inLegalList: false, inLoadedBank: true,
            weatherForced: false, isWeatherOverridden: false));
    }

    [Fact]
    public void Keep_LegalWeather()
    {
        Assert.True(WeatherRouting.ShouldReassertKeepHeldWeather(true, 3, 1010, inLegalList: true, inLoadedBank: false,
            weatherForced: false, isWeatherOverridden: false));
    }

    [Fact]
    public void Keep_ForeignOverriddenWeather()
    {
        Assert.True(WeatherRouting.ShouldReassertKeepHeldWeather(false, 0, 1010, inLegalList: false, inLoadedBank: false,
            weatherForced: false, isWeatherOverridden: true));
        Assert.True(WeatherRouting.ShouldReassertKeepHeldWeather(true, 48, 1010, inLegalList: false, inLoadedBank: false,
            weatherForced: true, isWeatherOverridden: true));
    }

    [Fact]
    public void Keep_ExplicitNone()
    {
        Assert.True(WeatherRouting.ShouldReassertKeepHeldWeather(true, 0, 1010, inLegalList: false, inLoadedBank: false,
            weatherForced: true, isWeatherOverridden: false));
    }

    [Fact]
    public void Keep_ForcedForeignWithoutOverride()
    {
        Assert.True(WeatherRouting.ShouldReassertKeepHeldWeather(true, 48, 1010, inLegalList: false, inLoadedBank: false,
            weatherForced: true, isWeatherOverridden: false));
    }

    [Fact]
    public void NoKeep_NoZoneLoaded()
    {
        Assert.False(WeatherRouting.ShouldReassertKeepHeldWeather(true, 3, 0, inLegalList: true, inLoadedBank: true,
            weatherForced: true, isWeatherOverridden: true));
    }

    [Fact]
    public void NoKeep_NoState()
    {
        Assert.False(WeatherRouting.ShouldReassertKeepHeldWeather(false, 3, 1010, inLegalList: true, inLoadedBank: true,
            weatherForced: true, isWeatherOverridden: false));
    }

    [Fact]
    public void NoKeep_UnforcedZeroOrForeign()
    {
        Assert.False(WeatherRouting.ShouldReassertKeepHeldWeather(true, 0, 1010, inLegalList: true, inLoadedBank: true,
            weatherForced: false, isWeatherOverridden: false));
        Assert.False(WeatherRouting.ShouldReassertKeepHeldWeather(true, 48, 1010, inLegalList: false, inLoadedBank: false,
            weatherForced: false, isWeatherOverridden: false));
    }
}

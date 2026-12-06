using System;

namespace HMSync.Services;

/// <summary>天气指令的应用模式：Auto 按天气库与昼夜表自动判断，其余为显式指定。</summary>
public enum WeatherApplyMode { Auto, Native, Preset, Graft }

/// <summary>天气最终走的应用路径，分别对应 SetWeatherNativeOnly / SetWeatherUnified / SetWeatherOrGraft。</summary>
public enum WeatherRouteAction { NativeOnly, UnifiedStatic, KeyframeGraft }

/// <summary><c>/hms mapweather</c> 解析结果。</summary>
public readonly record struct MapWeatherCommand(byte WeatherId, uint Donor, WeatherApplyMode Mode);

/// <summary>
/// 天气路由的纯逻辑：参数解析、应用路径选择、广播天气解析与 Reassert 保留判定。
/// 不依赖 Dalamud / Lumina / unsafe，测试项目直接链接本文件编译。
/// </summary>
public static class WeatherRouting
{
    /// <summary>
    /// 解析 <c>&lt;id&gt; [donor] [native|preset|graft]</c>，也接受 <c>&lt;id&gt; &lt;native|preset|graft&gt;</c>。
    /// 空串、非法 id、非法 donor、未知模式或多余参数返回 false。
    /// </summary>
    public static bool TryParseMapWeatherArgs(string? arg, out MapWeatherCommand cmd)
    {
        cmd = default;
        var toks = (arg ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (toks.Length == 0 || toks.Length > 3 || !byte.TryParse(toks[0], out var id)) return false;

        uint donor = 0;
        WeatherApplyMode? mode = null;
        if (toks.Length >= 2)
        {
            if (uint.TryParse(toks[1], out var d)) donor = d;
            else if (toks.Length == 2 && TryParseMode(toks[1], out var m2)) mode = m2;
            else return false;
        }
        if (toks.Length == 3)
        {
            if (mode.HasValue || !TryParseMode(toks[2], out var m3)) return false;
            mode = m3;
        }

        cmd = new MapWeatherCommand(id, donor, mode ?? (donor != 0 ? WeatherApplyMode.Graft : WeatherApplyMode.Auto));
        return true;
    }

    private static bool TryParseMode(string tok, out WeatherApplyMode mode)
    {
        switch (tok.ToLowerInvariant())
        {
            case "native": mode = WeatherApplyMode.Native; return true;
            case "preset": mode = WeatherApplyMode.Preset; return true;
            case "graft": mode = WeatherApplyMode.Graft; return true;
            default: mode = WeatherApplyMode.Auto; return false;
        }
    }

    /// <summary>
    /// 选择应用路径。本图天气库里的天气在 Auto 下一律原生写入，不会被外来昼夜表劫持；无天气（0）始终原生写入。
    /// </summary>
    public static WeatherRouteAction ResolveApplyAction(byte weatherId, uint donor, WeatherApplyMode mode, bool inLoadedBank, bool hasTimeMarching)
    {
        if (weatherId == 0) return WeatherRouteAction.NativeOnly;
        if (mode == WeatherApplyMode.Native) return WeatherRouteAction.NativeOnly;
        if (mode == WeatherApplyMode.Preset) return WeatherRouteAction.UnifiedStatic;
        if (mode == WeatherApplyMode.Graft || donor != 0) return WeatherRouteAction.KeyframeGraft;
        if (inLoadedBank) return WeatherRouteAction.NativeOnly;
        return hasTimeMarching ? WeatherRouteAction.KeyframeGraft : WeatherRouteAction.UnifiedStatic;
    }

    /// <summary>
    /// PushMapState 广播的天气。显式指定直接透传；嫁接广播已存的天气；已加载地图时，外来预设/嫁接生效中广播显示天气，
    /// 显式无天气广播 0，其余读引擎当前天气；未加载地图时回退到已存天气或本图默认天气。
    /// </summary>
    public static byte ResolveEffectivePushWeather(byte? weatherOverride, uint effectiveDonor, byte configWeatherId, bool configWeatherForced,
        bool isZoneLoaded, bool isWeatherOverridden, byte displayWeather, byte activeWeather, byte defaultWeather)
    {
        if (weatherOverride.HasValue) return weatherOverride.Value;
        if (effectiveDonor != 0) return configWeatherId;
        if (isZoneLoaded)
        {
            if (isWeatherOverridden && displayWeather != 0) return displayWeather;
            if (configWeatherForced && configWeatherId == 0) return 0;
            return activeWeather;
        }
        return configWeatherId != 0 ? configWeatherId : defaultWeather;
    }

    /// <summary>
    /// Reassert 是否保留当前天气（而不是打回本图默认）：外来预设/嫁接生效中、显式指定（含无天气），
    /// 或已存天气属于本图合法列表或天气库时返回 true。
    /// </summary>
    public static bool ShouldReassertKeepHeldWeather(bool hasState, byte weatherId, uint loadedZoneId, bool inLegalList, bool inLoadedBank,
        bool weatherForced, bool isWeatherOverridden)
    {
        if (loadedZoneId == 0) return false;
        if (isWeatherOverridden) return true;
        return hasState && (weatherForced || (weatherId != 0 && (inLegalList || inLoadedBank)));
    }
}

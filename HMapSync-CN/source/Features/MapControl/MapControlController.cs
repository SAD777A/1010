using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Plugin.Services;
using HMSync.Services;
using HMSync.Sync;
using HMSync.UI;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace HMSync.Features.MapControl;

/// <summary>
/// 地图环境控制：天气、时间、BGM、NPC 隐藏。房主一侧写入、广播（PushState）和加载后重新下发；成员一侧镜像房主的地图状态。
///
/// 状态来源：房主的选择存在 config.Map*（NPC 隐藏按地图存在 config.MapNpcHide）。stateCapture.MapState 是广播副本，
/// mapSettings 的同名字段是 Reassert 用的副本，两者都只由 <see cref="PushState"/>（房主）或 <see cref="ApplyHostState"/>
/// （成员）写入，不要在别处单独改。
///
/// 本地模式：不在会话中，或者是房主但还没加载虚拟地图时，天气、时间、BGM 只作用于当前真实地图，不保存也不广播。
/// 界面（HMSyncUI.DrawTimeAndWeather）和命令按同一规则判断，见 <see cref="LocalOnly"/>。
/// </summary>
public sealed class MapControlController
{
    private const int ReassertDelayFrames = 150;    // 加载后约 2.5 秒再重新下发（加载会覆盖天气和时间）
    private const int GuestReapplyDelayFrames = 120;
    private const int NudgeIntervalFrames = 20;     // 显式选天气后再广播两次，每次间隔约 0.33 秒
    private const int NudgeRepeats = 2;
    private const int SaveDelayFrames = 30;         // 配置延迟约 0.5 秒写盘，拖动时间滑块时不会每帧写文件

    private readonly IObjectTable objectTable;
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly HMSyncConfig config;
    private readonly RelaySyncService relay;
    private readonly ZoneLoadService zoneLoad;
    private readonly MapSettingsService mapSettings;
    private readonly StateCaptureService stateCapture;
    private readonly StateApplyService stateApply;
    private readonly NpcVisibilityService npcVisibility;

    private int reassertCountdown;
    private int guestReapplyCountdown;
    private int nudgeCountdown, nudgeReps;
    private byte? nudgeWeather;
    private uint? nudgeDonor;
    private int saveCountdown;

    // 成员一侧上次应用的值：房主拖动时间滑块时每帧都会推送新版本号，只在值变化时重新接管天气和重播 BGM。
    private uint lastAppliedBgm;
    private int lastAppliedWeather = -1;
    private uint lastAppliedDonor = uint.MaxValue;

    public MapControlController(IObjectTable objectTable, IChatGui chat, IPluginLog log, HMSyncConfig config,
        RelaySyncService relay, ZoneLoadService zoneLoad, MapSettingsService mapSettings, StateCaptureService stateCapture,
        StateApplyService stateApply, NpcVisibilityService npcVisibility)
    {
        this.objectTable = objectTable;
        this.chat = chat;
        this.log = log;
        this.config = config;
        this.relay = relay;
        this.zoneLoad = zoneLoad;
        this.mapSettings = mapSettings;
        this.stateCapture = stateCapture;
        this.stateApply = stateApply;
        this.npcVisibility = npcVisibility;
    }

    /// <summary>房主（或单人）且已加载虚拟地图：设置立即生效并广播。</summary>
    public bool Live => relay.HasMapAuthority && zoneLoad.IsZoneLoaded;

    /// <summary>只作用于当前真实地图（不保存、不广播）：不在会话中，或是房主但还没加载虚拟地图。</summary>
    public bool LocalOnly => !relay.IsSessionActive || (relay.HasMapAuthority && !zoneLoad.IsZoneLoaded);

    /// <summary>加载后的重新下发还没执行（拍照收藏要等它先落地）。</summary>
    public bool ReassertPending => reassertCountdown > 0;

    // ── 房主：广播 ───────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 把房主的地图设置写入广播副本和 mapSettings，递增版本号（随下一帧位置同步发给成员），并安排保存配置。
    ///
    /// 天气广播规则（v0.7.475 起"广播现实而非意图"，细则见 WeatherRouting.ResolveEffectivePushWeather）：
    ///   • 显式选择（weatherOverride）原样广播，包括 0（无天气）和调试天气。刚写入的天气引擎下一帧才显示，读回会落后一拍。
    ///   • 其他推送（加载后、改时间、改 BGM、改 NPC）读引擎当前显示的天气，房主和成员不各自解析，避免分歧。
    ///   • weatherForcedOverride 区分显式选择（成员照搬）和本图原生天气（成员用自己的原生天气，NB-44）。
    /// BGM 广播解析后的具体曲目，从不广播 0，成员原样播放。
    /// </summary>
    public void PushState(byte? weatherOverride = null, uint? donorOverride = null, bool? weatherForcedOverride = null)
    {
        uint donor = donorOverride ?? config.MapWeatherDonor;
        bool forced = weatherForcedOverride ?? config.MapWeatherForced;
        bool zoneLoaded = zoneLoad.IsZoneLoaded;
        byte weather = WeatherRouting.ResolveEffectivePushWeather(
            weatherOverride, donor, config.MapWeatherId, forced, zoneLoaded,
            mapSettings.IsWeatherOverridden, mapSettings.GetDisplayWeather(), mapSettings.GetActiveWeather(),
            zoneLoaded ? (byte)0 : mapSettings.GetDefaultWeather(zoneLoad.CurrentLoadedZone));
        uint bgm = config.MapBgmId != 0 ? config.MapBgmId : mapSettings.GetDefaultBgm(zoneLoad.CurrentLoadedZone);
        uint[]? hiddenNpcs = config.MapHiddenNpcDataIds.Count > 0 ? config.MapHiddenNpcDataIds.ToArray() : null;

        ref var s = ref stateCapture.MapState;
        s.WeatherId = weather;
        s.WeatherDonor = donor;
        s.WeatherForced = forced;
        s.TimeForced = config.MapTimeForced;
        s.EorzeaHour = config.MapEorzeaHour;
        s.EorzeaMinute = config.MapEorzeaMinute;
        s.BgmId = bgm;
        s.RemoveNpcs = config.MapRemoveNpcs;
        s.HideQuestSigns = config.MapHideQuestSigns;
        s.HiddenNpcDataIds = hiddenNpcs;
        s.Epoch++;

        mapSettings.WeatherId = weather;
        mapSettings.WeatherDonor = donor;
        mapSettings.WeatherForced = forced;
        mapSettings.TimeForced = config.MapTimeForced;
        mapSettings.EorzeaHour = config.MapEorzeaHour;
        mapSettings.EorzeaMinute = config.MapEorzeaMinute;
        mapSettings.BgmId = bgm;
        mapSettings.RemoveNpcs = config.MapRemoveNpcs;
        mapSettings.HideQuestSigns = config.MapHideQuestSigns;
        mapSettings.MarkStateSet();

        if (Live) DriveNpcVisibility(config.MapRemoveNpcs, config.MapHideQuestSigns, hiddenNpcs);
        RequestSave();
    }

    /// <summary>
    /// 显式选天气后再广播两次（NB-40）。单次推送可能丢失或成员正忙于加载，重复推送对已应用的成员无影响
    /// （成员按值变化判断）。重复的是同一个显式值，不读引擎。
    /// </summary>
    public void ArmNudge(byte? weather, uint? donor)
    {
        nudgeWeather = weather;
        nudgeDonor = donor;
        nudgeReps = NudgeRepeats;
        nudgeCountdown = NudgeIntervalFrames;
    }

    /// <summary>把天气记为房主的显式选择（成员照搬，NB-44）。只写状态，不应用、不广播。</summary>
    public void MarkExplicitWeather(byte weather, uint donor)
    {
        config.MapWeatherId = weather;
        config.MapWeatherDonor = donor;
        config.MapWeatherForced = true;
        mapSettings.WeatherForced = true;
    }

    /// <summary>天气已经应用到引擎后调用：记为显式选择，地图已加载时广播并补发。</summary>
    public void CommitExplicitWeather(byte weather, uint donor)
    {
        MarkExplicitWeather(weather, donor);
        if (Live)
        {
            PushState(weather, donor, weatherForcedOverride: true);
            ArmNudge(weather, donor);
        }
        else RequestSave();
    }

    // ── 房主：加载与接任 ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 房主开始加载新地图：清掉上一张图的天气和 BGM 选择（不跨地图保留，新图跟随自己的默认值），
    /// 清掉成员侧的应用记录，并安排加载完成后重新下发。
    /// </summary>
    public void ResetPicksForLoad()
    {
        config.MapWeatherId = 0;
        config.MapWeatherDonor = 0;
        config.MapWeatherForced = false;   // NB-44：加载后的重新下发带 forced=false，成员用自己的原生天气
        mapSettings.WeatherId = 0;
        mapSettings.WeatherDonor = 0;
        mapSettings.WeatherForced = false;
        config.MapBgmId = 0;               // 0 = 跟随新地图默认音乐
        mapSettings.BgmId = 0;
        ResetGuestLatches();
    }

    /// <summary>加载后约 2.5 秒重新下发房主的地图状态。同时取消上一张图未完成的补发，避免把旧天气发到新图。</summary>
    public void ArmReassert()
    {
        reassertCountdown = ReassertDelayFrames;
        nudgeReps = 0;
        nudgeCountdown = 0;
    }

    /// <summary>
    /// 接任房主时（S330c）继承上一位房主的地图状态，版本号接着往下走。config 也要一起写入：
    /// 之后任何一次推送（例如拖时间、改 NPC）都从 config 读取，否则会用本机旧配置把成员的时间、BGM、NPC 隐藏改回去。
    /// </summary>
    public void InheritHostState(TransformData inherited)
    {
        config.MapWeatherId = inherited.MapWeatherId;
        config.MapWeatherDonor = inherited.MapWeatherDonor;
        config.MapWeatherForced = inherited.MapWeatherForced;
        mapSettings.WeatherForced = inherited.MapWeatherForced;
        config.MapTimeForced = inherited.MapTimeForced;
        config.MapEorzeaHour = inherited.MapEorzeaHour;
        config.MapEorzeaMinute = inherited.MapEorzeaMinute;
        config.MapBgmId = inherited.MapBgmId;
        config.MapRemoveNpcs = inherited.MapRemoveNpcs;
        config.MapHideQuestSigns = inherited.MapHideQuestSigns;
        config.MapHiddenNpcDataIds = inherited.MapHiddenNpcDataIds is { Length: > 0 } ids
            ? new HashSet<uint>(ids) : new HashSet<uint>();

        ref var s = ref stateCapture.MapState;
        s.WeatherId = inherited.MapWeatherId;
        s.WeatherDonor = inherited.MapWeatherDonor;
        s.WeatherForced = inherited.MapWeatherForced;
        s.TimeForced = inherited.MapTimeForced;
        s.EorzeaHour = inherited.MapEorzeaHour;
        s.EorzeaMinute = inherited.MapEorzeaMinute;
        s.BgmId = inherited.MapBgmId;
        s.RemoveNpcs = inherited.MapRemoveNpcs;
        s.HideQuestSigns = inherited.MapHideQuestSigns;
        s.HiddenNpcDataIds = inherited.MapHiddenNpcDataIds;
        s.Epoch = inherited.MapStateEpoch;   // 接着上一位房主的版本号，不从头开始
        log.Information("[HMSync] Inherited map-state on host promotion (epoch " + inherited.MapStateEpoch + ").");
    }

    // ── 成员：镜像房主 ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 成员应用房主广播的地图状态（框架线程）。状态始终记下，只有本地已加载地图时才写引擎。
    /// 天气原样照搬，包括 0（v0.7.475）：房主广播的就是它看到的天空，成员不再自行解析。
    /// </summary>
    public void ApplyHostState(TransformData td)
    {
        mapSettings.WeatherId = td.MapWeatherId;
        mapSettings.WeatherDonor = td.MapWeatherDonor;
        mapSettings.TimeForced = td.MapTimeForced;
        mapSettings.EorzeaHour = td.MapEorzeaHour;
        mapSettings.EorzeaMinute = td.MapEorzeaMinute;
        mapSettings.BgmId = td.MapBgmId;
        mapSettings.RemoveNpcs = td.MapRemoveNpcs;
        mapSettings.HideQuestSigns = td.MapHideQuestSigns;
        mapSettings.MarkStateSet();
        if (!zoneLoad.IsZoneLoaded) return;

        // b184：只在 (天气, donor) 变化时重新接管，否则房主拖时间时每帧都会重启昼夜嫁接。
        if (td.MapWeatherId != lastAppliedWeather || td.MapWeatherDonor != lastAppliedDonor)
        {
            // NB-44：显式选择走完整路由（外来预设、昼夜嫁接、物件）；本图原生天气只做原生写入，
            // 不能走嫁接（Magna Glacies 1010：原生字节带昼夜表，会被嫁接成城市天空）。
            // 两种都取消 NB-43 的黑天补救：它会独立重新解析，把正常偏暗的副本天空误判成黑天。
            if (td.MapWeatherForced)
                mapSettings.SetWeatherOrGraft(td.MapWeatherId, td.MapWeatherDonor);
            else
                mapSettings.SetWeatherNativeOnly(td.MapWeatherId);
            mapSettings.CancelNativeSkyVerify();
            lastAppliedWeather = td.MapWeatherId;
            lastAppliedDonor = td.MapWeatherDonor;
        }
        if (td.MapTimeForced) mapSettings.ApplyTime(td.MapEorzeaHour, td.MapEorzeaMinute);
        else mapSettings.DisableTimeOverride();
        // BGM：房主广播的是解析后的具体曲目，原样播放；只在变化时重播，拖时间不会让音乐重头开始。
        if (td.MapBgmId != 0 && td.MapBgmId != lastAppliedBgm)
            mapSettings.PlayBgm(td.MapBgmId);
        lastAppliedBgm = td.MapBgmId;
        DriveNpcVisibility(td.MapRemoveNpcs, td.MapHideQuestSigns, td.MapHiddenNpcDataIds);
    }

    /// <summary>清掉成员侧的应用记录，下一次收到的状态会完整重新应用。换图、离开会话时调用。</summary>
    public void ResetGuestLatches()
    {
        lastAppliedBgm = 0;
        ResetWeatherLatch();
    }

    /// <summary>
    /// 只清天气的应用记录（BGM 不重播）。房主转交后被降级时用：新房主的第一次广播如果恰好和旧记录相同，会被跳过（NB-45）。
    /// </summary>
    public void ResetWeatherLatch()
    {
        lastAppliedWeather = -1;
        lastAppliedDonor = uint.MaxValue;
    }

    /// <summary>成员加载完新地图后，等地图真正加载好再强制重新应用一次房主状态（S327j）。</summary>
    public void ArmGuestReapply()
    {
        guestReapplyCountdown = GuestReapplyDelayFrames;
        ResetGuestLatches();
    }

    // ── 每帧 ─────────────────────────────────────────────────────────────────────────────────────────────

    public void Tick()
    {
        TickReassert();
        TickNudge();
        TickGuestReapply();
        if (saveCountdown > 0 && --saveCountdown == 0) config.Save();
    }

    /// <summary>立即写入待保存的配置（插件卸载时调用）。</summary>
    public void Flush()
    {
        if (saveCountdown <= 0) return;
        saveCountdown = 0;
        config.Save();
    }

    private void RequestSave() => saveCountdown = SaveDelayFrames;

    // NB-25：倒计时只是最短等待，地图没加载完就一直等。广播 Reassert 解析出的天气，而不是引擎显示值（加载时会滞后）。
    private void TickReassert()
    {
        if (reassertCountdown <= 0) return;
        if (--reassertCountdown > 0 || !relay.HasMapAuthority) return;
        if (!zoneLoad.IsZoneLoaded)
        {
            reassertCountdown = 1;
            return;
        }
        // NB-20：先换成这张图保存的 NPC 隐藏设置，再推送。
        config.LoadNpcHideCache(zoneLoad.CurrentLoadedZone);
        byte resolvedWeather = mapSettings.Reassert(zoneLoad.CurrentLoadedZone);
        PushState(resolvedWeather);
        log.Debug("[HMSync] [WX-REASSERT] host reassert broadcast: zone=" + zoneLoad.CurrentLoadedZone
            + " resolvedWeather=" + resolvedWeather + " (" + mapSettings.WeatherName(resolvedWeather) + ")");
    }

    private void TickNudge()
    {
        if (nudgeCountdown <= 0) return;
        if (--nudgeCountdown > 0) return;
        if (relay.HasMapAuthority) PushState(nudgeWeather, nudgeDonor);
        if (--nudgeReps > 0) nudgeCountdown = NudgeIntervalFrames;
    }

    // S328ab：倒计时到 0 时地图可能还在加载，此时应用会被跳过却消耗掉版本号，所以要等地图加载完。
    private void TickGuestReapply()
    {
        if (guestReapplyCountdown <= 0) return;
        if (--guestReapplyCountdown > 0 || relay.HasMapAuthority) return;
        if (zoneLoad.IsZoneLoaded) stateApply.ForceMapStateReapply();
        else guestReapplyCountdown = 1;
    }

    // ── 天气 ─────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>按 WeatherRouting.ResolveApplyAction 写入天气：本图天气库内走原生写入，外来天气走静态预设或嫁接。</summary>
    public string ApplyRoutedWeather(MapWeatherCommand cmd)
    {
        var action = WeatherRouting.ResolveApplyAction(cmd.WeatherId, cmd.Donor, cmd.Mode,
            mapSettings.IsWeatherInLoadedBank(cmd.WeatherId), mapSettings.HasTimeMarchingSet(cmd.WeatherId));
        return action switch
        {
            WeatherRouteAction.NativeOnly => mapSettings.SetWeatherNativeOnly(cmd.WeatherId),
            WeatherRouteAction.UnifiedStatic => mapSettings.SetWeatherUnified(cmd.WeatherId),
            _ => mapSettings.SetWeatherOrGraft(cmd.WeatherId, cmd.Donor),
        };
    }

    /// <summary>`/hms mapweather &lt;id&gt; [donor] [native|preset|graft]`。</summary>
    public void SetWeather(string? arg)
    {
        if (!relay.HasMapAuthority && !LocalOnly) { chat.Print("[HMSync] 只有房主可以设置地图天气。"); return; }
        if (!WeatherRouting.TryParseMapWeatherArgs(arg, out var cmd))
        { chat.Print("[HMSync] 用法：/hms mapweather <ID> [donor] [native|preset|graft]（0 = 无天气）。"); return; }
        ApplyWeather(cmd, announce: true);
    }

    /// <summary>
    /// 应用一次天气选择。本地模式只写当前真实地图；房主模式先应用（v0.7.475：先应用再广播），记为显式选择，广播并补发。
    /// 访客调用时什么也不做。announce 为 true 时本地模式在聊天框确认（命令用；界面点击不刷屏）。
    /// </summary>
    public void ApplyWeather(MapWeatherCommand cmd, bool announce = false)
    {
        bool local = LocalOnly;
        if (!relay.HasMapAuthority && !local) return;
        byte wid = cmd.WeatherId;
        if (local)
        {
            var localResult = ApplyRoutedWeather(cmd);
            if (announce)
            {
                chat.Print("[HMSync] 天气已设为 " + mapSettings.WeatherName(wid) + "（仅本地）。");
                if (config.ShowDebugCommands) chat.Print(localResult);
            }
            return;
        }
        // v0.7.475：先应用再广播；显式选择原样广播并补发。
        string? result = Live ? ApplyRoutedWeather(cmd) : null;
        MarkExplicitWeather(wid, cmd.Donor);
        PushState(wid, cmd.Donor, weatherForcedOverride: true);
        ArmNudge(wid, cmd.Donor);
        if (config.ShowDebugCommands)
            chat.Print("[HMSync] 地图天气已设为 " + mapSettings.WeatherName(wid) + (Live ? "。" + result : "（已保存，加载地图时生效）。"));
    }

    /// <summary>界面「环境天气」按钮：只接受当前天气库内的天气，原生写入并记为显式选择。</summary>
    public void PickEnvWeather(byte id)
    {
        if (relay.IsSessionActive && !relay.HasMapAuthority) return;   // 联机访客无权改房间天气
        if (id != 0 && !mapSettings.IsWeatherInLoadedBank(id))
        {
            chat.Print("[HMSync] 天气 " + id + " 不在当前天气库中，已跳过写入。");
            return;
        }
        // SetWeatherNativeOnly 会先停掉外来预设和嫁接；Reassert 按 WeatherForced 保留这次选择。
        mapSettings.SetWeatherNativeOnly(id);
        CommitExplicitWeather(id, 0);
    }

    // ── 时间 ─────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>写入房主时间并冻结或释放，不广播（调用方负责 PushState）。</summary>
    public void ApplyHostTimeLocal(ushort hour, byte minute, bool forced)
    {
        config.MapEorzeaHour = hour;
        config.MapEorzeaMinute = minute;
        config.MapTimeForced = forced;
        if (forced) mapSettings.ApplyTime(hour, minute);
        else mapSettings.DisableTimeOverride();
    }

    /// <summary>界面时间滑块、冻结、重置的统一入口（S327g）。拖动时每帧调用：不发聊天，配置延迟保存。</summary>
    public void SetHostTime(ushort hour, byte minute, bool forced)
    {
        ApplyHostTimeLocal(hour, minute, forced);
        PushState();
    }

    /// <summary>`/hms maptime &lt;小时&gt;[:分钟] | off`。</summary>
    public void SetTime(string? arg)
    {
        bool local = LocalOnly;
        if (!relay.HasMapAuthority && !local) { chat.Print("[HMSync] 只有房主可以设置地图时间。"); return; }
        var a = arg?.Trim() ?? "";
        if (a.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            if (local) { mapSettings.DisableTimeOverride(); chat.Print("[HMSync] 已取消时间锁定（仅本地）。"); return; }
            config.MapTimeForced = false;
            if (Live) mapSettings.DisableTimeOverride();
            PushState();
            chat.Print("[HMSync] 已取消地图时间锁定（时间正常流逝）。");
            return;
        }
        var parts = a.Split(':');
        if (parts.Length == 0 || !int.TryParse(parts[0], out int hour))
        { chat.Print("[HMSync] 用法：/hms maptime <小时 0-23>[:分钟] | off"); return; }
        int minute = 0;
        if (parts.Length > 1) int.TryParse(parts[1], out minute);
        ushort h = (ushort)Math.Clamp(hour, 0, 23);
        byte m = (byte)Math.Clamp(minute, 0, 59);
        if (local)
        {
            mapSettings.ApplyTime(h, m);
            chat.Print("[HMSync] 时间 → " + h + ":" + m.ToString("D2") + "（仅本地，已锁定）。");
            return;
        }
        config.MapTimeForced = true;
        config.MapEorzeaHour = h;
        config.MapEorzeaMinute = m;
        if (Live) mapSettings.ApplyTime(h, m);
        PushState();
        chat.Print("[HMSync] 地图时间 → " + h + ":" + m.ToString("D2") + (Live ? "（已锁定）。" : "（已保存，加载地图时生效）。"));
    }

    // ── BGM ─────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>`/hms mapbgm &lt;id&gt; | stop`。房主改 BGM 不发聊天提示（音乐页会显示当前曲目）。</summary>
    public void SetBgm(string? arg)
    {
        bool local = LocalOnly;
        if (!relay.HasMapAuthority && !local) { chat.Print("[HMSync] 只有房主可以设置地图 BGM。"); return; }
        var a = arg?.Trim() ?? "";
        if (a.Equals("stop", StringComparison.OrdinalIgnoreCase)) a = "0";
        if (!uint.TryParse(a, out var bid)) { chat.Print("[HMSync] 用法：/hms mapbgm <ID> | stop（0 或 stop = 静音）。"); return; }
        if (local)
        {
            if (bid == 0) mapSettings.StopBgm(); else mapSettings.PlayBgm(bid);
            chat.Print("[HMSync] BGM " + (bid == 0 ? "已停止" : "→ " + mapSettings.BgmName(bid)) + "（仅本地）。");
            return;
        }
        config.MapBgmId = bid;
        PushState();
        if (Live) mapSettings.PlayBgm(bid);
    }

    /// <summary>界面显示的当前 BGM 名称（房主选择的曲目，跟随默认时为空）。</summary>
    public string BgmNowPlaying() => config.MapBgmId == 0 ? "" : mapSettings.BgmName(config.MapBgmId);

    // ── NPC 隐藏 ─────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>`/hms npc on|off`：隐藏所有事件 NPC（保留木人）。只能在会话中由房主设置，按地图保存。</summary>
    public void SetRemoveNpcs(string? arg)
    {
        if (!relay.HasMapAuthority) { chat.Print("[HMSync] 只有房主可以设置隐藏 NPC。"); return; }
        config.MapRemoveNpcs = IsOn(arg);
        SaveNpcHides();
        chat.Print("[HMSync] 隐藏 NPC" + (config.MapRemoveNpcs ? "已开启（隐藏事件 NPC，保留木人）。" : "已关闭（NPC 已恢复）。")
            + (Live ? "" : "（已保存，加载地图时生效）。"));
    }

    /// <summary>`/hms qbubble on|off`：隐藏头顶任务标记（保留 NPC）。</summary>
    public void SetHideQuestSigns(string? arg)
    {
        if (!relay.HasMapAuthority) { chat.Print("[HMSync] 只有房主可以设置隐藏任务标记。"); return; }
        config.MapHideQuestSigns = IsOn(arg);
        SaveNpcHides();
        chat.Print("[HMSync] 隐藏任务标记" + (config.MapHideQuestSigns ? "已开启（隐藏头顶任务标记，保留 NPC）。" : "已关闭（任务标记已恢复）。")
            + (Live ? "" : "（已保存，加载地图时生效）。"));
    }

    /// <summary>NB-20：切换当前地图上某个 NPC（ENpc DataId）的单独隐藏，按地图保存并广播。</summary>
    public void ToggleHiddenNpc(uint dataId)
    {
        if (!relay.HasMapAuthority || dataId == 0) return;
        if (!config.MapHiddenNpcDataIds.Add(dataId)) config.MapHiddenNpcDataIds.Remove(dataId);
        SaveNpcHides();
    }

    /// <summary>NB-20：清除当前地图所有单独隐藏的 NPC（不影响"隐藏全部"和"隐藏任务标记"）。</summary>
    public void RestoreHiddenNpcs()
    {
        if (!relay.HasMapAuthority || config.MapHiddenNpcDataIds.Count == 0) return;
        config.MapHiddenNpcDataIds.Clear();
        SaveNpcHides();
    }

    /// <summary>
    /// NB-20：当前渲染中的事件 NPC，供点选隐藏的标记层使用（界面绘制时调用，主线程）。
    /// 只取有 DrawObject 的 NPC，没渲染的点不中；没有 DataId 的导演生成角色无法同步隐藏，跳过。
    /// </summary>
    public unsafe IReadOnlyList<HMSyncUI.NpcDotInfo> BuildNpcDots()
    {
        var list = new List<HMSyncUI.NpcDotInfo>();
        foreach (var obj in objectTable)
        {
            if (obj.ObjectKind != ObjectKind.EventNpc) continue;
            var native = (GameObject*)obj.Address;
            if (native == null || native->DrawObject == null) continue;
            uint dataId = native->BaseId;
            if (dataId == 0) continue;
            var pos = obj.Position;
            pos.Y += 1.0f;   // 抬到头部高度，方便点击
            list.Add(new HMSyncUI.NpcDotInfo(pos, dataId, obj.Name.TextValue ?? "", config.MapHiddenNpcDataIds.Contains(dataId)));
        }
        return list;
    }

    /// <summary>
    /// 按三种模式启停 NPC 清理服务（S328aa）：任一开启时启动（已运行时只更新模式），全部关闭时停止并恢复所有 NPC。
    /// </summary>
    private void DriveNpcVisibility(bool despawn, bool hideQuestSigns, uint[]? granularHidden)
    {
        bool anyGranular = granularHidden != null && granularHidden.Length > 0;
        if (despawn || hideQuestSigns || anyGranular)
        {
            npcVisibility.SetModes(despawn, hideQuestSigns, granularHidden);
            npcVisibility.Start();
        }
        else
        {
            npcVisibility.Stop();
        }
    }

    // NPC 隐藏按地图保存（当前加载的虚拟地图，未加载时不记录），然后广播。
    private void SaveNpcHides()
    {
        uint zone = zoneLoad.IsZoneLoaded ? zoneLoad.CurrentLoadedZone : 0u;
        if (zone != 0) config.SaveNpcHideCache(zone);
        PushState();
    }

    private static bool IsOn(string? arg) => (arg?.Trim() ?? "").Equals("on", StringComparison.OrdinalIgnoreCase);
}

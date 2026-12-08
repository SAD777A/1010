using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using HMSync.Features.CutsceneDressing;
using HMSync.Features.MapControl;
using HMSync.Features.MapEffects;
using HMSync.Features.Movement;
using HMSync.Services;
using HMSync.Sync;

namespace HMSync.Features.Bookmarks;

/// <summary>拍照收藏夹需要主类提供的场景信息和加载入口。</summary>
public interface IBookmarkSceneHost
{
    /// <summary>当前过场舞台的 Key（bg 或 bg#row）；普通地图返回 null。</summary>
    string? CurrentStageKey();

    /// <summary>当前地图的布局版本 Key；默认布局返回 0。</summary>
    uint CurrentLayoutKey();

    string StageDisplayName(string stageKey);

    /// <summary>换布局版本时正在经过中转旅馆。</summary>
    bool LayoutHopPending { get; }

    uint LayoutHopZone { get; }

    /// <summary>开单人会话，返回之后是否在会话中（失败原因已在聊天框说明）。</summary>
    bool StartSoloSession();

    /// <summary>加载收藏对应的场景。返回 false 表示被拒绝（原因已在聊天框说明）。</summary>
    bool LoadBookmarkScene(PhotoBookmark bm);

    void ApplySceneLayers(uint zone, List<uint> hiddenLayerIds);
}

/// <summary>
/// 拍照收藏夹。
/// 抓取：读当前场景、机位、天气时间、氛围和机关图层，生成一条 PhotoBookmark（UI 绘制期间调用，处在主线程）。
/// 载入：已在同一场景时立刻还原状态；否则先加载场景，等加载、Reassert 和开场机关状态都落地后再还原，
/// 避免 Reassert 把收藏里的天气、NPC 设置打回本图默认。由插件主类每帧调用 <see cref="Tick"/>。
/// </summary>
public sealed class PhotoBookmarkController
{
    private readonly IObjectTable objectTable;
    private readonly IClientState clientState;
    private readonly IChatGui chat;
    private readonly HMSyncConfig config;
    private readonly RelaySyncService relay;
    private readonly ZoneLoadService zoneLoad;
    private readonly CutsceneDressingService dressing;
    private readonly MapSettingsService mapSettings;
    private readonly MapControlController mapControl;
    private readonly MapEffectService mapEffects;
    private readonly MapEffectSceneController mapEffectScene;
    private readonly LightsOutService lightsOut;
    private readonly MovementController movement;
    private readonly IBookmarkSceneHost host;

    private PhotoBookmark? pendingBookmark;
    private uint pendingBookmarkStartGen;
    private int pendingBookmarkSettleFrames;
    private int pendingBookmarkTimeout;     // 等待场景加载完成的帧数上限
    private int pendingBookmarkHardCap;     // 整个流程的帧数上限，防止任何等待条件卡住

    public PhotoBookmarkController(IObjectTable objectTable, IClientState clientState, IChatGui chat, HMSyncConfig config,
        RelaySyncService relay, ZoneLoadService zoneLoad, CutsceneDressingService dressing, MapSettingsService mapSettings,
        MapControlController mapControl, MapEffectService mapEffects, MapEffectSceneController mapEffectScene,
        LightsOutService lightsOut, MovementController movement, IBookmarkSceneHost host)
    {
        this.objectTable = objectTable;
        this.clientState = clientState;
        this.chat = chat;
        this.config = config;
        this.relay = relay;
        this.zoneLoad = zoneLoad;
        this.dressing = dressing;
        this.mapSettings = mapSettings;
        this.mapControl = mapControl;
        this.mapEffects = mapEffects;
        this.mapEffectScene = mapEffectScene;
        this.lightsOut = lightsOut;
        this.movement = movement;
        this.host = host;
    }

    /// <summary>放弃等待中的跨场景还原（加载被拒绝时调用）。</summary>
    public void CancelPending() => pendingBookmark = null;

    public PhotoBookmark Capture(PhotoBookmarkCaptureRequest req)
    {
        bool loaded = zoneLoad.IsZoneLoaded;
        bool live = mapControl.Live;
        uint zone = zoneLoad.CurrentLoadedZone != 0 ? zoneLoad.CurrentLoadedZone : clientState.TerritoryType;
        string? stageKey = host.CurrentStageKey();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var bm = new PhotoBookmark
        {
            Name = req.Name,
            Tag = req.Tag,
            Note = req.Note,
            CreatedAtUnix = now,
            UpdatedAtUnix = now,
            TerritoryId = zone,
            StageBg = stageKey,
            DressingRow = loaded ? dressing.ActiveRow : 0u,
            LayoutKey = host.CurrentLayoutKey(),
            ZoneDisplayName = stageKey != null ? host.StageDisplayName(stageKey) : (zone != 0 ? mapSettings.GetZoneName(zone) : ""),
            ApplyPosition = req.ApplyPosition,
            ApplyWeather = req.ApplyWeatherTime,
            ApplyTime = req.ApplyWeatherTime,
            ApplyAtmosphere = req.ApplyAtmosphere,
            ApplyMapEffects = req.ApplyMapEffects && loaded,   // 机关和图层只对已加载的虚拟地图有意义
        };

        var player = objectTable.LocalPlayer;
        if (player != null)
        {
            var p = player.Position;
            bm.Position = new[] { p.X, p.Y, p.Z, player.Rotation };
        }
        else bm.ApplyPosition = false;

        // 天气：显示天气（外来预设/嫁接生效时是用户选的天气，而不是引擎里的本图原生字节）。嫁接来源只在房主实况下有效。
        bm.WeatherId = mapSettings.GetDisplayWeather();
        bm.WeatherDonor = live && mapSettings.IsWeatherOverridden ? config.MapWeatherDonor : 0u;
        bm.WeatherNative = !mapSettings.IsWeatherOverridden && bm.WeatherDonor == 0;

        var (h, m) = mapSettings.GetEorzeaTimeOfDay();
        bm.TimeFrozen = mapSettings.IsTimeOverridden() || (live && config.MapTimeForced);
        bm.EorzeaHour = (ushort)Math.Clamp(h, 0, 23);
        bm.EorzeaMinute = (byte)Math.Clamp(m, 0, 59);

        bm.BgmId = live && config.MapBgmId != 0 ? config.MapBgmId : mapSettings.GetCurrentBgm();
        bm.StageLightsOut = lightsOut.StageLightsSuppressed;
        bm.HideVfx = lightsOut.VfxSuppressed;
        bm.RemoveNpcs = loaded && config.MapRemoveNpcs;
        bm.HideQuestSigns = loaded && config.MapHideQuestSigns;

        // 机关与图层：与阶段预设相同的收集逻辑。
        if (loaded)
        {
            mapEffectScene.CollectState(zoneLoad.CurrentLoadedZone, bm.Effects, bm.Festivals, bm.ShownSlotObjects);
            bm.HiddenLayers = new List<uint>(req.HiddenLayers ?? new List<uint>());
        }
        return bm;
    }

    private bool IsSceneCurrent(PhotoBookmark bm)
    {
        if (!zoneLoad.IsZoneLoaded || zoneLoad.IsTransitioning) return false;
        string? cur = host.CurrentStageKey();
        if (!string.IsNullOrEmpty(bm.StageBg)) return cur == bm.StageBg;
        return cur == null && zoneLoad.ActiveStageBg == null && zoneLoad.CurrentLoadedZone == bm.TerritoryId
               && (bm.LayoutKey == 0 || host.CurrentLayoutKey() == bm.LayoutKey);
    }

    public void Load(PhotoBookmark bm)
    {
        if (!relay.IsSessionActive)
        {
            if (!config.FavoriteAutoStartSolo)
            {
                chat.Print("[HMSync] 请先开启单人会话或创建房间后再加载收藏场景。");
                return;
            }
            if (!host.StartSoloSession()) return;   // 失败原因已在聊天框说明
        }
        if (!relay.HasMapAuthority)
        {
            chat.Print("[HMSync] 只有房主或单人模式下才能加载收藏场景。");
            return;
        }

        if (IsSceneCurrent(bm))
        {
            pendingBookmark = null;
            ApplySceneState(bm);   // 同一场景：直接切机位/天气/时间/机关，不重新加载
            return;
        }

        pendingBookmark = bm;
        pendingBookmarkStartGen = zoneLoad.LoadGeneration;
        pendingBookmarkSettleFrames = 90;
        pendingBookmarkTimeout = 600;
        pendingBookmarkHardCap = 3600;
        if (!host.LoadBookmarkScene(bm)) pendingBookmark = null;
    }

    public void Tick()
    {
        var bm = pendingBookmark;
        if (bm == null) return;
        if (!relay.IsSessionActive || --pendingBookmarkHardCap <= 0) { pendingBookmark = null; return; }

        // 换布局版本时会先经过旅馆再冷加载目标，中转期间不算到达。
        bool zoneLoadedNow = zoneLoad.IsZoneLoaded && !zoneLoad.IsTransitioning
                             && zoneLoad.LoadGeneration != pendingBookmarkStartGen
                             && !host.LayoutHopPending
                             && (zoneLoad.CurrentLoadedZone != host.LayoutHopZone || bm.TerritoryId == host.LayoutHopZone);
        if (!zoneLoadedNow)
        {
            if (--pendingBookmarkTimeout <= 0)
            {
                pendingBookmark = null;
                chat.Print("[HMSync] 收藏场景「" + bm.Name + "」加载超时，未还原机位与天气。");
            }
            return;
        }
        // 目标一致性校验：如果载入途中玩家手动切去了别的地图/过场，放弃旧的待还原收藏，避免误套机位和机关。
        bool matchesTarget = !string.IsNullOrEmpty(bm.StageBg)
            ? host.CurrentStageKey() == bm.StageBg
            : zoneLoad.ActiveStageBg == null && zoneLoad.CurrentLoadedZone == bm.TerritoryId;
        if (!matchesTarget)
        {
            pendingBookmark = null;
            return;
        }
        if (pendingBookmarkSettleFrames > 0) { pendingBookmarkSettleFrames--; return; }
        // 加载后的 Reassert 会重写天气、BGM 和 NPC 隐藏；开场机关状态会重写机关。等它们先落地。
        if (mapControl.ReassertPending || (mapEffectScene.OpeningPending && mapEffects.DirectorReady)) return;

        pendingBookmark = null;
        ApplySceneState(bm);
    }

    private void ApplySceneState(PhotoBookmark bm)
    {
        if (!config.FavoriteAutoApplySceneState)
        {
            chat.Print("[HMSync] 已加载收藏场景「" + bm.Name + "」（未开启自动还原机位、天气等）。");
            return;
        }
        if (!relay.HasMapAuthority || !zoneLoad.IsZoneLoaded) return;
        uint zone = zoneLoad.CurrentLoadedZone;

        // 1. 机位（第 4 位是朝向，传送保持期间一并保持）。
        if (bm.ApplyPosition && bm.Position is { Length: >= 3 } p)
            movement.Teleport(new System.Numerics.Vector3(p[0], p[1], p[2]), p.Length >= 4 ? p[3] : null);

        // 2. 天气：按收藏时的写入方式路由。原生写入但天气不在当前天气库时改走自动路由，避免写出黑天。
        byte? pushWeather = null;
        uint? pushDonor = null;
        if (bm.ApplyWeather)
        {
            var mode = bm.WeatherNative ? WeatherApplyMode.Native
                     : bm.WeatherDonor != 0 ? WeatherApplyMode.Graft : WeatherApplyMode.Auto;
            if (mode == WeatherApplyMode.Native && bm.WeatherId != 0 && !mapSettings.IsWeatherInLoadedBank(bm.WeatherId))
                mode = WeatherApplyMode.Auto;
            mapControl.ApplyRoutedWeather(new MapWeatherCommand(bm.WeatherId, bm.WeatherDonor, mode));
            mapControl.MarkExplicitWeather(bm.WeatherId, bm.WeatherDonor);
            pushWeather = bm.WeatherId;
            pushDonor = bm.WeatherDonor;
        }

        // 3. 时间：冻结到收藏时刻，或取消冻结。
        if (bm.ApplyTime)
            mapControl.ApplyHostTimeLocal((ushort)Math.Min((int)bm.EorzeaHour, 23), (byte)Math.Min((int)bm.EorzeaMinute, 59), bm.TimeFrozen);

        // 4. 音乐与氛围。
        if (bm.ApplyAtmosphere)
        {
            if (bm.BgmId != 0)
            {
                config.MapBgmId = bm.BgmId;
                mapSettings.PlayBgm(bm.BgmId);
            }
            if (lightsOut.StageLightsSuppressed != bm.StageLightsOut) lightsOut.ToggleStageLights();
            if (lightsOut.VfxSuppressed != bm.HideVfx) lightsOut.ToggleVfx();
            config.MapRemoveNpcs = bm.RemoveNpcs;
            config.MapHideQuestSigns = bm.HideQuestSigns;
            config.SaveNpcHideCache(zone);
        }

        // 5. 机关与图层。
        int effectsApplied = 0;
        bool effectsSkipped = false;
        if (bm.ApplyMapEffects)
        {
            host.ApplySceneLayers(zone, bm.HiddenLayers);
            mapEffectScene.SetObjectsHidden(zone, true);
            foreach (var slot in bm.ShownSlotObjects) mapEffectScene.ShowObject(zone, slot);
            if (bm.Festivals.Count > 0)
                mapEffects.SetFestivals(bm.Festivals.ConvertAll(f => (f.Id, f.Phase)));
            if (mapEffects.DirectorReady)
            {
                foreach (var e in bm.Effects)
                    if (mapEffects.Apply(e.Slot, e.State)) effectsApplied++;
            }
            effectsSkipped = bm.Effects.Count > 0 && effectsApplied == 0;
        }

        // 一次性广播：显式天气按原值透传（刚写入的天气引擎还没显示出来，读回会落后一拍）。
        if (bm.ApplyWeather || bm.ApplyTime || bm.ApplyAtmosphere)
        {
            mapControl.PushState(pushWeather, pushDonor, bm.ApplyWeather ? true : null);
            if (bm.ApplyWeather) mapControl.ArmNudge(pushWeather, pushDonor);
        }
        config.Save();

        chat.Print("[HMSync] 已载入收藏场景「" + bm.Name + "」。" + (effectsSkipped ? mapEffectScene.EffectsSkippedNote() : ""));
    }
}

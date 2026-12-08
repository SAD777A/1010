using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using HMSync.Features.MapControl;
using HMSync.Services;

namespace HMSync.Features.MapEffects;

/// <summary>
/// 已加载虚拟地图上的副本机关场景：载入后应用开场机关状态、自动隐藏机关物体，单个机关物体的显隐，
/// 以及阶段预设的保存和应用。由插件主类每帧调用 <see cref="Tick"/>，界面和拍照收藏夹通过这里操作机关。
/// </summary>
public sealed class MapEffectSceneController
{
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly HMSyncConfig config;
    private readonly ZoneLoadService zoneLoad;
    private readonly MapEffectService mapEffects;
    private readonly MapSettingsService mapSettings;
    private readonly MapControlController mapControl;

    /// <summary>堆叠阶段场地（TEA）的开场图层隐藏，由界面实现。界面创建后赋值。</summary>
    public Action<uint, HashSet<uint>>? HideOpeningLayers { get; set; }

    // CN port: auto-hide map-effect slot objects after a load settles (see HMSyncConfig.HideMapEffectObjects).
    private uint meHideZone;
    private int meHideDelay;
    private readonly HashSet<uint> meHidden = new();
    private uint meLoadGeneration;
    private bool meOpeningPending;
    private int meOpeningDelay;

    public MapEffectSceneController(IChatGui chat, IPluginLog log, HMSyncConfig config, ZoneLoadService zoneLoad,
        MapEffectService mapEffects, MapSettingsService mapSettings, MapControlController mapControl)
    {
        this.chat = chat;
        this.log = log;
        this.config = config;
        this.zoneLoad = zoneLoad;
        this.mapEffects = mapEffects;
        this.mapSettings = mapSettings;
        this.mapControl = mapControl;
    }

    /// <summary>当前被隐藏的机关物体数。</summary>
    public int HiddenObjectCount => meHidden.Count;

    /// <summary>载入后的开场机关状态还没应用（拍照收藏等它落地后再还原机关）。</summary>
    public bool OpeningPending => meOpeningPending;

    public void Tick()
    {
        uint zone = zoneLoad.IsZoneLoaded && !zoneLoad.IsTransitioning ? zoneLoad.CurrentLoadedZone : 0;
        // IsTransitioning falls back within the loading frame, so reloads and stage hops are seen by the generation.
        if (zone != meHideZone || zoneLoad.LoadGeneration != meLoadGeneration)
        {
            meHidden.Clear();   // LoadZone already dropped the holds
            mapEffects.InvalidateSnapshot();
            meLoadGeneration = zoneLoad.LoadGeneration;
            meHideZone = zone;
            meHideDelay = zone != 0 ? 60 : 0;   // ~1s for the layout to stream in
            meOpeningPending = zone != 0 && config.EnableMapEffects;
            meOpeningDelay = 120;   // ~2s after the load settles
            return;
        }
        // Opening states: a retail zone-in gets a snapshot that puts every slot at rest (FRU: all 4). A client-side load
        // never receives it, so every gimmick shows its default timeline. Apply it once the director is up.
        // Wait until the layout's SharedGroups have streamed in: a state written before its SGB instance exists is
        // stored but its timeline never plays, so the gimmick later appears in its default look (live-observed: FRU
        // hourglasses stayed visible after an immediate apply). AnoMech likewise retries until the director is ready.
        if (meOpeningPending && zone != 0 && mapEffects.DirectorReady)
        {
            if (meOpeningDelay > 0) meOpeningDelay--;
            else
            {
                meOpeningPending = false;
                int n = mapEffects.ResetToInitial(zone);
                if (n > 0) log.Information("[HMSync] [MAPEFFECT] opening states applied to " + n + " slot(s) in " + zone);
            }
        }
        if (meHideDelay <= 0) return;
        if (--meHideDelay > 0) return;
        if (zone == 0) return;
        var openingHidden = mapEffects.GetOpeningHiddenLayers(zone);
        if (openingHidden.Count > 0) HideOpeningLayers?.Invoke(zone, openingHidden);   // stacked phase arenas (TEA)
        if (!config.HideMapEffectObjects) return;
        SetObjectsHidden(zone, true);
    }

    public void SetObjectsHidden(uint zone, bool hide)
    {
        var ids = mapEffects.GetSlotInstanceIds(zone);
        if (ids.Count == 0) return;
        zoneLoad.ApplyIdSet(ids, hide, "MEOBJ");
        if (hide) meHidden.UnionWith(ids); else meHidden.ExceptWith(ids);
    }

    public void ShowObject(uint zone, ushort slot)
    {
        foreach (var s in mapEffects.GetZoneSlots(zone))
        {
            if (s.Slot != slot || s.LayoutId == 0) continue;
            if (!meHidden.Remove(s.LayoutId)) return;
            zoneLoad.ApplyIdSet(new HashSet<uint> { s.LayoutId }, false, "MEOBJ");
            return;
        }
    }

    /// <summary>切换一个机关：先让它的物体显示出来，再写状态。</summary>
    public void ApplyEffect(ushort slot, ushort state, ushort timeline = 0)
    {
        ShowObject(zoneLoad.CurrentLoadedZone, slot);
        mapEffects.Apply(slot, state, timeline);
    }

    /// <summary>收集当前机关状态、生效的节日和可见的机关物体（阶段预设和拍照收藏共用）。</summary>
    public void CollectState(uint zone, List<MapPhaseEffect> effects, List<MapPhaseFestival> festivals, List<ushort> shownSlots)
    {
        var slots = mapEffects.GetZoneSlots(zone);
        foreach (var s in slots)
        {
            var st = mapEffects.GetCurrentState(s.Slot);
            if (st.HasValue) effects.Add(new MapPhaseEffect { Slot = s.Slot, State = st.Value });
        }
        foreach (var (id, phase) in mapEffects.GetActiveFestivals())
            festivals.Add(new MapPhaseFestival { Id = id, Phase = phase });
        foreach (var s in slots)
            if (s.LayoutId != 0 && !meHidden.Contains(s.LayoutId)) shownSlots.Add(s.Slot);
    }

    // CN port: Hyperborea-style phase presets. Snapshot = every resolved slot's live state + live weather + festivals.
    public void SavePhasePreset(uint territory, string name, List<uint> hiddenLayers)
    {
        var preset = new MapPhasePreset
        {
            Name = string.IsNullOrWhiteSpace(name) ? "阶段 " + DateTime.Now.ToString("HH:mm:ss") : name.Trim(),
            Weather = mapSettings.GetDisplayWeather(),   // 外来预设/嫁接生效时存用户选的天气，而不是引擎里的本图默认字节
            HiddenLayers = new List<uint>(hiddenLayers),
        };
        CollectState(territory, preset.Effects, preset.Festivals, preset.ShownSlotObjects);
        if (!config.MapPhasePresets.TryGetValue(territory, out var list))
            config.MapPhasePresets[territory] = list = new List<MapPhasePreset>();
        list.Add(preset);
        config.Save();
        chat.Print("[HMSync] 已保存阶段预设“" + preset.Name + "”：" + preset.Effects.Count + " 个机关，天气 " + preset.Weather +
                   "，" + preset.Festivals.Count + " 个节日，隐藏 " + preset.HiddenLayers.Count + " 个图层。");
    }

    public void ApplyPhasePreset(MapPhasePreset preset)
    {
        // Slot objects: built-in presets hide them all; saved presets restore which ones were visible.
        uint zone = zoneLoad.CurrentLoadedZone;
        if (zone != 0)
        {
            if (preset.IsBuiltin) SetObjectsHidden(zone, false);   // states drive visibility; never hide geometry
            else
            {
                SetObjectsHidden(zone, true);
                if (!preset.HideAllMapEffectObjects)
                    foreach (var slot in preset.ShownSlotObjects) ShowObject(zone, slot);
            }
        }
        int applied = 0;
        if (mapEffects.DirectorReady)
            foreach (var e in preset.Effects)
                // Always re-apply, even when the stored state already matches: the stored value can be right while
                // the SGB never played that timeline (written before the instance streamed in).
                if (mapEffects.Apply(e.Slot, e.State)) applied++;
        // 天气：原生 / 无天气 / 本图默认一律原生写入（SetWeatherNativeOnly 先停掉 cram/graft），不让外来昼夜表劫持；
        // 普通天气在本图天气库内也原生写入，否则走预设/嫁接。有天气变更时取消待执行的 Reassert 并记为显式指定。
        byte? presetWeather = null;
        bool presetNative = false;
        if (preset.WeatherNative && preset.Weather != 0) { presetWeather = preset.Weather; presetNative = true; }
        else if (preset.WeatherNone) { presetWeather = 0; presetNative = true; }
        else if (preset.WeatherZoneDefault && zone != 0)
        {
            var w = mapSettings.GetDefaultWeather(zone);
            if (w != 0) { presetWeather = w; presetNative = true; }
        }
        else if (preset.Weather != 0)
        {
            presetWeather = preset.Weather;
            presetNative = mapSettings.IsWeatherInLoadedBank(preset.Weather);
        }
        if (presetWeather is byte pw)
        {
            if (presetNative) mapSettings.SetWeatherNativeOnly(pw);
            else mapSettings.SetWeatherOrGraft(pw);
            mapControl.CommitExplicitWeather(pw, 0);
        }
        if (preset.Festivals.Count > 0)
            mapEffects.SetFestivals(preset.Festivals.ConvertAll(f => (f.Id, f.Phase)));
        chat.Print("[HMSync] 已应用阶段预设“" + preset.Name + "”" +
                   (preset.Effects.Count > 0 && applied == 0 ? EffectsSkippedNote() : "") + "。");
    }

    /// <summary>机关没有切换时附在提示后面的原因。</summary>
    public string EffectsSkippedNote()
        => config.EnableMapEffects ? "（副本控制器未就绪，机关未切换）" : "（未开启“启用副本机关”，机关未切换）";
}

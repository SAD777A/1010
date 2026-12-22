using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Plugin.Services;
using HMSync.Services;
using HMSync.Sync;
using Lumina.Excel.Sheets;

namespace HMSync.UI;

// 地图控制页：天气、时间、BGM、NPC 选点、副本机关、阶段预设、场景图层、传送点。
public partial class HMSyncUI
{
    // v0.7.446: MAP CONTROL tab. Time / weather / BGM / NPC cleanup for the currently loaded map, plus the
    // spawn-point controls - moved here from the Session tab, which had grown too busy. These are map-authority
    // actions (host or solo), so a guest sees a short note instead; idle / no-map states are handled by the
    // sub-sections themselves (they show "Load a map..." guidance). The tab is always present so the strip
    // stays stable across states.
    private bool spawnPanelOpen;          // 房主/单人：出生点与传送点，默认收起
    private bool effectsPanelOpen;        // 房主/单人：场地机关与区域，默认收起
    private bool guestSpawnOpen = true;   // 成员：出生点与传送点，默认展开

    // 折叠时标题行右侧的摘要。
    private string SpawnSummary()
    {
        uint zone = CurrentLoadedZone?.Invoke() ?? 0;
        if (zone == 0) return "加载地图后可用";
        bool custom = HasUserSpawn?.Invoke(zone) ?? config.UserSpawns.ContainsKey(zone);
        string? key = CurrentMapKey?.Invoke();
        int points = key != null && config.UserTeleportPoints.TryGetValue(key, out var list) ? list.Count : 0;
        return (custom ? "自定义出生点" : "默认出生点") + " · 传送点 " + points;
    }

    private string EffectsSummary()
    {
        uint zone = CurrentLoadedZone?.Invoke() ?? 0;
        if (zone == 0) return "加载地图后可用";
        int areas = GetZoneAreas?.Invoke(zone)?.Count ?? 0;
        int slots = GetMapEffectSlots?.Invoke(zone)?.Count ?? 0;
        var parts = new List<string>();
        if (areas > 0) parts.Add("区域 " + areas);
        if (slots > 0) parts.Add("机关 " + slots);
        if (hiddenLayers.Count > 0) parts.Add("隐藏图层 " + hiddenLayers.Count);
        return parts.Count > 0 ? string.Join(" · ", parts) : "图层、节日装饰、阶段预设";
    }

    private void DrawMapControlTab()
    {
        if (!ImGui.BeginTabItem("地图控制"))
            return;
        BeginTabBody("##mapctrlbody");

        var connected = relay.IsSessionActive;
        if (connected && !relay.HasMapAuthority)
        {
            // NB-16: guest map state (zone / weather / time / music) shown here READ-ONLY. The host owns synced map
            // state, but a peer should still SEE it - moved out of the Session tab to sit right beside where the host's
            // authoring surface lives (same tab, same "Map control" panel, just non-interactive). Easy "where am I /
            // what's the scene" lookup.
            BeginPanel("地图控制");
            ImGui.TextDisabled("只读：时间、天气和音乐由房主控制。");
            ImGui.Spacing();
            DrawGuestMapReadOnly();
            EndPanel();

            // NB-8: spawn + teleport are NOT synced map control - they're private, local-only conveniences. A peer
            // can privately tag a spawn point while exploring and teleport to get around the map quicker, without
            // touching anyone else's session. So a guest gets the same Spawn point panel as host/solo.
            // 成员这一页只有两块，出生点面板默认展开。
            if (PanelHeader("guestspawn", "出生点与传送点", ref guestSpawnOpen, SpawnSummary()))
            {
                BeginPanelBody();
                DrawThisMapControls();
                EndPanel();
            }
        }
        else
        {
            // Host / solo / idle - the full authoring surface. DrawTimeAndWeather and DrawThisMapControls
            // each self-guard when no map is loaded, so idle degrades to "Load a map..." cleanly.
            // 天气、时间、音乐常驻展开；出生点和场地机关默认收起，标题行带摘要，展开状态在本次运行中记住。
            BeginPanel("地图控制");
            DrawTimeAndWeather();
            EndPanel();

            if (PanelHeader("spawn", "出生点与传送点", ref spawnPanelOpen, SpawnSummary()))
            {
                BeginPanelBody();
                DrawThisMapControls();
                EndPanel();
            }
            else ImGui.Spacing();

            if (PanelHeader("effects", "场地机关与区域", ref effectsPanelOpen, EffectsSummary()))
            {
                BeginPanelBody();
                DrawMapEffects();
                EndPanel();
            }
        }

        EndTabBody();
        ImGui.EndTabItem();
    }

    // b226: rebuild the weather/BGM choice caches when the acted-on zone changes. Keyed on `tt` (the loaded synthetic
    // zone when live, the real current zone when local), so the live-tab and the local-cinematic path share one
    // invalidation. Idempotent: a no-op once cached for the current tt. Also resets the local-cinematic accent trackers
    // so a stale pick can't accent a chip after a zone hop. Called by BOTH DrawTimeAndWeather and DrawWeatherPresetsWindow
    // (the pop-out) so a torn-off window still tracks zone changes when the Map Control tab isn't the one being drawn.
    private void RefreshWeatherCacheFor(uint tt)
    {
        if (MapSettings == null) return;
        // 8.0 抢先地图挂在 donor 地图上，donor 的 WeatherRate 不对：已加载的 ex6 舞台改用 .lvb 实测的原生天气。
        string? ex6Bg = CurrentStageBg?.Invoke();
        if (!EarlyAccessEx6.IsEx6StageBg(ex6Bg) || CurrentLoadedZone?.Invoke() != tt) ex6Bg = null;
        if (tt == mapSettingsCachedTerritory && ex6Bg == mapSettingsCachedStageBg) return;
        mapSettingsCachedTerritory = tt;
        mapSettingsCachedStageBg = ex6Bg;
        if (ex6Bg != null && MapSettings.TryGetEx6StageWeathers(ex6Bg, out var ex6Weathers, out var ex6Default))
        {
            mapWeatherChoices = ex6Weathers;
            mapDefaultWeather = ex6Default;
        }
        else
        {
            mapWeatherChoices = MapSettings.GetLegalWeather(tt);
            mapDefaultWeather = MapSettings.GetDefaultWeather(tt);
        }
        mapBgmChoices = MapSettings.GetBgmChoices(tt, MapSettings.GetDefaultBgm(tt));
        mapAllWeather = null;   // lazy-rebuilt if "Extra presets" is open
        localPickWeather = 0; localPickDonor = 0;   // drop the local-cinematic accent pick on a zone change
    }

    // 天气选择统一交给 MapControlController.ApplyWeather：本地模式只写当前真实地图，房主模式应用、保存、广播并补发。
    // 本地模式下另外记住这次选择，用于高亮按钮（房主模式读 config.MapWeatherId）。
    private void ApplyWeatherPick(bool local, byte wid, uint donor, WeatherApplyMode mode)
    {
        if (local) { localPickWeather = wid; localPickDonor = donor; }
        ApplyWeather?.Invoke(new MapWeatherCommand(wid, donor, mode));
    }

    // b226: EXTRA-PRESET tap (the A-Z cram grid). Asterisked/`hasKf` = a day-night graft (donor 0 = first available set);
    // otherwise a static cram.
    private void ApplyWeatherPresetImpl(bool local, byte wid, bool hasKf)
        => ApplyWeatherPick(local, wid, 0, hasKf ? WeatherApplyMode.Graft : WeatherApplyMode.Preset);

    // b226: CITY-VARIANT tap (weather × donor day-night graft).
    private void ApplyCityGraftImpl(bool local, byte wid, uint donor)
        => ApplyWeatherPick(local, wid, donor, WeatherApplyMode.Graft);

    // 本图原生天气（下拉框、恢复本图默认）：
    //   • strictNative=true（无天气 0 / env-bank 推广项）：强制原生写入，绝不回落到 cram/graft；
    //   • strictNative=false（WeatherRate 合法列表 / 本图默认）：在当前天气库内同样原生写入（不被昼夜表劫持），
    //     若某张图 WeatherRate 含不在当前天气库的条目，则走静态预设兜底，避免点击无反应。
    private void ApplyNativeWeatherPick(bool local, byte wid, bool strictNative = true)
    {
        if (MapSettings == null) return;
        bool native = strictNative || wid == 0 || MapSettings.IsWeatherInLoadedBank(wid);
        ApplyWeatherPick(local, wid, 0, native ? WeatherApplyMode.Native : WeatherApplyMode.Preset);
    }

    // 本图天气下拉框：无天气、本图默认、WeatherRate 合法天气，以及本图天气库里的额外状态。主界面 DrawTimeAndWeather
    // 与独立「天气预设」窗口共用。调用前需已对当前地图执行 RefreshWeatherCacheFor。
    private void DrawNativeWeatherCombo(bool local, float width)
    {
        if (MapSettings == null) return;
        // b295: one truth for every control. GetDisplayWeather = the pick HMS is applying (an extra preset or graft while it
        // runs), else the engine's weather; the DTR readout uses the same. Before b295 the dropdown showed the engine byte,
        // which a preset never moves, so it read "Blizzards" under an Annealing Winds sky.
        byte curW = MapSettings.GetDisplayWeather();
        bool curIsMapWeather = curW == 0 || curW == mapDefaultWeather || MapSettings.IsWeatherInLoadedBank(curW)
            || (mapWeatherChoices != null && mapWeatherChoices.Exists(c => c.Item1 == curW));
        string curWName = curW == 0 ? "无天气"
            : curW == mapDefaultWeather ? MapSettings.WeatherName(curW) + "（本图默认）"
            : MapSettings.WeatherName(curW) + (curIsMapWeather ? "" : "（额外预设）");
        ImGui.SetNextItemWidth(width);
        // v0.7.474: HeightLarge. The default combo popup is ~8 rows; 958 has 9 legal weathers once CutScene is
        // promoted, so the promoted entry - appended last by design - fell below the scroll fold and read as
        // "the promotion didn't work". Promotions will always land last, so this must not clip.
        if (!ImGui.BeginCombo("##mapweather", curWName, ImGuiComboFlags.HeightLarge)) return;

        if (ImGui.Selectable("无天气", curW == 0)) ApplyNativeWeatherPick(local, 0, strictNative: true);
        if (mapDefaultWeather != 0 && ImGui.Selectable(MapSettings.WeatherName(mapDefaultWeather) + "（本图默认）", curW == mapDefaultWeather))
            ApplyNativeWeatherPick(local, mapDefaultWeather, strictNative: false);
        ImGui.Separator();

        if (mapWeatherChoices != null)
            foreach (var (wid, wname) in mapWeatherChoices)
            {
                if (wid == 0 || wid == mapDefaultWeather) continue;
                if (ImGui.Selectable(wname + "##w" + wid, wid == curW)) ApplyNativeWeatherPick(local, wid, strictNative: false);
            }

        // v0.7.475 (2026-08-17): promote the LOADED ZONE'S NATIVE ENV-BANK states into the picker. WeatherRate
        // lists only the weathers the game RANDOMLY rolls; a zone's env bank (EnvScene.WeatherIds[32], read live)
        // carries MORE — trial/story "phase" weathers that render NATIVELY (in-bank → ApplyWeather is safe, no
        // resource-loader fault) yet never appear in the rate table. Medias Res carries ~10 such states but
        // WeatherRate shows only Fair Skies. These are NOT guessable exotics (that's the "extra presets" grid for
        // FOREIGN weathers needing a cram) — they're native to THIS map, so they belong in the ordinary dropdown,
        // shown for everyone. Deduped against everything already listed above; live-read so it tracks the loaded
        // zone regardless of the sheet-derived mapWeatherChoices. Native-ONLY pick: these must never fall through to
        // the cram path (that caused the dark-map bug — see MapSettings.SetWeatherNativeOnly).
        var wShown = new System.Collections.Generic.HashSet<byte> { 0 };
        if (mapDefaultWeather != 0) wShown.Add(mapDefaultWeather);
        if (mapWeatherChoices != null) foreach (var (wid, _) in mapWeatherChoices) wShown.Add(wid);
        bool bankHdr = false;
        foreach (var bid in MapSettings.GetLoadedBankWeatherIds())
        {
            if (!wShown.Add(bid)) continue;   // already offered above
            if (!bankHdr) { ImGui.Separator(); ImGui.TextDisabled("本图天气"); bankHdr = true; }
            // Name (id): env-bank phases reuse generic names ("Fair Skies" ×N) — the id disambiguates distinct states.
            if (ImGui.Selectable(MapSettings.WeatherName(bid) + " (" + bid + ")##wb" + bid, bid == curW)) ApplyNativeWeatherPick(local, bid);
        }
        ImGui.EndCombo();
    }

    // b226: the shared "Extra presets" body - the ~70-chip crammable-weather A-Z grid plus the city-variant day-night
    // donor sub-block. Extracted from DrawTimeAndWeather so BOTH the inline collapsible AND the torn-off window
    // (DrawWeatherPresetsWindow) render the identical grid and drive the same apply path (ApplyWeatherPresetImpl /
    // ApplyCityGraftImpl). `local` selects the local-cinematic apply route; pickW/pickD drive the chip accents.
    private void DrawWeatherPresetBody(uint tt, bool local, byte pickW, uint pickD)
    {
        if (MapSettings == null) return;
        // Rebuild the full flagged list if it's null (invalidated by a zone change) so the grid persists across hops.
        // 按 tt 取（live = 已加载虚拟地图，local = 当前真实地图）；本地模式下 loadedZone 为 0，取到的合法标记会全错。
        if (mapAllWeather == null) mapAllWeather = MapSettings.GetZoneWeathers(tt, true);
        if (mapAllWeather != null)
        {
            var extras = new System.Collections.Generic.List<(byte wid, string name)>();
            foreach (var (ewid, ename, elegal) in mapAllWeather)
                // b106: skip the bank-less six (91/36-39/83) — no env bank anywhere carries them, so they can never be
                // baked or crammed; they'd sit as permanently-grey never-satisfiable chips. Uncapturable, not unbaked.
                if (!elegal && ewid != 0 && ewid != mapDefaultWeather && !MapSettingsService.BankLessWeatherIds.Contains(ewid))
                    extras.Add((ewid, ename));
            // v0.7.474: alphabetical, then by id. The natural order is the sheet's (grouped by id), which is a
            // fine data order and a poor reading order across ~70 chips. Note the game reuses names across ids
            // (three "Termination", two "Gales"), so identical labels now sit adjacent instead of scattered -
            // they are genuinely different weathers; the ImGui id suffix (##wc{id}) already keeps them distinct.
            extras.Sort((a, b) =>
            {
                int c = string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase);
                return c != 0 ? c : a.wid.CompareTo(b.wid);
            });
            float cavail = ImGui.GetContentRegionAvail().X;
            float cx = 0f; const float cgap = 6f;
            bool cfirst = true;
            char curLetter = '\0';   // b168: A–Z section headers over the alphabetised grid (~70 chips is a wall otherwise)
            foreach (var e in extras)
            {
                // b168: a trailing "*" (after the closing bracket) marks weathers we have a day-night KEYFRAME set for —
                // tapping one engages the graft (b170) and travels the sun through a full day, not just a fixed snapshot.
                // b170: TRUTH-GATE via HasTimeMarchingSet (not merely HasKeyframeSet): a set only earns the "*" if its sky
                // floats actually MOVE across the captured day. A flat donor capture (e.g. Kugane's static CutScene 59)
                // has a stored set but no motion, so it no longer wears the "*" it couldn't honour — "as advertised".
                bool hasKf = MapSettings.HasTimeMarchingSet(e.wid);
                // Ask 3 (2026-08-16): show the id on the chip. The game reuses names across ids (three "Gales", two
                // "Gloom"), which are genuinely DISTINCT weathers needing separate bakes — the bare label made them
                // indistinguishable. "Name (id)" disambiguates them at a glance; ##wc{id} still keeps ImGui ids unique.
                string clabel = e.name + " (" + e.wid + ")" + (hasKf ? "*" : "");

                // b168: emit a letter header whenever the initial letter changes (the grid is alphabetised above). It
                // sits on its own line; the next chip falls below it (cfirst reset), so each letter forms its own block.
                char letter = e.name.Length > 0 ? char.ToUpperInvariant(e.name[0]) : '#';
                if (letter != curLetter)
                {
                    curLetter = letter;
                    if (!cfirst) ImGui.Spacing();               // gap between groups (not before the first)
                    ImGui.TextDisabled(letter.ToString());
                    cx = 0f; cfirst = true;
                }

                float cw = ImGui.CalcTextSize(clabel).X + ImGui.GetStyle().FramePadding.X * 2f;
                if (!cfirst)
                {
                    if (cx + cgap + cw > cavail - PanelPad) cx = 0f;   // wrap, leaving the right margin
                    else { ImGui.SameLine(0f, cgap); cx += cgap; }
                }
                // Chip tint = a gradient of the user's ACCENT (PushChipColors): full accent = ACTIVE (the live pick), a
                // darkened accent = a baked preset available but not active, neutral grey = no preset. (b184 replaced the
                // old fixed green/blue with the accent family so the grid tracks the user's theme; the active step is a
                // brighter gradient of the SAME hue, not a clashing colour — UX convention.)
                // b184 (supersedes the b110 "no accent" note): the accent is keyed off the LIVE pick
                // (config.MapWeatherId/Donor), which resets to 0 on every zone hop (HMSyncPlugin ~L3415) — so it marks
                // the genuinely-active preset, not the "stuck last-tapped" frozen state b110 rightly warned against. The
                // Donor==0 guard keeps a city-variant pick (donor!=0, accented in its own grid below) from ALSO lighting
                // the plain chip for the same weather.
                bool hasPreset = MapSettings.HasPreset(e.wid);
                bool isActive = pickW == e.wid && pickD == 0;
                PushChipColors(isActive, hasPreset);
                // b183: asterisked (genuinely-cycling) → day-night graft; else a static cram. LIVE broadcasts; LOCAL
                // applies the same route on this client only (see ApplyWeatherPresetImpl). Embedded keyframe library +
                // shared Eorzea clock keep a grafted sky in lockstep across peers.
                if (ImGui.Button(clabel + "##wc" + e.wid, new Vector2(cw, 0f)))
                    ApplyWeatherPresetImpl(local, e.wid, hasKf);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip((MapSettingsService.AvfxSafeWeatherIds.Contains(e.wid)
                        ? "天气 " + e.wid + " — 特效安全：点击会生成原生场景装饰" + (hasPreset ? " 在强制天空下。" : "（需烘焙预设才能在其下显示正确天空）。")
                        : hasPreset
                            ? "天气 " + e.wid + " — 有已烘焙预设；点击会用防崩溃的重写方式渲染。"
                            : "天气 " + e.wid + " — 本地图自带则原生显示，否则需烘焙预设（在来源地图上用 wxbake）后强制套用。")
                        + (hasKf ? "\n* 带昼夜（时间推进）设置 — 让太阳走完一整天。" : ""));
                ImGui.PopStyleColor(4);
                cx += cw;
                cfirst = false;
            }
        }

        // ── City sky variants (b175). Path I: the same spine weather (Clear Skies, Fog, Rain…) renders a subtly different
        // sky per city, so wxkfcities captures a donor-TAGGED full-day keyframe set for each (weather × city) pair. Here we
        // surface those as sub-chips grouped by weather: "Clear Skies → [Limsa] [Kugane] [Gridania] …". Tapping a city chip
        // engages that specific donor's day-night graft (travels the sun through that city's full day). Only appears once
        // wxkfcities has populated at least one cycling donor set — the section is invisible on a fresh install (no walls).
        var cityWeathers = MapSettings.WeathersWithDonorVariants;
        // b223: FOLDED into the "Extra presets" collapsible (was its own "City sky variants##cityvariants" CollapsingHeader).
        // The two set-once weather collapsibles were redundant, so the day-night donor skies now NEST under the same header
        // as the static extra presets, as a grouped sub-block below the A–Z grid — one expandable weather section instead of
        // two. Kept keyed off WeathersWithDonorVariants (NOT the extras' zone-legal filter): a donor'd spine weather can be
        // native/legal in THIS zone and thus absent from the crammable grid above, yet its city donors must still be offered.
        if (cityWeathers != null && cityWeathers.Count > 0)
        {
            ImGui.Spacing();
            InsetSeparator();
            ImGui.TextDisabled("城市昼夜天空");
            ImGui.Spacing();
            float dvAvail = ImGui.GetContentRegionAvail().X;
            const float dvGap = 6f;
            foreach (var w in cityWeathers)
            {
                var donors = MapSettings.TimeMarchingDonorsForWeather(w);   // only donors whose set actually cycles earn a chip
                if (donors == null || donors.Count == 0) continue;
                ImGui.TextDisabled(MapSettings.WeatherName(w));
                float dvx = 0f; bool dvfirst = true;
                foreach (var d in donors)
                {
                    // Chip label = the stored donor set name (e.g. "Limsa · Clear Skies"); fall back to the raw tt if unnamed.
                    string dvName = MapSettings.DonorSetName(w, d) ?? ("tt" + d);
                    string dvLabel = dvName;
                    float dvw = ImGui.CalcTextSize(dvLabel).X + ImGui.GetStyle().FramePadding.X * 2f;
                    if (!dvfirst)
                    {
                        if (dvx + dvGap + dvw > dvAvail - PanelPad) dvx = 0f;   // wrap, leaving the right margin
                        else { ImGui.SameLine(0f, dvGap); dvx += dvGap; }
                    }
                    // b184: accent the ACTIVE city graft (this exact weather×donor is the live pick). config resets on a
                    // zone hop, so the accent tracks the genuinely-running graft, not a stale last-tap. Every city chip
                    // has a captured donor set, so all are "available" → same accent-gradient language as the extra-preset
                    // grid (full accent = active, darkened accent = available), one consistent "this is on" look.
                    bool dvActive = pickW == w && pickD == d;
                    PushChipColors(dvActive, available: true);
                    // b183: engage this city's day-night graft. LIVE broadcasts (weather, donor); LOCAL runs the same
                    // graft on this client only (see ApplyCityGraftImpl). Embedded keyframe library + shared clock keep it
                    // in lockstep across peers when synced.
                    if (ImGui.Button(dvLabel + "##dv" + w + "_" + d, new Vector2(dvw, 0f)))
                        ApplyCityGraftImpl(local, w, d);
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(dvName + " — 昼夜嫁接：让太阳走完这座城市的一整天。");
                    ImGui.PopStyleColor(4);
                    dvx += dvw;
                    dvfirst = false;
                }
                ImGui.Spacing();
            }
        }
    }

    // b226: the torn-off "Extra presets" window. Registered as its own UiBuilder.Draw callback (like the Carpet / Face /
    // Movement / Appearance tear-offs), so it survives tab switches and doesn't vanish when the Map Control tab isn't the
    // active one. Renders only when weatherPresetsPoppedOut. It recomputes the same live/local context DrawTimeAndWeather
    // does (so the grid tracks the loaded synthetic zone when live, the real zone when local) and drives the shared body.
    // b258: live-map time controls (reset / HH:MM slider / Freeze) as ONE shared row, so the Map Control panel and the
    // torn-off Weather-presets window drive the IDENTICAL path (no divergence). `local` = out-of-session local-cinematic
    // (Brio time hook: ApplyTime/FreezeAtCurrent/DisableTimeOverride) vs in-session host (SetHostTime + epoch push).
    private void DrawTimeControls(bool local, bool compact = false)
    {
        if (MapSettings == null) return;
        // Time: HH:MM slider (0..1439) + Freeze + reset. Moving the slider AUTO-FREEZES (pins) the time - RP scenes need
        // a static sky, and the Eorzea clock races (~20x real), so dragging to a time you want and having it hold is the
        // desired default. Uncheck Freeze (or hit reset) to release the override and let the real clock resume.
        // DISPLAY: always read the LIVE Eorzea clock (GetEorzeaTimeOfDay reads ClientTime.EorzeaTime). When frozen the
        // clock IS the held value (the Brio hook pins it), when not it's the real marching time. Reading the live clock
        // on BOTH host and peer means the displayed integers match exactly - they read the same underlying field, which
        // the freeze holds identically on every client.
        int totalMin;
        {
            var (lh, lm) = MapSettings.GetEorzeaTimeOfDay();
            totalMin = (lh * 60 + lm) % 1440;
        }
        int sliderVal = totalMin;
        string hhmm = (sliderVal / 60).ToString("D2") + ":" + (sliderVal % 60).ToString("D2");
        // Reset button - release the freeze, real clock resumes.
        if (ImGuiComponents.IconButton("##timereset", FontAwesomeIcon.UndoAlt))
        {
            if (local) MapSettings.DisableTimeOverride();   // release the local freeze - the real clock resumes
            else SetHostTime?.Invoke(config.MapEorzeaHour, config.MapEorzeaMinute, false);   // forced=false → unfreeze
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("恢复为正常流动的艾欧泽亚时间。");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(210);
        bool sliderChanged = ImGui.SliderInt("##maptime", ref sliderVal, 0, 1439, hhmm);
        if (sliderChanged)
        {
            // Dragging pins the time (auto-freeze). One silent path: SetHostTime updates config + applies locally +
            // bumps the map-state epoch so peers get THIS value on the next transform. LOCAL: just pin the Brio freeze.
            if (local) MapSettings.ApplyTime((ushort)(sliderVal / 60), (byte)(sliderVal % 60));
            else SetHostTime?.Invoke((ushort)(sliderVal / 60), (byte)(sliderVal % 60), true);
        }
        TimeDragHold = ImGui.IsItemActive();
        ImGui.SameLine();
        bool timeForced = local ? MapSettings.IsTimeOverridden() : config.MapTimeForced;
        if (ImGui.Checkbox("冻结时间", ref timeForced))
        {
            if (timeForced)
            {
                // Freeze pins the time showing RIGHT NOW (capture the live clock, not a stale stored value).
                if (local) MapSettings.FreezeAtCurrent();
                else { var (nh, nm) = MapSettings.GetEorzeaTimeOfDay(); SetHostTime?.Invoke((ushort)nh, (byte)nm, true); }
            }
            else if (local) MapSettings.DisableTimeOverride();
            else SetHostTime?.Invoke(config.MapEorzeaHour, config.MapEorzeaMinute, false);
        }
        if (compact) return;   // 精简模式：省掉下面的说明行
        bool timeFrozenNow = local ? MapSettings.IsTimeOverridden() : config.MapTimeForced;
        if (timeFrozenNow)
            ImGui.TextDisabled("时间冻结于 " + hhmm + "。取消“冻结”或点重置即可恢复真实时间。");
        else
            ImGui.Dummy(new Vector2(0f, ImGui.GetTextLineHeightWithSpacing()));   // a slider + time is self-explanatory; keep the space, no how-to text
    }

    // 天气/时间控件作用于哪张地图：live = 已加载虚拟地图且有控制权；local = 未加载虚拟地图时由未开会话者、房主或单人
    // 调当前真实地图（b241 起不再需要调试模式）；tt = 实际作用的地图。主界面、天气预设小窗和精简模式共用。
    private (bool Live, bool Local, uint Tt) SceneControlContext()
    {
        uint loadedZone = CurrentLoadedZone?.Invoke() ?? 0;
        uint real = CurrentRealTerritory?.Invoke() ?? 0;
        bool live = (CanLoad?.Invoke() ?? false) && loadedZone != 0;
        bool local = !live && (!relay.IsSessionActive || relay.HasMapAuthority) && real != 0;
        return (live, local, live ? loadedZone : real);
    }

    public void DrawWeatherPresetsWindow()
    {
        if (!weatherPresetsPoppedOut || MapSettings == null) return;
        var (live, local, tt) = SceneControlContext();

        // 窗口皮肤：柔雾玫瑰色板或原版标题栏强调色，using 在 End() 之后配对弹出。
        using var theme = PushWindowTheme(false);
        ImGui.SetNextWindowSize(new Vector2(360, 460), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("天气预设##hmswxpresets", ref weatherPresetsPoppedOut))
        {
            ImGui.End();
            return;
        }
        if (!live && !local)
            ImGui.TextDisabled("加载地图后才能调整天气预设。");
        else
        {
            RefreshWeatherCacheFor(tt);
            // b258: time controls at the top of the pop-out (above the A-Z presets), so the DTR-launched window can set
            // time-of-day too (HMS changes live-map time like Weatherman) without opening the main HMS window.
            DrawTimeControls(local);
            // 本图原生天气 + 恢复本图默认：在小窗口里也能直接切回本图天气，不必回主界面。
            const string restoreLabel = "恢复本图默认";
            float restoreW = ImGui.CalcTextSize(restoreLabel).X + ImGui.GetStyle().FramePadding.X * 2f;
            float gap = ImGui.GetStyle().ItemSpacing.X;
            DrawNativeWeatherCombo(local, Math.Max(80f, ImGui.GetContentRegionAvail().X - restoreW - gap));
            ImGui.SameLine(0f, gap);
            if (mapDefaultWeather == 0) ImGui.BeginDisabled();
            if (ImGui.Button(restoreLabel + "##wxrestoredefault")) ApplyNativeWeatherPick(local, mapDefaultWeather, strictNative: false);
            if (mapDefaultWeather == 0) ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(mapDefaultWeather != 0
                    ? "切回本图默认天气：" + MapSettings.WeatherName(mapDefaultWeather) + "（原生写入，停止外来预设）。"
                    : "本图没有默认天气。");
            ImGui.Separator();
            byte pickW = local ? localPickWeather : config.MapWeatherId;
            uint pickD = local ? localPickDonor : config.MapWeatherDonor;
            DrawWeatherPresetBody(tt, local, pickW, pickD);
        }
        ImGui.End();
    }

    // Time & weather for the CURRENTLY LOADED map (the "load it, adjust, save" model - no territory selector). Time as
    // HH:MM with Freeze on the same row; weather from the loaded map's legal set.
    private void DrawTimeAndWeather()
    {
        if (MapSettings == null) { ImGui.TextDisabled("不可用。"); return; }
        var (live, local, tt) = SceneControlContext();
        // OUT-OF-SESSION LOCAL CINEMATIC (no session; b241: no longer Debug-gated): time / weather / BGM / lights / VFX are ALL
        // purely-local scene writes (EnvManager weather, the Brio time-freeze hook, scene-0 BGM playback, the layout
        // light/VFX suppressor), so with no map loaded they can still drive the REAL zone the player stands in - the
        // same cosmetic surface Weatherman / Orchestrion offer, mogging both. In this mode nothing is persisted as a
        // map setting and nothing is broadcast (there are no peers); the NPC-hide and spawn/teleport controls stay
        // loaded-map / session features and are omitted below. `local` selects that path; `tt` is the zone the
        // controls act on either way (the loaded synthetic zone when live, the real current zone when local).
        if (!live && !local) { ImGui.TextDisabled("加载地图后才能调整时间和天气。"); return; }

        // Rebuild the loaded map's weather list when the loaded zone changes. (Weather is settled to default on the
        // load event itself in DoLoad, so a stale weather can't bleed across a map change - no sanitise needed here.)
        RefreshWeatherCacheFor(tt);   // b226: shared with the pop-out preset window so both invalidate the caches identically

        // Weather apply paths - the ONE difference between live and local. LIVE hands the pick to DoMapWeather on the main
        // thread via RunCommand("mapweather", …) (single apply + config + broadcast, host-authoritative). LOCAL runs the
        // SAME MapSettings route directly, records the pick for grid accenting only, and neither persists nor broadcasts.
        // Native combo: ApplyNativeWeatherPick; extra presets / city grafts: ApplyWeatherPresetImpl / ApplyCityGraftImpl.

        // 作用的地图名和 ID 已经显示在顶部常驻状态条上，这里不再重复一行。

        // Weather. The dropdown's DISPLAYED value is the LIVE weather the engine is rendering (GetActiveWeather), so it
        // always matches the sky - even the map's natural weather on load, which the host never explicitly picked.
        // Picking applies LIVE (ApplyWeather writes EnvManager directly). "None - Atmospheric" (0) is a synthetic forced
        // blank the host can choose; it only reads as the selected row when the live weather is actually 0.
        // b259: "Extra presets" (the ~70-chip cram grid + city-variant sub-block) ALWAYS opens in its own window - never an
        // inline expander. 下拉框和「更多预设」放在同一行。
        {
            const string presetLabel = "更多预设";
            float pw = ImGui.CalcTextSize(presetLabel).X + ImGui.GetStyle().FramePadding.X * 2f;
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled("天气");
            ImGui.SameLine();
            DrawNativeWeatherCombo(local, Math.Max(80f, ImGui.GetContentRegionAvail().X - pw - PanelPad - 6f));   // 与「天气预设」小窗口共用
            ImGui.SameLine(0f, 6f);
            PushChipColors(weatherPresetsPoppedOut, false);
            if (ImGui.Button(presetLabel + "##openpresets", new Vector2(pw, 0f))) weatherPresetsPoppedOut = !weatherPresetsPoppedOut;
            ImGui.PopStyleColor(4);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(weatherPresetsPoppedOut ? "关闭天气预设窗口" : "在独立窗口中打开完整天气预设（可强制套用的列表 + 城市天空变体）。");
        }

        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("时间");
        ImGui.SameLine();
        DrawTimeControls(local);   // b258: shared time row (reset / HH:MM slider / Freeze), also used by the Weather-presets pop-out

        // ── Music (BGM). Play/Stop toggle + reset-to-zone-default (single curved arrow) + Browse. The row shows the
        // CURRENTLY-PLAYING track (read live) so a name is present even before the host picks one, and it STAYS when
        // stopped (stopping silences playback but the row keeps naming the track). Friendly titles need the Orchestrion
        // community CSV (deferred) - "Track N" for now. Playback mechanism (scene-0 write) also deferred.
        ImGui.Spacing();
        // Track to NAME: the host's explicit pick if set, else the zone's STATIC default (GetDefaultBgm - now resolves
        // instanced zones correctly via CFC→InstanceContent). We do NOT use the live scene read for display: mid-load it
        // returns the previous zone's track (the stale-entry bug). The static default is reliable and refreshes with the
        // loaded zone. config.MapBgmId=0 after load (reset), so a fresh map shows its own default immediately.
        uint liveTrack = MapSettings.GetCurrentBgm();
        // Track to NAME. LIVE: the host's explicit pick, else the zone STATIC default (not the live scene read - mid-load
        // it returns the previous zone's track). LOCAL (no persisted pick): the currently-PLAYING track if it's real,
        // else the zone default - so the row names what you'd hear.
        uint shownTrack = local
            ? (liveTrack != 0 && liveTrack != 1 ? liveTrack : MapSettings.GetDefaultBgm(tt))
            : (config.MapBgmId != 0 ? config.MapBgmId : MapSettings.GetDefaultBgm(tt));
        // b236 verbatim-label: if the user picked a track from the Browse picker for THIS panel + zone, echo that exact
        // label. The picker's id may resolve (via BGMSituation/BGMSwitch) to a different concrete scene id at play time,
        // so re-deriving from the live id showed "Track N"; the remembered label is what they actually chose. Stop/Reset
        // clear the pick, and the zone-scope check drops it on a zone change - both then fall back to the derived name.
        var pick = local ? bgmPickLocal : bgmPickHost;
        string nowBgm = pick.HasValue && pick.Value.tt == tt
            ? pick.Value.label
            : (shownTrack != 0 ? MapSettings.BgmName(shownTrack) : "无");
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("音乐：");
        ImGui.SameLine();
        // Play (▶): resume the map's music. Play the PICKED track if it's a real track; if nothing is picked OR the pick
        // is the SILENCE sentinel (1, set by Stop), fall through to the zone default - otherwise Play after Stop just
        // replays silence and looks dead (the bug). LOCAL plays the track directly (scene-0 write); no persist/broadcast.
        if (ImGuiComponents.IconButton("##bgmplay", FontAwesomeIcon.Play))
        {
            if (local)
            {
                uint toPlay = (liveTrack != 0 && liveTrack != 1) ? liveTrack : MapSettings.GetDefaultBgm(tt);
                MapSettings.PlayBgm(toPlay);
            }
            else
            {
                uint picked = config.MapBgmId;
                uint toPlay = (picked != 0 && picked != 1) ? picked : MapSettings.GetDefaultBgm(tt);
                RunCommand?.Invoke("mapbgm", toPlay.ToString());
            }
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("播放选中的曲目（未选择或停止后则播放地图默认音乐）。");
        ImGui.SameLine();
        // Stop (■): actual SILENCE. LIVE broadcasts the null track (BGM 1) so peers go quiet too; LOCAL silences here only.
        // Distinct from Reset, which restores the zone's own default music. (Writing 0 would re-resolve the default = not silence.)
        if (ImGuiComponents.IconButton("##bgmstop", FontAwesomeIcon.Stop))
        {
            if (local) { MapSettings.StopBgm(); bgmPickLocal = null; }
            else { RunCommand?.Invoke("mapbgm", "1"); bgmPickHost = null; }   // b236: drop the remembered pick -> row shows "Silence"
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("停止：关闭地图音乐（对所有人）。");
        ImGui.SameLine();
        // Reset to the zone's default track.
        if (ImGuiComponents.IconButton("##bgmreset", FontAwesomeIcon.UndoAlt))
        {
            var def = MapSettings.GetDefaultBgm(tt);
            if (local) { MapSettings.PlayBgm(def); bgmPickLocal = null; }
            else { RunCommand?.Invoke("mapbgm", def.ToString()); bgmPickHost = null; }   // b236: drop the pick -> row shows the zone-default name
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("恢复为地图默认音乐。");
        ImGui.SameLine();
        // b238: opens the pop-out picker window (category chips + lazy per-category parse) instead of the old inline popup.
        // 曲名和「浏览音乐」与播放按钮同一行，曲名过长时截断（悬停看全名）。
        {
            const string browseLabel = "浏览音乐";
            float bw = ImGui.CalcTextSize(browseLabel).X + ImGui.GetStyle().FramePadding.X * 2f;
            float nameW = ImGui.GetContentRegionAvail().X - bw - PanelPad - 8f;
            string shownBgm = FitText(nowBgm, nameW);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(shownBgm);
            if (shownBgm != nowBgm && ImGui.IsItemHovered()) ImGui.SetTooltip(nowBgm);
            ImGui.SameLine();
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0f, nameW - ImGui.CalcTextSize(shownBgm).X));
            if (ImGui.Button(browseLabel + "##bgm", new Vector2(bw, 0f))) { bgmBrowseFilter = ""; OpenBgmPicker(local); }
        }

        // NPC scene-cleanup (host-authoritative), folded in here so all scene-presentation controls live together. LOCAL
        // cinematic omits it - hiding NPCs on the REAL live zone is a session/loaded-map feature, not a cosmetic sky tweak.
        if (!local)
        {
        ImGui.Spacing();
        bool npcHide = config.MapRemoveNpcs;
        if (ImGui.Checkbox("隐藏 NPC", ref npcHide))
        { RunCommand?.Invoke("npc", npcHide ? "on" : "off"); }
        ImGui.SameLine();
        bool signHide = config.MapHideQuestSigns;
        if (ImGui.Checkbox("隐藏任务标记", ref signHide))
        { RunCommand?.Invoke("qbubble", signHide ? "on" : "off"); }

        // NB-20: granular per-NPC hide. A dot-lens picker (ported from Begone!): toggle it on, then click any NPC's dot
        // in the world to hide/show that NPC kind on this map. Host-authoritative and synced; recorded per map.
        bool canEdit = CanEditNpcHides?.Invoke() ?? false;
        int hiddenCount = HiddenNpcCount?.Invoke() ?? 0;
        ImGui.Spacing();
        if (!canEdit) ImGui.BeginDisabled();
        bool picking = npcPickerActive;
        if (ImGui.Checkbox("点选隐藏 NPC", ref picking)) npcPickerActive = picking;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("打开场景叠加层，然后点击 NPC 的圆点来隐藏 / 显示。\n隐藏一个会隐藏本地图中该 NPC 的所有副本，并同步到会话。");
        ImGui.SameLine();
        if (hiddenCount == 0) ImGui.BeginDisabled();
        if (ImGui.Button("恢复 NPC（" + hiddenCount + "）")) RestoreNpcHides?.Invoke();
        if (hiddenCount == 0) ImGui.EndDisabled();
        if (!canEdit) ImGui.EndDisabled();
        if (npcPickerActive && canEdit)
            ImGui.TextDisabled("选择模式已开启：点击场景中的圆点。绿 = 显示，红 = 隐藏。");
        }   // end if (!local) - NPC-hide controls

        // b213: atmosphere toggles, same row layout as Hide NPCs / Hide quest markers above. These mirror the
        // /hms stagelights and /hms vfxoff runtime toggles (map-global, no host gate — they work solo out of session
        // too, self-gating to instanced content), so the checkbox reflects the live suppression state and a click
        // flips it via the command (which is allow-listed out of session). Kept in BOTH the live and local paths.
        ImGui.Spacing();
        bool stageOut = StageLightsActive?.Invoke() ?? false;
        if (ImGui.Checkbox("熄灭场景灯光", ref stageOut)) RunCommand?.Invoke("stagelights", null);
        ImGui.SameLine();
        bool vfxHidden = VfxHidden?.Invoke() ?? false;
        if (ImGui.Checkbox("隐藏特效", ref vfxHidden)) RunCommand?.Invoke("vfxoff", null);

        if (local)
        {
            ImGui.Spacing();
            ImGui.TextDisabled("仅本地：给当前地图换一个电影感天空，不保存也不同步。");
        }
    }

    /// <summary>NB-20: the dot-lens NPC picker overlay (ported from Begone!). Registered as a standalone UiBuilder.Draw
    /// handler so it renders over the game world even when the main window is on another tab. Draws a clickable dot at
    /// each rendered EventNpc; hover within ~12px highlights, a click toggles that NPC's DataId in the map's hidden set.
    /// Only active while the picker checkbox is on AND the host can edit (a virtual map is loaded).</summary>
    public void DrawNpcPickerOverlay()
    {
        if (!npcPickerActive) return;
        if (!(CanEditNpcHides?.Invoke() ?? false)) { npcPickerActive = false; return; }
        var dots = EnumerateNpcDots?.Invoke();
        if (dots == null || dots.Count == 0) return;

        var draw = ImGui.GetBackgroundDrawList();
        var mouse = ImGui.GetMousePos();
        bool clicked = ImGui.IsMouseClicked(ImGuiMouseButton.Left);
        uint toToggle = 0;
        bool anyHover = false;

        foreach (var d in dots)
        {
            if (!gameGui.WorldToScreen(d.World, out var screen)) continue;   // behind camera / off-screen
            float dx = screen.X - mouse.X, dy = screen.Y - mouse.Y;
            bool hover = (dx * dx + dy * dy) <= (12f * 12f);
            if (hover) anyHover = true;

            // Green = currently shown (click to hide), red = currently hidden (click to show). Brighter/larger on hover.
            uint col = d.Hidden
                ? ImGui.GetColorU32(new Vector4(0.90f, 0.25f, 0.25f, hover ? 1f : 0.75f))
                : ImGui.GetColorU32(new Vector4(0.30f, 0.85f, 0.35f, hover ? 1f : 0.75f));
            float r = hover ? 7f : 5f;
            draw.AddCircleFilled(new Vector2(screen.X, screen.Y), r, col);
            draw.AddCircle(new Vector2(screen.X, screen.Y), r, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.85f)), 0, 1.5f);

            if (hover)
            {
                string label = (string.IsNullOrEmpty(d.Name) ? "NPC" : d.Name) + "  #" + d.DataId + (d.Hidden ? "  (hidden)" : "");
                var ts = ImGui.CalcTextSize(label);
                var tp = new Vector2(screen.X + 10f, screen.Y - ts.Y * 0.5f);
                draw.AddRectFilled(new Vector2(tp.X - 3f, tp.Y - 2f), new Vector2(tp.X + ts.X + 3f, tp.Y + ts.Y + 2f), ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.70f)));
                draw.AddText(tp, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f)), label);
                if (clicked) toToggle = d.DataId;
            }
        }

        // Claim the click so it doesn't also target/interact with the game world underneath the dot.
        if (anyHover) ImGui.SetNextFrameWantCaptureMouse(true);
        if (toToggle != 0) ToggleNpcHide?.Invoke(toToggle);
    }

    // b238: the chip categories for the BGM picker. Reuses the Zones-tab classification verbatim (so a chip == a map
    // category and the territory list is free), plus the "Orchestrion" roll catalog chip. Order mirrors the Zones pill row.
    // NOTE: lazily built on first ACCESS, not as a static field-initializer. `Categories` is declared later in the file, so
    // a `= BuildBgmChips()` field-initializer would run inside the type initializer BEFORE `Categories` is set -> NRE that
    // crashes the whole plugin's render (b238 regression). Deferring to first use (well after the cctor) is order-safe.
    private static string[]? bgmChipsCache;
    private static string[] BgmChips => bgmChipsCache ??= BuildBgmChips();
    private static string[] BuildBgmChips()
    {
        var list = new List<string>(Categories.Length + 1);
        // b240: no Cutscenes chip - cutscene music isn't reachable through the territory/LGB machinery (director-driven per
        // scene, not bound to a browsable territory). b242: no "All" chip - it built the whole flat catalog on open (the
        // launch-stutter path); every chip is now a bounded lazy category. Orchestrion appended as its own chip.
        // 8.0 抢先（Evercold）没有地图 BGM 可解析，列的是固定的 Benchmark 曲目清单（MapSettingsService 直接发布）。
        foreach (var c in Categories) { if (c == "All" || c == "Cutscenes") continue; list.Add(c); }
        list.AddRange(Services.MapSettingsService.AttributedBgmChips);   // b315/b316: titled tracks with no duty or zone, by kind
        list.Add("Orchestrion");
        return list.ToArray();
    }

    // b238: territory ids per chip category, built once from the Zones clusters. "Orchestrion" isn't zone-derived.
    private List<uint> BgmChipTerritories(string cat)
    {
        if (bgmChipZones == null)
        {
            if (clusters == null) BuildClusters();
            bgmChipZones = new Dictionary<string, List<uint>>(StringComparer.Ordinal);
            if (clusters != null)
                foreach (var c in clusters)
                {
                    if (!bgmChipZones.TryGetValue(c.Category, out var l)) { l = new List<uint>(); bgmChipZones[c.Category] = l; }
                    foreach (var v in c.Variants) l.Add(v.Id);
                }
        }
        return bgmChipZones.TryGetValue(cat, out var ids) ? ids : new List<uint>();
    }

    // b238: the pop-out BGM picker window. Category chips across the top; the active chip's tracks below, parsed LAZILY by
    // the service (no eager all-zones sweep -> no lag). "Orchestrion" shows the roll catalog; any map category parses just
    // its own territories' LGBs on first open (cached after). Selection mirrors the inline Music row: local preview plays
    // via PlayBgm, host writes config.MapBgmId + broadcasts, and the picked label is remembered verbatim (b236). Rendered
    // every frame from HMSyncPlugin's UiBuilder.Draw; no-op unless popped out.
    public void DrawBgmPickerWindow()
    {
        if (!bgmPickerOpen || MapSettings == null) return;
        var swDraw = System.Diagnostics.Stopwatch.StartNew();   // b312: slow-frame instrument (reported once per chip)
        try { DrawBgmPickerWindowBody(); }
        finally { MapSettings?.NotePickerDraw(bgmPickerCat ?? "", lastPickerRows, swDraw.Elapsed.TotalMilliseconds); }
    }

    private int lastPickerRows;
    private void DrawBgmPickerWindowBody()
    {
        if (MapSettings == null) return;
        uint loadedZone = CurrentLoadedZone?.Invoke() ?? 0;
        bool live = (CanLoad?.Invoke() ?? false) && loadedZone != 0;
        uint tt = live ? loadedZone : (CurrentRealTerritory?.Invoke() ?? 0);
        bool local = bgmPickerLocal;
        uint zoneDefault = tt != 0 ? MapSettings.GetDefaultBgm(tt) : 0;

        var acc = Accent();
        using var theme = PushWindowTheme(false);
        ImGui.SetNextWindowSize(new Vector2(420, 520), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("浏览音乐##hmsbgmpicker", ref bgmPickerOpen))
        {
            ImGui.End();
            return;
        }

        // Search box.
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##bgmpickersearch", "按名称搜索…", ref bgmBrowseFilter, 128);
        var q = bgmBrowseFilter.Trim();
        bool searching = q.Length > 0;

        // Category pill row (single-select, reflowing) - mirrors the Zones tab.
        {
            float avail0 = ImGui.GetContentRegionAvail().X, x = 0f; const float gap = 6f;
            for (int i = 0; i < BgmChips.Length; i++)
            {
                string lbl = BgmChips[i];
                float w = ImGui.CalcTextSize(CatLabel(lbl)).X + ImGui.GetStyle().FramePadding.X * 2f + 4f;
                if (i > 0) { if (x + gap + w > avail0) x = 0f; else { ImGui.SameLine(0f, gap); x += gap; } }
                bool on = bgmPickerCat == lbl;
                ImGui.PushStyleColor(ImGuiCol.Button, on ? Darken(acc, 0.5f) : ChipRest());
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ChipHover());
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, ChipHover());
                ImGui.PushStyleColor(ImGuiCol.Text, on ? Lighten(acc, 1.05f) : ChipText());
                if (ImGui.Button(CatLabel(lbl) + "##bgmchip" + i, new Vector2(w, 0f))) bgmPickerCat = lbl;
                ImGui.PopStyleColor(4);
                x += w;
            }
        }
        ImGui.Separator();

        uint activeSel = local ? MapSettings.GetCurrentBgm() : config.MapBgmId;

        if (ImGui.BeginChild("##bgmpickerlist", new Vector2(0f, 0f)))
        {
            if (bgmPickerCat == "Orchestrion")
            {
                DrawBgmPickerOrchestrion(q, searching, activeSel, local);
            }
            else
            {
                // Zone default + None affordances (top of every track chip).
                if (zoneDefault != 0 && (!searching || "zone default".Contains(q, StringComparison.OrdinalIgnoreCase)))
                    BgmPickerRow(zoneDefault, "Zone default (" + MapSettings.BgmName(zoneDefault) + ")", activeSel, tt, local);
                if (!searching || "none".Contains(q, StringComparison.OrdinalIgnoreCase))
                    BgmPickerRow(0, "None", activeSel, tt, local);

                // The chip's tracks: parse this category's territories lazily (background, cached), then list its bucket
                // sorted by name. b242: no "All" flat-catalog branch any more - every chip is a bounded lazy category.
                MapSettings.EnsureCategoryParsed(bgmPickerCat, BgmChipTerritories(bgmPickerCat));
                if (!MapSettings.IsCategoryReady(bgmPickerCat))
                    ImGui.TextDisabled("正在加载 " + CatLabel(bgmPickerCat) + " 曲目…");
                if (bgmPickerCat == Services.EarlyAccessEx6.BgmChip)
                    ImGui.TextDisabled("只在 8.0 地图内播放新曲，其他地图仍是原曲。");
                lastPickerRows = 0;   // b312
                foreach (var kv in MapSettings.GetCategoryTracks(bgmPickerCat)
                             .Where(kv => kv.Key != zoneDefault)
                             .OrderBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase))
                {
                    lastPickerRows++;
                    if (searching && !kv.Value.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
                    BgmPickerRow(kv.Key, kv.Value, activeSel, tt, local);
                }
            }
        }
        ImGui.EndChild();
        ImGui.End();
    }

    // b238: one selectable track row in the pop-out picker. Same routing as the inline Music row: local preview via
    // PlayBgm, host via config.MapBgmId + broadcast; the picked label is remembered verbatim (b236). id 0 = "None".
    private void BgmPickerRow(uint id, string name, uint activeSel, uint tt, bool local)
    {
        if (ImGui.Selectable(name + "##bgmpick" + id, activeSel == id))
        {
            if (local) { MapSettings!.PlayBgm(id); bgmPickLocal = (tt, id, name); }
            else { RunCommand?.Invoke("mapbgm", id.ToString()); bgmPickHost = (tt, id, name); }
        }
    }

    // b238: the Orchestrion section, grouped by the game's genre categories (mirrors the inline popup's orchestrion block).
    private void DrawBgmPickerOrchestrion(string q, bool searching, uint activeSel, bool local)
    {
        var orch = MapSettings!.GetOrchestrionChoices();
        string curCat = "";
        foreach (var (sel, title, category, catOrder, order) in orch)
        {
            if (searching && !title.Contains(q, StringComparison.OrdinalIgnoreCase)) continue;
            if (category != curCat)
            {
                curCat = category;
                if (!string.IsNullOrEmpty(category))
                    ImGui.TextColored(new Vector4(0.55f, 0.70f, 0.90f, 1f), category);
            }
            if (ImGui.Selectable(title + "##bgmpickorch" + sel, activeSel == sel))
            {
                if (local) MapSettings.PlayBgm(sel);
                else { RunCommand?.Invoke("mapbgm", sel.ToString()); }
            }
        }
    }

    // "This map" spawn-point editor (loaded-map scoped). BGM moved into Time & weather; Hide-NPCs into the
    // maps-menu filter row - spawn is what remains. Set-from-here + a same-size revert arrow; the live
    // coordinate readout is toggle-gated and rides a permanently-reserved line so toggling never reflows.
    // CN port: duty arena MapEffect panel. Each slot is one switchable set piece (phase floor, barrier, lights...);
    // its states come from the SGB's timeline table. Applying needs the duty director, which is only created on load
    // when the toggle is on.
    private void DrawMapEffects()
    {
        bool enabled = config.EnableMapEffects;
        if (ImGui.Checkbox("启用副本机关", ref enabled)) SetMapEffectsEnabled?.Invoke(enabled);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("开启后，加载副本地图时会创建副本控制器，才能切换转场场地、屏障、灯光等机关。\n副作用：屏幕上会出现“任务信息”栏。改动后需重新加载地图生效。");

        uint loadedZone = CurrentLoadedZone?.Invoke() ?? 0;
        if (loadedZone == 0) { ImGui.TextDisabled("先加载一张地图。"); return; }
        SyncHiddenLayers();

        // Area jump: boss arenas, event / ending rooms (e.g. a deep dungeon's floor 100), phase arenas - read from the
        // level's LGB layers, so hidden rooms far below/above the spawn are one click away.
        var areas = GetZoneAreas?.Invoke(loadedZone);
        if (areas != null && areas.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextDisabled("区域跳转（" + areas.Count + "）");
            foreach (var a in areas)
            {
                ImGui.PushID("area" + a.Layer);
                if (ImGui.Button("传送##go", new Vector2(52f, 0f))) OnTeleport?.Invoke(a.Position);
                ImGui.SameLine(0f, 8f);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(a.Label);
                ImGui.SameLine(0f, 8f);
                ImGui.TextDisabled(a.Position.X.ToString("F0") + ", " + a.Position.Y.ToString("F0") + ", " + a.Position.Z.ToString("F0"));
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(a.Layer + "\n位置可能在空中或地下，掉落时先开 /hms fly 再传送。");
                ImGui.PopID();
            }
        }

        DrawEnvWeathers(loadedZone);
        DrawLayoutKeys(loadedZone);
        if (!(InSwapStage?.Invoke() ?? false)) DrawPhasePresets(loadedZone);   // presets are stored per territory, a stage only borrows one
        DrawFestivals(loadedZone);
        DrawSceneLayers(loadedZone);

        var slots = GetMapEffectSlots?.Invoke(loadedZone);
        if (MapEffectDirectorReady?.Invoke() ?? false) EnsureMapEffectSnapshot?.Invoke(loadedZone);
        ImGui.Spacing();
        bool canReset = HasMapEffectSnapshot?.Invoke(loadedZone) ?? false;
        if (!canReset) ImGui.BeginDisabled();
        if (ImGui.Button("复位机关")) ResetMapEffects?.Invoke(loadedZone);
        if (!canReset) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("把所有机关恢复到加载地图时的状态（不重载地图）。");
        if (slots == null || slots.Count == 0) { ImGui.TextDisabled("这张地图没有可切换的机关。"); return; }

        bool ready = MapEffectDirectorReady?.Invoke() ?? false;
        if (!ready)
        {
            ImGui.TextColored(new Vector4(0.95f, 0.75f, 0.35f, 1f),
                enabled ? "副本控制器未就绪，请重新加载这张地图。" : "勾选上方开关并重新加载地图后可用。");
        }

        // Gimmick objects (hourglasses, towers, orbs...) are hidden after each load by default; picking a slot state
        // un-hides that one. Works without the director (it only hides geometry).
        bool hideObj = config.HideMapEffectObjects;
        if (ImGui.Checkbox("进图时隐藏机关", ref hideObj)) { config.HideMapEffectObjects = hideObj; config.Save(); }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("本地加载时所有机关物体（沙漏、塔、球体等）都会按默认状态显示。\n开启后加载地图会自动隐藏它们；给某个槽位选状态时只显示那一个。");
        ImGui.SameLine();
        if (ImGui.SmallButton("全部隐藏##meobjhide")) SetMapEffectObjectsHidden?.Invoke(loadedZone, true);
        ImGui.SameLine();
        if (ImGui.SmallButton("全部显示##meobjshow")) SetMapEffectObjectsHidden?.Invoke(loadedZone, false);
        ImGui.SameLine();
        ImGui.TextDisabled("已隐藏 " + (MapEffectObjectsHiddenCount?.Invoke() ?? 0));

        ImGui.TextDisabled("共 " + slots.Count + " 个机关槽位。点选状态即刻切换。");
        if (slots.Count > 8)
        {
            ImGui.SetNextItemWidth(-PanelPad);
            ImGui.InputTextWithHint("##slotfilter", "按编号、名称或状态筛选，可输多个词，例如 地板 破碎", ref slotFilter, 64);
            DrawGroupChips("megrp", ObjectNames.SlotGroupOrder, slots.Select(s => s.Names.Group), ref slotGroup);
        }
        else slotFilter = slotGroup = "";   // 槽位少时不显示筛选，也不沿用上一张图的条件
        var terms = SearchText.Terms(slotFilter);
        var listed = slots.Where(s => (slotGroup.Length == 0 || s.Names.Group == slotGroup)
                                      && (terms.Length == 0 || SearchText.Matches(terms, "#" + s.Slot, s.Names.Title, s.Names.Group, s.SgbName, string.Join(' ', s.Names.States)))).ToList();
        if (listed.Count == 0) ImGui.TextDisabled("没有匹配的机关。");
        if (!ready) ImGui.BeginDisabled();
        foreach (var s in listed)
        {
            ImGui.PushID("me" + s.Slot);
            var cur = MapEffectState?.Invoke(s.Slot);
            var curName = cur.HasValue ? StateLabel(s, cur.Value) : "?";
            ImGui.SetNextItemWidth(-PanelPad);
            if (ImGui.BeginCombo("##st", "#" + s.Slot + "  " + s.Names.Title + "  —  " + curName))
            {
                if (ImGui.Selectable("初始（0）", cur == 0)) ApplyMapEffect?.Invoke(s.Slot, 0);
                for (int i = 0; i < s.States.Length; i++)
                {
                    var (state, name) = s.States[i];
                    if (ImGui.Selectable(state + "：" + s.Names.States[i] + "##s" + i, cur == state))
                        ApplyMapEffect?.Invoke(s.Slot, state);
                    if (ImGui.IsItemHovered() && !string.IsNullOrEmpty(name)) ImGui.SetTooltip(name);
                }
                if (s.States.Length == 0)
                    foreach (ushort st in new ushort[] { 1, 2, 4, 8, 16, 32 })
                        if (ImGui.Selectable(st + "（未知）", cur == st)) ApplyMapEffect?.Invoke(s.Slot, st);
                // Timeline playback (Hyperborea's timeline override): keep the current state but play another
                // timeline - transitions (floor breaking, gates opening) often live in a timeline that is not a
                // resting state of its own.
                if (s.States.Length > 0 && cur.HasValue && cur.Value != 0)
                {
                    ImGui.Separator();
                    ImGui.TextDisabled("只播放动画（不改变状态）：");
                    for (int i = 0; i < s.States.Length; i++)
                    {
                        var (state, name) = s.States[i];
                        if (ImGui.Selectable("播放 " + state + "：" + s.Names.States[i] + "##tl" + i))
                            ApplyMapEffectTimeline?.Invoke(s.Slot, cur.Value, state);
                        if (ImGui.IsItemHovered() && !string.IsNullOrEmpty(name)) ImGui.SetTooltip(name);
                    }
                }
                ImGui.EndCombo();
            }
            if (ImGui.IsItemHovered())
            {
                var raw = cur.HasValue ? RawStateName(s, cur.Value) : "";
                ImGui.SetTooltip((string.IsNullOrEmpty(s.SgbPath) ? s.SgbName : s.SgbPath) + (raw.Length > 0 ? "\n当前状态：" + raw : ""));
            }
            ImGui.PopID();
        }
        if (!ready) ImGui.EndDisabled();
    }

    // CN port: Hyperborea-style phase presets - save the current arena state (all slot states + weather + festivals)
    // under a name, re-apply it in one click. Stored per territory in HMSyncConfig.MapPhasePresets.
    private void DrawPhasePresets(uint zone)
    {
        ImGui.Spacing();
        ImGui.TextDisabled("阶段预设");
        ImGui.SetNextItemWidth(-110f);
        ImGui.InputTextWithHint("##phasename", "预设名称（例如 P5 结束）", ref phasePresetName, 64);
        ImGui.SameLine(0f, 6f);
        if (ImGui.Button("保存当前##phasesave", new Vector2(-PanelPad, 0f)))
        {
            SavePhasePreset?.Invoke(zone, phasePresetName, new List<uint>(hiddenLayers.Keys));
            phasePresetName = "";
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("把当前所有机关状态、天气、节日装饰和隐藏的场景图层保存为一个预设。");

        // Built-in presets: scene-layer visibility per phase (hand-tuned for known duties, auto from "_pN" layer tags).
        var builtin = GetBuiltinPresets?.Invoke(zone);
        if (builtin != null && builtin.Count > 0)
        {
            for (int i = 0; i < builtin.Count; i++)
            {
                var b = builtin[i];
                ImGui.PushID("bphase" + i);
                if (ImGui.Button("应用##bap", new Vector2(52f, 0f)))
                {
                    var bp = new MapPhasePreset
                    {
                        Name = b.Name, HiddenLayers = new List<uint>(b.Hidden),
                        ForceShownLayers = new List<uint>(b.ForceShown), IsBuiltin = true,
                        Weather = b.Weather > 0 ? (byte)b.Weather : (byte)0, WeatherZoneDefault = b.Weather == -1,
                        WeatherNone = b.Weather == -2, WeatherNative = b.NativeWeather,
                    };
                    foreach (var kv in b.Effects) bp.Effects.Add(new MapPhaseEffect { Slot = kv.Key, State = kv.Value });
                    ApplyPresetLayers(zone, bp);
                    ApplyPhasePreset?.Invoke(bp);
                }
                ImGui.SameLine(0f, 8f);
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted(b.Name);
                ImGui.SameLine(0f, 8f);
                ImGui.TextDisabled(b.IsFlow
                    ? "内置流程 · 天气 " + (b.Weather == -1 ? "默认" : b.Weather == -2 ? "无" : b.Weather.ToString()) + " · " + b.Effects.Count + " 机关"
                      + (b.Hidden.Count > 0 ? " · 隐藏 " + b.Hidden.Count + " 图层" : "")
                    : "内置 · 隐藏 " + b.Hidden.Count + " 图层");
                ImGui.PopID();
            }
            ImGui.TextDisabled(builtin.Exists(x => x.IsFlow)
                ? "内置流程来自实战录制（AnoMech），切换天气和机关；需开启“启用副本机关”。"
                : "内置预设按图层名推断，只切换场景图层；可再调整机关后另存。");
        }

        if (!config.MapPhasePresets.TryGetValue(zone, out var list) || list.Count == 0)
        {
            ImGui.TextDisabled("（这张地图还没有预设）");
            return;
        }
        MapPhasePreset? toDelete = null;
        for (int i = 0; i < list.Count; i++)
        {
            var p = list[i];
            ImGui.PushID("phase" + i);
            if (ImGui.Button("应用##ap", new Vector2(52f, 0f)))
            {
                ApplyPresetLayers(zone, p);
                ApplyPhasePreset?.Invoke(p);
            }
            ImGui.SameLine(0f, 8f);
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(p.Name);
            ImGui.SameLine(0f, 8f);
            ImGui.TextDisabled(p.Effects.Count + " 机关 · 天气 " + p.Weather + " · " + p.Festivals.Count + " 节日 · " + p.HiddenLayers.Count + " 图层");
            ImGui.SameLine();
            ImGui.SetCursorPosX(ImGui.GetContentRegionMax().X - 52f);
            bool ctrl = ImGui.GetIO().KeyCtrl;
            if (!ctrl) ImGui.BeginDisabled();
            if (ImGui.Button("删除##del", new Vector2(52f, 0f))) toDelete = p;
            if (!ctrl) ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("按住 Ctrl 再点删除。");
            ImGui.PopID();
        }
        if (toDelete != null) DeletePhasePreset?.Invoke(zone, toDelete);
    }

    // CN port: every weather the zone's environment file defines (incl. duty-only phase / victory weathers that the
    // regular weather list never offers). Phase scenery is mostly weather-driven, so this is the generic "switch the
    // look of this map" control for free exploration. Writes natively (no sky cram).
    private void DrawEnvWeathers(uint zone)
    {
        var list = GetZoneWeathers?.Invoke(zone);
        if (list == null || list.Count == 0) return;
        ImGui.Spacing();
        ImGui.TextDisabled("环境天气（" + list.Count + "）· 转场 / 通关场景多由天气切换");
        byte cur = ActiveWeather?.Invoke() ?? 0;
        var acc = Accent();
        float avail = ImGui.GetContentRegionAvail().X, x = 0f; const float gap = 6f;
        void Btn(byte id, string label)
        {
            float w = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2f + 4f;
            if (x > 0f) { if (x + gap + w > avail) x = 0f; else { ImGui.SameLine(0f, gap); x += gap; } }
            bool on = cur == id;
            if (on) ImGui.PushStyleColor(ImGuiCol.Button, Darken(acc, 0.5f));
            if (ImGui.Button(label + "##envwx" + id, new Vector2(w, 0f))) ApplyEnvWeather?.Invoke(id);
            if (on) ImGui.PopStyleColor();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("天气 ID " + id + (on ? "（当前）" : ""));
            x += w;
        }
        Btn(0, "无");
        foreach (var (id, name) in list) Btn(id, id + " " + name);
    }

    // CN port: Hyperborea-style "Story Progress" - pick which layer-set key the map loads with (story states of a
    // city, built vs ruined towns, alternate duty layouts). Re-loads the map cold with that key.
    private void DrawLayoutKeys(uint zone)
    {
        var keys = GetLayoutKeys?.Invoke(zone);
        if (keys == null || keys.Count == 0) return;
        uint cur = CurrentLayoutKey?.Invoke() ?? 0;
        ImGui.Spacing();
        ImGui.TextDisabled("布局版本（" + keys.Count + "）");
        string Label(MapEffectService.LayoutKey k) => k.Title + (k.PluginDefault ? "（插件默认）" : "");
        var forced = keys.Find(k => k.PluginDefault);
        string defLabel = forced != null ? "默认（插件固定为 " + forced.Title + "）"
            : (InSwapStage?.Invoke() ?? false) ? "默认（插件自动选择）" : "默认（游戏原本的版本）";
        var curKey = keys.Find(k => k.Key == cur);
        ImGui.SetNextItemWidth(-PanelPad);
        if (ImGui.BeginCombo("##layoutkey", cur == 0 || curKey == null ? defLabel : Label(curKey)))
        {
            if (ImGui.Selectable(defLabel, cur == 0)) LoadLayoutKey?.Invoke(zone, 0);
            foreach (var k in keys)
            {
                if (ImGui.Selectable(Label(k) + "##lk" + k.Key, cur == k.Key)) LoadLayoutKey?.Invoke(zone, k.Key);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip("编号 " + k.Key + "：新增 " + k.Include + " 个图层，隐藏 " + k.Exclude + " 个图层"
                                     + (k.Samples.Count > 0 ? "\n图层：" + string.Join(", ", k.Samples) : ""));
            }
            ImGui.EndCombo();
        }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("名称按图层名推断：阶段 vN 通常是剧情推进的先后，数字越大越靠后。\n切换会重新加载地图（已在本图时先经过旅馆再回来）。");
    }

    // CN port: scene layer toggles. Phase scenery in many duties (FRU P2-P5 floors, debris, lighting...) is whole bg
    // layers the server shows/hides per phase; a client-side load shows them all, so hiding the other phases' layers
    // reproduces a given phase. Hidden state is local and dropped when another map loads.
    private void DrawSceneLayers(uint zone)
    {
        var layers = GetSceneLayers?.Invoke(zone);
        if (layers == null || layers.Count == 0) return;

        ImGui.Spacing();
        // "###" 让 ID 只取后缀；用 "##" 时整段标题都算进 ID，隐藏一个图层计数一变，标题就被当成新的而收起。
        if (!ImGui.CollapsingHeader("场景图层（" + layers.Count + "，已隐藏 " + hiddenLayers.Count + "）###scenelayers")) return;
        ImGui.TextDisabled("取消勾选即隐藏该图层。转阶段的场景常按图层切换，例如光暗未来的 P2-3、P4-5、P6-7。");
        ImGui.SetNextItemWidth(-90f);
        ImGui.InputTextWithHint("##layerfilter", "按名称筛选，可输多个词，例如 阶段 p4", ref layerFilter, 64);
        ImGui.SameLine(0f, 6f);
        bool any = hiddenLayers.Count > 0;
        if (!any) ImGui.BeginDisabled();
        if (ImGui.Button("全部显示##layershowall", new Vector2(-PanelPad, 0f)))
        {
            foreach (var l in hiddenLayers.Values) SetSceneLayerHidden?.Invoke(l, false);
            hiddenLayers.Clear();
        }
        if (!any) ImGui.EndDisabled();

        DrawGroupChips("lygrp", ObjectNames.LayerGroupOrder, layers.Select(l => l.Group), ref layerGroup);
        var terms = SearchText.Terms(layerFilter);
        var listed = layers.Where(l => (layerGroup.Length == 0 || l.Group == layerGroup)
                                       && SearchText.Matches(terms, l.Name, l.Display, l.Group)).ToList();
        if (layerGroup.Length > 0 || terms.Length > 0)
        {
            if (listed.Count == 0) { ImGui.TextDisabled("没有匹配的图层。"); return; }
            if (ImGui.SmallButton("隐藏这 " + listed.Count + " 个###lyhidelisted")) SetLayersHidden(listed, true);
            ImGui.SameLine();
            if (ImGui.SmallButton("显示这 " + listed.Count + " 个###lyshowlisted")) SetLayersHidden(listed, false);
        }

        foreach (var l in listed)
        {
            bool shown = !hiddenLayers.ContainsKey(l.Id);
            if (ImGui.Checkbox((l.Display.Length > 0 ? l.Display : l.Name) + "##ly" + l.Id, ref shown))
            {
                if (shown) hiddenLayers.Remove(l.Id); else hiddenLayers[l.Id] = l;
                SetSceneLayerHidden?.Invoke(l, !shown);
            }
            ImGui.SameLine();
            ImGui.TextDisabled((l.Display.Length > 0 && l.Display != l.Name ? l.Name + "  " : "") + l.InstanceIds.Count + " 个物体");
        }
    }

    private void SetLayersHidden(List<SceneLayer> layers, bool hide)
    {
        foreach (var l in layers)
        {
            if (hiddenLayers.ContainsKey(l.Id) == hide) continue;
            if (hide) hiddenLayers[l.Id] = l; else hiddenLayers.Remove(l.Id);
            SetSceneLayerHidden?.Invoke(l, hide);
        }
    }

    // Brings the scene-layer visibility in line with a preset: shows layers it doesn't hide, hides the ones it does.
    private void ApplyPresetLayers(uint zone, MapPhasePreset p)
    {
        SyncHiddenLayers();
        var layers = GetSceneLayers?.Invoke(zone);
        if (layers == null) return;
        var want = new HashSet<uint>(p.HiddenLayers);
        foreach (var id in new List<uint>(hiddenLayers.Keys))
            if (!want.Contains(id)) { SetSceneLayerHidden?.Invoke(hiddenLayers[id], false); hiddenLayers.Remove(id); }
        foreach (var l in layers)
            if (want.Contains(l.Id) && !hiddenLayers.ContainsKey(l.Id)) { hiddenLayers[l.Id] = l; SetSceneLayerHidden?.Invoke(l, true); }
        // Force-show scenery the game keeps drawn-invisible until the server reveals it (e.g. FRU's clear flower field).
        var force = new HashSet<uint>(p.ForceShownLayers);
        foreach (var l in layers)
            if (force.Contains(l.Id) && !want.Contains(l.Id)) SetSceneLayerHidden?.Invoke(l, false);
    }

    // A new load starts with every layer shown and LoadZone has dropped the holds: only forget the old map's check marks.
    private void SyncHiddenLayers()
    {
        uint generation = LoadGeneration?.Invoke() ?? 0;
        if (generation == hiddenLayersGeneration) return;
        hiddenLayers.Clear();
        hiddenLayersGeneration = generation;
    }

    /// <summary>Hides a duty's later-phase layers right after it loads, keeping the layer list's check marks in step.</summary>
    public void HideOpeningLayers(uint zone, HashSet<uint> layerIds) =>
        ApplyPresetLayers(zone, new MapPhasePreset { HiddenLayers = new List<uint>(layerIds) });

    // CN port: festival decoration toggles (Hyperborea feature). Lists the festivals whose layers exist in this level;
    // each combo picks Off or a phase, applied to the live layout immediately. Local only; reloading the map resets.
    private void DrawFestivals(uint zone)
    {
        var fests = GetZoneFestivals?.Invoke(zone);
        if (fests == null || fests.Count == 0) return;

        ImGui.Spacing();
        ImGui.TextDisabled("节日装饰（" + fests.Count + "）");
        bool showUnsafe = config.ShowUnsafeFestivals;
        ImGui.SameLine();
        if (ImGui.Checkbox("显示可能出错的##unsafefest", ref showUnsafe)) { config.ShowUnsafeFestivals = showUnsafe; config.Save(); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Hyperborea 标记为不安全的节日（多为地区限定），切换可能出错或崩溃。");

        var active = GetActiveFestivals?.Invoke() ?? new List<(ushort, ushort)>();
        foreach (var (id, phases) in fests)
        {
            FestivalNames.All.TryGetValue(id, out var info);
            if (info != null && info.Unsafe && !showUnsafe) continue;
            int cur = active.FindIndex(a => a.Id == id);
            string name = info?.Name ?? ("节日 #" + id);
            string PhaseName(int ph) => ph == 0 ? "开启" : (info != null && info.Phases.TryGetValue(ph, out var pn) ? pn : "阶段 " + ph);
            string preview = cur < 0 ? "关闭" : PhaseName(active[cur].Phase);

            ImGui.PushID("fest" + id);
            ImGui.SetNextItemWidth(-PanelPad);
            if (ImGui.BeginCombo("##f", name + "  —  " + preview))
            {
                if (ImGui.Selectable("关闭", cur < 0))
                {
                    var next = new List<(ushort, ushort)>(active);
                    next.RemoveAll(a => a.Item1 == id);
                    SetFestivals?.Invoke(next);
                }
                foreach (var ph in phases)
                {
                    if (ImGui.Selectable(PhaseName(ph) + "##p" + ph, cur >= 0 && active[cur].Phase == ph))
                    {
                        var next = new List<(ushort, ushort)>(active);
                        next.RemoveAll(a => a.Item1 == id);
                        if (next.Count < 8) next.Add(((ushort)id, (ushort)ph));
                        SetFestivals?.Invoke(next);
                    }
                }
                ImGui.EndCombo();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("节日 ID " + id + (info?.Unsafe == true ? "（不安全）" : ""));
            ImGui.PopID();
        }
    }

    private static string StateLabel(MapEffectSlotInfo s, ushort state)
    {
        if (state == 0) return "初始（0）";
        for (int i = 0; i < s.States.Length; i++)
            if (s.States[i].State == state) return state + "：" + s.Names.States[i];
        return state.ToString();
    }

    private static string RawStateName(MapEffectSlotInfo s, ushort state)
    {
        foreach (var (st, name) in s.States)
            if (st == state) return name;
        return "";
    }

    private void DrawThisMapControls()
    {
        uint loadedZone = CurrentLoadedZone?.Invoke() ?? 0;
        // NB-8: spawn/teleport is a LOCAL, peer-inclusive convenience - gate only on "a virtual zone is loaded on
        // THIS client" (CurrentLoadedZone!=0 tracks IsZoneLoaded 1:1), NOT on map authority. CanLoad = HasMapAuthority
        // is false for a peer, so requiring it here left peers stuck on "Load a map..." even while standing in the
        // host's loaded map. Time & weather (DrawTimeAndWeather) stays authority-gated - that's synced map control.
        bool live = loadedZone != 0;

        if (!live) { ImGui.TextDisabled("加载地图后才能设置出生点。"); return; }

        // Status: the SAVED custom spawn for this map vs the game default. HasUserSpawn is stage-aware (checks the
        // swap-stage bg key as well as the territory key) - the reset button gates on it. For the coordinate readout we
        // can only cheaply show the territory-keyed value; on a swap stage we show a generic "custom set" line (the
        // exact coords live under the bg key, which the panel doesn't resolve - the reset button still works).
        bool hasTerrSpawn = config.UserSpawns.TryGetValue(loadedZone, out var us) && us.Length >= 3;
        bool hasSpawn = HasUserSpawn?.Invoke(loadedZone) ?? hasTerrSpawn;
        if (hasTerrSpawn)
            // v0.7.340: display in native X, Y, Z order (elevation is Y in the game). Stored array is [X,Y,Z,facing];
            // print [0],[1],[2] straight through - no transposition (reverted the old X,Z,Y display).
            ImGui.TextColored(new Vector4(0.40f, 0.76f, 0.61f, 1f),
                "自定义出生点  " + us![0].ToString("F1") + "  " + us![1].ToString("F1") + "  " + us![2].ToString("F1"));
        else if (hasSpawn)
            ImGui.TextColored(new Vector4(0.40f, 0.76f, 0.61f, 1f), "此场景已设置自定义出生点");
        else
            ImGui.TextDisabled("使用默认出生点");

        // Set + reset. Reset is a tidy square - default IconButton, same UndoAlt glyph and dimensions as the
        // time/BGM reverts - greyed when there's nothing to reset.
        ImGui.Spacing();
        if (ImGui.Button("回到出生点##spawnreturn")) OnReturnToSpawn?.Invoke();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(hasSpawn ? "传送到自定义出生点。" : "传送到这张地图的默认出生点。");
        ImGui.SameLine(0f, 8f);
        if (ImGui.Button("设置出生点")) CaptureSpawnFor?.Invoke(loadedZone);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("把当前位置和朝向保存为这张地图的出生点。");
        ImGui.SameLine(0f, 8f);
        if (!hasSpawn) ImGui.BeginDisabled();
        if (ImGuiComponents.IconButton("##spawnresetmenu", FontAwesomeIcon.UndoAlt))
            RevertSpawnFor?.Invoke(loadedZone);
        if (!hasSpawn) ImGui.EndDisabled();
        if (hasSpawn && ImGui.IsItemHovered()) ImGui.SetTooltip("重置出生点");
        ImGui.SameLine(0f, 8f);
        if (ImGui.Button("★ 存为拍照收藏##spawnfav")) OpenFavoriteForm();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("把当前机位、天气、时间等存进「★ 收藏夹」，以后一键回到这里。");

ImGui.Spacing();

        // Live coordinates: always shown (NB-8: the "Show coordinates" toggle is gone - coords are useful enough,
        // for host/solo and for exploring peers, that gating them behind a tickbox was pure friction). The fields
        // show your position continuously; DOUBLE-CLICK one to edit it into a teleport target, then Teleport. No
        // "Set to here" - the fields already read "here". (Only reachable with a zone loaded, so teleport can't move
        // you on an un-loaded real map.)
        {
            var livePos = LivePosition?.Invoke();
            if (!coordsEditing && livePos.HasValue) { tpX = livePos.Value.X; tpY = livePos.Value.Y; tpZ = livePos.Value.Z; }

            var cf = coordsEditing ? ImGuiInputTextFlags.None : ImGuiInputTextFlags.ReadOnly;

            // v0.7.340: native X, Y, Z order (Y = elevation, as the game stores it) - reverted the old X, Z, Y display
            // transposition. Labels sit exactly on each box's left edge: capture the cursor X at the label row, then
            // place the three boxes on the next row at the SAME three X positions (box width 76 + 6px gap = 82px
            // stride). Anchoring to the live cursor X (not absolute window offsets) keeps labels aligned regardless of
            // panel indent - the standing GUI alignment rule.
            float col0 = ImGui.GetCursorPosX();
            float stride = 82f;   // 76 box + 6 gap
            ImGui.TextDisabled("X");
            ImGui.SameLine(); ImGui.SetCursorPosX(col0 + stride);      ImGui.TextDisabled("Y");
            ImGui.SameLine(); ImGui.SetCursorPosX(col0 + stride * 2f); ImGui.TextDisabled("Z");

            if (coordsEditing && coordFocusField == 0) ImGui.SetKeyboardFocusHere();
            ImGui.SetCursorPosX(col0);
            ImGui.SetNextItemWidth(76); ImGui.InputFloat("##tpx", ref tpX, 0f, 0f, "%.3f", cf);
            if (!coordsEditing && ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) { coordsEditing = true; coordFocusField = 0; }
            ImGui.SameLine(0f, 6f);
            if (coordsEditing && coordFocusField == 1) ImGui.SetKeyboardFocusHere();
            ImGui.SetNextItemWidth(76); ImGui.InputFloat("##tpy", ref tpY, 0f, 0f, "%.3f", cf);
            if (!coordsEditing && ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) { coordsEditing = true; coordFocusField = 1; }
            ImGui.SameLine(0f, 6f);
            if (coordsEditing && coordFocusField == 2) ImGui.SetKeyboardFocusHere();
            ImGui.SetNextItemWidth(76); ImGui.InputFloat("##tpz", ref tpZ, 0f, 0f, "%.3f", cf);
            if (!coordsEditing && ImGui.IsItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) { coordsEditing = true; coordFocusField = 2; }

            // Focus applied for one frame on entering edit, then cleared. Edit mode PERSISTS until Teleport so a set
            // target isn't lost by clicking elsewhere; Teleport resumes the live readout.
            if (coordFocusField >= 0) coordFocusField = -1;

            ImGui.Spacing();
            if (PrimaryButton("传送", new Vector2(-PanelPad, 0f))) { OnTeleport?.Invoke(new Vector3(tpX, tpY, tpZ)); coordsEditing = false; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(coordsEditing ? "传送到上方坐标（X、Y、Z）。" : "双击坐标可编辑（X、Y、Z），然后点“传送”。");

            // Forward hop: propel the actor N units along its current facing (Y preserved). Editable distance + button
            // on one row. Handy for punching through a wall/gap without editing raw coords. Local-only, like Teleport.
            ImGui.Spacing();
            ImGui.SetNextItemWidth(76);
            if (ImGui.InputFloat("##tpfwd", ref tpForwardUnits, 0f, 0f, "%.0f")) { if (tpForwardUnits < 0f) tpForwardUnits = 0f; }
            ImGui.SameLine(0f, 6f);
            if (ImGui.Button("向前传送", new Vector2(-PanelPad, 0f))) OnTeleportForward?.Invoke(tpForwardUnits);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("向前推进 " + tpForwardUnits.ToString("F0") + " 个单位（沿面朝方向）。");
        }

        DrawTeleportPoints();
    }

    // CN port: several named teleport points per map, saved in config (UserTeleportPoints). Add the current position,
    // click 传送 to jump back, double-click a name to rename, × to delete.
    private void DrawTeleportPoints()
    {
        string? key = CurrentMapKey?.Invoke();
        if (key == null) return;
        config.UserTeleportPoints.TryGetValue(key, out var points);
        int count = points?.Count ?? 0;

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextDisabled("传送点（" + count + "）");
        ImGui.SetNextItemWidth(-(110f + PanelPad));
        ImGui.InputTextWithHint("##newtpname", "名称（可留空）", ref newTpName, 32);
        ImGui.SameLine(0f, 6f);
        if (ImGui.Button("+ 记录当前位置##addtp", new Vector2(-PanelPad, 0f)) && LivePosition?.Invoke() is { } here)
        {
            if (points == null) { points = new List<TeleportPoint>(); config.UserTeleportPoints[key] = points; }
            string name = newTpName.Trim();
            points.Add(new TeleportPoint { Name = name.Length > 0 ? name : "传送点 " + (points.Count + 1), X = here.X, Y = here.Y, Z = here.Z });
            newTpName = "";
            config.Save();
        }
        if (points == null || points.Count == 0)
        {
            ImGui.TextDisabled("还没有传送点。站到想去的位置，点「+ 记录当前位置」。");
            return;
        }

        int remove = -1;
        for (int i = 0; i < points.Count; i++)
        {
            var p = points[i];
            ImGui.PushID("tp" + i);
            if (ImGui.Button("传送", new Vector2(52f, 0f))) OnTeleport?.Invoke(new Vector3(p.X, p.Y, p.Z));
            ImGui.SameLine(0f, 8f);
            float nameW = ImGui.GetContentRegionAvail().X - PanelPad - ImGui.GetFrameHeight() - 8f;
            if (renamingTp == i)
            {
                ImGui.SetNextItemWidth(nameW);
                if (ImGui.IsWindowAppearing() || !ImGui.IsAnyItemActive()) ImGui.SetKeyboardFocusHere();
                bool done = ImGui.InputText("##rename", ref renameTpBuf, 32, ImGuiInputTextFlags.EnterReturnsTrue);
                if (done || ImGui.IsItemDeactivated())
                {
                    if (renameTpBuf.Trim().Length > 0) { p.Name = renameTpBuf.Trim(); config.Save(); }
                    renamingTp = -1;
                }
            }
            else
            {
                ImGui.AlignTextToFramePadding();
                ImGui.PushTextWrapPos(-1f);
                ImGui.TextUnformatted(FitText(p.Name, nameW));
                ImGui.PopTextWrapPos();
                if (ImGui.IsItemHovered())
                {
                    ImGui.SetTooltip(p.X.ToString("F1") + ", " + p.Y.ToString("F1") + ", " + p.Z.ToString("F1") + "\n双击改名");
                    if (ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)) { renamingTp = i; renameTpBuf = p.Name; }
                }
            }
            // Delete button pinned to the right edge whatever the name's width.
            ImGui.SameLine(ImGui.GetContentRegionMax().X - PanelPad - ImGui.GetFrameHeight());
            if (ImGuiComponents.IconButton("##deltp", FontAwesomeIcon.Times, new Vector2(ImGui.GetFrameHeight(), ImGui.GetFrameHeight()))) remove = i;
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("删除这个传送点");
            ImGui.PopID();
        }
        if (remove >= 0)
        {
            points.RemoveAt(remove);
            if (renamingTp >= points.Count) renamingTp = -1;
            if (points.Count == 0) config.UserTeleportPoints.Remove(key);
            config.Save();
        }
    }
}

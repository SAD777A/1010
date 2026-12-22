# Changelog

All notable changes to HMapSync (HMS) are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [1.6.1.0] - 2026-12-22 (HMapSync-CN, in development)

### Added

- **Filter groups for scene layers and gimmick slots.** Both lists get chips with counts (phases, lighting, VFX, gimmicks, terrain, buildings, ...); only groups present on the current map are shown. Slots get the chips and a search box when a map has more than eight.
- **Hide or show all filtered scene layers at once** ("隐藏这 N 个" / "显示这 N 个").
- **Duty nicknames in the map search**: P12S, M4S, T9, 绝伊甸, TOP and so on find the matching raid or ultimate, in any client language.

### Changed

- **Searches take several words** separated by spaces, in any order; every word has to match. Applies to the map list, cutscene stages, 8.0 maps, scene layers and slots.
- About 260 more words in `object-names.zh.json`, so fewer layers and slots show raw development names.

## [1.6.0.0] - 2026-12-22 (HMapSync-CN, in development)

### Added

- **IPC `HMSync.IsServerIsolated`** (provider 1.1) returns true while the packet filter is suppressing outbound traffic. HDM-CN uses it to allow targetable puppets only on a loaded virtual map.

## [1.5.0.0] - 2026-12-09 (HMapSync-CN, in development)

### Changed

- **Chat messages are in Chinese.** About 160 user-facing messages (sessions, joining and hosting, reconnects, relay errors, map control, mounts, emotes, minions, fashion accessories, spawn points, /say opcode re-learn, `/hms status`, peers joining and leaving, protocol mismatch) are translated. Output of debug-only commands stays in English.
- **Movement and map control moved out of the plugin class** into `Features/Movement/MovementController` and `Features/MapControl/MapControlController`. The UI and the wire format are unchanged.
- **The map tab's weather, BGM and NPC controls go through `MapControlController`** like the commands, instead of writing the config and calling the map services directly. A guest's click no longer touches the config before the host check.
- **Minimap fog reveal moved into `Features/MapReveal/MapRevealService`.** Reveal, restore on leave and unload, and crash recovery behave as before; unloading the plugin during the crash-recovery poll now detaches the poll.
- **Emotes, minions, fashion accessories and the weapon / headgear / visor toggles moved into `Features/Cosmetics/CosmeticsController`.** The three ID-or-name lookups share one helper; matching (exact ID, exact name, then partial name) and messages are unchanged.
- **Debug and research commands moved out of `OnCommand`** into `HMSyncPlugin.DebugCommands.cs`, together with the out-of-session allowlist and the debug-mode list (both now plain name sets). Which commands need a session or debug mode is unchanged.
- **Photo bookmarks moved into `Features/Bookmarks/PhotoBookmarkController`, and map-effect scene handling (opening states, slot-object visibility, phase presets) into `Features/MapEffects/MapEffectSceneController`.** Bookmarks and phase presets share one state-collection method, and loading a cutscene stage from the stage list and from a bookmark now runs the same code. Behavior is unchanged.
- **The /say passthrough (version check at session start, drift shut-off, manual verify and re-learn) moved into `Features/SayPassthrough/SayPassthroughController`.** The leftover code of the retired `/hms sayfind` command is removed.
- **The UI is split into one file per tab** (`UI/HMSyncUI.*.cs`, a partial class); the 750-line settings tab is split into one method per panel. Layout and behavior are unchanged.
- **Compact mode replaces the old minimise.** The "-" button in the title bar now shrinks the main window to the everyday controls: session status, flight / free flight / carpet and weapon / headgear / visor, weather and time (host, solo or out of session), and pinned favorites plus recent maps (one click loads). "动作 / 坐骑" in the bottom-right corner opens a small window with the emote, mount, minion and fashion-accessory lists. "+" brings back the full window at its previous size. The choice is remembered (`CompactMode`).
- **"天气预设" button on the status strip.** Opens or closes the weather-presets window from any tab (hidden for guests).
- **Favorites live in the Maps tab.** The tab bar loses the separate ★ Favorites tab: Maps now opens on a "地图目录 | ★ 收藏夹" switch, so every way of loading a scene is in one tab. Session moves to the first tab. "Open on favorites" (`DefaultToFavoritesTab`), "★ 收藏当前" and a map row's "已收藏" jump straight to Maps → ★ 收藏夹.
- **Map categories fit on one row.** Nine common categories stay as chips; the other fourteen are under "更多 ▼", which shows the picked category's name while one of them is active.
- **Shorter map-control tab.** Weather sits on one row with "更多预设", time on the next, and the track name and "浏览音乐" share the music row; the zone line is gone (the status strip already shows it). "出生点与传送点" and "场地机关与区域" fold to one line with a summary (spawn and teleport-point count; areas, gimmick slots, hidden layers) and start folded for the host; a guest's spawn panel starts open.
- **Summons and Carpet become one "角色" tab.** It opens on "移动与外观" (flight, 穿墙, carpet, appearance and face control), followed by emotes, mounts, minions and fashion accessories. The carpet settings sit right under the movement toggles as a folding "浮空地板设置" section that opens by itself when the carpet is switched on; the carpet bar's "设置" button jumps there (leaving compact mode), and the fine controls start folded with a summary line.
- **Collectible lists scroll on their own.** The search box and chips stay put while the emote / mount / minion / accessory list scrolls below them; before, the whole tab scrolled and the search box went out of view.
- **Session tab: your own controls come first.** Host and guest views put flight / free flight / carpet and the weapon / headgear / visor toggles right under the room controls, above the member list; face control is a one-line pop-out link there (the full panel is in 角色). Pinned favorites show as one-click chips next to recent maps, also when idle.
- **Settings split into "常规 | 聊天放行 | 开发者".** 常规 holds relay, appearance, favorites, server info bar, modules (folded, with an installed / not-installed summary) and about. 聊天放行 holds the /say opcode panel, and its label gets a dot while the passthrough is shut by drift (the drift banner also shows on 常规). 开发者 holds debug mode and the advanced relay settings; with debug mode on it adds "调试命令 | 数据包检查器". The separate debug-only Packets tab is gone, so the tab bar no longer changes when debug mode is toggled.
- **Free flight is now called 穿墙** in the UI and chat messages (`/hms noclip` is unchanged), so it is no longer mistaken for ordinary flight.

### Fixed

- `/hms fly` and `/hms noclip` printed the same "free flight" text; `/hms fly` now says flight (mount flight allowed), `/hms noclip` says free flight, and `/hms status` lists both.
- An active flight or free flight could not be turned off by command once the map was no longer loaded: the command layer let the "off" through, but the handler checked the gate again without telling on from off.
- `/hms maptime` and `/hms mapbgm` still required debug mode outside a session, although the UI had dropped that requirement (b241). Weather, time and BGM commands and the UI now use one rule: outside a session, or as host before a virtual map is loaded, they change the current real zone only.
- `/hms maptime off` released the time hold for peers but not for the host.
- Dragging the host time slider wrote the config file twice per frame. Map-state changes now save once, about half a second after the last change, and on unload.
- A member promoted to host inherited only the weather; the next map-state push (a time change, an NPC toggle) sent the new host's own stale time, BGM and NPC settings to everyone. Time, BGM and all NPC-hide settings are now inherited too.
- `/hms npc` and `/hms qbubble` only confirmed in chat with debug mode on.
- Turning on the ground carpet while 穿墙 was active could leave the character stuck in the first patch: 穿墙 was switched off in the same frame, and the fall speed the game had built up while hovering drove the actor into the thin patch. 穿墙 now holds position for a few frames so the actor lands on the first patch, then switches off.

## [1.4.1.0] - 2026-12-08 (HMapSync-CN, in development)

### Fixed

- **Entering an 8.0 map crashed the international client.** The 8.0 layouts place EventNPCs and EventObjects whose ENpcBase / EObj rows the running client does not have; the stand-object manager then dereferenced the missing row. The ex6 scan now checks every `bg/ex6/*.lgb` against the running client's sheets, removes only the instances whose row is missing, and redirects the layout to a filtered copy in the plugin's `ex6-cache` folder. Layouts with nothing to remove are served unchanged, and a layout that fails the structure check is left as it is.

### Changed

- **Puppet movement sync is throttled and smoothed.** HDM reports a possessed puppet's position every frame (60–144 Hz, even when standing still); HMS now sends it at most 20 times a second, re-sends an unchanged pose once a second, and always delivers the final resting pose. Receivers interpolate mirror puppets between samples instead of snapping them, and still snap jumps over 10 m.

## [1.4.0.0] - 2026-12-08 (HMapSync-CN, in development)

### Added

- **8.0 music from the Benchmark.** The six Benchmark tracks (cutscenes 00810–00840 and character creation) now play on the 8.0 maps through the built-in loader, without Penumbra and without the asset pack having to carry them. They take over the client paths the Benchmark itself borrows (`music/ffxiv/bgm_field_gri_01..05.scd`, BGM 8–12, and `bgm_system_chara.scd`, BGM 4) only while an 8.0 map is loaded; everywhere else the client's original tracks play. The scan reads them straight from the Benchmark's SqPack (index2 lookup plus standard-file inflate) and unpacks them to `ex6-music` in the plugin config folder, rewriting a cached file only when its content changes. The Benchmark is found automatically (Downloads, Desktop, Documents, then three levels of every fixed drive, skipping system folders; it must contain `sqpack/ex6`, so a 7.x client is never picked up), or set with the new 「Benchmark 目录」 field on the 「8.0 抢先」 page. Tracks an asset pack already carries take precedence.
- **「8.0 抢先」 category in the music browser** listing those six tracks, with a note that the new music only plays on 8.0 maps. The list is fixed and never renames the same ids in other categories.
- **8.0 BGM volume multiplier** (「8.0 BGM 音量倍数」, ×0.5–×4, default ×2). The 7.x client plays the 8.0 HCA tracks noticeably quieter than its own Vorbis music, although their source loudness and mix volume are normal; the multiplier scales the sound entry's mix volume in the unpacked files.

### Fixed

- **Loading the 8.0 map you were already on crashed the game** inside scene creation. It now returns you to the spawn point instead; clicking a map that is still loading shows a wait message.
- **Free flight sometimes stopped responding mid-flight.** When the game stops passing move input through RMIWalk / RMIFly for more than six frames, free flight falls back to reading WASD directly, and logs the player's state once so the cause can be traced.
- **Free flight and the floating floor fought over the character's position.** Both write it every frame; turning one on now turns the other off with a chat note, and the automatic floating floor on entering an 8.0 map no longer interrupts free flight. The game's own mount flight is left alone.
- **The grass-zone substitute on v7f1 and v7f3 failed to load.** Only the expansion byte of the category ID was rewritten, so the read looked for `02_ykt_y6` in chunk 1; the chunk byte now follows the substitute path too.

## [1.3.0.0] - 2026-12-08 (HMapSync-CN, in development)

### Fixed

- **Loading a map from a seasonal event zone could crash the game on the way back.** Ending a session reloads the zone you started from locally, and a seasonal event zone (zone 1265, IntendedUse 32) crashed inside scene creation on that reload. Starting a session from a seasonal zone (IntendedUse 32 / 34 / 40 / 63) is now refused before anything is loaded, with a message asking you to leave the event zone first; any stage, 8.0 or bookmark load the caller had queued is cleared so the next real zone change stays normal. Map hops inside a session are unaffected.

- **The scene layer list folded itself up after hiding a layer.** Its header label carries the hidden count and used `##`, so the whole label was part of the ImGui id and a new count looked like a new header; it now uses `###`. The session member header had the same problem.

### Added

- **Free flight (自由飞行) replaces noclip (穿墙).** The plugin now owns the character's position: eased acceleration and braking, frame-rate independent speed (1x ≈ 15 yalms/s, slider 0.2x–6x; above 1x only on an HMS-loaded map), camera-relative WASD that follows the camera pitch past a small dead zone, Space up / Shift down, and hovering in place when you stop. It ignores every wall, invisible boundary and ceiling. The game's own move input is read through the RMIWalk / RMIFly hooks (key binds, legacy mode and gamepads work) and zeroed while free flight is on, so the game no longer fights the position (the old noclip stuttered and sank). The character turns to the camera heading and plays run / walk-back / strafe, mount run or mount flight clips while moving. Falls back to raw WASD keys if the hooks cannot be resolved. The game still applies its fall step after the plugin's per-frame write (Dalamud's Update runs before the game tick), so the step is measured each frame and pre-compensated; downward drift no longer re-anchors the flight (that was the occasional drop), the idle clip is pinned while hovering so a stop no longer shows the falling pose, and the teleport buttons move the flight anchor with them.
- **Custom teleport points per map.** The 「出生点与传送点」 panel can save any number of named points for the current map (「+ 记录当前位置」, default name 传送点 N); each row teleports on click, renames on double-click and deletes with ×. Points are stored per map key (stage or zone) in `UserTeleportPoints`.
- **Return to spawn (「回到出生点」, `/hms spawn`).** Teleports to where the current map would put you on a fresh load: the custom spawn if one is set, otherwise the default (curated stage spawn, dressing spawn or the map's own), with its facing. The load path and this button now share one spawn resolver, so they cannot drift apart; free flight continues from the spawn.
- **Sponsor link.** A small heart next to the minimise button and an 「关于与支持」 panel at the bottom of the settings tab open the Afdian page; the panel also links the public plugin repository.
- **`/hms wallprobe [distance]`.** Casts rays from the character (eight directions plus up, three filter variants) and writes every collider it hits to the log under [WALLPROBE]: type, materials, layer mask, position and pcb path. Used to identify the invisible walls flight runs into on field maps.
- **Starting-place reminder.** The session panel and the chat now recommend starting from a house, an inn room or Grand Company barracks; the chat reminder appears once when a session starts anywhere else.

## [1.2.5.0] - 2026-12-07 (HMapSync-CN, in development)

### Fixed

- **The heartbeat position pin switched itself off while flying.** The layout check compared every heartbeat with the live position. In flight the heartbeat height runs about 1.5 above the live position and fast movement adds about 2 of lag, so three misses in a row stopped the pin and the server received the on-map position for the rest of the session. The check now runs only until it passes once per session and compares horizontal distance with a tolerance of 8; the packet size is still checked on every heartbeat.

## [1.2.4.0] - 2026-12-07 (HMapSync-CN, in development)

### Added

- **Penumbra mod index.** When the asset folder is an extracted Penumbra mod (`files/` next to `meta.json` / `default_mod.json` / `group_*.json`), the index follows the mod's file mappings, including game paths that point at a differently named file; plain folders are still indexed by directory structure.

### Fixed

- **8.0 models, textures and sounds failed to load (`FailureD`), leaving the maps empty.** The client checks `.mdl` / `.tex` / `.scd` against the SqPack index by CRC64 before reading and rejects unknown files. The loader now registers its own files and sends them through the game's local-file loaders (`CheckFileState`, `LoadMdlFileExtern`, `TexHandleOnLoad`, `SoundOnLoad`), the same way Penumbra handles mod files.
- **Field maps (v7f1 / v7f3 / q7f2) froze on load with error 20601.** Files missing from the asset pack fell through to SqPack, and the client tried to open the nonexistent `sqpack/ex6/020601.win32.index`. Missing `bg/ex6/` files now resolve to client paths, with the expansion byte of the category ID rewritten to match: `grass/grass_zone_data.gzd` (absent from every Evercold release) loads the client's empty grass zone, so these maps have no grass clumps; anything else, such as two v7f3 effects, is skipped as a normal load failure.
- **Async reads of long asset paths failed.** The read descriptor's path buffer is fixed-size; the loader now writes a pointer marker there and restores the full `\\?\` path in a `CreateFileW` hook.
- **8.0 files the 7.x client lacks were not redirected with the `bgcommon` toggle off** (e.g. `bgcommon/env/.../ex6_*`). The scan now records which `bgcommon/` files the client lacks, and those are always redirected on an 8.0 stage; the toggle only decides whether to replace files the client already has.
- The crash at `ffxiv_dx11.exe+735BE3` about a second after loading comes from the asset data, not the loader: type 92 instances in some `vfx.lgb` files overflow the layout pool for type 86. Use an asset pack with those instances removed (Evercold v1.1 or later).

## [1.2.3.0] - 2026-12-07 (HMapSync-CN, in development)

### Added

- **Built-in loose-file loader for the 8.0 maps** (`Ex6ResourceRedirectService`). Penumbra refuses to redirect `.lvb` / `.lgb` / `.sgb`, so HMS now reads `bg/ex6/` straight from disk itself; `bgcommon/` is redirected only while on an 8.0 stage. The Penumbra mod no longer needs to be enabled.
- **Asset folder setting** on the "8.0 抢先" tab: explicit path or auto-detection under Penumbra's mod directory, apply / auto-detect / refresh buttons, `bgcommon` toggle, index and redirect counters, and warnings for hook failures or over-long paths.

### Changed

- Map readiness is decided by the built-in index instead of Penumbra's `ResolveDefaultPath`, which reported installed packs as unmounted.

### Fixed

- Removed hard-coded local developer paths and the two "copy path" buttons that exposed them.
- Guests now clear the previous swap-stage marker when the host returns to a normal map.

## [1.2.2.0] - 2026-12-07 (HMapSync-CN, in development)

### Added

- **8.0 (Evercold) early-access maps.** Four ex6 stages extracted from the benchmark build — `v7t1` new city, `v7f1` field, `v7f3` volcanic highlands, `q7f2` frozen snowfield — load as bg-swap stages once their assets are mounted through Penumbra (default collection). Measured spawn points / facings and `.lvb` native weather lists (default Fair Skies, `q7f2` Snow) are built in.
- **"8.0 抢先" chip in the Zones tab.** Mount status card (Penumbra connection, `X/4` maps mounted, refresh, copy asset path, debug "force load" toggle) plus a per-map list with mount dot, favourite star, area summary, spawn summary and an Enter button. The maps are also searchable from "All" by Chinese / English name, zone code, `8.0` or stage path, and `/hms load v7t1` (or `q7f2`, `新主城`, `ex6/.../level`) resolves directly.
- **Penumbra mount probe** (`PenumbraStageProbe`) over the Penumbra v5 IPC labels (`ApiVersion.V5`, `ResolveDefaultPath`) with a 2-second cache; no new NuGet dependency. Loading an unmounted 8.0 map is blocked with a chat hint instead of dropping into a black void (override: `AllowUnmountedEx6Load`).
- **Auto floating floor on 8.0 maps.** After the first map reassert on an ex6 stage the carpet turns on automatically to cover collision gaps in the benchmark assets; it can be turned off from the Carpet tab as usual.
- **8.0 native weathers in the weather dropdown.** On a loaded ex6 stage the dropdown lists the stage's `.lvb` weathers (unknown ids show as `8.0 天气 #id`) instead of the donor map's WeatherRate; 7.x extra presets and grafts still work.

## [1.2.1.0] - 2026-12-07 (HMapSync-CN, in development)

### Added

- **Complete TEA (The Epic of Alexander, TT 887) phase flow from live ARR replay.** Upgraded TT 887 from SGB heuristics into `FlowPresets` with exact zone-in opening snapshot (`slots 1..7`) and 10 retail-verified phases with native envb weathers (`2 / 105 / 71 / 72 / 108 / 132`), slot states (including arena ring `slot 1`, P3 giant Alexander `slot 3`, P4 judgment colossus `slot 6`, and victory stage with ring & sky gears cleared), and per-phase `boss1..4` layer hiding.

## [1.2.0.1] - 2026-12-06 (HMapSync-CN, in development)

### Fixed

- **Opaque Velvet Rose window & header strip.** Removed `NoBackground` on the main window when Velvet Rose is active, raised window/card opacity to eliminate background bleed-through, added an opaque rose-tinted backing bar to the top status strip, increased active/inactive tab contrast, and hid the duplicate `★ 收藏当前` button on the Favourites tab.
- **Duty-name search in Zones tab.** Indexed all `ContentFinderCondition` duty names per territory (including shared multi-difficulty duties) so searching by duty name (e.g. raids, trials, ultimates, deep dungeons) matches directly, auto-expands matched multi-variant clusters, and displays duty names inline and in tooltips.

## [1.2.0.0] - 2026-12-06 (HMapSync-CN, in development)

### Security

- **Heartbeat position pin & layout self-check** (ported from upstream `248b3a3` / `5a50269`). Keep-alive packets in a virtual session report your real origin position instead of your virtual-map coordinates, and verify packet size and live position fields before writing.
- **Immediate home restore on mid-session unload.** Disabling or reloading the plugin while in a virtual map writes back the origin position immediately instead of leaving you out of bounds.

### Fixed

- **Weather controls and reset bugs.** Extracted pure routing logic (`WeatherRouting`) so native / env-bank / zero weathers are no longer hijacked by foreign keyframe grafts or double-written across UI and framework threads; fixed `PushMapState`, `Reassert`, env-weather buttons, and phase presets reverting weather to default; fixed the torn-off weather presets popup passing `loadedZone=0` in local mode and added a native weather dropdown plus "恢复本图默认" button to the popup.

### Added

- **★ Favourites (photo bookmarks).** A new first tab saves photo scenes: the map or cutscene stage (with dressing and layout version), camera position and facing, weather, time, BGM / lights / VFX / NPC hiding, and map effects, festivals and hidden scene layers, each group optional. Load jumps to the scene in one click (starts a solo session first if needed) and restores the saved state once the load, reassert and opening gimmick states have settled; on the same scene it applies instantly with no reload. Cards support pin, tag filter, search, inline edit, overwrite from the current scene and Ctrl-click delete.
- **Share codes.** One or all bookmarks can be copied as an `HMS1:` code (JSON + GZip + Base64) and imported from the clipboard. Imports are size-capped, sanitised (invalid entries dropped, coordinates and time validated) and de-duplicated by name, map, stage and layout.
- **Shortcuts.** `★ 收藏当前` in the new header strip, `★ 存为拍照收藏` in the spawn panel, and a `+收藏` column in the map library and cutscene list.
- Unit tests for the share code, sanitising, filtering / sorting and import merge (`PhotoBookmarkCodecTests`).

### Changed

- **Velvet Rose skin.** A berry-black and soft-rose theme for the main window and all six tear-off windows (weather presets, music browser, movement, appearance, face control, floating floor), with card-style panels. On by default; Settings → 外观 switches back to the stock Dalamud colours. The default accent is now rose `#F080A8`; configs still on the old default gold are migrated once, custom accents are kept. The accent presets are rose, gold, violet, azure and emerald.
- **Header strip.** Every tab shows the session state, the current map or stage with its id, `★ 收藏当前` and (in a session) `退出`. The session status block is two lines instead of four.
- The main window opens on ★ Favourites by default (Settings → 收藏夹).

## [1.1.4.1] - 2026-12-01 (HMapSync-CN, in development)

### Fixed

- **Deep dungeon floor order.** Floor sets under each deep dungeon were sorted by TerritoryType id, which does not follow the floors in Heaven-on-High (31-40 is 782, after 41-50 at 773), so four sets sat at the end. They now follow the ContentFinderCondition row, which runs in floor order for all four deep dungeons.

## [1.1.4.0] - 2026-12-01 (HMapSync-CN, in development)

### Changed

- **Readable in-scene object names.** Map-effect slots and their states, scene layers and area jumps showed dev names (sgbg_n4g8_a1_gmc12, floor_def_a, n4gw_phs01_lig, LVD_boss3_room_m); they are now translated word by word from object-names.zh.json, with the raw name kept in a tooltip or in grey. Words that are not in the list stay as they are.
- **Clearer option names.** About 30 labels renamed (for example 地毯 → 浮空地板, 无 - 环境音 → 无天气, 加载副本时启用场地机关 → 启用副本机关); duty categories use the official CN names; cutscene stages are grouped by 重生 / 苍穹 / … instead of ARR / HW.

## [1.1.3.0] - 2026-11-25 (HMapSync-CN, in development)

### Changed

- **Map effects are on by default.** With "enable map effects when loading a duty" off, no duty director is created and no opening state is applied, so every gimmick showed its default look on fresh installs. Existing configs are switched on once; turning it off again is kept. Side effect: the duty info panel appears while a duty map is loaded.
- Applying a preset with map effects off now says so instead of "director not ready".

## [1.1.2.0] - 2026-11-25 (HMapSync-CN, in development)

### Fixed

- **Missing floors in duties.** Gimmicks that start without server data now rest at their default, autoplay or rest state (4) instead of a state picked by its name: names with "off" / "hide" switched off floors and stages in 73 duties.
- **Overlapping scenery.** The Epic of Alexander hides the other phases' stacked arenas; seven cutscene stages load one layout variant instead of all of them; held hides no longer carry over into later maps; a reload of the same map re-applies the opening states; the layout version list only offers keys the level has.
- **Brio furniture vanished in loaded maps.** The leaked-furniture de-draw no longer hides furniture models spawned while gposing (verified on the Global client).
- Colliders come back when a hidden layer is shown again; the scene panel reads the stage itself in cutscene stages.

## [1.1.1.0] - 2026-11-22 (HMapSync-CN, in development)

Not an upstream HMapSync release. See CN-PORT.md for what the fork changes. Not yet verified in game.

### Fixed

- **MessagePack 2.5.303.** Fixes GHSA-qhrr-8q5h-9q3h in the bundled serializer.

## [1.1.0.5] - 2026-11-19

### Added

- **531 more tracks in Browse music.** 190 join the duties they play in, and 341 fill three new categories (below).
- **Music titles.** Tracks in Browse music now show their title and where they play, for example "Echoes in the Dark (The Seat of Sacrifice)", in your game language.
- **Boss-phase tracks.** Tracks that only play during an encounter, such as a boss's second phase, are now listed under the duty they belong to. Before, they were missing.
- **Three new music categories:** Cutscene themes (118), Mount themes (101), and Event & misc (122).

Track titles and duty information come from the community FFXIV music list distributed with the Orchestrion Plugin. Thank you to everyone who maintains it.

## [1.1.0.4] - 2026-11-19

### Fixed

- **Music browser freeze.** Opening a music category, World in particular, could freeze the game for minutes on some PCs. A few of the game's level files are empty stubs, and reading one of them could make HMS reserve tens of gigabytes of memory. HMS now checks each file first and skips the stubs. You get the same tracks as before.

## [1.1.0.3] - 2026-11-19

### Added

- **Music browser diagnostics.** If the game freezes while you browse music, `dalamud.log` now records what HMS was doing and how long the game stalled. Nothing changes in game. If you hit the freeze, please send your whole `dalamud.log`.

## [1.1.0.2] - 2026-11-19

### Fixed

- **Lighter music catalogue.** The first time you open a Browse music category after an update, HMS builds its track list from about 7% of the game data it used to read, with the same tracks. This should stop the freeze some players saw when doing this inside a trial.

## [1.1.0.1] - 2026-11-18

### Fixed

- **Alexandria (old town, no neon): no more purple light on the walls.** The neon's own lights are now switched off too, so the purple glow it cast on nearby walls is gone. The town's sky lighting is unchanged.
- **Floors made of collision boxes stay walkable.** When HMS removes a map's section walls and barriers, it now keeps the thin flat boxes some maps use as floors. On The Tower of Babil, for example, the spawn platform and the stair tops are solid again.

## [1.1.0.0] - 2026-11-18

### Added

- **Alexandria (old town, no neon).** A new entry under Alexandria: the medieval town without its purple neon or the holographic sky dome, with Empyreum lamps in place of the neon lamps. Like The For'ard Cabins, it is its own pick and the plain Alexandria load is unchanged.

### Fixed

- **Trial and raid arenas no longer flicker.** Arenas loaded through HMS used to draw every phase of the fight at once, so overlapping floors flickered. Thirteen arenas (about 30 territories, including The Seat of Sacrifice) now show one clean floor.
- **Arenas that depend on their weather load with it.** Some arenas (for example The Crown of the Immaculate) kept the previous zone's sky and were missing parts of their geometry until the weather changed. They now load with their own weather.
- **Spawn points.** You no longer arrive under The Limitless Blue's island, in the hole in Sigmascape V4.0's arena ring, or beside the ship deck in Vault Oneiron.

## [1.0.9.1] - 2026-11-17

### Fixed

- **Weather controls agree with each other.** Switching weather after an extra preset (from the dropdown, another preset or the default) now gives exactly the new weather, with no leftover tint or particles. A preset no longer follows you out of a session, into a newly loaded map or across a zone change, and Apocalypse's meteors and ash no longer linger under a later preset. The weather dropdown now shows the weather actually applied, including extra presets, marked "(extra)".
- **Music controls work on every map.** On some maps (for example The Seat of Sacrifice), picking a track, Stop and Reset did nothing. They now work there too.

## [1.0.9.0] - 2026-11-16

### Added

- **Weapon overrides show for your session.** When you put on another class's weapon with HOutfits' Override (HOutfits 1.2.0 or later), others in your HMS session now see it too, and see your own weapon again when you restore it or leave. After a redraw on their side, your own weapon can show for about a second before the override returns. Players on older versions see your normal weapon.

## [1.0.8.0] - 2026-11-15

### Added

- **About 130 more cutscene scenes**, including the set-piece scenes built mostly from ready-made scene pieces. They are listed with the other dressings.
- **The Excelsior and The Gration's bridge**, from Ysayle's attack in The First Flight of the Excelsior: one scene with two arrival points.

### Changed

- **Clearer cutscene names:** Zenos' chambers, Valens van Varro's HQ, Werlyt Orphanage and The Ragnarok's bridge.
- **Empty placeholder stages replaced with real scenes:** Airship above the clouds, The Fault in Our Cards, Bamboo huts, Shaaloani and The Excelsior.

### Fixed

- **Each cutscene arrives at its own spawn point.** Scenes sharing a stage all used the first scene's spawn.

## [1.0.7.0] - 2026-11-14

### Added

- **Automatic reconnect.** If your connection to the relay drops unexpectedly (a network hiccup, not you leaving), HMS keeps your session running, with the map, your position and the rest unchanged, and rejoins the same room in the background, usually within a second. It keeps trying for up to three minutes before ending the session. Others in the room briefly see you leave and come back.
- If you were hosting and someone else took over as host while you were away, you come back as a member; you can take the host role back as usual. If everyone had left and the room closed, HMS opens a new one for you with the same password.

## [1.0.6.2] - 2026-11-14

### Fixed

- **Ending a session only reveals the players HMS hid.** If someone HMS had hidden left during the session and another player took their place in the game's list, HMS could reveal that newcomer at session end, even if another plugin was hiding them. HMS now checks it is still the same player before restoring.

## [1.0.6.1] - 2026-11-14

### Fixed

- **Players who walked into your area during a session are visible again when it ends.** Since game patch 7.58, someone who arrived mid-session without joining could stay invisible and untargetable after you left. HMS now fully restores the players it hid.

## [1.0.6.0] - 2026-11-12

### Added

- **The For'ard Cabins, furnished.** A new map edit of The For'ard Cabins: every cottage furnished like the original, with its lights, doors you can walk through, walkable decks, steps and pier, and a fifth cottage facing the sea. Find it in the Zones list under The For'ard Cabins, marked ✦ and labelled "Map edit". Peers in your session see the same edit.

### Changed

- After an HMS update, the cutscene dressings are rebuilt from the installed game once more (a few seconds in the background, the first time HMS starts on the new version).

## [1.0.5.1] - 2026-11-07

### Changed

- **Cutscene dressings now update themselves after a game patch.** HMS rebuilds its dressing list from the installed game the first time it starts on a new game version (a few seconds, in the background) and keeps the result for later starts, so cutscenes added by a patch appear without waiting for an HMS update. The list shipped with HMS is used until the rebuild finishes, and stays in use if it fails.
- **New dressings from recent patches**, including Phantom Village, Unmoored Isle, The Skydeep Cenote and Urqopacha. One existing Lochs dressing is renamed "The Lochs (stmact07080)", because a new Lochs scene now takes the plain name.
- **Objects a scene moves are no longer doubled.** When a dressing re-places an object the map already has, the map's own copy is now found and switched off as the area loads.

## [1.0.5.0] - 2026-11-07

### Added

- **Cutscene set dressing.** Many cutscenes rearrange a map with their own props and switch parts of the level off. HMS can now load a map with one cutscene's dressing layered on top, so rooms, hangars and facilities appear the way the scene shows them, at the cutscene's scale and with collision where the game provides it. Curated scenes include Valnain, the Imperial hangars, Valens van Varro's furnished chambers and the Black Rose facility, plus more than 200 found automatically.
- **Where to find them.** A dressed version of a real territory is listed under that territory in the Zones list, marked ✦, next to its other variants. Stages without a territory of their own are grouped in the Cutscenes chip, with their dressed versions folded under them.
- **Recent remembers the dressed version** you loaded, so its chip reopens the furnished room rather than the bare map.
- **Shared with your session.** Peers load the same dressing when you load one. Players on an older version load the plain map.

## [1.0.4.6] - 2026-10-30

### Changed

- **The Extra presets weather grid now opens in its own window** instead of expanding in place, so the Music, Map control, and Spawn point sections stay reachable.

## [1.0.4.5] - 2026-10-30

### Changed

- **Set the time of day from the pop-out weather window.** The time slider, Freeze and reset now sit at the top of the weather-presets pop-out, so you can adjust the sky and the hour without opening the main HMS window.

## [1.0.4.4] - 2026-10-29

### Fixed

- **Players who enter your room mid-session now reliably appear when the session ends.** A stricter-than-necessary internal check was occasionally dropping some of them.

## [1.0.4.3] - 2026-10-29

### Fixed

- **Face, body and eye control work again after the latest game patch.** The gaze controls were pointing at outdated memory; they have been rebuilt for the current game version.

## [1.0.4.2] - 2026-10-14

### Fixed

- **Walk-ins appear in the right place when a session ends.** A player who walks into your room during a session now shows up where they actually are when it ends, instead of at the doorway until they next move.

## [1.0.4.1] - 2026-09-30

### Fixed

- **Cleaner session roster on reconnect.** A member who drops and rejoins no longer appears twice, and a member who drops without rejoining is removed once their connection goes quiet.
- **Cleaner dungeon doorways.** The purple glow that lingered after the dungeon entry/exit curtain is auto-hidden is now removed too, in every dungeon.

## [1.0.4.0] - 2026-09-23

### Added

- **Browse music window**: a new pop-out picker lets you preview and set a zone's background music, organised into category chips (World, City, Dungeon, Trial, Raid, Orchestrion, and more). Tracks are indexed in the background as you open each category, so the picker never affects your framerate. Alliance-raid music is grouped by series (for example *YoRHa: Dark Apocalypse* and *Myths of the Realm*).
- **Orchestrion rolls in the picker**: the picker's Orchestrion section plays any orchestrion roll on your current zone, grouped by the game's own categories.
- **Music in the server info bar**: an optional readout in Dalamud's server info bar (top-right) shows the name of the current track, similar to the weather readout. It is off by default; the "Server info bar" section in the Config tab turns it on. Clicking it opens the music picker.

### Changed

- **The local cinematic no longer needs Debug mode**: with no map loaded and no session running, the Map Control panel's time, weather, music, and the ambient-light and hide-VFX toggles now drive the real zone you are standing in — for everyone, not just in Debug mode. Nothing is saved or shared; it stays a purely local preview.

## [1.0.3.0] - 2026-09-16

### Added

- **Set weather, time, and music without loading a map**: with Debug mode on and no session running, the Map Control panel now applies a weather preset, time of day, background music, and the ambient-light and hide-VFX toggles to the zone you are standing in, as a local cinematic. Nothing is saved or shared with anyone else, and you no longer have to load an HMS map first.
- **Weather in the server info bar**: an optional readout in Dalamud's server info bar (top-right) shows the name of the current weather, similar to the Weatherman plugin. It is off by default; a new "Server info bar" section in the Config tab turns it on. Clicking it opens the weather presets.
- **Pop-out weather presets**: the weather-preset grid can now open in its own floating window, so you can browse and apply presets without keeping the main HMS window open.

## [1.0.2.0] - 2026-09-11

### Changed

- **Fuller command reference in Debug mode**: the Debug-mode command panel now lists every `/hms` command with a one-line description and a tag noting when each one applies (for example whether it needs an active session or host authority). The weather commands are folded into a collapsible section to keep the list readable. This panel is only shown when Debug mode is enabled.

### Fixed

- **Teleport to a member requires a loaded map or cutscene**: the right-click "Teleport to" action for another session member now works only on a loaded HMS map or cutscene, matching flight and noclip. Otherwise the menu item is greyed out with a hint to load a map first.
- **Departed members return to the right spot**: a session member who left while everyone was on an HMS map could be returned to their real location at the wrong height, floating above or sunk into the ground until they next moved. They are now returned to their true saved position.
- **Returning home works from instanced and solo maps**: if your real location was an instance, a busy (sharded) area, or certain solo event scenes, ending an HMS session could strand you on the last map instead of returning you home. The plugin now reads your true location in these cases and reliably rebuilds your home zone on return.

## [1.0.1.9] - 2026-09-07

### Added

- **Atmosphere toggles in Map Control**: the lights-out and hide-VFX controls now have checkboxes in the Map Control panel ("Toggle ambient lights" and "Hide VFX"), so you can flip them without typing `/hms stagelights` or `/hms vfxoff`. Each checkbox reflects the current state, including when another session member changes it.

### Changed

- **Lights-out and hide-VFX now reset on each map**: these toggles no longer carry across a map change; every map now starts with its lights and effects on. Turning a toggle back off, or ending the session, still restores everything as before.

## [1.0.1.8] - 2026-09-06

### Added

- **Per-channel control for custom names in chat**: the "Use custom names in chat" option now has four sub-toggles so you can pick which channels show a session member's custom Moniker name: map chat (say, yell, shout, and /em emotes), party, cross-world linkshells, and other channels (Free Company, alliance, linkshells, novice network, PvP team). Untick a group to show real names there while keeping custom names elsewhere; for example, keep the disguise name in party and linkshell chat but show your real name in /say. All four sit under the master toggle and require Moniker.

### Fixed

- **Late joiners become visible right away**: a player who arrived in the session after you were already there could stay invisible to the rest of the room, particularly after a game update. New arrivals now appear for everyone as soon as they walk in.
- **Disguises clear cleanly when a session ends (HDM)**: if other members were wearing an HDM disguise, ending or leaving the session now returns their characters to normal automatically, instead of sometimes leaving a stale disguise on a member that needed a manual revert. Requires HDM.

## [1.0.1.7] - 2026-09-05

### Fixed

- **Custom names now show in more chat channels**: custom Moniker names for session members now also appear in party, cross-world party, alliance, Free Company, linkshell, cross-world linkshell, novice network, and PvP team chat, matching how they already showed in say, yell, and shout. Only session members' names are restamped; everyone else's chat is left exactly as the game shows it.
- **Emote names**: `/em` and standard emotes now reliably show a session member's custom Moniker name, both your own and other members'.

## [1.0.1.6] - 2026-09-04

### Added

- **Lights-out**: darken a map's atmosphere for your whole session. `/hms stagelights` extinguishes the ambient map lights, and `/hms vfxoff` hides every visual effect on the map (flames, weather, effect props); `/hms vfxlist` previews what would be hidden without changing anything. Anyone in the session can toggle it with everyone seeing the same result. Turning a toggle back off, or ending the session, restores everything.

## [1.0.1.5] - 2026-08-30

### Added

- **Custom names in chat**: your session's custom Moniker names can now appear in the chat log too, not only on nameplates. Say, yell, shout, and /em emotes from you and other session members show the Moniker name so chat matches the plate. On by default (a "Use custom names in chat" toggle under Moniker in the Modules panel turns it off); requires the Moniker plugin.
- **Possession sync (HDM)**: when a player drives a possessed NPC through the HDM disguise module, everyone in the session now sees that NPC move and animate, and the driver's own hidden body stays hidden for the whole group. Requires HDM.
- **Frozen poses sync (HDM)**: freezing a disguise or puppet in place through HDM now holds it in the same pose for everyone in the session. Requires HDM.

### Fixed

- **Disguise returns to normal when a session ends (HDM)**: ending or leaving a session while wearing an HDM disguise now restores your character's normal size and height straight away, instead of leaving it shrunk or floating until you reloaded the area or relogged. Requires HDM.

## [1.0.1.4] - 2026-08-26

### Added

- **Sync custom names in the lobby**: shows each other's custom Moniker names while gathered together before anyone loads a map, not only once inside a loaded map. On by default (a setting under Moniker in the Modules panel lets you turn it off); requires the Moniker plugin.

### Fixed

- **Hidden status icon now syncs**: if you use Moniker's option to hide the status icon on your nameplate, other players in your session now see it hidden too, matching the name, title, and Free Company tag options that already synced.
- **Weather-preset sections no longer jump the view**: opening **Extra presets** or **City sky variants** in Map Control could snap the tab back to the top; they now expand in place.

## [1.0.1.3] - 2026-08-25

### Fixed

- **Summoned puppets are visible to other players again**: a companion you spawn in a session now appears for everyone in the lobby, not only once you disguise it. A recent change left the "spawn" and "remove" signals for a puppet indistinguishable on the wire, so peers treated every spawn as a removal and never showed the puppet; the two are now told apart explicitly.
- **Weather no longer resets when the host changes**: after the host role passed to another player, the sky could snap back to the zone default and stop following the new host until they picked a fresh preset; the scene now keeps tracking the new host across a handoff.
- **Tidier weather-preset headers**: the **Extra presets** and **City sky variants** collapsibles in Map Control no longer extend slightly past the panel's right edge; their frames now line up with the controls beneath them.

## [1.0.1.2] - 2026-08-24

### Added

- **Keep a session open with no map loaded**: a hosted lobby can now stay live for open-world roleplay without loading a virtual zone first.
- **HDM groundwork**: adds the disguise-sync and accent handshake the upcoming HDM module builds on, plus its entry in the modules list; inert until HDM is installed.

## [1.0.1.1] - 2026-08-23

### Changed

- **See which weather preset is currently live**: the **Extra presets** and **City sky variants** grids in Map Control now highlight the sky you have applied right now, so the active pick stands out from the others that are merely available to choose.

### Fixed

- **Pose changes now sync on the first try**: cycling your standing or sitting pose (`/cpose`) sometimes did not reach other players until you repeated it; the first change now broadcasts reliably.
- **Matching sky on instanced zones**: in some instanced zones (for example Magna Glacies), a synced player could show a different sky than the host even when both were on the zone's own weather; synced players now match the host's native sky, and a chosen weather preset is only imposed when the host actually picks one.
- **Relay key status is correct after a restart**: a valid key could show as "No key" until you re-entered it; the plugin now re-checks your saved key on launch so the status reflects reality without any manual step.

## [1.0.1.0] - 2026-08-21

### Added

- **Cram any weather onto any map**: the weather picker in Map Control gains an **Extra presets** library — an alphabetised grid of weathers you can apply to the current zone even when the map doesn't naturally carry them, drawing in a foreign sky and, where it's safe to, the ambient effects that go with it. Weathers the map *does* carry but never randomly rolls now surface too, grouped under **This map's states**.
- **Skies that move with the time of day, shared across a session**: crammed city weathers marked with an asterisk (`*`) now travel the sun through a full day instead of holding a single fixed moment — and the moving sky is synced, so every member of a session watches the same city dusk roll in at the same pace, not only the host. A companion **City sky variants** section offers the same weather as it looks in different cities — a Limsa, Kugane, or Gridania sky, for instance — each cycling through that city's day, synced to the group when you host.
- **Set weather from chat**: `/hms setweather <id>` applies any weather to the current zone by number, whether it's native to the map or crammed in from elsewhere, and shares it with the session when you're hosting.
- **Roam through invisible barriers**: the invisible blockers that fence off boss arenas, dungeon sections, quest-phase areas, and NPC pens are now lifted automatically on every map you load, letting you walk straight through them with no command. Only the invisible walls are dropped — the scenery stays visible and floors are never affected. Turn it off for the session with `/hms dropcolliders off` (`on` puts them back and re-enables it).

### Changed

- **Locked emotes trigger the normal way in a session**: emotes you haven't unlocked now play from the emote menu, from their `/emote` text command, and from hotbar macros — not only from `/hms emote`. Locked and owned emotes now respond identically to these native triggers during a session, and both are visible to other members. Emotes that are genuinely unusable in the moment — a standing-only emote while seated, say — are still correctly refused.
- **Peaceful Solution Nine and Tuliyollal**: loading Solution Nine or Tuliyollal now hides the lingering event and post-battle debris, so both cities read clean and calm on a free-roam visit, in line with the other decluttered zones.

## [1.0.0.9] - 2026-08-08

### Added

- **More explorable cutscene stages, discovered automatically**: HMS now finds cutscene-only locations from the game's own data rather than a hand-kept list, so stages added by a patch surface on their own each update. New this release: the Dawntrail title-screen vista, the Everkeep server room, the Cosmic Exploration capsule, and the Scion's ship from the Endwalker intro.
- **Switch between a cutscene stage's alternate looks**: a few cutscene stages exist in more than one form — for example a ruined and a restored version of the same set. `/hms stagestate` flips between them (call it again to cycle, or name the look you want). Every such stage still loads clean on its own; this is just for manually switching to the other composition.

### Fixed

- **Cutscene stages no longer shimmer as they load**: a handful of cutscene stages that flickered or z-fought on entry (such as the Doma throne-room finale) now come up clean, with the correct version of overlapping set pieces shown by default.
- **Cutscenes load with their intended sky**: cutscene stages now show their own authored weather instead of sometimes coming up under a blank, atmospheric "none" sky (which could depend on where you launched from). Everyone in a session sees the same sky.
- **Cutscene stages now identify themselves like any zone**: the zone header and `/hms status` now show the cutscene stage's own name and tag instead of the internal map it borrows to load, so loading a cutscene reads the same as loading a normal zone.

### Changed

- **New and tidied cutscene stages**: added a Cosmic Exploration stage and a dedicated Seaship stage (also listed under Seaships alongside the other sailing locations), and cleaned up a PvP stage's name.
- **Magna Glacies boss-arena declutter**: the "do not cross" border curtain in the Magna Glacies boss arena is now hidden on free-roam, matching the other decluttered arenas.

## [1.0.0.8] - 2026-08-06

### Added

- **Two story zones now load already finished**: virtual-loading Doma Enclave or Elysion now presents the map the way it looks once its questline is complete, rather than mid-progress. This applies to these two maps specifically. Doma Enclave also arrives with its streets populated by the end-state residents, and both load automatically with no extra step and no visible rebuild flicker.
- **Pin favourite cutscene stages**: cutscene stages can now be starred just like zones. Favourited stages pin to the top of the list with a filled star, matching how pinned zones already behave.

### Fixed

- **Terncliff loading**: fixed a loading issue with Terncliff so the zone now comes up correctly.
- **Cosmic Exploration spawn point (Auxesia)**: entering Auxesia now places you on the ground toward the center of the area, instead of dropping you into mid-air off to one side.

## [1.0.0.7] - 2026-08-04

### Added

- **Live join and leave**: session members who arrive or leave partway through a session are now handled live. A late joiner is bound and driven as soon as they join, and a member who leaves no longer leaves a lingering frozen copy behind on other members' screens. HMS also re-learns the game's player spawn and despawn packets automatically if a game patch shifts them, so this keeps working across patches without waiting for a plugin update.

### Fixed

- **Facing preserved on session end**: when a session ends, members are handed back facing their true direction instead of snapping to the last synced heading.

## [1.0.0.6] - 2026-08-04

### Added

- **Teleport to a session member**: right-click a participant in the lobby list and choose "Teleport to" to jump straight to their live position, handy on large maps where it's easy to lose the group. It's a private, local-only move (no host control, no relay traffic), and the option is disabled for anyone not currently visible to you.

### Fixed

- **Leaving or ending a session while airborne no longer strands a frozen body**: a member who disconnects, is kicked, or stops the session while falling, flying, or noclipping is now returned to solid ground and reset to a neutral idle before their character unloads. Other members could previously see them frozen mid-fall or left hanging in the air.
- **Seated members stand up when the group changes maps**: hopping to a new map no longer drops a seated participant into a stuck seated pose above the ground on everyone else's screen; they now stand as the new map loads.
- **Weather matches for everyone after a map change**: the host now lets the new map's sky settle before sharing it, so every member sees the same weather. Previously a mistimed read right after loading could briefly hand peers a stale or generic sky (often plain fair skies) that didn't match the host's.

## [1.0.0.5] - 2026-08-02

### Added

- **Granular NPC hide per map**: available in the Map Control tab. Hides selected NPC(s) for you and HMS peers. Hide settings persist between sessions.

### Fixed

- **Version stamp**: the version in the main window now reflects the actual build number.

## [1.0.0.4] - 2026-08-02

### Fixed

- **Session /say, /yell and /shout no longer vanish for members using name mods**: spatial chat from a session member is now matched by the speaker's underlying character identity rather than the displayed chat name. Members running a nameplate or name-prefix mod (e.g. one that prepends a class abbreviation) had all their proximity chat wrongly hidden while in a session; it now shows correctly.

### Changed

- **Guest map state moved to the Map Control tab**: for session guests, the read-only zone / weather / time / music readout now lives under Map Control alongside the Spawn point panel, instead of the Session tab — keeping all map-related information in one place.

## [1.0.0.3] - 2026-08-01

### Added

- **Teleport forward**: a new button in the Spawn point panel propels you a set distance in the direction you're facing (distance is editable), for quickly crossing gaps or punching through geometry without typing coordinates.
- **Spawn point & teleport for session guests**: peers now get the same Spawn point panel as the host/solo view. Tagging a spawn and teleporting are private, local-only conveniences — synced map state (weather, music, time of day) remains host-controlled.

### Fixed

- **Chat restrictions no longer leak into loaded zones**: virtual-loading a duty or the Mordion Gaol no longer inherits that zone's chat lockdown (e.g. "/tell unavailable while bound by duty", or disabled shout/party). Chat now follows your real location's rules.

### Changed

- **Coordinates always shown**: the live X/Y/Z readout and Teleport controls now display without the "Show coordinates" toggle.
- **The Clyteum visual cleanup**: leftover combat-event debris that no longer fits a free-roam visit is now hidden, so the factory floor reads clean.

## [1.0.0.2] - 2026-07-31

### Added

- **Hide-title syncing (HMoniker)**: when a session member uses HMoniker's new "hide title" option, other members now see that nameplate title hidden too, matching what the wearer sees. Requires HMoniker.

### Fixed

- **`/em` emotes now reach session members**: custom text emotes (`/em`) from co-located session members are now visible, alongside the existing `/say`, `/yell`, and `/shout` passthrough.
- **Aetherial Sea location**: loading the Aetherial Sea (the login-screen backdrop) now places you on solid footing instead of an unusable spot.
- **Bayside Battleground spawn**: loading the Bayside Battleground (PvP) now drops you at a better starting position.
- **Relay key stays confirmed across restarts**: a saved relay key now shows as confirmed after you restart the game, instead of appearing editable again.

## [1.0.0.1] - 2026-07-28

### Fixed

- **Map reveal in newly patched zones**: automatic HUD map reveal now works in zones added by patch 7.55, such as The North Horn. The game's discovery table grew with the patch and the previous build silently skipped the new maps.

### Added

- **Installer buttons**: the plugin's entry in the Dalamud installer now has working **Open** and **Settings** buttons, opening the main window and jumping to the config tab respectively.

### Changed

- **Relay key check**: a pasted relay key is now verified against the real relay handshake, so the status light reflects whether the key is actually accepted instead of lighting green for any input.

## [1.0.0] - 2026-07-28

Initial public release.

### Added

- **Client-side zone loading**: enter any in-game map with `/hms load` (by number, name, or from the GUI) and roam it freely from an apartment, estate, FC room, or the world map, including cutscene-only locations such as pre-war Garlemald, the Garlean throne room, and the Steps of Faith.
- **Packet firewall**: a filter engages automatically on entering a virtual zone, passing only heartbeat traffic so the server sees you as idle in your room. Optional `/say`, `/yell`, and `/shout` passthrough, plus an auto-fail safeguard that ends the session and returns you safely if the filter ever stutters.
- **Co-op sessions**: host or join lobbies of up to 20 players over the RMS relay with no time limits or action restrictions. Requires a relay key (closed beta).
- **Solo mode**: `/hms startsolo` runs everything locally and never connects to the relay.
- **Shared map state**: hosts control weather, background music, and time of day, synced to every peer on the map.
- **Carpet mode**: spawn a personal floor to stand or walk where collision is missing, such as ledges, bridges, and texture-only surfaces, with slope controls.
- **Movement helpers**: flight (`/hms fly`) and noclip (`/hms noclip`) toggles for reaching and framing otherwise inaccessible spots.
- **Face control**: head-tilt and gaze tracking broadcast to peers outside of gpose for more expressive roleplay.
- **Mounts, emotes, and minions**: client-side summons visible to peers, with all emotes unlocked during a session.
- **Chat**: proximity `/say` and `/yell` passthrough after a one-time opcode setup; party, alliance, and free company chat always work behind the firewall.
- **Scene cleanup**: hide event NPCs and remove VFX clutter (entrance curtains, arena barriers, border lines) for an immersive freeroam.
- **Curated spawns** for every zone, with your own spawn points recorded via `/hms memo`.
- **Optional integrations**: Glamourer for cosmetic visibility toggles, and Moniker for in-session nameplate changes.

[1.0.1.2]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.1.2
[1.0.1.1]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.1.1
[1.0.1.0]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.1.0
[1.0.0.9]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.0.9
[1.0.0.8]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.0.8
[1.0.0.7]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.0.7
[1.0.0.6]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.0.6
[1.0.0.5]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.0.5
[1.0.0.4]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.0.4
[1.0.0.3]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.0.3
[1.0.0.2]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.0.2
[1.0.0.1]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.0.1
[1.0.0]: https://github.com/Enceladeum/HMapSync/releases/tag/v1.0.0.0

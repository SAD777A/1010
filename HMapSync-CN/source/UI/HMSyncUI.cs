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

// S240: single consolidated /hms window. Two tabs:
//   - Session: connection status + quick command reference (the old status window).
//   - Zones:   the zone directory (the old MapsWindow), searchable + category-tabbed,
//              one-click load via the caller-supplied loader.
// One Begin(), one toggle. /hms opens it; /hms maps opens it focused on the Zones tab.
// MapsWindow is retired - its logic lives here unchanged, just hosted in a tab.
public partial class HMSyncUI
{
    private readonly HMSyncConfig config;
    private readonly RelaySyncService relay;
    private readonly IPluginLog log;
    private readonly IDataManager dataManager;
    private readonly IGameGui gameGui;   // S316: WorldToScreen for the carpet orientation rings
    private readonly ITextureProvider textureProvider;   // S322e: emote-browser icons

    // S322e: emote catalog for the Emotes tab - built once from the sheet (id, name, icon, looped).
    private List<(ushort id, string name, uint icon, bool looped)>? emoteCatalog;
    // S322: id → details lookup, for rendering the Favourites / Recently-played rows (which store ids only).
    private Dictionary<ushort, (string name, uint icon, bool looped)>? emoteById;
    private string emoteSearch = "";

    // S322: minion catalog for the Minions tab - built once from the Companion sheet (id, name, icon). The
    // `looped` slot is unused for minions (kept so it shares the emote tuple shape / row helpers).
    private List<(ushort id, string name, uint icon, bool looped)>? minionCatalog;
    private Dictionary<ushort, (string name, uint icon)>? minionById;
    private string minionSearch = "";

    private bool showMain;
    // 精简模式（config.CompactMode）：标题栏「-」把主窗口收成一组常用操作（见 HMSyncUI.Compact.cs），取代 NB-21 只剩
    // Tab 栏的最小化。savedWindowSize 记住收起前的完整尺寸，展开时推回一次；插件重载后不知道原尺寸时用默认尺寸。
    private Vector2 savedWindowSize;
    private bool restoreSizePending;
    // v0.7.252: the tear-off carpet control bar - a separate floating ImGui window with the carpet controls you reach
    // for mid-session (toggle / downhill / uphill / rings / settings), so you don't need the main window open. This is
    // the first instance of the planned "HMS hotbar" idea (custom floating bars of plugin actions - summons, mounts,
    // chips - since users can't hand-record game macros for plugin buttons).
    private bool showCarpetBar;
    public void ToggleCarpetBar() { showCarpetBar = !showCarpetBar; }
    private bool showFaceBar;
    // v0.7.465: tear-off state for the Movement and Appearance strips, matching Face Control and Carpet. Opened by
    // clicking the section's own name (see PopOutHeader) rather than a separate button - the header IS the control.
    private bool showMoveBar;
    private bool showAppearanceBar;
    private int summonsChip;   // 「角色」页当前分段，序号见 CharacterChips（0 = 移动与外观）
    public void ToggleFaceBar() { showFaceBar = !showFaceBar; }
    private string statusText = "Disconnected";

    // v0.7.464 (RMS QA F3, soft tier): transient throttle banner. The relay emits a soft notice at most ~1/3 s
    // while it is dropping our excess ingress; each notice re-arms this for 5 s, so the line stays continuously
    // lit through a burst and self-clears ~5 s after the throttle stops. No user action, no teardown - advisory.
    private DateTime throttleUntil = DateTime.MinValue;
    public void NoteThrottled() => throttleUntil = DateTime.UtcNow.AddSeconds(5);

    // When set, the next Draw selects the Zones tab once (so /hms maps jumps there).
    private bool focusZonesTab;
    private bool focusCharacterTab;   // 跳到「角色」页（浮空地板工具栏的「设置」等，见 FocusCharacterChip）
    private bool focusSessionTab = true;   // S329c: force Session as the default tab on open (not Character/last-used)
    private bool focusConfigTab;   // installer "Settings" button (UiBuilder.OpenConfigUi) jumps to the Config tab

    // ── 拍照收藏夹 ── 抓取由插件同步执行（读当前场景与机位）；载入由插件排到主线程，跨场景时等加载稳定后再还原状态。
    public Func<PhotoBookmarkCaptureRequest, PhotoBookmark>? CapturePhotoBookmark;
    public Action<PhotoBookmark>? LoadPhotoBookmark;
    private string favSearch = "";
    private string favActiveTag = PhotoBookmarkCodec.AllTag;
    private bool favOnlyPinned;
    private bool favFormOpen;                 // 内联“收藏当前拍照场景”表单
    private string favFormName = "";
    private string favFormTag = PhotoBookmarkCodec.DefaultTag;
    private string favFormNote = "";
    private bool favFormPos = true, favFormWeatherTime = true, favFormAtmos, favFormEffects;
    private string? favEditId;                // 正在内联编辑的收藏
    private string favEditName = "", favEditTag = "", favEditNote = "";
    private string favStatus = "";            // 面板内的临时状态反馈（导入/分享/删除结果）
    private bool favStatusError;
    private DateTime favStatusUntil = DateTime.MinValue;

    // Zone directory wiring (moved from MapsWindow).
    // Called when the user clicks Load on a row. Plugin wires this to DoLoad(id).
    public Action<uint>? OnLoadZone;
    public Action<uint>? OnQuickLoad;                  // recent-list quick-load (auto-starts solo when idle)
    // Greys out Load when not hosting / not in a session.
    public Func<bool>? CanLoad;
    // Runs any /hms subcommand from a button. (sub, optional arg).
    public Action<string, string?>? RunCommand;

    // S322: does the local player have an emote unlocked? Set by the plugin (UI avoids unsafe game calls).
    // Used to grey locked emote rows when not in a session. Null → treat everything as usable (no gating).
    public Func<ushort, bool>? CanUseEmote;

    // S322: does the local player have a minion unlocked? Same role as CanUseEmote, for the Minions tab.
    public Func<ushort, bool>? CanUseMinion;

    // S315: direct reference to the carpet service for the Carpet tab (live two-way binding to its
    // tunables). Set by the plugin after construction.
    public CarpetService? Carpet;
    // 8.0 抢先页：内置挂载器与扫描回调（插件构造后注入）；未注入时按未就绪显示。
    public Ex6ResourceRedirectService? Ex6Redirect;
    public System.Action? ReloadEx6Assets;
    public System.Action? AutoDetectEx6Assets;
    private string? ex6PathEdit;        // 资源目录输入框的临时内容，null = 尚未从配置载入
    private string? ex6BenchEdit;       // Benchmark 目录输入框的临时内容，同上
    private bool ex6AutoRescanned;      // 首次打开本页且无索引时补扫一次（启动时 Penumbra 可能还没加载完）
    // 当前已加载舞台的 bg（未加载 / 普通地图为 null）。8.0 地图的天气选单按它取原生天气列表。
    public Func<string?>? CurrentStageBg;

    // S248: Glamourer cosmetic-toggle badges. The plugin reads Glamourer state and pushes it here
    // (UI never calls IPC directly). glamourerKnown=false → Glamourer absent or state unreadable
    // (non-human model etc.) → badges hidden, plain command buttons shown instead.
    private bool glamourerAvailable;
    private bool glamourerKnown;
    private bool badgeWeaponVisible;
    private bool badgeHatVisible;
    private bool badgeVisorToggled;

    /// <summary>Plugin pushes fresh Glamourer meta-state for the badges (called on StateChanged + on open).</summary>
    public void SetGlamourerBadges(bool available, bool known, bool weaponVisible, bool hatVisible, bool visorToggled)
    {
        glamourerAvailable = available;
        glamourerKnown = known;
        badgeWeaponVisible = weaponVisible;
        badgeHatVisible = hatVisible;
        badgeVisorToggled = visorToggled;
    }

    /// <summary>Set true while the consolidated window is open, so the plugin knows to refresh badges.</summary>
    public bool IsOpen => showMain;

    // Text-input buffers for arg-taking commands on the Session tab.
    // (S326n: the per-section id fields were merged into the section search boxes - removed emoteIdInput,
    //  minionIdInput, mountIdInput, ornamentIdInput; the search box now doubles as summon/play-by-id input.)

    // S322k: fashion accessory (ornament) tab - id reference + favourites/history grids (Hasel doesn't list these).
    private List<(ushort id, string name, uint icon)>? ornamentCatalog;
    private Dictionary<ushort, (string name, uint icon)>? ornamentById;
    private string ornamentSearch = "";
    public Func<ushort, bool>? CanUseOrnament; // local ornament-unlock check, for greying locked rows out of session

    // S323c: Mounts tab - favourites/history grids over the Mount sheet, same shape as Minions/Accessories.
    private List<(ushort id, string name, uint icon)>? mountCatalog;
    private Dictionary<ushort, (string name, uint icon)>? mountById;
    private string mountSearch = "";
    public Func<ushort, bool>? CanUseMount; // local mount-unlock check, for greying locked rows out of session

    // S326: Map Settings tab. The plugin sets this so the tab can read legal weather / BGM names per territory.
    // Changes route through RunCommand ("mapweather"/"maptime"/"mapbgm"/"npc"/"qbubble") which the plugin applies host-side
    // and broadcasts. (Environment is now scoped to the loaded map - set on Load, adjust live in the Session dash.)
    // S326d: the currently-loaded territory id (from ZoneLoadService.CurrentLoadedZone), so the Map Settings tab can
    // tell "editing the map I'm on" (live apply) from "preparing another map" (store only). 0 = none loaded.
    public Func<uint>? CurrentLoadedZone;
    // The REAL territory the player physically stands in (clientState.TerritoryType), independent of any loaded
    // synthetic map. Used only by the Debug-mode local-cinematic weather picker, which drives weather on the real
    // zone when out of a session (no synthetic map loaded). 0 = not in a zone (login screen etc.).
    public Func<uint>? CurrentRealTerritory;
    // v0.7.340: the active cutscene STAGE name (null when on a plain zone). Lets the Zone: header show the cutscene
    // name instead of the donor territory's name for a swap-loaded stage.
    public Func<string?>? CurrentStageName;
    // NB-37: the active cutscene stage's OWN tag (e.g. "e3e4"), null when on a plain zone. The Zone: header parenthetical
    // uses this instead of the donor territory id for a swap-loaded stage, so a cutscene reads "Doma castle finale (e3e4)"
    // — uniform with a TT's "Ul'dah (130)" — instead of showing the meaningless donor id.
    public Func<string?>? CurrentStageTag;
    // v0.7.445: fly / noclip / carpet all require an HMS-loaded map or cutscene, or research mode
    // (see MovementController.CanMove) - movement on the bare live zone is a teleport cheat.
    public Func<bool>? MovementResearchAllowed;
    // S328am: relay connection state + active URL, for the service picker's live indicator.
    public Func<bool>? ConnectedRelay;
    // Relay key verification: the UI reads the status (grey/green/amber/red) and fires ConfirmRelayKey when the user
    // confirms a pasted key (which locks the field + probes /health?k=<key>). ResetRelayKeyEdit re-opens editing.
    public Func<RelayKeyStatus>? RelayKeyStatusGet;
    public System.Action? ConfirmRelayKey;
    public System.Action? ResetRelayKeyEdit;
    private bool relayKeyLocked;   // when true the key field is non-editable (confirmed); editing re-opens it
    private bool relayKeyLockInit; // NB-5: false until the first key-field draw derives the lock from the saved key
    public Func<string>? ActiveRelayUrl;
    public Func<RelayLight>? RelayLightFn;                 // relay reachability light (green/red/grey) for the uplink dot

    // S326e: session roster (connected peer names) for the "who's here" list on the Session tab, and the
    // live packet-filter state for its status. S326f: upgraded to a structured participant list (Wholist-style).
    public Func<bool>? PacketFilterActive;

    // Config tab (S328p): debug-mode toggle (now config-backed) + say-opcode management.
    public Func<bool>? DebugMode;
    public Action<bool>? SetDebugMode;
    public System.Action? ReloadWeatherDtr;   // b225: called after flipping config.ShowWeatherDtr so the DTR entry is created/removed
    public System.Action? ReloadTrackDtr;     // b240: called after flipping config.ShowTrackDtr so the music DTR entry is created/removed
    public Func<(uint outbound, uint inbound, bool verified, string version)>? SayOpcodeState;
    public Action<uint, uint>? SetSayOpcodes;      // manual key-in: (outbound, inbound)
    public System.Action? VerifySayOpcodes;               // stamp current opcodes verified on the current game version
    public System.Action? RelearnSayOpcodes;              // arm the finder to auto-capture the inbound opcode
    public Func<bool>? SayDriftBanner;             // true when the passthrough auto-shut (drift/patch)
    public System.Action? DismissSayDriftBanner;
    public Func<bool>? MonikerAvailable;           // S328x: grey/green indicator chip for Moniker detection
    public Func<bool>? HdmAvailable;               // FEAT-R2: grey/green chip for HDM (IPC-handshake-backed, like Moniker)
    public System.Action? AccentChanged;           // fired after the user commits an accent change → pushes HMSync.AccentChanged over IPC

    // v0.7.371: Modules panel - presence + one-click open, wired by the plugin to InstalledPluginService.
    // ModulePresent(internalName) → installed AND loaded. ModuleCanOpen → it exposes a window we can open.
    // OpenModule → opens that plugin's own UI (no slash command needed).
    public Func<string, bool>? ModulePresent;
    public Func<string, bool>? ModuleCanOpen;
    public Action<string>? OpenModule;

    // One row of the Modules panel. When the module is installed AND exposes a window, the NAME becomes a clickable
    // link that opens it. Rendered as a borderless button sized to the text so it sits on the same baseline and left
    // edge as the plain-text version - the panel stays aligned whether a module is installed or not.
    private void DrawModuleRow(string label, string internalName, bool present, string tagline)
    {
        var dot = present ? new Vector4(0.35f, 0.85f, 0.42f, 1f) : new Vector4(0.5f, 0.5f, 0.5f, 1f);
        ImGui.TextColored(dot, "●"); ImGui.SameLine(0, 6);

        bool canOpen = present && (ModuleCanOpen?.Invoke(internalName) ?? false);
        if (canOpen)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0, 0, 0, 0));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(1f, 1f, 1f, 0.08f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(1f, 1f, 1f, 0.14f));
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.55f, 0.78f, 1.00f, 1f));   // link blue
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(0, 0));
            if (ImGui.Button(label + "##openmod" + internalName)) OpenModule?.Invoke(internalName);
            ImGui.PopStyleVar();
            ImGui.PopStyleColor(4);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("打开" + label);
        }
        else ImGui.TextUnformatted(label);

        ImGui.SameLine();
        if (present) ImGui.TextColored(new Vector4(0.40f, 0.76f, 0.61f, 1f), "  已安装");
        else ImGui.TextDisabled("  未安装");

        ImGui.Indent(18f);
        ImGui.TextDisabled(tagline);
        ImGui.Unindent(18f);
    }

    // Packet inspector (capture tab) wiring.
    public Func<bool>? CaptureActive;                                  // is capture currently on
    public Action<string?>? SetCapture;                               // start capture (arg = opcode filter csv or null); called with "" to just start-all
    public System.Action? StopCapture;                                // stop capture
    public System.Action? ClearCapture;                               // clear the buffer
    public Func<List<PacketFilterService.CapturedPacket>>? SnapshotCapture;   // current captured packets
    public Func<ushort, string>? OpcodeName;                                 // resolve inbound opcode → packet name (or "")
    public Func<string>? OpcodeMapStatus;                                    // opcode-name map source/staleness line
    public Func<uint>? LocalEntityId;                                        // local player's entity id (for the local-only filter)
    public Func<uint, string>? EntityName;                                  // resolve entity id → actor name (or "")

    // S326m: movement-mode state for folded toggle buttons (Fly/Noclip/Carpet show ON/OFF in the button itself).
    public Func<bool>? FlyActive;
    public Func<bool>? NoclipActive;
    public Func<bool>? CarpetActive;

    // S326m: spawn management. HereCoords returns a display string of the live position (the "Show
    // coordinates" readout); CaptureSpawnFor saves current pos+facing as the user spawn for a territory
    // (0 = loaded); RevertSpawnFor clears it; HasUserSpawn reports whether one is set.
    public Func<string?>? HereCoords;
    public Func<uint, bool>? CaptureSpawnFor;
    // CN port: map-effect (arena state) panel
    public Func<uint, List<MapEffectSlotInfo>>? GetMapEffectSlots;
    public Func<uint, List<ZoneArea>>? GetZoneAreas;
    public Func<uint, List<(int Id, List<int> Phases)>>? GetZoneFestivals;
    public Func<List<(ushort Id, ushort Phase)>>? GetActiveFestivals;
    public Action<List<(ushort Id, ushort Phase)>>? SetFestivals;
    public Action<uint, string, List<uint>>? SavePhasePreset;   // territory, name, hidden scene layer ids
    public Action<MapPhasePreset>? ApplyPhasePreset;
    public Action<uint, MapPhasePreset>? DeletePhasePreset;
    private string phasePresetName = "";
    public Func<ushort, ushort?>? MapEffectState;
    public Func<bool>? MapEffectDirectorReady;
    public Action<ushort, ushort>? ApplyMapEffect;
    public Action<ushort, ushort, ushort>? ApplyMapEffectTimeline;   // slot, state, timeline
    public Func<uint, List<SceneLayer>>? GetSceneLayers;
    public Func<uint, List<(byte Id, string Name)>>? GetZoneWeathers;
    public Func<uint, List<MapEffectService.LayoutKey>>? GetLayoutKeys;
    public Func<uint>? CurrentLayoutKey;
    public Action<uint, uint>? LoadLayoutKey;
    public Func<byte>? ActiveWeather;
    public Action<byte>? ApplyEnvWeather;
    public Action<MapWeatherCommand>? ApplyWeather;   // 天气选择（本地或房主由 MapControlController 判断）
    public Action<uint, bool>? SetMapEffectObjectsHidden;
    public Func<int>? MapEffectObjectsHiddenCount;
    public Func<uint, List<MapEffectService.BuiltinPreset>>? GetBuiltinPresets;
    public Action<SceneLayer, bool>? SetSceneLayerHidden;            // layer, hide
    private uint hiddenLayersGeneration;
    public Func<uint>? LoadGeneration;
    public Func<bool>? InSwapStage;
    public Func<string?>? CurrentMapKey;                 // key for per-map teleport points (stage bg or territory id)
    private readonly Dictionary<uint, SceneLayer> hiddenLayers = new();
    private string layerFilter = "";
    private string layerGroup = "";                      // active filter group, empty = all
    private string slotFilter = "";
    private string slotGroup = "";
    public Action<uint>? EnsureMapEffectSnapshot;
    public Func<uint, bool>? HasMapEffectSnapshot;
    public Action<uint>? ResetMapEffects;
    public Action<bool>? SetMapEffectsEnabled;
    public Action<uint>? RevertSpawnFor;
    public Func<uint, bool>? HasUserSpawn;
    public Func<Vector3?>? LivePosition;                 // live player position (raw XYZ) for the teleport fields
    public Action<Vector3>? OnTeleport;                  // teleport the player to an XYZ target
    public Action<float>? OnTeleportForward;             // propel the player N units along current facing
    public System.Action? OnReturnToSpawn;               // teleport to this map's spawn (custom if set, else default)

    // S326p: "is X currently out" for the dynamic single action buttons (Play/Stop, Summon/Dismiss, Mount/Dismount).
    public Func<bool>? EmotePlaying;
    public Func<bool>? MinionOut;
    public Func<bool>? OrnamentOut;
    public Func<bool>? MountOut;

    // S326f: a participant row for the session table - resolved live per frame from the peer's object.
    public struct ParticipantRow
    {
        public string PeerId;
        public string Name;
        public string World;
        public string Fc;
        public float Distance;     // yalms from local player; -1 if unresolved
        public double? Bearing;    // v0.7.430: camera-relative bearing (radians) for the compass arrow; null = don't draw
        public bool Resolved;      // did we find the live object this frame?
        public bool IsSelf;        // S326h: the local player row - no action buttons, full designator
        public bool IsHost;        // pinned to #1 and amber-tinted
    }
    public Func<List<ParticipantRow>>? SessionParticipants;   // the full participant table
    public Action<string>? SummonPeer;                        // summon a peer to host (by peerId)
    public Action<string>? KickPeer;                          // remove a peer from the room (by peerId)
    public Action<string>? TransferHost;                      // S326h: hand host to a peer (by peerId)
    public Action<string>? TeleportToPeer;                    // teleport local player to a peer's live position (by peerId)

    public MapSettingsService? MapSettings;

    // ── NB-20: granular NPC hide (dot-lens picker, ported from Begone!). The plugin supplies the current rendered
    // EventNpc list (world pos + DataId + name + already-hidden), and receives host-authoritative toggle/restore. The
    // picker overlay draws a clickable dot over each NPC via GetBackgroundDrawList + WorldToScreen; clicking a dot
    // toggles that NPC's DataId in the current map's hidden set. Host-only (CanEditNpcHides gates the UI). ──
    public readonly record struct NpcDotInfo(System.Numerics.Vector3 World, uint DataId, string Name, bool Hidden);
    public Func<IReadOnlyList<NpcDotInfo>>? EnumerateNpcDots;   // rendered EventNpcs this frame
    public Action<uint>? ToggleNpcHide;                        // host toggles one DataId in the current map's hidden set
    public System.Action? RestoreNpcHides;                     // host clears ALL granular hides for the current map
    public Func<int>? HiddenNpcCount;                          // count of granular hides on the current map (button enable/label)
    public Func<bool>? CanEditNpcHides;                        // host authority + a virtual map is loaded
    public Func<bool>? StageLightsActive;                      // b213: current lights-out suppression state (checkbox mirror for /hms stagelights)
    public Func<bool>? VfxHidden;                              // b213: current all-VFX suppression state (checkbox mirror for /hms vfxoff)
    private bool npcPickerActive;                              // the dot-lens overlay is engaged

    public bool TimeDragHold;   // S326u: true while the time slider is being actively dragged (previews live even if not frozen)
    public Func<string>? BgmNowPlaying;   // S326w: title of the currently-selected BGM track (for host + guest display)
    public Action<ushort, byte, bool>? SetHostTime;   // S327g: (hour, minute, forced) - silent host time-set: apply + push epoch, no chat spam
    private string bgmBrowseFilter = "";  // S326w: filter in the BGM browse popup
    // b236 verbatim-label: remember the EXACT label the user picked from the Browse picker so the Music row shows it
    // verbatim, instead of re-deriving a name from the live scene id. When a situation/switch track is played the native
    // director resolves it to a DIFFERENT concrete id than the one the picker offered, and that resolved id has no catalog
    // entry -> the row showed "Track 855" for what the picker called "Garlemald - Day". Keyed by (territory, id) so it
    // self-invalidates on zone change and is dropped by Stop/Reset. Separate slots for the local-cinematic vs host panels.
    private (uint tt, uint id, string label)? bgmPickLocal;
    private (uint tt, uint id, string label)? bgmPickHost;
    // b238: pop-out BGM picker window (like the Zones/maps window) with category chips. `bgmPickerOpen` toggles the
    // floating window; `bgmPickerCat` is the active chip; the per-chip track list is parsed lazily by the service when its
    // chip is first opened (no eager sweep -> no lag). Territory-ids-per-chip come from the Zones `clusters` classification.
    private bool bgmPickerOpen;
    private bool bgmPickerLocal = true;   // selection routing: true = local preview (PlayBgm), false = host (config + broadcast)
    private string bgmPickerCat = "World";   // b242: default chip (no more "All" flat-catalog view)
    private Dictionary<string, List<uint>>? bgmChipZones;   // chip category -> its territory ids (built once from clusters)
    public void OpenBgmPicker(bool local) { bgmPickerOpen = true; bgmPickerLocal = local; }
    // b240: open the picker in the right context automatically (used by the server-info-bar entry, which has no local/host
    // context of its own): host path when this client is hosting a loaded session, else local preview.
    public void OpenBgmPickerAuto()
    {
        uint loadedZone = CurrentLoadedZone?.Invoke() ?? 0;
        bool live = (CanLoad?.Invoke() ?? false) && loadedZone != 0;
        OpenBgmPicker(!live);
    }
    // Cached lists for the loaded map's Time & weather (rebuilt when the loaded zone changes).
    private uint mapSettingsCachedTerritory = uint.MaxValue;
    private string? mapSettingsCachedStageBg;   // 缓存所对应的 8.0 舞台（非 ex6 为 null），切换舞台时同 tt 也要重建
    private List<(byte id, string name)>? mapWeatherChoices;   // the map's legal/accepted weathers
    private List<(uint id, string name)>? mapBgmChoices;
    private byte mapDefaultWeather;                      // the territory's native weather (for the "Default -" label)
    // Out-of-session LOCAL-CINEMATIC accent trackers (Debug mode, no session, real zone). The weather grids accent the
    // ACTIVE pick; in-session that reads config.MapWeatherId/Donor (the persisted host pick), but a local cinematic
    // pick is never persisted, so it's tracked here instead. Reset when the acted-on zone changes. (The weather/BGM
    // choice caches above are keyed on the acted-on zone `tt`, so live and local reuse them - they never render at once.)
    private byte localPickWeather;
    private uint localPickDonor;
    private bool weatherPresetsPoppedOut;               // b226: render the Extra-presets grid in its own floating window (DrawWeatherPresetsWindow)
    private List<(byte id, string name, bool legal)>? mapAllWeather;   // lazy full flagged list for the loaded zone
    private string roomPasswordInput = "";              // S326f: room password entry (host) - shared by Host/Join segments

    // Segmented entry mode - which of Solo/Host/Join the idle panel is showing. Purely a UI selection; it doesn't
    // start anything until the mode's action button is pressed.
    private enum IdleMode { Solo, Host, Join }
    private IdleMode idleMode = IdleMode.Solo;
    // S328am: relay-service picker - custom-add input buffers.
    private string customServiceUrl = "";
    private string customServiceName = "";
    private float tpX, tpY, tpZ;                         // teleport target (live readout; editable on double-click)
    private bool coordsEditing;                          // false = live readout, true = user is editing (entered via double-click)
    private int coordFocusField = -1;                    // which coord field to keyboard-focus on entering edit (-1 = none)
    private string newTpName = "";                        // name field for the next saved teleport point
    private int renamingTp = -1;                          // index of the teleport point being renamed (-1 = none)
    private string renameTpBuf = "";
    private float tpForwardUnits = 500f;                  // "Teleport forward" distance (editable), along current facing

    // S328am: hide the ?k=<token> in a displayed URL (log/screenshot hygiene - the token is a bearer credential).
    private static string RedactToken(string url)
    {
        if (string.IsNullOrEmpty(url)) return "(none)";
        int i = url.IndexOf("k=", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return url;
        // keep everything up to k=, then mask
        return url.Substring(0, i + 2) + "••••••••";
    }

    public HMSyncUI(HMSyncConfig config, RelaySyncService relay, IPluginLog log, IDataManager dataManager, IGameGui gameGui, ITextureProvider textureProvider)
    {
        this.config = config;
        this.relay = relay;
        this.log = log;
        this.dataManager = dataManager;
        this.gameGui = gameGui;
        this.textureProvider = textureProvider;
    }

    public void SetStatus(string text) => statusText = text;
    public void ToggleMain() { showMain = !showMain; if (showMain) FocusDefaultTab(); }   // S329c: default tab on open

    // 打开主窗口时的默认 Tab：开启“默认进入收藏夹”时聚焦「地图 → ★ 收藏夹」，否则聚焦会话。
    private void FocusDefaultTab()
    {
        if (config.DefaultToFavoritesTab) FocusFavorites();
        else { focusSessionTab = true; focusZonesTab = false; }
    }

    // v0.7.400: tab bodies scroll INSIDE a child region, so the tab strip stays PINNED at the top of
    // the window instead of scrolling away with the content - and the scrollbar belongs to the body,
    // so it no longer runs up into the strip. Size (0,0) fills the remaining window area.
    // EndTabBody() must run on EVERY exit path: EndChild is unconditional in ImGui and must match
    // BeginChild one-for-one regardless of what BeginChild returned.
    private void BeginTabBody(string id, bool showStripFav = true)
    {
        // 精简常驻状态条：每个 Tab 的内容区之前画一行，所以跨 Tab 都可见。
        DrawTabHeaderStrip(showStripFav);

        // v0.7.405 - the child paints its OWN background via ChildBg, replacing the hand-drawn rect
        // that used to sit in the parent window.
        //
        // Why: that rect was positioned by arithmetic over the PARENT's content region, while the
        // content inside was laid out against the CHILD's. The two never quite agreed - measured on a
        // screenshot, the panel spanned x18..547 while the button row reached 553, overrunning it and
        // cropping "Join", with a 20px left margin against a 3px right one. Painting the background as
        // the child's own means panel edge and content edge are the same rect by construction, and the
        // scrollbar is accounted for automatically. No arithmetic left to get wrong.
        //
        // WindowPadding gives the inner margin so content is not flush against the panel border; it is
        // pushed before BeginChild because that is when padding is read.
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(10f, 8f));
        ImGui.PushStyleColor(ImGuiCol.ChildBg, ImGui.GetColorU32(ImGuiCol.WindowBg));

        // v0.7.406 - AlwaysUseWindowPadding is why v0.7.405's margins did nothing.
        // ImGui FORCES WindowPadding to (0,0) for a borderless child unless this flag is set, so the
        // pushed padding was silently discarded and content stayed flush against the panel edge. The
        // push above was correct; it was being overridden one call later.
        //
        // Height -grip leaves clearance at the bottom for the window's resize corner, which otherwise
        // sits directly on the child's edge with nothing between them.
        float grip = ImGui.GetFrameHeight() * 0.55f;
        ImGui.BeginChild(id, new Vector2(0f, -grip), false, ImGuiWindowFlags.AlwaysUseWindowPadding);

        ImGui.PopStyleColor();
        ImGui.PopStyleVar();

        // v0.7.432 - GLOBAL WRAP BOUNDARY. Every tab body passes through here, so pushing a wrap
        // position once makes ALL text inside wrap to the panel's content edge instead of overflowing
        // the border (ImGui.Text/TextDisabled/TextUnformatted/TextColored do NOT wrap on their own -
        // only TextWrapped did, and it was used in ~10 of 135 sites, so long strings overran everywhere).
        // Position 0.0 = wrap at the current content-region right edge, which inside this child IS the
        // panel edge (padding already accounted for). Popped in EndTabBody, one-for-one. Tables suspend
        // this internally (SuspendWrap/ResumeWrap) because a wrap-pos interferes with column auto-sizing;
        // glyph/label sites that must stay on one line push their own PushTextWrapPos(-1) locally.
        ImGui.PushTextWrapPos(0f);
    }

    private static void EndTabBody()
    {
        ImGui.PopTextWrapPos();   // v0.7.432 - matches the PushTextWrapPos(0) in BeginTabBody
        ImGui.EndChild();
    }

    // v0.7.432 - tables set their own per-column wrapping; the global panel-edge wrap boundary (pushed
    // in BeginTabBody) interferes with column auto-sizing and squashes fixed columns. Each table
    // therefore suspends it FOR ITS OWN BODY: SuspendWrap() is called immediately after a successful
    // BeginTable (pushes wrap-off on top of the boundary), ResumeWrap() immediately before EndTable
    // (pops it). Push and pop live in the same table scope, so they can't mismatch, and the boundary
    // is exposed again for any text after the table.
    private static void SuspendWrap() => ImGui.PushTextWrapPos(-1f);
    private static void ResumeWrap() => ImGui.PopTextWrapPos();

    // Open the window on the Zones tab (used by /hms maps).
    public void OpenZones()
    {
        showMain = true;
        focusSessionTab = false;
        focusZonesTab = true;
        mapsShowFavorites = false;
    }

    // Installer "Open" button (UiBuilder.OpenMainUi): show the window on its default Session tab.
    public void OpenMain()
    {
        showMain = true;
        FocusDefaultTab();
    }

    // b226: DTR weather readout click-action - pop out the weather-presets window (DrawWeatherPresetsWindow). It's an
    // independent tear-off, so this just raises the flag; the window appears whether or not the main HMS window is open.
    public void OpenWeatherPresets()
    {
        weatherPresetsPoppedOut = true;
    }

    // Installer "Settings" button (UiBuilder.OpenConfigUi): show the window and jump to the Config tab.
    public void OpenConfig()
    {
        showMain = true;
        focusSessionTab = false;   // clear any pending default-to-Session so it can't fight the Config jump on first open
        focusZonesTab = false;
        focusConfigTab = true;
    }

    public void Draw()
    {
        if (!showMain) return;
        DrawSummonPickerWindow();   // 精简模式「动作 / 坐骑」打开的小窗，跟随主窗口显示

        // Accent the title bar. v0.7.442 - the tab-bar SEPARATOR that EndTabBar draws (the persistent
        // overrun) is coloured ImGuiCol_TabActive (focused) / TabUnfocusedActive (not). TabBarBorderSize
        // (which would disable it) does NOT exist in this Hexa-derived binding - confirmed by compile
        // error - so we kill the line by zeroing those two colours' ALPHA. Side effect: the SELECTED tab
        // loses its accent fill and instead reads as the band surface (alpha 0 → shows the band behind),
        // i.e. the active tab "opens into" the panel while unselected tabs stay a shade darker/recessed
        // (ImGuiCol_Tab, set below). That's a clean, deliberate tab idiom - and our own accent divider
        // (drawn after EndTabBar, clamped to content) is the only line, with no overrun.
        var acc = Accent();
        bool velvet = config.UseVelvetRoseTheme;
        // 窗口皮肤（柔雾玫瑰色板或原版标题栏强调色），using 保证在 End() 之后、所有路径上配对弹出。
        using var theme = PushWindowTheme(true);
        ImGui.PushStyleColor(ImGuiCol.TabActive, new Vector4(0f, 0f, 0f, 0f));          // was accent fill; now nil → kills separator
        ImGui.PushStyleColor(ImGuiCol.TabHovered, velvet ? Blend(VelvetTabRest, acc, 0.28f) : Darken(acc, 0.72f));
        // v0.7.435 - TAB VALUE LADDER. Previously ImGuiCol.Tab (the UNSELECTED resting colour) was left
        // at ImGui's default grey, which was LIGHTER than the header band and made unselected tabs blend
        // into it. The design fix: unify the band with the body surface (WindowBg, done below), then set
        // unselected tabs a shade DARKER than that surface so they read as recessed "cut into" the bar,
        // with the accented active tab popping forward - separation by value-step, not borders. Derived
        // from WindowBg so it tracks the theme. TabUnfocused* cover the window-not-focused states.
        {
            // v0.7.436 - a fixed dark tab-rest colour a shade below the standard dark-theme WindowBg
            // (~0.06 grey), so unselected tabs recede into the band. (GetStyleColorVec4 returns a
            // Vector4* in this ImGui.NET binding and can't be dereferenced outside unsafe context, so
            // we use a constant rather than reading WindowBg's components - the band still matches the
            // body via GetColorU32(ImGuiCol.WindowBg) below, which needs no components.)
            var tabRest = velvet ? VelvetTabRest : new Vector4(0.045f, 0.045f, 0.050f, 1f);   // darker than body → recessed tabs
            ImGui.PushStyleColor(ImGuiCol.Tab, tabRest);
            ImGui.PushStyleColor(ImGuiCol.TabUnfocused, tabRest);
            ImGui.PushStyleColor(ImGuiCol.TabUnfocusedActive, new Vector4(0f, 0f, 0f, 0f));   // v0.7.442 - nil, kills the unfocused-window separator too (active tab opens into panel)
        }

        ImGui.SetNextWindowSize(DefaultWindowSize, ImGuiCond.FirstUseEver);
        // 精简模式：宽度固定、高度每帧按内容自适应（SetNextWindowSize 的 0 轴 = auto-fit）。
        // 展开时把收起前的完整尺寸推回一次，之后用户可自由调整。
        bool compact = config.CompactMode;
        if (compact)
            ImGui.SetNextWindowSize(new Vector2(CompactWidth * ImGui.GetIO().FontGlobalScale, 0f), ImGuiCond.Always);
        else if (restoreSizePending)
        {
            ImGui.SetNextWindowSize(savedWindowSize.X > 0f ? savedWindowSize : DefaultWindowSize, ImGuiCond.Always);
            restoreSizePending = false;
        }
        // v0.7.400 - the tab strip IS the window header.
        //   NoTitleBar   : no redundant chrome band; name + version moved into the Session strip.
        //   NoBackground : the window paints nothing, so the strip above the tab underline is
        //                  TRANSPARENT. The body background is drawn back manually below, starting
        //                  under the strip - that is what makes only the top band see-through.
        // The window still drags from any empty body area (NoMove is not set); ✕ is a trailing tab.
        // v0.7.403: NoScrollbar/NoScrollWithMouse - since v0.7.400 each tab body scrolls inside its own
        // child, so the WINDOW's scrollbar was a second, redundant one sitting outside the panel. The
        // child keeps its scrollbar; the window no longer competes for the wheel.
        // Stable ImGui id: the window's saved size/position key off the label id, so the version string (shown
        // by the grey header text below) must NOT leak into it. "###HMSyncMain" pins the id across version bumps.
        var mainFlags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.NoTitleBar
            | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        // 柔雾玫瑰模式绘制完整实心窗口底与外框，避免顶栏、状态条和内容区之间出现透明缝隙；原版保持旧行为。
        if (!velvet) mainFlags |= ImGuiWindowFlags.NoBackground;
        if (!ImGui.Begin(WindowTitle + "###HMSyncMain", ref showMain, mainFlags))
        {
            ImGui.End();
            ImGui.PopStyleColor(5);
            return;
        }

        // Repaint the body background by hand, from just below the tab strip to the window bottom.
        // Everything drawn afterwards lands on top of it, so no channel splitting is needed.
        // A touch more vertical breathing room between controls than the ImGui default (8,4) - buttons were clustered.
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(8f, 6f));
        // v0.7.437 - SQUARE TABS. Default TabRounding (~4px) rounded the tab corners, and the first
        // tab's left rounding overshot the strip edge - that overshoot is the little blue "notch" where
        // ImGui's built-in tab underline pokes left of the divider clamp. Squaring the tabs removes the
        // rounding AND the notch in one move, and reads cleaner against the flat band. Popped with the
        // ItemSpacing var at the end of Draw().
        ImGui.PushStyleVar(ImGuiStyleVar.TabRounding, 0f);
        ImGui.PushTextWrapPos(0f);   // wrap long text at the window/column edge throughout (no horizontal overflow)

        // The strip stays at its natural X - that IS the content region's left edge, and the body
        // panel above is now drawn to match it. Forcing it further left only clips it.
        float tabRowY = ImGui.GetCursorPosY();
        float barBottomY = 0f;

        // v0.7.433 - TAB-STRIP BACKGROUND BAND. The header band was fully transparent (NoBackground),
        // which over a busy game scene made the tabs hard to read. Paint a semi-transparent black band
        // behind the tab row - same tone as the ImGui body - spanning the true window border-to-border
        // width. It stops just ABOVE the accent divider so the intentional gap between tabs and the
        // divider line is preserved. Drawn here (before the tabs submit) so tab text lands on top.
        // v0.7.434 - TAB-STRIP BACKGROUND BAND, aligned to the BODY panel. The band, the accent
        // divider, and the body panel below must all share the SAME left/right extent. The body is a
        // width-0 child, so it spans the CONTENT REGION (window minus WindowPadding on each side) - NOT
        // the full window box. v0.7.433 used winPos.X..winPos.X+winSize.X (the window box), overshooting
        // by WindowPadding.X on both sides - that was the "extends beyond the body" overflow. Use the
        // content-region screen X for all three so their edges line up exactly.
        var winPos = ImGui.GetWindowPos();
        float padX = ImGui.GetStyle().WindowPadding.X;
        float stripLeftX = winPos.X + padX;
        float stripRightX = winPos.X + ImGui.GetWindowContentRegionMax().X;
        // Band spans the TAB ROW exactly: top = row top, bottom = row top + frame height (the tab
        // height). The accent divider sits at that same bottom edge, so the band TOUCHES the line with
        // no gap, and the band height equals the tab height.
        float stripTopScreen = winPos.Y + tabRowY;
        float accentDividerY = winPos.Y + tabRowY + ImGui.GetFrameHeight();
        {
            // 柔雾玫瑰模式：顶栏底色用卡片暗莓色（选中 Tab 透出该色块，未选 Tab 为更深的 VelvetTabRest），选中感清晰。
            uint bandBgU = velvet
                ? ImGui.GetColorU32(VelvetHeaderActive)
                : ImGui.GetColorU32(ImGuiCol.WindowBg);
            ImGui.GetWindowDrawList().AddRectFilled(
                new Vector2(stripLeftX, stripTopScreen),
                new Vector2(stripRightX, accentDividerY),
                bandBgU);
        }

        // 精简模式不画 Tab：状态行占 Tab 栏的位置（右侧留出爱心/展开/关闭三个按钮），下面是常用操作。
        if (compact)
            DrawCompactBody(ImGui.GetFrameHeight() * 3f + 12f);
        else if (ImGui.BeginTabBar("##hmstabs"))
        {
            // v0.7.404: the bar's bottom edge, captured HERE - immediately after BeginTabBar and
            // BEFORE any tab content is submitted. Measuring after EndTabBar (v0.7.403) read the
            // cursor below the ENTIRE tab body, so the close button was sized to the whole window:
            // a full-panel red button that swallowed clicks and highlighted on hover.
            barBottomY = ImGui.GetCursorPosY();

            // Tab 顺序：会话 · 地图（目录 / ★ 收藏夹）· 地图控制 · 角色 · 设置（数据包检查器在「设置 → 开发者」）。
            DrawSessionTab();
            DrawZonesTab();         // 地图目录 + 拍照收藏夹：所有“载入场景”的入口
            DrawMapControlTab();
            DrawCharacterTab();     // 移动与外观 · 情感动作 · 坐骑 · 宠物 · 时尚配饰 · 浮空地板
            DrawConfigTab();        // S328p: settings + say-opcode management + debug-mode toggle

            ImGui.EndTabBar();
        }

        // v0.7.401: close button, drawn AFTER the bar and positioned by hand on the bar's own row.
        //   • "X" not "✕" - the game font has no U+2715, which rendered as "=".
        //   • TabItemButton with the Trailing flag placed it immediately after the last tab rather
        //     than flush right, so it is a plain button positioned absolutely instead. That also keeps
        //     it correct whatever the tab set is (Packets appears only in debug mode).
        {
            var savePos = ImGui.GetCursorPos();

            // Height of the tab-bar row itself. CLAMPED - a bad measurement must never be able to
            // produce a window-sized button again, so anything outside a plausible range falls back
            // to the frame height.
            float barH = barBottomY > tabRowY
                ? barBottomY - tabRowY - ImGui.GetStyle().ItemSpacing.Y
                : ImGui.GetFrameHeight();
            float fh = ImGui.GetFrameHeight();
            if (barH < fh * 0.5f || barH > fh * 2f) barH = fh;

            // Against contentRegionMax, not window width - past that edge ImGui clips it away entirely,
            // which is where it went in v0.7.401.
            float rightX = ImGui.GetWindowContentRegionMax().X;
            ImGui.SetCursorPos(new Vector2(rightX - barH, tabRowY));

            // Distinct from the tabs: muted red at rest, brighter on hover, so it reads as "close"
            // rather than as one more tab.
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 0f);   // v0.7.437 - square, matching the tabs
            ImGui.PushStyleColor(ImGuiCol.Button,        velvet ? new Vector4(0.42f, 0.16f, 0.24f, 1f) : new Vector4(0.42f, 0.16f, 0.16f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, velvet ? new Vector4(0.68f, 0.22f, 0.34f, 1f) : new Vector4(0.72f, 0.22f, 0.22f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  velvet ? new Vector4(0.80f, 0.28f, 0.42f, 1f) : new Vector4(0.85f, 0.28f, 0.28f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Text,          new Vector4(1f, 0.88f, 0.92f, 1f));
            if (ImGui.Button("X##hmsclose", new Vector2(barH, barH)))
                showMain = false;
            ImGui.PopStyleColor(4);
            ImGui.PopStyleVar();   // v0.7.437 - FrameRounding

            if (ImGui.IsItemHovered()) ImGui.SetTooltip("关闭");

            // NB-21: MINIMISE button, immediately LEFT of the close button on the same row, same square
            // shape/size. Neutral grey (not red) so it reads as "collapse", not "close". Glyph flips
            // "-" (minimise) / "+" (restore) to mirror ImGui's collapse affordance. Positioned one
            // button-width + a small gap left of the close button.
            const float btnGap = 3f;
            ImGui.SetCursorPos(new Vector2(rightX - barH * 2f - btnGap, tabRowY));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 0f);
            ImGui.PushStyleColor(ImGuiCol.Button,        velvet ? VelvetButton : new Vector4(0.20f, 0.20f, 0.22f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, velvet ? Blend(VelvetButton, acc, 0.28f) : new Vector4(0.34f, 0.34f, 0.38f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  velvet ? Blend(VelvetButton, acc, 0.42f) : new Vector4(0.44f, 0.44f, 0.50f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Text,          velvet ? VelvetText : new Vector4(0.90f, 0.90f, 0.92f, 1f));
            if (ImGui.Button((compact ? "+" : "-") + "##hmsmin", new Vector2(barH, barH)))
                SetCompactMode(!compact);
            ImGui.PopStyleColor(4);
            ImGui.PopStyleVar();

            if (ImGui.IsItemHovered()) ImGui.SetTooltip(compact ? "展开完整界面" : "精简模式：只保留常用操作");

            // 赞助小爱心：最小化按钮左边，透明底、粉色图标，点击打开爱发电（设置页「关于与支持」共用同一链接）。
            ImGui.SetCursorPos(new Vector2(rightX - barH * 3f - btnGap * 2f, tabRowY));
            ImGui.PushStyleVar(ImGuiStyleVar.FrameRounding, 0f);
            ImGui.PushStyleColor(ImGuiCol.Button,        new Vector4(0f, 0f, 0f, 0f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(HeartColor.X, HeartColor.Y, HeartColor.Z, 0.18f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  new Vector4(HeartColor.X, HeartColor.Y, HeartColor.Z, 0.30f));
            ImGui.PushStyleColor(ImGuiCol.Text,          HeartColor);
            ImGui.PushFont(UiBuilder.IconFont);
            if (ImGui.Button(FontAwesomeIcon.Heart.ToIconString() + "##hmsheart", new Vector2(barH, barH)))
                Dalamud.Utility.Util.OpenLink(AfdianUrl);
            ImGui.PopFont();
            ImGui.PopStyleColor(4);
            ImGui.PopStyleVar();

            if (ImGui.IsItemHovered()) ImGui.SetTooltip("支持作者 / 爱发电赞助\n" + AfdianUrl);

            ImGui.SetCursorPos(savePos);
        }

        // v0.7.442 - our accent divider, the ONLY line now. ImGui's tab separator is suppressed by
        // zeroing TabActive/TabUnfocusedActive alpha (above) - TabBarBorderSize doesn't exist in this
        // binding. Clamped exactly to the content region, so no overrun past the panel edges.
        {
            var dl = ImGui.GetWindowDrawList();
            // 柔雾玫瑰模式：1.5px 玫瑰粉细线统一收口 Tab 栏底部。
            var accCol = ImGui.GetColorU32(velvet ? new Vector4(acc.X, acc.Y, acc.Z, 0.78f) : Darken(acc, 0.58f));
            dl.AddLine(new Vector2(stripLeftX, accentDividerY),
                       new Vector2(stripRightX, accentDividerY), accCol, 1.5f);
        }

        ImGui.PopTextWrapPos();
        ImGui.PopStyleVar(2);   // ItemSpacing + TabRounding
        ImGui.End();
        ImGui.PopStyleColor(5);
    }

    // 精简顶部常驻状态条（BeginTabBody 在每个 Tab 内容区之前调用，所以跨 Tab 可见）：
    // 左侧 状态胶囊点（单人=绿 / 房主=主色粉 / 成员=蓝 / 未开会话=灰）+ 角色 · 当前地图或过场舞台名与 ID；
    // 右侧「★ 收藏当前」（跳到收藏夹并展开新建表单）和会话中才显示的「退出」。
    private void DrawTabHeaderStrip(bool showFavButton)
    {
        var acc = Accent();
        bool velvet = config.UseVelvetRoseTheme;
        bool inSession = relay.IsSessionActive;
        var grey = velvet ? VelvetTextDim : new Vector4(0.52f, 0.52f, 0.55f, 1f);
        var (dot, full) = SessionStatusLine();

        // 「天气预设」：任意 Tab 一键开关天气预设小窗（成员没有天气控制权，不显示）。
        bool showWx = !inSession || relay.HasMapAuthority;
        const string wxLabel = "天气预设";
        const string favLabel = "★ 收藏当前";
        const string exitLabel = "退出";
        var style = ImGui.GetStyle();
        const float gap = 4f;
        const float padX = 8f;
        const float padY = 4f;
        float wxW = showWx ? ImGui.CalcTextSize(wxLabel).X + style.FramePadding.X * 2f : 0f;
        float favW = showFavButton ? ImGui.CalcTextSize(favLabel).X + style.FramePadding.X * 2f : 0f;
        float exitW = inSession ? ImGui.CalcTextSize(exitLabel).X + style.FramePadding.X * 2f : 0f;
        int nButtons = (showWx ? 1 : 0) + (showFavButton ? 1 : 0) + (inSession ? 1 : 0);
        float buttonsW = wxW + favW + exitW + Math.Max(0, nButtons - 1) * gap;

        var dl = ImGui.GetWindowDrawList();
        var stripStart = ImGui.GetCursorScreenPos();
        float stripW = ImGui.GetContentRegionAvail().X;
        dl.ChannelsSplit(2);
        dl.ChannelsSetCurrent(1);

        ImGui.Dummy(new Vector2(0f, padY));
        ImGui.Indent(padX);
        float startX = ImGui.GetCursorPosX();
        float availW = stripW - padX * 2f;
        float dotW = ImGui.CalcTextSize("●").X + 4f;

        ImGui.PushTextWrapPos(-1f);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(dot, "●");
        ImGui.SameLine(0f, 4f);
        string shown = FitText(full, availW - buttonsW - dotW - (buttonsW > 0f ? 10f : 2f));
        ImGui.TextColored(inSession ? (velvet ? VelvetText : new Vector4(0.92f, 0.92f, 0.94f, 1f)) : grey, shown);
        if (shown != full && ImGui.IsItemHovered()) ImGui.SetTooltip(full);

        if (buttonsW > 0f)
        {
            ImGui.SameLine();
            ImGui.SetCursorPosX(startX + Math.Max(0f, availW - buttonsW));
            if (showWx)
            {
                PushChipColors(weatherPresetsPoppedOut, false);
                if (ImGui.Button(wxLabel + "##stripwx", new Vector2(wxW, 0f))) weatherPresetsPoppedOut = !weatherPresetsPoppedOut;
                ImGui.PopStyleColor(4);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(weatherPresetsPoppedOut ? "关闭天气预设窗口" : "打开天气预设窗口（天气、时间和全部预设）");
                if (showFavButton || inSession) ImGui.SameLine(0f, gap);
            }
            if (showFavButton)
            {
                if (ImGui.Button(favLabel + "##stripfav", new Vector2(favW, 0f))) OpenFavoriteForm();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("把当前场景存为拍照收藏（跳到「地图 → ★ 收藏夹」并展开新建表单）");
                if (inSession) ImGui.SameLine(0f, gap);
            }
            if (inSession)
            {
                ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.40f, 0.15f, 0.22f, 1f));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.56f, 0.21f, 0.30f, 1f));
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.66f, 0.25f, 0.35f, 1f));
                ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1f, 0.88f, 0.91f, 1f));
                if (ImGui.Button(exitLabel + "##stripexit", new Vector2(exitW, 0f))) RunCommand?.Invoke("leave", null);
                ImGui.PopStyleColor(4);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("离开会话并返回原点");
            }
        }
        ImGui.PopTextWrapPos();
        ImGui.Unindent(padX);
        ImGui.Dummy(new Vector2(0f, padY));
        var stripEnd = ImGui.GetCursorScreenPos();

        dl.ChannelsSetCurrent(0);
        uint bgCol = velvet
            ? ImGui.GetColorU32(Blend(VelvetBerrySolid, acc, 0.06f))
            : ImGui.GetColorU32(ImGuiCol.WindowBg);
        dl.AddRectFilled(stripStart, new Vector2(stripStart.X + stripW, stripEnd.Y), bgCol, velvet ? 4f : 0f);
        uint lineCol = velvet
            ? ImGui.GetColorU32(new Vector4(acc.X, acc.Y, acc.Z, 0.24f))
            : ImGui.GetColorU32(ImGuiCol.Separator);
        dl.AddLine(new Vector2(stripStart.X, stripEnd.Y), new Vector2(stripStart.X + stripW, stripEnd.Y), lineCol, 1f);
        dl.ChannelsMerge();
    }

    // 状态点颜色（单人=绿 / 房主=主色粉 / 成员=蓝 / 未开会话=灰）和「角色 · 场景名 · ID」，常驻状态条和精简模式共用。
    private (Vector4 Dot, string Text) SessionStatusLine()
    {
        Vector4 dot; string role;
        if (!relay.IsSessionActive) { dot = config.UseVelvetRoseTheme ? VelvetTextDim : new Vector4(0.52f, 0.52f, 0.55f, 1f); role = "未开会话"; }
        else if (relay.SoloMode) { dot = new Vector4(0.30f, 0.85f, 0.40f, 1f); role = "单人"; }
        else if (relay.IsHost) { dot = Accent(); role = "房主"; }
        else { dot = new Vector4(0.40f, 0.68f, 0.98f, 1f); role = "成员"; }
        var (sceneName, sceneId) = CurrentSceneInfo();
        return (dot, role + " · " + sceneName + (sceneId.Length > 0 ? " · " + sceneId : ""));
    }

    // 当前所在场景的显示名与 ID：已加载虚拟地图时优先过场舞台名（ID 用舞台标签），否则真实地图。
    private (string Name, string Id) CurrentSceneInfo()
    {
        string ZoneName(uint id)
        {
            var n = MapSettings?.GetZoneName(id);
            return string.IsNullOrEmpty(n) ? "地图 " + id : n;
        }
        uint loaded = CurrentLoadedZone?.Invoke() ?? 0;
        if (loaded != 0)
        {
            var stage = CurrentStageName?.Invoke();
            if (!string.IsNullOrEmpty(stage)) return (stage, CurrentStageTag?.Invoke() ?? loaded.ToString());
            return (ZoneName(loaded), loaded.ToString());
        }
        uint real = CurrentRealTerritory?.Invoke() ?? 0;
        return real != 0 ? (ZoneName(real), real.ToString()) : ("未在地图中", "");
    }

    // 文本超出宽度时截断并补省略号（二分查找最长可容纳前缀）。
    private static string FitText(string s, float maxW)
    {
        if (maxW <= 0f) return "";
        if (ImGui.CalcTextSize(s).X <= maxW) return s;
        const string ell = "…";
        int lo = 0, hi = s.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (ImGui.CalcTextSize(s[..mid] + ell).X <= maxW) lo = mid; else hi = mid - 1;
        }
        return lo == 0 ? ell : s[..lo] + ell;
    }

    private static void HelpMarker(string text)
    {
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
        {
            ImGui.BeginTooltip();
            ImGui.PushTextWrapPos(ImGui.GetFontSize() * 28f);
            ImGui.TextUnformatted(text);
            ImGui.PopTextWrapPos();
            ImGui.EndTooltip();
        }
    }

    // S316: world-overlay ring renderer for the carpet, subscribed to UiBuilder.Draw SEPARATELY from
    // Draw() so it renders even when the main window is closed (people orient by the rings while using
    // the tool, before they're comfortable turning them off). Draws a translucent ring at each live patch
    // centre - the patch you're standing on (oldest, index 0) is red-ish, the lead patches green - by
    // sampling points around the circle and projecting via WorldToScreen onto the background draw list.
    private readonly List<Vector3> carpetRingBuf = new();
    private bool carpetDirty;   // S319: a carpet tunable changed this frame; flush to config on release
    // ── Dynamic Face Control ──────────────────────────────────────────────────────────────────────────────────
    // Brio-style per-slot gaze: Eyes / Body / Head, each a [toggle] + [set-to-camera] + [X/Y/Z]. Self-actor; the
    // state is broadcast per-actor (FaceControlState → capture → WARM → updateLookAt on peers). "Set to camera" fills
    // that slot's point from the live camera eye; coords can also be keyed manually. Rows are left-aligned per the
    // GUI standing rule. Shared body - rendered both in the Character tab section and the tear-off window.
    private static unsafe System.Numerics.Vector3 CameraEyeWorld()
    {
        var camMgr = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
        if (camMgr == null || camMgr->Camera == null) return default;
        var m = camMgr->Camera->SceneCamera.ViewMatrix;
        return new System.Numerics.Vector3(
            -(m.M11 * m.M41 + m.M12 * m.M42 + m.M13 * m.M43),
            -(m.M21 * m.M41 + m.M22 * m.M42 + m.M23 * m.M43),
            -(m.M31 * m.M41 + m.M32 * m.M42 + m.M33 * m.M43));
    }
}

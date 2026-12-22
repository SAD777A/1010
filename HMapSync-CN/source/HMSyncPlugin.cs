using System;
using System.Linq;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using HMSync.Features.Bookmarks;
using HMSync.Features.Cosmetics;
using HMSync.Features.CutsceneDressing;
using HMSync.Features.MapControl;
using HMSync.Features.MapEffects;
using HMSync.Features.MapReveal;
using HMSync.Features.Movement;
using HMSync.Features.SayPassthrough;
using HMSync.Services;
using HMSync.Sync;
using HMSync.UI;
using Glamourer.Api.Enums;
using CharacterModes = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes;

namespace HMSync;

public sealed partial class HMSyncPlugin : IDalamudPlugin, IBookmarkSceneHost
{
    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commands;
    private readonly IObjectTable objectTable;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly IChatGui chat;
    private readonly IGameInteropProvider hooks;
    private readonly ISigScanner sigScanner;
    private readonly IDataManager dataManager;
    private readonly IClientState clientState;
    private readonly IGameGui gameGui;   // S316: for carpet orientation-ring WorldToScreen overlay
    private readonly ITextureProvider textureProvider;   // S322e: emote-browser icons
    private readonly IAddonLifecycle addonLifecycle;   // v0.7.339: mount-HUD icon click-to-dismount
    private readonly IDtrBar dtrBar;   // b225: server-info-bar (DTR) weather readout

    private readonly HMSyncConfig config;
    private readonly RelaySyncService relay;
    private readonly StateCaptureService stateCapture;
    private readonly StateApplyService stateApply;
    private readonly PacketFilterService packetFilter;
    private readonly OpcodeMapService opcodeMap;
    private SayFilterService sayFilter = null!;
    private readonly SayPassthroughController sayPassthrough;   // 会话中的 /say 放行：版本检查、漂移关闭、opcode 重新学习
    private readonly ZoneLoadService zoneLoad;
    private readonly QuestSpoofService questSpoof;   // NB-19 Phase 1: quest-populace read-spoof (per-zone policy) + /hms questprobe read-log
    private readonly CutsceneStageService cutscene;   // cutscene free-roam (Tier B LoadZone / Tier A donor-redirect)
    private readonly DressingIngest dressingIngest;     // b272: derives the dressing catalog from the installed game (per game version)
    private volatile bool disposed;                     // set first in Dispose; background callbacks (DressingIngest) check it before touching services
    private readonly CutsceneDressingService dressing;   // b260: cutscene set dressing layered onto a loaded map (Features/CutsceneDressing)
    private readonly NoclipService noclip;
    private readonly CarpetService carpet;   // S315: ported HCollider ground-carpet (walk anywhere)
    private readonly MovementController movement;   // 本地移动：飞行、穿墙、浮空地板、传送、出生点
    private readonly DeckFloorService deckFloor;   // v0.7.351: constructive collision - add box floor patches
    private readonly GPoseMountDrawService gposeMountDraw;   // v0.7.358: keep HMS mounts drawn in gpose
    private readonly SkillSyncService skillSync;   // COSM_1_016: cosmetic skill capture + peer replay
    private readonly EmoteUnlockService emoteUnlock;   // NB-40: in-session ownership bypass so native triggers fire locked emotes
    private readonly HOutfitsIpc hOutfits;   // b292: HOutfits weapon-override IPC (read-only consumer)
    private readonly PenumbraStageProbe penumbraProbe;   // 8.0 抢先地图：取 Penumbra Mod 根目录以自动探测资产
    private readonly Ex6ResourceRedirectService ex6Redirect;   // 8.0 抢先地图：内置散装文件加载器
    // 8.0 地图正在发起加载（CreateScene 同步读取阶段就要命中 bgcommon）。资源线程会读它。
    private volatile bool pendingEx6Load;
    // 8.0 抢先地图加载后，等首次 Reassert（场景与落点已就位、ZoneWillChange 的 carpet.Disable 已跑完）再开浮空地板。
    private bool pendingAutoCarpetForEx6;
    private readonly InstalledPluginService installedPlugins;   // v0.7.371: Modules panel presence + open
    private readonly LocalStateDetector detector;
    private readonly MonikerService moniker;   // S328x: Moniker nameplate integration
    private readonly HdmIpc hdm;   // FEAT-R2: HDM (mob-disguise) IPC consumer (optional; inert if HDM absent)
    private readonly HmsIpcProvider hmsProvider;   // HMS's first IPC PROVIDER surface (HMSync.* — accent + version gate)
    private readonly DisguiseSyncService disguiseSync;   // FEAT-R2: HDM ⇄ relay disguise-sync bridge
    private readonly LightsOutService lightsOut;   // Q-0010: instanced-dungeon stage-light / flame-VFX suppression, synced to peers (0x56)
    private readonly LobbyNameplateSyncService lobbyNameplate;   // b195: Moniker nameplate sync in the lobby (out of map)
    private readonly WeatherDtrService weatherDtr;   // b225: optional server-info-bar readout of the displayed weather
    private readonly TrackDtrService trackDtr;       // b240: optional server-info-bar music readout (click → BGM picker)
    private readonly NpcVisibilityService npcVisibility;   // S328aa: host-authoritative NPC scene-cleanup
    private readonly NetStatsService netStats;   // S328ag: relay bandwidth instrumentation
    private readonly RelayHealthService relayHealth;   // background /health poll → relay traffic-light
    private readonly LocoDiagService locoDiag;   // S328ai: receiver-side locomotion diagnostic
    private readonly EmoteDiagService emoteDiag;
    private readonly ActorVisibilityService actorVisibility;
    private readonly MapSettingsService mapSettings;   // S326: host-authoritative environment (time/weather/BGM/NPC)
    private readonly MapControlController mapControl;   // 地图控制：天气、时间、BGM、NPC 隐藏的房主推送与成员镜像
    private readonly MapEffectSceneController mapEffectScene;   // 副本机关场景：开场状态、机关物体显隐、阶段预设
    private readonly PhotoBookmarkController bookmarks;   // 拍照收藏夹：抓取、载入、跨场景还原
    private readonly MapRevealService mapReveal;   // 小地图迷雾揭示：载入后揭示，退出时按快照恢复，含崩溃恢复
    private readonly CosmeticsController cosmetics;   // 本地外观：表情、宠物、时尚配饰、武器/头部/面罩显示
    private readonly TimeFreezeService timeFreeze;      // S327f: Brio-style Eorzea-time freeze hook
    private readonly MapEffectService mapEffects;       // CN port: duty arena MapEffect panel
    private readonly WeatherCramService weatherCram;    // WEATHER-CRAM b96: Brio-style UpdateEnvironment restamp hook
    private readonly WeatherPresetStore weatherPresets;  // WEATHER-CRAM Tier-1 b98: baked EnvState preset library
    private readonly KeyframeSetStore keyframeSets;      // PATH I b163: durable day-night sky-graft keyframe library
    private readonly GlamourerIpc glamourer;   // S246: cosmetic visibility toggles via Glamourer (if installed)
    private readonly AfkNotificationSuppressor afkSuppressor;   // S250: hide duty AFK warning in-session only
    private readonly MountHudDismountService mountHudDismount;   // v0.7.339: click-to-dismount on the mount HUD icon
    private readonly HMSyncUI ui;

    private readonly ConcurrentQueue<Action> mainThreadQueue = new();

    public HMSyncPlugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commands,
        IObjectTable objectTable,
        IFramework framework,
        IPluginLog log,
        IChatGui chat,
        IGameInteropProvider hooks,
        ISigScanner sigScanner,
        IDataManager dataManager,
        IClientState clientState,
        IGameGui gameGui,
        ITextureProvider textureProvider,
        IAddonLifecycle addonLifecycle,
        IDtrBar dtrBar)
    {
        this.pluginInterface = pluginInterface;
        this.commands = commands;
        this.objectTable = objectTable;
        this.framework = framework;
        this.log = log;
        this.chat = chat;
        this.hooks = hooks;
        this.sigScanner = sigScanner;
        this.dataManager = dataManager;
        this.clientState = clientState;
        this.gameGui = gameGui;
        this.textureProvider = textureProvider;
        this.addonLifecycle = addonLifecycle;
        this.dtrBar = dtrBar;

        config = pluginInterface.GetPluginConfig() as HMSyncConfig ?? new HMSyncConfig();
        config.MigrateRecentZones();   // v0.7.231: forward-migrate legacy RecentZones → RecentPlaces (idempotent)
        config.MigrateRelayKeys();     // v0.7.248: split baked-in ?k= keys into the Key field (fixes stale-master-key bug)
        config.Initialize(pluginInterface);
        config.MigrateMapEffectsDefault();   // CN port: map effects on by default (needs Initialize for Save)
        config.MigrateVelvetRoseDefault();   // 旧版默认金色主色 → 柔雾玫瑰粉（只迁移一次，保留用户自选颜色）
        config.EnsureRelayServicesSeeded();   // S328am: populate built-in relay services on first run
        config.EnforceRelayServiceForMode(config.ShowDebugCommands);   // v0.7.338: keep non-debug users off the localhost dev endpoint

        // S329a (Stage 1): validate the sync-lane census - every TransformData field must map to exactly one lane
        // (or be marked non-render). This is the anti-orphan guard: it fails LOUD here if a field is added without a
        // lane assignment, rather than silently not-syncing after the Stage 2/3 split. Scaffolding only right now -
        // the wire still carries the monolithic TransformUpdate; this just keeps the census honest ahead of the split.
        var laneCensusError = HMSync.Sync.LaneCensus.Validate();
        if (laneCensusError != null)
            log.Error("[HMSync] SYNC-LANE CENSUS INVALID - a field is orphaned or misassigned:\n" + laneCensusError);
        else
        {
            var lc = HMSync.Sync.LaneCensus.LaneCounts();
            log.Information("[HMSync] Sync-lane census OK - HOT:" + lc.GetValueOrDefault(HMSync.Sync.SyncLane.Hot)
                + " WARM:" + lc.GetValueOrDefault(HMSync.Sync.SyncLane.Warm)
                + " COLD:" + lc.GetValueOrDefault(HMSync.Sync.SyncLane.Cold)
                + " HOST:" + lc.GetValueOrDefault(HMSync.Sync.SyncLane.Host)
                + " (scaffolding - wire still monolithic TransformUpdate).");
        }

        relay = new RelaySyncService(log);
        netStats = new NetStatsService();   // S328ag
        relay.NetStats = netStats;          // relay feeds byte counters
        relayHealth = new RelayHealthService(config, log, () => ui?.IsOpen ?? false);
        relayHealth.Start();                // /health poll while the window is open → the uplink light
        // Auto-validate a stored key on load. KeyStatus defaults to NoKey and used to only advance on a MANUAL confirm,
        // so after a plugin update/reopen a perfectly valid key showed "○ No key" until the user re-edited + re-confirmed
        // it. Kick the same WS-handshake probe ConfirmRelayKey uses against the already-stored key (fire-and-forget,
        // off-thread) so the status dot reflects reality without any manual step. Empty key → CheckKey no-ops to NoKey.
        {
            var svcs0 = config.RelayServices; int s0 = config.SelectedRelayService;
            if (s0 >= 0 && s0 < svcs0.Count && !string.IsNullOrWhiteSpace(svcs0[s0].Key))
                _ = relayHealth.CheckKey(svcs0[s0].Key ?? "");
        }
        detector = new LocalStateDetector(objectTable, dataManager, log);
        detector.DebugTrace = config.ShowDebugCommands;   // S328w: LOCOTRACE only when debug mode is on
        moniker = new MonikerService(pluginInterface, log);   // S328x: Moniker nameplate integration (optional; inert if absent)
        hmsProvider = new HmsIpcProvider(pluginInterface, log, () => config.AccentColor,
            () => packetFilter is { IsActive: true });   // HMS→modules IPC (HMSync.* accent/version)
        npcVisibility = new NpcVisibilityService(objectTable, log);   // S328aa: NPC scene-cleanup (despawn / hide quest signs)
        stateCapture = new StateCaptureService(objectTable, framework, relay, detector, log);
        // (S328ag dirty-check toggle removed - change-detection is always on now.)
        locoDiag = new LocoDiagService(log);   // S328ai
        stateApply = new StateApplyService(objectTable, framework, dataManager, log, pluginInterface, sigScanner);
        stateApply.LocoDiag = locoDiag;        // receiver-side locomotion diagnostic hook (after stateApply exists)
        stateApply.DebugTrace = config.ShowDebugCommands;   // S329b: receiver traces respect plugin debug mode
        // FEAT-R2: HDM disguise sync. HdmIpc is the (optional) IPC boundary to the mob-disguise plugin; DisguiseSyncService
        // bridges it to the relay wire (0x50/0x51/0x52), resolving identity via stateApply's roster. Inert if HDM absent.
        hdm = new HdmIpc(pluginInterface, log);
        disguiseSync = new DisguiseSyncService(hdm, relay, stateApply, framework, log, LocalContentId);
        // Q-0010: lights-out. Self-contained local suppression (stage Lights + all VFX) that rides its own relay lane
        // (0x56) so anyone in a co-located session can black out the map for everyone. Gated ONLY by "is an HMS map
        // loaded" (works on ANY map — city/overworld/dungeon, not just instanced content); no host gate; inert (idle
        // no-op) when no map is loaded.
        // TT source is the EFFECTIVE/loaded territory, not the raw client TT: in a synthetic HMS session
        // clientState.TerritoryType is the ORIGIN zone we physically stand in, while the rendered map layout
        // (the lights/VFX we suppress) belongs to zoneLoad.CurrentLoadedZone. Deferred Func — zoneLoad is assigned
        // later in this ctor but only read at command/tick time. Falls back to the real TT when no map is loaded.
        lightsOut = new LightsOutService(relay, framework,
            () => zoneLoad!.IsZoneLoaded ? zoneLoad!.CurrentLoadedZone : clientState.TerritoryType,
            () => zoneLoad!.IsZoneLoaded,   // gate: works on ANY loaded HMS map (city/overworld/dungeon), not just instanced content
            () => !relay.IsSessionActive,   // b221/b241: out-of-session local-cinematic exception (real zone's own layout; b241 dropped the Debug-mode gate)
            log, LocalContentId, s => chat.Print(s));
        // NOTE: puppet POSSESSION (drive an NPC from the DM's MoveController intent while the DM body stays static) is
        // owned by HDM, not HMS. HMS's role is peer sync only: when HDM drives a possessed puppet it fires PuppetMoved
        // each frame, which DisguiseSyncService.OnLocalPuppetMoved reads + broadcasts (transform + resolved timeline)
        // to session peers. No HMS-side possession loop. (The b191 HMS-side PossessionService was rolled back.)
        packetFilter = new PacketFilterService(log, hooks, sigScanner);
        packetFilter.NotifyChat = s => RunOnMainThread(() => chat.Print(s));   // b327/b329: loud heartbeat-pin layout warning (marshaled to main thread)
        opcodeMap = new OpcodeMapService(log);
        sayPassthrough = new SayPassthroughController(chat, log, config, packetFilter, GetGameVersion, RunOnMainThread);
        // Stage 2 (D-16): PlayerSpawn opcode SELF-HEAL. Fires on the network thread when the room pass-through detects the
        // spawn signature on a rotated opcode and re-seeds itself (walk-in instantiation recovers WITHOUT a plugin update).
        // Positive event - inform the user their session self-repaired; no config to change on their side.
        packetFilter.OnSpawnOpcodeRelearned = op => RunOnMainThread(() =>
        {
            log.Information("[HMSync] [RELEARN] PlayerSpawn opcode self-healed to " + op + " (0x" + op.ToString("X3") + ").");
            chat.Print("[HMSync] 已自动恢复：游戏的角色生成数据包发生了变化（可能是游戏更新），HMS 已自行重新识别。" +
                "之后加入的会话成员会正常显示，无需操作。");
        });

        // Stage 2b (D-16): DespawnCharacter opcode SELF-HEAL. Fires on the network thread when the correlation scan (a2==me
        // + a known-spawned leaver, repeated across distinct departures) re-seeds the despawn opcode. Restores phantom
        // cleanup for departed players without a plugin update.
        packetFilter.OnDespawnOpcodeRelearned = op => RunOnMainThread(() =>
        {
            log.Information("[HMSync] [RELEARN] DespawnCharacter opcode self-healed to " + op + " (0x" + op.ToString("X3") + ").");
            chat.Print("[HMSync] 已自动恢复：游戏的角色消失数据包发生了变化（可能是游戏更新），HMS 已自行重新识别。" +
                "离开区域的玩家不会再留下残影，无需操作。");
        });

        // Say filter: supplier returns the set of session-member character names (local + peers), lower-cased. Used to
        // decide whose /say to allow; everyone else's /say is hidden while the filter is enabled (session active + opt-in).
        sayFilter = new SayFilterService(chat, log, () =>
        {
            var names = new System.Collections.Generic.HashSet<string>();
            var lp = objectTable.LocalPlayer;
            if (lp != null) names.Add(lp.Name.TextValue.ToLowerInvariant());
            foreach (var info in stateApply.Peers.Values)
                if (!string.IsNullOrEmpty(info.CharacterName)) names.Add(info.CharacterName.ToLowerInvariant());
            return names;
        },
        // Synthetic distance (yalms) from local player to the named sender's puppet. Same computation as the
        // participants list: distance between local player and the peer's rendered (synthetic-position) object.
        // 0 for the local player (always in range); -1 if the sender isn't a resolvable session peer.
        senderName =>
        {
            var lp = objectTable.LocalPlayer;
            if (lp == null) return -1f;
            if (string.Equals(lp.Name.TextValue, senderName, StringComparison.OrdinalIgnoreCase)) return 0f;
            foreach (var info in stateApply.Peers.Values)
            {
                if (!string.Equals(info.CharacterName, senderName, StringComparison.OrdinalIgnoreCase)) continue;
                if (info.ObjectIndex.HasValue)
                {
                    var obj = objectTable[info.ObjectIndex.Value];
                    if (obj != null) return (lp.Position - obj.Position).Length();
                }
                return -1f;   // known peer but no resolved body → don't cull
            }
            return -1f;
        },
        // b200 chat-name replacement: real name → the chosen Moniker name. Self-aware — if the real name is the local
        // player's, returns our own Moniker (GetLocalName); otherwise the peer's synced LastAppliedMonikerName (the same
        // value HMS pushed to their nameplate). Null when the pref is off, Moniker is absent, the name isn't a session
        // member, or they have no moniker set → the say filter then leaves the real name untouched.
        realName =>
        {
            if (!config.ReplaceChatNames || !moniker.Available || string.IsNullOrEmpty(realName)) return null;
            var lp = objectTable.LocalPlayer;
            if (lp != null && string.Equals(lp.Name.TextValue, realName, StringComparison.OrdinalIgnoreCase))
            {
                var own = moniker.GetLocalName().name;
                return string.IsNullOrEmpty(own) ? null : own;
            }
            foreach (var info in stateApply.Peers.Values)
                if (string.Equals(info.CharacterName, realName, StringComparison.OrdinalIgnoreCase))
                    return string.IsNullOrEmpty(info.LastAppliedMonikerName) ? null : info.LastAppliedMonikerName;
            return null;
        },
        // b200: our own REAL name, so own emote/flat lines (which never carry a PlayerPayload) can be resolved back
        // through the self-aware moniker lookup above.
        () => objectTable.LocalPlayer?.Name.TextValue,
        // b209/b210: per-channel-group restamp gate. Classify the chat kind into one of four buckets and return that
        // bucket's toggle. The master ReplaceChatNames is already enforced inside monikerForRealName (returns null when
        // off), so this only carries the per-bucket preference. b210: /em (CustomEmote/StandardEmote) now rides the
        // map-audibles bucket — from the presentation UX it's identical to /say (both are used in the same in-map RP
        // sequence). Any unlisted player-sender channel (FC, alliance, LS1-8, novice, PvP team) falls to RestampOther.
        kind =>
        {
            switch (kind)
            {
                case Dalamud.Game.Text.XivChatType.Say:
                case Dalamud.Game.Text.XivChatType.Yell:
                case Dalamud.Game.Text.XivChatType.Shout:
                case Dalamud.Game.Text.XivChatType.CustomEmote:
                case Dalamud.Game.Text.XivChatType.StandardEmote:
                    return config.RestampMapAudibles;
                case Dalamud.Game.Text.XivChatType.Party:
                case Dalamud.Game.Text.XivChatType.CrossParty:
                    return config.RestampParty;
                case Dalamud.Game.Text.XivChatType.CrossLinkShell1:
                case Dalamud.Game.Text.XivChatType.CrossLinkShell2:
                case Dalamud.Game.Text.XivChatType.CrossLinkShell3:
                case Dalamud.Game.Text.XivChatType.CrossLinkShell4:
                case Dalamud.Game.Text.XivChatType.CrossLinkShell5:
                case Dalamud.Game.Text.XivChatType.CrossLinkShell6:
                case Dalamud.Game.Text.XivChatType.CrossLinkShell7:
                case Dalamud.Game.Text.XivChatType.CrossLinkShell8:
                    return config.RestampCwls;
                default:
                    return config.RestampOther;
            }
        });
        zoneLoad = new ZoneLoadService(objectTable, log, sigScanner, hooks, framework, dataManager);
        // b195: lobby nameplate sync — carries the local Moniker name to peers on the dedicated 0x54 lane while in the
        // lobby (out of map), where the Cold-lane courier isn't running. Constructed here (after zoneLoad) so its
        // inLoadedMap probe (zoneLoad.IsZoneLoaded) references an assigned field. Off unless config.SyncLobbyNameplates.
        lobbyNameplate = new LobbyNameplateSyncService(relay, stateApply, moniker, config, framework, log,
            LocalContentId, () => zoneLoad.IsZoneLoaded);
        zoneLoad.DebugMode = config.ShowDebugCommands;      // v0.7.259: origin/map-hop notifications only in debug (must be AFTER construction)
        zoneLoad.AutoDropColliders = config.AutoDropColliders;   // b185: auto-drop section colliders on every HMS map load (default ON)
        zoneLoad.MapEffectsEnabled = config.EnableMapEffects;    // CN port: map-effect panel director switch
        mapEffects = new MapEffectService(dataManager, log);
        questSpoof = new QuestSpoofService(sigScanner, hooks, framework, dataManager, log);   // NB-19 read-spoof (hooks created disabled)
        zoneLoad.ArmQuestSpoof = questSpoof.ArmForZone;   // wire the virtual-load-only quest-populace spoof lifecycle
        zoneLoad.DisarmQuestSpoof = questSpoof.Disarm;
        cutscene = new CutsceneStageService(pluginInterface, log, dataManager, zoneLoad);
        dressing = new CutsceneDressingService(log, sigScanner, dataManager, () => zoneLoad.IsZoneLoaded && !zoneLoad.IsTransitioning);
        // b263/b266: the auto-ranked lab dressings join the stage list; TT-backed ones show in the zone tree under their territory, TT-less ones in the Cutscenes chip.
        PublishDressingStages();
        // b272: re-derive the dressings from the installed game once per game version (cached); the shipped data covers the gap.
        dressingIngest = new DressingIngest(log, dataManager, pluginInterface.ConfigDirectory.FullName);
        dressingIngest.Start(GetGameVersion(), OnDressingIngested);
        noclip = new NoclipService(objectTable, framework, log, sigScanner, hooks);
        carpet = new CarpetService(objectTable, framework, log, config);
        movement = new MovementController(objectTable, chat, config, noclip, carpet, zoneLoad, cutscene, dressing, stateApply, PeerName);
        emoteDiag = new EmoteDiagService(objectTable, framework, dataManager, log);
        actorVisibility = new ActorVisibilityService(objectTable, framework, log);
        timeFreeze = new TimeFreezeService(sigScanner, hooks, log);   // S327f: Brio-style time-freeze hook
        weatherCram = new WeatherCramService(sigScanner, hooks, log);   // WEATHER-CRAM b96: Brio-style UpdateEnvironment restamp
        weatherPresets = new WeatherPresetStore(pluginInterface, log);   // WEATHER-CRAM Tier-1 b98: baked EnvState preset library
        keyframeSets = new KeyframeSetStore(pluginInterface, log);       // PATH I b163: durable day-night sky-graft keyframe library
        mapSettings = new MapSettingsService(dataManager, log, timeFreeze, weatherCram, weatherPresets, keyframeSets, sigScanner);   // S326
        mapControl = new MapControlController(objectTable, chat, log, config, relay, zoneLoad, mapSettings, stateCapture, stateApply, npcVisibility);
        mapEffectScene = new MapEffectSceneController(chat, log, config, zoneLoad, mapEffects, mapSettings, mapControl);
        bookmarks = new PhotoBookmarkController(objectTable, clientState, chat, config, relay, zoneLoad, dressing, mapSettings,
            mapControl, mapEffects, mapEffectScene, lightsOut, movement, this);
        mapReveal = new MapRevealService(chat, log, dataManager, framework, zoneLoad, pluginInterface.ConfigDirectory.FullName);
        // b237: disk cache for the lazy per-category LGB track→name parse, so the one-time indexing runs once per build (not per launch).
        mapSettings.InitBgmCache(System.IO.Path.Combine(pluginInterface.ConfigDirectory.FullName, "bgm-track-names.cache"));
        glamourer = new GlamourerIpc(pluginInterface);   // S246: optional Glamourer routing for visibility toggles
        // S248: when Glamourer reports ANY actor's state changed, mark badges dirty. The refresh
        // (main thread) reads the LOCAL player's state - we don't need to match the address here;
        // a cheap re-read on any change keeps the badges correct without per-frame polling.
        glamourer.StateChanged += _ => glamourerBadgesDirty = true;

        // S250: AFK-warning suppressor. Gated on relay.IsConnected so it ONLY acts during an HMS
        // session - never swallows a real player's expel warning in a real dungeon.
        afkSuppressor = new AfkNotificationSuppressor(chat, log, () => relay.IsSessionActive);

        // v0.7.351: deck-floor patcher. Player-position getter reuses MovementController.ReadLivePosition (native GameObject.Position).
        deckFloor = new DeckFloorService(log, () => movement.ReadLivePosition());

        // v0.7.358: keep HMS-applied mounts drawn while gposing (the probe proved state is fine; draw is the issue).
        gposeMountDraw = new GPoseMountDrawService(log, clientState, objectTable,
            () => relay.IsSessionActive, () => stateApply.GetPeerObjectIndices(),
            // v0.7.391: only let the recovery pass un-hide objects HMS itself hid. Blanket-clearing 0x02
            // undid the game's own hide of gpose originals, so original + clone both drew.
            idx => actorVisibility.WasHiddenByUs(idx));
        // v0.7.360: the hide sweep must stand down during gpose - it was hiding the player's gpose COPY
        // (different object index than the live local player) and the mount inherited the hide.
        actorVisibility.IsGPosing = () => clientState.IsGPosing;
        zoneLoad.IsGPosing = () => clientState.IsGPosing;

        // D-16.2/.3: when the packet filter passes a real walk-in's spawn through (inbound), it fires this on the NETWORK
        // thread. QueueImmediateHide only enqueues (thread-safe); ActorVisibility.Update drains it next frame so the
        // newcomer is hidden before the throttled sweep would catch it, avoiding a real-room flash into the virtual
        // scene. If they later join the session, the ContentId-bind → RegisterPeer path reveals + drives them.
        packetFilter.OnRoomActorArrived = eid => actorVisibility.QueueImmediateHide(eid);

        // COSM_1_016: skills. Capture hooks UseAction (original runs first, so the game keeps enforcing cooldowns/
        // restrictions); the sender carries the cast on WARM; the receiver replays it on the peer's puppet via the
        // engine's own ActionEffectHandler.Receive, which cascades animation + VFX + sound for free.
        installedPlugins = new InstalledPluginService(pluginInterface);
        skillSync = new SkillSyncService(log, hooks, () => relay.IsSessionActive);
        skillSync.Init();
        // NB-40: open the game's NATIVE emote path (/wave, emote menu, hotbar) to fire LOCKED emotes in session,
        // the last asymmetry vs `/hms emote`. Two guards let the command reach its executor, then an executor
        // redirect diverts a genuinely-locked in-session play to HMS's own force-play (cosmetics.TryForcePlayLockedEmote) -
        // the identical client-force path `/hms emote <locked>` uses. Session-gated, SelfCall-immune, firewall-covered.
        emoteUnlock = new EmoteUnlockService(log, hooks, () => relay.IsSessionActive, id => cosmetics!.TryForcePlayLockedEmote(id));   // cosmetics 在下一行创建，钩子只在运行时回调
        emoteUnlock.Init();
        cosmetics = new CosmeticsController(objectTable, chat, log, dataManager, config, relay, stateApply, glamourer, emoteUnlock,
            () => glamourerBadgesDirty = true);
        stateCapture.SkillCastSupplier = () => (skillSync.PendingActionId, skillSync.PendingActionType,
                                                skillSync.PendingActionEpoch, skillSync.PendingActionTarget,
                                                skillSync.PendingActionTargetCid);
        // The delegate's signature contains a Character*, so CONSTRUCTING it needs unsafe context here (the bridge
        // method being unsafe isn't sufficient - CS0214 is raised at the conversion site).
        unsafe { stateApply.SkillReplay = SkillReplayBridge; }

        // v0.7.339: click-to-dismount on the mount-status HUD icon (_StatusCustom2). The native click fires a dismount
        // ACTION the filter drops behind the firewall; route the click to HMS's local dismount instead. Only acts while
        // a synthetic session is active AND you're actually mounted - outside a session the native click works normally,
        // so we no-op and let the game handle it.
        mountHudDismount = new MountHudDismountService(addonLifecycle, gameGui, log, () =>
        {
            if (!relay.IsSessionActive) return;         // real play → let the game's own click handle it
            if (cosmetics.CurrentMountId() == 0) return;          // not mounted → nothing to do
            var result = stateApply.MountSelf(0);
            if (result == StateApplyService.MountResult.Dismounted)
            {
                noclip.DisableFlight();
                chat.Print("[HMSync] 已下坐骑。");
            }
        });
        mountHudDismount.Enable();

        relay.OnTransformReceived += stateApply.OnTransformReceived;
        stateApply.OnPeerBound = idx => { actorVisibility.RegisterPeer(idx); zoneLoad.UnhidePreservedObject(idx); disguiseSync.OnPeerBound(idx); };   // S327/v0.7.335: show a puppet the moment it binds, clearing BOTH hide systems; FEAT-R2: apply any cached disguise
        // S328x: Moniker nameplate integration - capture the local chosen name into outgoing transforms, and apply a
        // peer's chosen name to their puppet. Both no-op if Moniker isn't installed (MonikerService.Available == false).
        stateCapture.MonikerNameSupplier = () => moniker.GetLocalName();
        // b292: HOutfits weapon override → Cold lane → peers draw it on our body (StateApplyService.ApplyWeaponOverride).
        hOutfits = new HOutfitsIpc(pluginInterface, log);
        penumbraProbe = new PenumbraStageProbe(pluginInterface, log);
        ex6Redirect = new Ex6ResourceRedirectService(hooks, sigScanner, log,
            isEx6Active: () => pendingEx6Load || EarlyAccessEx6.IsEx6StageBg(zoneLoad.ActiveStageBg),
            redirectBgCommon: () => config.Ex6RedirectBgCommon,
            gameFileExists: dataManager.FileExists,
            lgbRowExists: Ex6LgbRowExists);
        stateCapture.WeaponOverrideSupplier = () => hOutfits.GetWeaponOverride();
        stateApply.ApplyMonikerName = (idx, name, hideFc, hideName, hideTitle, hideStatus, redraw) => moniker.ApplyName(idx, name, hideFc, hideName, hideTitle, hideStatus, redraw);
        moniker.LocalPlayerIndex = () => { var lp = objectTable.LocalPlayer; return lp != null ? (int)lp.ObjectIndex : -1; };
        relay.OnPeerJoined += OnPeerJoined;
        relay.OnPeerLeft += OnPeerLeft;
        relay.OnHostTransfer += OnHostTransfer;
        relay.OnRoomJoined += OnRoomJoined;
        relay.WireDumpEmit = s => chat.Print(s);   // S331: route /hms wiredump output to chat
        relay.OnZoneLoadReceived += OnZoneLoadReceived;
        relay.OnSessionEnded += OnSessionEnded;
        relay.OnDisconnected += OnDisconnected;
        relay.OnError += OnRelayError;
        relay.OnRateLimited += OnRelayRateLimited;   // v0.7.464: soft throttle - advisory banner, no teardown

        packetFilter.Initialize();
        sayFilter.Initialize();
        zoneLoad.Initialize();
        questSpoof.Initialize();   // NB-19 Phase 1: create the three quest-read hooks (disabled until a policy arms or /hms questprobe)
        noclip.Initialize();
        carpet.Initialize();
        afkSuppressor.Initialize();

        // Route status messages (e.g. flight) to chat - same surface as the /hms commands.
        noclip.StatusReport = msg => chat.Print(msg);
        carpet.StatusReport = msg => chat.Print(msg);
        zoneLoad.StatusReport = msg => chat.Print(msg);
        stateApply.Notify = msg => chat.Print(msg);
        // S326: peers apply the host's map-state from the host's stream (framework thread; StateApplyService bounces it).
        stateApply.ApplyMapState = td => mapControl.ApplyHostState(td);
        // S291: once the deferred home-restore settles the actor at home, drop the packet filter. Held up
        // through the entire reload+restore so the server can't snap us back to the stale foreign-zone
        // position (the air-stop fling). This is the Hyperborea firewall-after-revert ordering, adapted
        // to our async (deferred-restore) revert.
        zoneLoad.OnHomeRestoreComplete = () =>
        {
            // v0.7.419 - POSTURE SANITISE AFTER SETTLE. Force-clear any posture the reload
            // rebuilt from the client's internal cache.
            // v0.7.449 - only evict the base lane (idle stomp) when the ORIGIN was a genuine seated/emote
            // posture (the cache-rebuild case that needs it). If the origin was merely STANDING (e.g. a
            // folded-arms cpose), the forced clear still resets mode/emote/draw-offset but SKIPS the idle
            // stomp that would otherwise flicker the cpose off-and-on for one cycle on exit.
            bool originWasPosture = originMode == CharacterModes.InPositionLoop
                                 || originMode == CharacterModes.EmoteLoop;
            SanitiseLocalPosture("post-settle", force: true, evictBaseLane: originWasPosture);

            if (packetFilter.IsActive)
            {
                packetFilter.Disable();
                chat.Print("[HMSync] 封包过滤已关闭。");
            }

            // v0.7.419 - SERVER-ACKNOWLEDGED STANDUP. The filter prevented us from telling the
            // server we stood up. After the filter drops, re-enter the origin posture and execute
            // the sit toggle so the server processes the mode transition. See ServerAckStandup().
            if (originWasPosture)
                ServerAckStandup();

            // v0.7.419 - re-clear peers after the reload rebuilt them from cached HMS state.
            // Stop() ran before the reload but the reload overwrites it. Do a second pass now
            // that the actors are settled. The server's natural update cadence will repaint
            // peers with their real state once both filters are down.
            stateApply.SanitisePeerPostures();

            // v0.7.328: write each preserved peer's captured origin position back onto its frozen actor, undoing the
            // synthetic-coord freeze (the "peer stuck at ~75u / OOB on return" bug). The actor is a continuously-present
            // real player pinned at origin by the firewall, so its true position is the session-start spot we captured.
            // Re-assert for a short window since a stray late settle-write could re-touch it right after the reload.
            if (retPeerOrigins.Count > 0)
            {
                foreach (var (idx, pos, rot) in retPeerOrigins) stateApply.WritePeerPosition(idx, pos, rot);
                retOriginFrames = 120;   // ~2s of re-assert
            }

            // b212: NOW that the reload has settled, re-revert the peer disguises. The pre-clear revert in DoLeaveInternal
            // fired BEFORE the reload; the reload rebuilt each peer's real body and HDM re-asserted the disguise on the
            // rebuild — this is the disguise analogue of SanitisePeerPostures's post-settle pass above. Reproduces the
            // manual-HDM-revert-tap timing so the base model sticks with no user action. Re-asserted over the window below.
            if (retDisguisedIndices.Count > 0)
            {
                disguiseSync.ReRevertDisguises(retDisguisedIndices);
                if (retOriginFrames <= 0) retOriginFrames = 120;   // arm the window even when no origins needed re-asserting
            }
        };
        // Movement hooks stay inert during any zone load/revert (teardown window where zone
        // objects may be half-destroyed).
        noclip.TransitionGuard = () => zoneLoad.IsTransitioning;
        mapEffects.StageBgOf = terr => zoneLoad.IsZoneLoaded && terr == zoneLoad.CurrentLoadedZone ? zoneLoad.ActiveStageBg : null;
        noclip.SpeedMultiplier = () => config.NoclipSpeedMultiplier;
        noclip.BoostAllowed = () => zoneLoad.IsZoneLoaded && packetFilter.IsActive;
        carpet.TransitionGuard = () => zoneLoad.IsTransitioning;
        // S320: carpet is map-specific and must not carry across a zone load (you'd glide flat off the
        // first staircase on arrival). Turn it OFF + notify on ANY zone change - HMS-driven (/hms load)
        // or external (normal teleport / zone line). /hms stop|leave is handled in DoLeaveInternal.
        zoneLoad.ZoneWillChange += carpet.Disable;
        zoneLoad.ZoneWillChange += lightsOut.ClearForZoneChange;   // b213: lights-out/VFX toggles never carry across a map load/change/cutscene
        zoneLoad.ZoneWillChange += dressing.OnZoneWillChange;      // b260: tear the dressing down BEFORE the scene unloads; promote an armed one

        // S240: single consolidated window (Session + Zones tabs). Zone directory
        // wiring moves onto the unified UI; reuses the proven DoLoad path, greys out
        // Load unless hosting.
        ui = new HMSyncUI(config, relay, log, dataManager, gameGui, textureProvider)
        {
            OnLoadZone = id => RunOnMainThread(() => DoLoad(id)),
            OnQuickLoad = id => RunOnMainThread(() => DoQuickLoad(id)),
            OnLoadCutscene = idx => RunOnMainThread(() =>
            {
                if (idx < 0 || idx >= cutscene.Stages.Count) return;
                var stage = cutscene.Stages[idx];
                if (TryReuseLoadedEx6Stage(stage)) return;   // 同一张 8.0 地图不重建场景（重建会在 CreateScene 内崩溃）
                if (!CheckEarlyAccessLoad(stage)) return;     // 8.0 抢先地图：资源未就绪时拦截，不进黑屏
                if (!relay.IsSessionActive) DoStartSolo();    // solo-if-idle, mirrors DoQuickLoad
                if (relay.IsSessionActive) StartStageLoad(stage);
            }),
            CutsceneEntries = cutscene.Stages.Select((st, i) => new HMSyncUI.CutsceneEntry
            {
                Name = SceneNames.Stage(st), NameEn = st.Name, Region = st.Expansion, Quest = SceneNames.Quest(st.Quest), Code = st.Code, Bg = st.Key, Id = st.TerritoryId, Index = i, Lab = st.Lab && !DressingIngest.LabNames.ContainsKey(st.DressingRow), Dressed = st.DressingRow != 0, SetPiece = st.SetPiece, EarlyAccess = st.EarlyAccess   // b260: Key = bg#row for dressed variants (distinct favourites); b263 Lab; b266 Dressed; b287 a named lab row displays like curated; b287 SetPiece subsection
            }).ToList(),
            // v0.7.371: Modules panel. Aliases cover the internal-vs-display name gap (HMS itself ships as "HM-Sync"),
            // so a module isn't silently reported missing just because its manifest name differs from the label.
            // HDM ships as internal name "HDM" (renamed from "HGuise" at 0.8.54); keep the old name as an alias so a
            // peer on a pre-rename build still resolves. Moniker keeps its own alias set.
            ModulePresent = n => n == "Moniker"
                ? installedPlugins.IsPresent("Moniker", "HMoniker", "HM-Moniker")
                : n == "HDM"
                    ? installedPlugins.IsPresent("HDM", "HGuise")
                    : installedPlugins.IsPresent(n, "H" + n, "HM-" + n),
            ModuleCanOpen = n => n == "Moniker"
                ? installedPlugins.CanOpen("Moniker", "HMoniker", "HM-Moniker")
                : n == "HDM"
                    ? installedPlugins.CanOpen("HDM", "HGuise")
                    : installedPlugins.CanOpen(n, "H" + n, "HM-" + n),
            OpenModule = n => { if (n == "Moniker") installedPlugins.Open("Moniker", "HMoniker", "HM-Moniker");
                                else if (n == "HDM") installedPlugins.Open("HDM", "HGuise");
                                else installedPlugins.Open(n, "H" + n, "HM-" + n); },
            CanLoad = () => relay.HasMapAuthority,
            RunCommand = (sub, arg) => RunCommandFromUI(sub, arg),
            CanUseEmote = cosmetics.CanUseEmote,   // S322: lets the Emotes tab grey locked rows out of session
            CanUseMinion = cosmetics.CanUseMinion, // S322: same for the Minions tab
            CanUseOrnament = cosmetics.CanUseOrnament, // S322k: same for the Accessories tab
            CanUseMount = cosmetics.CanUseMount,    // S323c: same for the Mounts tab
            Carpet = carpet,   // S315: Carpet tab binds live to the service
            Ex6Redirect = ex6Redirect,   // 8.0 抢先页：内置挂载器状态
            ReloadEx6Assets = ReloadEx6Assets,
            AutoDetectEx6Assets = AutoDetectEx6Assets,
            CurrentStageBg = () => zoneLoad.IsZoneLoaded ? zoneLoad.ActiveStageBg : null,   // 8.0 地图的天气选单按舞台取原生天气
            MapSettings = mapSettings,   // S326: Map Settings tab reads legal weather / BGM names per territory
            CurrentLoadedZone = () => zoneLoad.CurrentLoadedZone,   // S326d: live-vs-prep mode discrimination
            CurrentRealTerritory = () => clientState.TerritoryType,   // b220: out-of-session weather presets act on the REAL zone we stand in
            CurrentStageName = () => zoneLoad.ActiveStageBg != null ? cutscene.GetStageName(zoneLoad.ActiveStageBg) : null,   // v0.7.340: cutscene name for the Zone: header
            CurrentStageTag = () => zoneLoad.ActiveStageBg != null ? StageTagFromBg(zoneLoad.ActiveStageBg) : null,   // NB-37: cutscene's OWN tag (e3e4) for the Zone: header paren, not the donor territory id
            MovementResearchAllowed = () => movement.CanMove, // v0.7.445: stricter gate for fly/noclip (teleport)
            PacketFilterActive = () => packetFilter.IsActive,       // S326e/f: packet-filter status (now a status dot)
            DebugMode = () => config.ShowDebugCommands,
            SetDebugMode = v => { config.ShowDebugCommands = v; config.Save(); detector.DebugTrace = v; stateApply.DebugTrace = v; zoneLoad.DebugMode = v; },
            ConnectedRelay = () => relay.IsConnected,                              // S328am: service-picker live indicator
            RelayKeyStatusGet = () => relayHealth.KeyStatus,                       // v0.7.317: key-status dot (grey/green/amber/red)
            ConfirmRelayKey = () =>                                                // verify the key via the relay's real WS handshake (101 = accepted)
            {
                var svcs = config.RelayServices; int s = config.SelectedRelayService;
                if (s >= 0 && s < svcs.Count) _ = relayHealth.CheckKey(svcs[s].Key ?? "");
            },
            ResetRelayKeyEdit = () => relayHealth.ResetKeyStatus(),                // re-open editing → clear the status
            RelayLightFn = () => relayHealth.Light,                                // relay reachability traffic-light
            ActiveRelayUrl = () => relay.IsConnected ? relay.ConnectedUrl : "",    // active endpoint (only when connected)
            SayOpcodeState = () => (config.SayOutboundOpcode, config.SayInboundOpcode, config.SayOpcodesVerified, config.SayOpcodesGameVersion),
            SetSayOpcodes = (o, i) => { config.SayOutboundOpcode = o; config.SayInboundOpcode = i; config.Save(); },
            VerifySayOpcodes = () => sayPassthrough.VerifyManually(),
            RelearnSayOpcodes = () => sayPassthrough.StartRelearn(),
            SayDriftBanner = () => sayPassthrough.DriftBanner,
            DismissSayDriftBanner = () => sayPassthrough.DismissDriftBanner(),
            MonikerAvailable = () => moniker.Available,
            HdmAvailable = () => hdm.Available,
            AccentChanged = () => hmsProvider.NotifyAccentChanged(),   // push HMSync.AccentChanged on accent commit (drops the consumer's poll lag)
            // S327x: packet inspector (Packets tab) wiring.
            CaptureActive = () => packetFilter.CaptureInbound,
            SetCapture = filterCsv => RunOnMainThread(() => DoPktCap(filterCsv ?? "")),
            StopCapture = () => RunOnMainThread(() => { if (packetFilter.CaptureInbound) DoPktCap(null); }),
            ClearCapture = () => packetFilter.ClearCapture(),
            SnapshotCapture = () => packetFilter.SnapshotCapture(),
            OpcodeName = op => opcodeMap.InboundName(op),
            OpcodeMapStatus = () => opcodeMap.StatusLine(),
            LocalEntityId = () => objectTable.LocalPlayer?.EntityId ?? 0u,
            EntityName = eid => objectTable.SearchByEntityId(eid)?.Name.TextValue ?? "",
            FlyActive = () => noclip.FlightActive,                  // S326m: folded movement toggle states
            NoclipActive = () => noclip.NoclipActive,
            CarpetActive = () => carpet.On,
            HereCoords = () => movement.ReadHereCoords(),                    // S326m: spawn management
            LivePosition = () => movement.ReadLivePosition(),
            OnTeleport = pos => RunOnMainThread(() => movement.Teleport(pos)),
            OnTeleportForward = units => RunOnMainThread(() => movement.TeleportForward(units)),
            OnReturnToSpawn = () => RunOnMainThread(movement.ReturnToSpawn),
            CaptureSpawnFor = terr => movement.CaptureSpawn(terr),
            // CN port: map-effect panel
            GetMapEffectSlots = terr => mapEffects.GetZoneSlots(terr),
            GetZoneAreas = terr => mapEffects.GetZoneAreas(terr),
            ApplyMapEffectTimeline = (slot, state, tl) => RunOnMainThread(() => mapEffectScene.ApplyEffect(slot, state, tl)),
            SetMapEffectObjectsHidden = (terr, hide) => RunOnMainThread(() => mapEffectScene.SetObjectsHidden(terr, hide)),
            MapEffectObjectsHiddenCount = () => mapEffectScene.HiddenObjectCount,
            GetSceneLayers = terr => mapEffects.GetSceneLayers(terr),
            GetZoneWeathers = terr => mapEffects.GetZoneWeathers(terr),
            GetLayoutKeys = terr => mapEffects.GetLayoutKeys(terr),
            CurrentLayoutKey = () => zoneLoad.CurrentLoadedZone == lastKeyZone ? LastLayoutKey : 0,
            LoadGeneration = () => zoneLoad.LoadGeneration,
            InSwapStage = () => zoneLoad.ActiveStageBg != null,
            CurrentMapKey = () => !zoneLoad.IsZoneLoaded ? null
                : zoneLoad.ActiveStageBg ?? zoneLoad.CurrentLoadedZone.ToString(),
            LoadLayoutKey = (terr, key) => RunOnMainThread(() => LoadWithLayoutKey(terr, key)),
            // 与原生/显示一致：外来预设或嫁接生效时引擎字节仍是本图原生值，用 GetDisplayWeather 才能让环境天气按钮正确高亮。
            ActiveWeather = () => mapSettings.GetDisplayWeather(),
            ApplyEnvWeather = id => RunOnMainThread(() => mapControl.PickEnvWeather(id)),
            ApplyWeather = cmd => RunOnMainThread(() => mapControl.ApplyWeather(cmd)),
            GetBuiltinPresets = terr => mapEffects.GetBuiltinPresets(terr),
            SetSceneLayerHidden = (layer, hide) => RunOnMainThread(() => zoneLoad.ApplyIdSet(layer.InstanceIds, hide, "LAYER " + layer.Name)),
            EnsureMapEffectSnapshot = terr => mapEffects.EnsureInitialSnapshot(terr),
            HasMapEffectSnapshot = terr => mapEffects.HasSnapshot(terr) || mapEffects.GetOpeningStates(terr).Count > 0,
            ResetMapEffects = terr => RunOnMainThread(() =>
            {
                var n = mapEffects.ResetToInitial(terr);
                chat.Print("[HMSync] 已复位 " + n + " 个机关。");
            }),
            GetZoneFestivals = terr => mapEffects.GetZoneFestivals(terr),
            GetActiveFestivals = () => mapEffects.GetActiveFestivals(),
            SetFestivals = list => RunOnMainThread(() => mapEffects.SetFestivals(list)),
            SavePhasePreset = (terr, name, layers) => RunOnMainThread(() => mapEffectScene.SavePhasePreset(terr, name, layers)),
            ApplyPhasePreset = preset => RunOnMainThread(() => mapEffectScene.ApplyPhasePreset(preset)),
            DeletePhasePreset = (terr, preset) =>
            {
                if (config.MapPhasePresets.TryGetValue(terr, out var l)) { l.Remove(preset); config.Save(); }
            },
            MapEffectState = slot => mapEffects.GetCurrentState(slot),
            MapEffectDirectorReady = () => mapEffects.DirectorReady,
            ApplyMapEffect = (slot, state) => RunOnMainThread(() => mapEffectScene.ApplyEffect(slot, state)),
            SetMapEffectsEnabled = on => { config.EnableMapEffects = on; zoneLoad.MapEffectsEnabled = on; config.Save(); },
            RevertSpawnFor = terr => movement.RevertSpawn(terr),
            HasUserSpawn = terr => movement.HasUserSpawn(terr),   // v0.7.230：过场舞台按 bg 查，见 MovementController
            BgmNowPlaying = () => mapControl.BgmNowPlaying(),
            // S327g: the SINGLE host time-set path (drag / Freeze / reset). Silent; config is saved after a short delay.
            SetHostTime = (h, m, forced) => mapControl.SetHostTime(h, m, forced),
            // 拍照收藏夹：抓取在 UI 绘制期间同步执行（主线程）；载入要触发场景加载，排到主线程队列。
            CapturePhotoBookmark = req => bookmarks.Capture(req),
            LoadPhotoBookmark = bm => RunOnMainThread(() => bookmarks.Load(bm)),
            EmotePlaying = () => cosmetics.IsEmotePlaying(),                  // S326p: dynamic action-button states
            MinionOut = () => cosmetics.CurrentMinionId() != 0,
            OrnamentOut = () => cosmetics.CurrentOrnamentId() != 0,
            MountOut = () => cosmetics.CurrentMountId() != 0,
            SessionParticipants = BuildParticipantList,             // S326f: Wholist-style participant table
            SummonPeer = peerId => DoSummonPeer(peerId),            // S326f: host summons a peer to their position
            KickPeer = peerId => DoKickPeer(peerId),                // S326f: host removes a peer from the room
            TransferHost = peerId => DoTransferHost(peerId),        // S326h: host hands the session to a peer
            TeleportToPeer = peerId => RunOnMainThread(() => movement.TeleportToPeer(peerId)),  // local self-move to a peer's spot
            // NB-20: granular NPC hide (dot-lens picker). Enumeration runs during UI Draw (main thread) so direct object
            // access is safe; toggle/restore route through the main thread + host-authoritative push.
            EnumerateNpcDots = mapControl.BuildNpcDots,
            ToggleNpcHide = id => RunOnMainThread(() => mapControl.ToggleHiddenNpc(id)),
            RestoreNpcHides = () => RunOnMainThread(() => mapControl.RestoreHiddenNpcs()),
            HiddenNpcCount = () => config.MapHiddenNpcDataIds.Count,
            CanEditNpcHides = () => relay.HasMapAuthority && zoneLoad.IsZoneLoaded,
            StageLightsActive = () => lightsOut.StageLightsSuppressed,   // b213: Map-control "Toggle ambient lights" checkbox mirror
            VfxHidden = () => lightsOut.VfxSuppressed,                    // b213: Map-control "Hide VFX" checkbox mirror
        };
        mapEffectScene.HideOpeningLayers = ui.HideOpeningLayers;   // 堆叠阶段场地的开场图层由界面隐藏
        // NB-33: the Cutscenes chip snapshots CutsceneEntries once (in the initializer above). The venue
        // auto-detection runs on a background thread and finishes seconds later, so rebuild that snapshot on
        // its completion signal (marshalled to the framework thread) - otherwise detected venues never show.
        cutscene.StagesChanged += () => RunOnMainThread(() =>
        {
            ui.CutsceneEntries = cutscene.Stages.Select((st, i) => new HMSyncUI.CutsceneEntry
            {
                Name = SceneNames.Stage(st), NameEn = st.Name, Region = st.Expansion, Quest = SceneNames.Quest(st.Quest), Code = st.Code, Bg = st.Key, Id = st.TerritoryId, Index = i, Lab = st.Lab && !DressingIngest.LabNames.ContainsKey(st.DressingRow), Dressed = st.DressingRow != 0, SetPiece = st.SetPiece, EarlyAccess = st.EarlyAccess   // b260: Key (see above); b263 Lab; b266 Dressed; b287 named lab row + SetPiece
            }).ToList();
            log.Information("[HMSync] Cutscene chip refreshed: " + ui.CutsceneEntries.Count + " venue(s)");
        });

        pluginInterface.UiBuilder.Draw += ui.Draw;
        pluginInterface.UiBuilder.Draw += ui.DrawNpcPickerOverlay;  // NB-20: NPC dot-lens picker (renders over the world)
        pluginInterface.UiBuilder.Draw += ui.DrawCarpetOverlay;   // S316: rings render even when window closed
        pluginInterface.UiBuilder.Draw += ui.DrawCarpetBar;       // v0.7.252: the tear-off carpet control bar
        pluginInterface.UiBuilder.Draw += ui.DrawFaceControlBar;  // dynamic face control tear-off
        pluginInterface.UiBuilder.Draw += ui.DrawMovementBar;      // v0.7.465: movement strip tear-off
        pluginInterface.UiBuilder.Draw += ui.DrawAppearanceBar;    // v0.7.465: appearance strip tear-off
        pluginInterface.UiBuilder.Draw += ui.DrawWeatherPresetsWindow;  // b226: torn-off "Extra presets" weather window
        pluginInterface.UiBuilder.Draw += ui.DrawBgmPickerWindow;       // b238: pop-out BGM picker with category chips
        pluginInterface.UiBuilder.OpenMainUi += ui.OpenMain;       // installer "Open" button → window on Session tab
        pluginInterface.UiBuilder.OpenConfigUi += ui.OpenConfig;   // installer "Settings" button → window on Config tab

        // b225: optional server-info-bar (DTR) weather readout, like Weatherman's "clear skies" entry. Off by default;
        // the Config tab toggle flips config.ShowWeatherDtr and calls Reload() to create/remove the entry. Text tracks
        // the currently displayed weather (real zone out of session, authored/synced value in a session); clicking it
        // opens HMS's Map Control tab. Driven by weatherDtr.Tick() from OnFrameworkUpdate (framework thread).
        weatherDtr = new WeatherDtrService(dtrBar, mapSettings, () => config.ShowWeatherDtr, () => ui.OpenWeatherPresets(), log);
        ui.ReloadWeatherDtr = () => weatherDtr.Reload();   // Config-tab toggle hook

        // b240: the music twin - the current BGM track in the DTR bar; clicking it opens the pop-out BGM picker.
        trackDtr = new TrackDtrService(dtrBar, mapSettings, () => config.ShowTrackDtr, () => ui.OpenBgmPickerAuto(), log);
        ui.ReloadTrackDtr = () => trackDtr.Reload();   // Config-tab toggle hook

        framework.Update += OnFrameworkUpdate;
        ReloadEx6Assets();   // 启动时后台扫描 8.0 资产目录；钩子在扫描完成后的框架帧里启用
        var legacyMusicCache = System.IO.Path.Combine(pluginInterface.ConfigDirectory.FullName, "ex6-music");   // 1.4.0.0 的曲子缓存，已并入 ex6-cache
        if (System.IO.Directory.Exists(legacyMusicCache))
            System.Threading.Tasks.Task.Run(() => { try { System.IO.Directory.Delete(legacyMusicCache, true); } catch { /* 游戏可能还开着旧文件，下次再删 */ } });

        // v0.7.448: if a prior session crashed with maps still auto-revealed, a pending-restore file exists.
        // Replay those restores once the discovery manager is live (deferred poll), then delete the file.
        mapReveal.ArmCrashRecovery();

#if HMS_TESTING
        // NB-11 / NB-22: TESTING-BUILD ONLY. The testing build registers ONLY "/hmst" (hms + t for testing) and NOT
        // "/hms". This lets a testing build run side-by-side with a prod install with no command collision AND —
        // the point of NB-22 — means typing "/hms" during testing always reaches the PROD plugin, never the testing
        // one by accident. OnCommand dispatches on args and ignores the command name, so every subcommand works
        // identically via /hmst. Gated on HMS_TESTING; the prod build (no symbol) registers the real "/hms" in the
        // #else branch. Do NOT promote the HMS_TESTING DefineConstants line.
        commands.AddHandler("/hmst", new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 HMapSync-CN 窗口（测试版）。",
            ShowInHelp = true,
        });
#else
        commands.AddHandler("/hms", new CommandInfo(OnCommand)
        {
            HelpMessage = "打开 HMapSync-CN 窗口。",
            ShowInHelp = true,
        });
#endif

        var asmVer = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        log.Information("[HMSync] Plugin loaded v" + (asmVer != null ? asmVer.ToString(3) : "?"));

        // F3: best-effort once-per-session refresh of the packet-inspector opcode-name map from GitHub. Non-blocking;
        // falls back to the bundled map if GitHub is unreachable. Labels only - cannot affect the firewall.
        opcodeMap.StartRefresh(GetGameVersion());
    }

    // Teleport hold - a one-shot SetPosition gets re-grounded/reverted by the engine each tick (which is why noclip
    // writes every frame), so we force the target for a few frames to make it stick.
    private int retOriginFrames;   // v0.7.328: post-return re-assert window for restoring peer origin positions
    private System.Collections.Generic.List<(ushort idx, System.Numerics.Vector3 pos, float? rot)> retPeerOrigins = new();
    private System.Collections.Generic.List<int> retDisguisedIndices = new();   // b212: peer bodies to re-revert after the return settles (the reload re-asserts HDM disguises)

    // v0.7.419 - origin posture state, captured at engage BEFORE SanitiseLocalPosture clears it.
    // Used in post-settle to execute a server-acknowledged standup if the server still thinks we're
    // in a posture. The server is the mode authority; the filter prevented us from telling it we stood.
    private CharacterModes originMode;
    private byte originModeParam;
    private ushort originEmoteId;   // v0.7.420: which emote to re-execute for origin restore
    // Dynamic face control auto-clear-on-move: anchor the player pose when a gaze is set; clear if they move/turn.
    private System.Numerics.Vector3 faceGazeAnchorPos;
    private float faceGazeAnchorRot;
    private bool faceGazeHasAnchor;
    private static float NormalizeAngle(float a)
    {
        while (a > MathF.PI) a -= MathF.PI * 2f;
        while (a < -MathF.PI) a += MathF.PI * 2f;
        return a;
    }

    private void OnFrameworkUpdate(IFramework fw)
    {
        // b329: cache the live position for the heartbeat layout check (send path never reads game state itself).
        if (packetFilter.IsActive) packetFilter.UpdatePlayerPose(objectTable.LocalPlayer?.Position);
        mapSettings.NoteFrame();   // b312: music-browser stall instrument (heartbeat; logs only a stall while the browser is in use)
        while (mainThreadQueue.TryDequeue(out var action))
        {
            try { action(); }
            catch (Exception ex) { log.Error("[HMSync] Main thread error: " + ex.Message); }
        }

        // Apply an in-progress teleport for a few frames so the engine's re-grounding doesn't revert it.
        movement.Tick();

        dressing.Tick();   // b260: land the cutscene dressing once the map settles; ready-gates spawned models
        mapEffectScene.Tick();
        TickKeyedLoad();
        bookmarks.Tick();   // 拍照收藏：跨场景载入时，等加载稳定后还原机位/天气/时间/机关

        // b195: drive lobby nameplate sync (broadcast our Moniker name + apply peers' names while out of a map). Self-
        // gating: no-op unless config.SyncLobbyNameplates && connected && room-joined && NOT in a loaded map.
        lobbyNameplate.Tick();
        lightsOut.Tick();   // Q-0010: hold the dungeon light/flame suppression against re-streaming; idle no-op unless active
        weatherDtr.Tick();  // b225: refresh the server-info-bar weather readout (change-gated; idle no-op unless enabled)
        trackDtr.Tick();    // b240: refresh the server-info-bar music readout (change-gated; idle no-op unless enabled)
        ReapTimedOutPeers(); // b248: drop peers whose heartbeat went silent (silent DC the relay never announced); self-throttled

        // b140 Path I: hold the donor-bank handle swap in EnvSpace+0x90 against any per-frame zone reassert (no-op unless
        // a wxcyclecram is active). Runs before the zone-change clear below so a real hop still tears it down cleanly.
        weatherCram.TickCycleCram();
        // b149 Path I: hold the swapped sky cubemap in EnvLocation+0x98/+0xA8 against any zone re-pin (no-op unless a
        // wxskyswap is active). Same lifetime discipline as the cram: torn down on the native zone change below.
        weatherCram.TickSkySwap();
        weatherCram.TickAmbientSwap();   // b152: hold the swapped ambient set in EnvLocation+0x90/+0xA0 (no-op unless active)
        weatherCram.TickStarForce();     // b155: hold the forced StarRenderer intensity params (no-op unless active)
        mapSettings.TickNativeSkyVerify(); // b173: deferred black-sky check after a native weather pick (no-op unless armed)

        // WEATHER-CRAM safety disarm (b105): a foreign restamp is a per-frame override that must not bleed across a REAL
        // zone change (aetheryte/gate/death) — HMS's own DoLoad already clears it on virtual hops, but a native zone
        // change has no such seam, so a stuck dark donor sky would ride into the new map. Poll clientState.TerritoryType
        // and drop any active replay the moment the real zone changes. Cram is never auto-armed on load (manual/chip
        // only), so clearing here can only prevent a stale override, never cancel an intended one.
        // b295: undo weather overrides at the START of a real zone change (loading screen), while the old scene and the
        // baseline recorded in it are still valid. The territory poll below only sees the change after the new scene exists.
        unsafe
        {
            var cond = FFXIVClientStructs.FFXIV.Client.Game.Conditions.Instance();
            bool between = cond != null && cond->BetweenAreas;
            if (between && !wasBetweenAreas) mapSettings.TeardownWeatherForZoneChange();
            wasBetweenAreas = between;
        }
        {
            uint ttNow = clientState.TerritoryType;
            if (ttNow != lastCramTerritory)
            {
                lastCramTerritory = ttNow;
                if (weatherCram.ReplayActive) { weatherCram.SetReplay(false); log.Information("[HMSync] [WXCRAM] auto-cleared restamp on zone change → " + ttNow); }
                // b140: a real zone change frees the old EnvScene/EnvSpaces — our swapped handle pointer would dangle.
                // Tear the cycle cram down on any native hop (the swapped slot belongs to the departing zone's graph).
                if (weatherCram.CycleActive) { weatherCram.StopCycleCram(); log.Information("[HMSync] [WXCYCLE] auto-cleared handle swap on zone change → " + ttNow); }
                // b149: the swapped sky cubemap belongs to the departing zone's EnvLocation graph — restore before the hop.
                if (weatherCram.SkyActive) { weatherCram.RestoreSkyCubemap(); log.Information("[HMSync] [WXSKY] auto-cleared cubemap swap on zone change → " + ttNow); }
                // b152: same for the swapped ambient set.
                if (weatherCram.AmbientActive) { weatherCram.RestoreAmbientSet(); log.Information("[HMSync] [WXSKY] auto-cleared ambient swap on zone change → " + ttNow); }
                // b155: the forced StarRenderer params belong to the departing scene — restore on the hop.
                if (weatherCram.StarForceActive) { weatherCram.StopStarForce(); log.Information("[HMSync] [WXSTAR] auto-cleared star-force on zone change → " + ttNow); }
                // b162: the keyframe graft restamps the departing zone's EnvState — drop it on the hop like the siblings
                // above. KEEPS the captured set (the donor→target travel flow needs it to survive); only the graft stops.
                if (mapSettings.StopKfGraftForZoneChange()) log.Information("[HMSync] [WXKF] auto-cleared keyframe graft on zone change → " + ttNow);
                // b166: the whole-city tour must stay in the donor zone (it walks that bank's weathers). A native hop
                // aborts it — the swept-so-far sets are already persisted, so cancelling just stops mid-list cleanly.
                if (mapSettings.KeyframeTourActive) log.Information("[HMSync] [WXKFTOUR] " + mapSettings.CancelKeyframeTour() + " (zone change → " + ttNow + ")");
            }
        }

        // WEATHER session-end sanitise (b113): the zone-change poll above only drops a CRAM override, never a NATIVE
        // ActiveWeather write (setweather/wxnative/wxtrans) — which is what left a forced sky bleeding into the apartment
        // past session end. On the logged-in→out transition, sanitise fully (disarm cram + reset ActiveWeather to a
        // natural weather). IsLoggedIn is a stable bool across Dalamud versions, so we poll it rather than binding the
        // version-variant Logout event.
        {
            bool loggedIn = clientState.IsLoggedIn;
            if (wasLoggedIn && !loggedIn)
            {
                mapSettings.SanitiseWeather();
                // b162: SanitiseWeather reverts ActiveWeather + cram but NOT the keyframe graft — which was persisting
                // across logout/login (the reported "wxkfclear persists between sessions" bug). Fully reset it here.
                mapSettings.ResetKeyframeGraftForSession();
                log.Information("[HMSync] weather sanitised on logout.");
                // NOTE (b201): no HDM own-body sanitise on the LOGOUT edge — it isn't needed. A true logout DESTROYS the
                // local GameObject; relog recreates it fresh, so the game resets Scale + DrawOffset on its own (they can't
                // survive an object that no longer exists). The real leak is the session-STOP edge (DoLeaveInternal),
                // where the object is NOT destroyed — only its draw object is rebuilt by a zone reload while the logical
                // GameObject's Scale/DrawOffset persist. That edge is sanitised in DoLeaveInternal below.
                // (HDM independently keeps its own OnLogout revert; nothing here relies on it.)
            }
            wasLoggedIn = loggedIn;
        }

        actorVisibility.Update();
        npcVisibility.Update();   // S328aa: persistent NPC re-scan (NPCs stream in by proximity like furniture)

        // v0.7.352: apply/clear baked collision patches for the active cutscene stage (o1e1 observation deck, etc.).
        // Idempotent - creates the colliders once when the stage becomes active, drops them when it changes to null or
        // another stage. Only while a session's virtual map is active (patches are a synthetic-scene edit).
        deckFloor.EnsureStagePatches(relay.IsSessionActive ? zoneLoad.ActiveStageBg : null);

        gposeMountDraw.Update();    // v0.7.358: keep HMS mounts drawn while gposing

        // v0.7.328: re-assert restored peer origin positions for a brief window after return, in case a late settle
        // write re-touches the actor right after the reload. Self-limiting; only runs when armed on return.
        if (retOriginFrames > 0)
        {
            retOriginFrames--;
            if (retOriginFrames % 15 == 0)
            {
                foreach (var (idx, pos, rot) in retPeerOrigins) stateApply.WritePeerPosition(idx, pos, rot);
                // b212: re-revert peer disguises across the same window — HDM could re-assert on a redraw a few frames
                // after settle. Idempotent (no-op on an already-clean body, no per-frame HDM re-assert → no flicker).
                if (retDisguisedIndices.Count > 0) disguiseSync.ReRevertDisguises(retDisguisedIndices);
            }
        }

        // v0.7.320: guarantee the furniture de-draw poll is running on EVERY client in a session on a virtual map -
        // not just whoever's load path armed it. A peer pulled into the host's map (by any path) must de-draw
        // furniture the same as the host; the trigger is role-agnostic, so once the poll is subscribed the peer
        // catches re-streaming furniture whenever it's visible, no matter who approached. Idempotent (no state reset).
        if (relay.IsSessionActive && zoneLoad.IsZoneLoaded)
            zoneLoad.EnsureDeDrawPollRunning();

        // Dynamic face control: apply the local player's own gaze so they SEE it while setting it (apply only drives
        // puppets). Auto-clear on movement (fire-and-forget): set a gaze, then walking/turning releases it - matches
        // the RP flow of glancing away then pivoting back. ApplyGazeToLocal is called EVERY frame (not gated on
        // anyGaze) so that when the last slot clears, its own on/off tracking fires the release - otherwise the head
        // would stick in the last gaze after clearing.
        {
            bool anyGaze = FaceControlState.EyesOn || FaceControlState.BodyOn || FaceControlState.HeadOn;
            var lp = objectTable.LocalPlayer;
            if (anyGaze && lp != null)
            {
                var p = lp.Position; float rot = lp.Rotation;
                if (!faceGazeHasAnchor)
                {
                    // First frame this gaze is active: anchor the pose ONCE. Don't re-anchor every frame - otherwise
                    // 'moved' only ever measures one frame's delta, so gradual walking never trips the threshold
                    // (that was the walk-doesn't-clear-but-pivot-does bug). Anchor-at-set makes displacement cumulative.
                    faceGazeAnchorPos = p; faceGazeAnchorRot = rot; faceGazeHasAnchor = true;
                }
                else if (!FaceControlState.Locked)
                {
                    // Fire-and-forget auto-clear (unless "hold coords" is locked): moving OR turning past a small
                    // threshold clears the gaze. Measured against the ANCHOR (set-point), so walking accumulates.
                    float moved = (p - faceGazeAnchorPos).Length();
                    float rotDelta = Math.Abs(NormalizeAngle(rot - faceGazeAnchorRot));
                    if (moved > 0.05f || rotDelta > 0.05f)
                        FaceControlState.ClearAll();
                }
                if (!(FaceControlState.EyesOn || FaceControlState.BodyOn || FaceControlState.HeadOn))
                    faceGazeHasAnchor = false;
            }
            else faceGazeHasAnchor = false;

            // Always apply/release self-gaze (release path fires when a slot just turned off).
            stateApply.ApplyGazeToLocal();
        }
        // (end face control self-apply)

        // S248: when the window transitions closed→open, force a badge refresh.
        if (ui.IsOpen && !uiWasOpen)
            glamourerBadgesDirty = true;
        uiWasOpen = ui.IsOpen;

        // S248: refresh the Glamourer display badges when the window is open and either Glamourer
        // signalled a state change or we haven't read yet this open-session. Event-driven (no
        // per-frame IPC) - glamourerBadgesDirty is set by the StateChanged handler and on window open.
        if (ui.IsOpen && glamourerBadgesDirty)
        {
            glamourerBadgesDirty = false;
            RefreshGlamourerBadges();
        }

        // 8.0 抢先地图：场景一旦加载完成且过渡结束，首帧立即开启浮空地板接住脚底，不等 2.5 秒天气重推（防局部 .pcb 碰撞缺失导致下坠）。
        if (pendingAutoCarpetForEx6 && zoneLoad.IsZoneLoaded && !zoneLoad.IsTransitioning && objectTable.LocalPlayer != null)
        {
            pendingAutoCarpetForEx6 = false;
            // 穿墙中不自动开：开启浮空地板会关掉穿墙，换图后突然掉下去。
            if (EarlyAccessEx6.IsEx6StageBg(zoneLoad.ActiveStageBg) && !carpet.On && !noclip.NoclipActive)
            {
                carpet.Enable();
                chat.Print("[HMSync] 已为 8.0 抢先地图自动开启浮空地板（防止跑分包局部碰撞缺失），随时可在「角色 → 移动与外观」关闭。");
            }
        }

        // S326h / NB-40 / S327j: post-load map-state reassert, weather nudge, guest re-apply, deferred config save.
        mapControl.Tick();

        mapReveal.Tick();   // v0.7.448: 载入稳定后揭示小地图迷雾

        // S327j: the old per-frame time-override lifecycle block was REMOVED here. It was the mystery disabler: it
        // gated "want time held" on `relay.IsHost`, so on a PEER (IsHost=false) it hit the else-branch and called
        // DisableTimeOverride() EVERY FRAME - unfreezing the clock ~1 frame after ApplyMapState froze it (the two
        // fought at frame cadence; the real clock won). It also fought the host's own SetHostTime path. Time is now
        // driven entirely by: host UI → SetHostTime (apply + push epoch) and peer → ApplyMapState (freeze if
        // MapTimeForced, else release). No per-frame re-assertion is needed - the Brio hook HOLDS once set, and
        // Reassert() re-applies after a map load. A single writer per client, no races.

        // S326h: PACKET-FILTER SAFETY WATCHDOG. The filter is what keeps the server seeing us idle while we're on a
        // virtual map broadcasting movement. If it drops UNEXPECTEDLY (hook failure, exception, external toggle) while
        // a map is loaded, we are exposed - the server sees real movement on a map we shouldn't be roaming. Previously
        // nothing reacted; the status dot just went red and relied on the host noticing. This makes it automatic and
        // immediate: an unexpected drop while loaded → full safe teardown (which returns us to origin + ends the
        // session, via the same idempotent DoLeaveInternal used on hard disconnect). We only trip when the filter was
        // EXPECTED to be on: connected + a virtual map loaded. During normal teardown the filter is turned off on
        // purpose, but by then IsZoneLoaded is being torn down too and DoLeaveInternal is already running/idempotent,
        // so re-entry is harmless. Latched so it fires once.
        if (relay.IsSessionActive && zoneLoad.IsZoneLoaded && !packetFilter.IsActive && !filterDropHandled)
        {
            filterDropHandled = true;
            log.Warning("[HMSync] Packet filter dropped while a virtual map was loaded - emergency return to origin + session end.");
            chat.PrintError("[HMSync] 虚拟地图上的保护已失效，正在把你送回安全位置并结束会话。");
            DoLeaveInternal(silent: true);
        }
        else if (packetFilter.IsActive || !relay.IsSessionActive)
        {
            // Reset the latch once we're safe again (filter back on, or fully out of a session).
            filterDropHandled = false;
        }
    }

    private bool wasBetweenAreas;   // b295: rising edge = a real zone change is starting
    private uint lastCramTerritory = uint.MaxValue;   // b105: last-seen real TerritoryType, for the weather-cram auto-disarm on zone change
    private bool wasLoggedIn;   // b113: prior-frame login state, for the session-end weather sanitise on logout
    private bool filterDropHandled;   // S326h: latch so the packet-filter-drop emergency return fires once

    private bool uiWasOpen;

    private bool glamourerBadgesDirty = true;

    // Reads Glamourer meta-state for the local player and pushes it to the UI badges. Main-thread only.
    private void RefreshGlamourerBadges()
    {
        try
        {
            if (!glamourer.Available)
            {
                ui.SetGlamourerBadges(false, false, false, false, false);
                return;
            }
            bool known = glamourer.TryGetMeta(0, out var wpn, out var hat, out var vis);
            ui.SetGlamourerBadges(true, known, wpn, hat, vis);
        }
        catch (Exception ex)
        {
            log.Debug("[HMSync] Glamourer badge refresh failed: " + ex.Message);
            ui.SetGlamourerBadges(false, false, false, false, false);
        }
    }

    private void RunOnMainThread(Action action) => mainThreadQueue.Enqueue(action);

    // CN port: "story progress" / layout version reload. A same-zone reload is served a cached layout regardless of
    // the key (see DoCastTest), so when already in the target zone we hop through a small inn first, then load the
    // target cold with the key armed. Key 0 = the game's default layout for the zone.
    private const uint LayoutHopZone = 177;   // Mizzenmast Inn - tiny, always available
    private uint keyedTarget, keyedKey;
    private int keyedDelay = -1;
    public uint LastLayoutKey { get; private set; }
    private uint lastKeyZone;

    private string? keyedStageBg;   // the swap stage to bring back after the hop
    private uint keyedDressing;

    private void LoadWithLayoutKey(uint territory, uint key)
    {
        if (zoneLoad.CurrentLoadedZone == territory)
        {
            keyedTarget = territory; keyedKey = key; keyedDelay = 45;
            keyedStageBg = zoneLoad.ActiveStageBg;
            keyedDressing = dressing.ActiveRow;
            chat.Print("[HMSync] 切换布局版本：先经过旅馆再冷加载地图…");
            DoQuickLoad(LayoutHopZone);
            return;
        }
        ArmKeyAndLoad(territory, key);
    }

    private void ArmKeyAndLoad(uint territory, uint key, string? stageBg = null, uint dressingRow = 0)
    {
        if (stageBg != null)
        {
            zoneLoad.ActiveStageBg = stageBg;
            zoneLoad.PendingStageBg = stageBg;
            zoneLoad.PendingStageKey = key != 0 ? key : null;
            dressing.Arm(dressingRow);
        }
        else if (key != 0) zoneLoad.PendingCastKeyOverride = key;
        log.Information("[HMSync] [LAYOUTKEY] loading " + (stageBg ?? territory.ToString()) + " with layout key " + (key == 0 ? "default" : key.ToString()));
        DoQuickLoad(territory);
        // LoadZone consumes these synchronously. A load that aborted before LoadZone must not leave them for the next map.
        zoneLoad.PendingCastKeyOverride = null;
        if (stageBg != null)
        {
            zoneLoad.PendingStageBg = null;
            zoneLoad.PendingStageKey = null;
            dressing.Disarm();
        }
        if (zoneLoad.CurrentLoadedZone != territory) return;
        LastLayoutKey = key;
        lastKeyZone = territory;
    }

    private void TickKeyedLoad()
    {
        if (keyedDelay < 0) return;
        if (zoneLoad.IsTransitioning) return;
        if (!zoneLoad.IsZoneLoaded || zoneLoad.CurrentLoadedZone != LayoutHopZone)
        {
            keyedDelay = -1;   // stopped, loaded something else, or the hop failed: don't hijack a later visit to the inn
            return;
        }
        if (--keyedDelay > 0) return;
        keyedDelay = -1;
        ArmKeyAndLoad(keyedTarget, keyedKey, keyedStageBg, keyedDressing);
    }

    private uint CurrentLayoutKeyValue() => zoneLoad.IsZoneLoaded && zoneLoad.CurrentLoadedZone == lastKeyZone ? LastLayoutKey : 0u;

    // 当前过场舞台的 Key（bg 或 bg#row），与 CutsceneStageService.Stage.Key 同一格式。真实地图上的布景
    // （TT 非 0 的过场条目按普通地图加载，ActiveStageBg 为空）按 布景行号 反查舞台条目。普通地图返回 null。
    private string? CurrentStageKey()
    {
        if (!zoneLoad.IsZoneLoaded) return null;
        uint row = dressing.ActiveRow;
        var bg = zoneLoad.ActiveStageBg;
        if (bg != null) return row != 0 ? bg + "#" + row : bg;
        if (row == 0) return null;
        foreach (var st in cutscene.Stages)
            if (st.TerritoryId == zoneLoad.CurrentLoadedZone && st.DressingRow == row) return st.Key;
        return null;
    }

    // 8.0 抢先地图的加载前检查：内置挂载器没索引到该图的 .lvb 时拦截（除非开启了强制加载），
    // 否则 CreateScene 读不到场景，会掉进黑屏虚空。非抢先舞台直接放行。
    private bool CheckEarlyAccessLoad(CutsceneStageService.Stage stage)
    {
        if (!stage.EarlyAccess || config.AllowUnmountedEx6Load) return true;
        if (ex6Redirect.IsStageReady(stage.Bg, out _)) return true;

        if (!ex6Redirect.HooksReady) chat.Print("[HMSync] " + ex6Redirect.HooksError);
        else if (ex6Redirect.IsScanning) chat.Print("[HMSync] 正在扫描 8.0 资产目录，请稍后再试。");
        else
        {
            // 启动时 Penumbra 可能还没加载完，这里补扫一次。
            ReloadEx6Assets();
            chat.Print("[HMSync] 未找到 " + EarlyAccessEx6.RequiredLvbGamePath(stage.Bg)
                + "，已重新扫描。若仍无法进入，请在「8.0 抢先」页指定资源目录。");
        }
        return false;
    }

    // 按当前配置重新扫描 8.0 资产目录；未指定目录时在 Penumbra Mod 根目录下自动探测。
    // 8.0 BGM 资产包里没有时从 Benchmark 读出；它和过滤后的 LGB 都缓存在插件配置目录的 ex6-cache 下。
    private void ReloadEx6Assets()
        => ex6Redirect.StartReloadAsync(config.Ex6AssetsPath,
            string.IsNullOrWhiteSpace(config.Ex6AssetsPath) ? penumbraProbe.GetModDirectory() : null,
            config.Ex6BenchmarkPath,
            System.IO.Path.Combine(pluginInterface.ConfigDirectory.FullName, "ex6-cache"),
            config.Ex6MusicGain,
            RunOnMainThread);

    // 8.0 LGB 里事件 NPC / 事件物体的基础 ID 在当前客户端表里是否存在（缺行的实例在扫描时被过滤掉，否则 NPC 生成时崩溃）。
    private bool Ex6LgbRowExists(int instanceType, uint baseId) => instanceType switch
    {
        EarlyAccessEx6.LgbEventNpc => dataManager.GetExcelSheet<Lumina.Excel.Sheets.ENpcBase>().GetRowOrDefault(baseId) != null,
        EarlyAccessEx6.LgbEventObject => dataManager.GetExcelSheet<Lumina.Excel.Sheets.EObj>().GetRowOrDefault(baseId) != null,
        _ => true,
    };

    private void AutoDetectEx6Assets()
    {
        config.Ex6AssetsPath = "";
        config.Save();
        ReloadEx6Assets();
    }

    private CutsceneStageService.Stage? FindStageByKey(string key)
    {
        int hash = key.IndexOf('#');
        string rawBg = hash >= 0 ? key[..hash] : key;
        uint row = hash >= 0 && uint.TryParse(key[(hash + 1)..], out var r) ? r : 0u;
        CutsceneStageService.Stage? byBg = null;
        foreach (var st in cutscene.Stages)
        {
            if (st.Key == key || (st.Bg == rawBg && st.DressingRow == row)) return st;
            if (byBg == null && st.Bg == rawBg) byBg = st;
        }
        return byBg;
    }

    private string StageDisplayName(string key)
    {
        var st = FindStageByKey(key);
        if (st != null) return SceneNames.Stage(st);
        int hash = key.IndexOf('#');
        return cutscene.GetStageName(hash >= 0 ? key[..hash] : key) ?? StageTagFromBg(key);
    }

    // ── 拍照收藏夹的场景接口（IBookmarkSceneHost），收藏本身见 Features/Bookmarks ──
    string? IBookmarkSceneHost.CurrentStageKey() => CurrentStageKey();
    uint IBookmarkSceneHost.CurrentLayoutKey() => CurrentLayoutKeyValue();
    string IBookmarkSceneHost.StageDisplayName(string stageKey) => StageDisplayName(stageKey);
    bool IBookmarkSceneHost.LayoutHopPending => keyedDelay >= 0;
    uint IBookmarkSceneHost.LayoutHopZone => LayoutHopZone;
    void IBookmarkSceneHost.ApplySceneLayers(uint zone, List<uint> hiddenLayerIds) => ui.ApplySceneLayers(zone, hiddenLayerIds);

    bool IBookmarkSceneHost.StartSoloSession()
    {
        DoStartSolo();
        return relay.IsSessionActive;
    }

    bool IBookmarkSceneHost.LoadBookmarkScene(PhotoBookmark bm)
    {
        if (!string.IsNullOrEmpty(bm.StageBg))
        {
            var stage = FindStageByKey(bm.StageBg);
            if (stage == null)
            {
                chat.Print("[HMSync] 找不到收藏里的过场舞台，可能已不在当前版本的场景列表中。");
                return false;
            }
            if (!CheckEarlyAccessLoad(stage)) return false;
            return StartStageLoad(stage);
        }
        if (bm.LayoutKey != 0) LoadWithLayoutKey(bm.TerritoryId, bm.LayoutKey);
        else DoLoad(bm.TerritoryId);
        return true;
    }

    // 加载过场舞台（界面点过场和载入收藏共用）。调用方已确认在会话中、8.0 资源就绪。当前地图作为 donor。
    private bool StartStageLoad(CutsceneStageService.Stage stage)
    {
        // 房客无权换图：LoadStage 会先写 ActiveStageBg 再被 DoLoad 拒绝，残留的 ex6 标记会让老地图读到 8.0 公共资源。
        if (stage.EarlyAccess && !relay.HasMapAuthority) { chat.Print("[HMSync] 只有房主可以加载地图。"); return false; }
        uint donor = clientState.TerritoryType != 0 ? clientState.TerritoryType : 1u;
        pendingAutoCarpetForEx6 = stage.EarlyAccess;
        pendingEx6Load = stage.EarlyAccess;
        dressing.Arm(stage.DressingRow);   // b260: rides the zone change LoadStage triggers (0 = plain stage)
        cutscene.LoadStage(stage, donor, DoLoad);   // DoLoad brings up the filter
        dressing.Disarm();                 // consumed by ZoneWillChange if the load ran; dropped if it aborted
        return true;
    }

    // Lets the GUI buttons run any /hms subcommand. Routes through the same dispatch as the
    // slash command, on the main thread. `sub` is the subcommand (e.g. "start"), `arg` optional.
    public void RunCommandFromUI(string sub, string? arg = null)
    {
        var args = arg == null ? sub : sub + " " + arg;
        RunOnMainThread(() => OnCommand("/hms", args));
    }

    private void OnCommand(string command, string args)
    {
        var parts = args.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) { ui.ToggleMain(); return; }

        var sub = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1].Trim() : null;

        // ── Default-deny session gate ──
        // 不在会话中时只放行 OutOfSessionCommands 名单里的命令（名单见 HMSyncPlugin.DebugCommands.cs），新命令默认拦截。
        if (!relay.IsSessionActive && !OutOfSessionCommands.Contains(sub))
        {
            chat.Print("[HMSync] 当前不在会话中。请先用 /hms start 开房或 /hms join <密码> 加入。");
            return;
        }

        // ── Debug-command gate (S328ad) ──
        // 开发和排错命令要先在设置中开启调试模式，没开时提示而不执行。名单见 HMSyncPlugin.DebugCommands.cs。
        if (DebugGatedCommands.Contains(sub) && !config.ShowDebugCommands)
        {
            chat.Print("[HMSync] /hms " + sub + " 是调试命令，需要先在设置中开启调试模式。");
            return;
        }

        switch (sub)
        {
            case "start": DoStart(arg); break;
            case "starts": case "startsolo": DoStartSolo(); break;   // 'starts' primary; 'startsolo' kept as alias
            // Q-0010: instanced-dungeon lights-out. Two independent map-global toggles (stage Lights vs flame VFX) +
            // a read-only dry-run. Each runs the local suppression and broadcasts the intent bit (0x56) to peers; the
            // service self-gates to instanced content and is a no-op elsewhere. See LightsOutService.
            case "stagelights": lightsOut.ToggleStageLights(); break;
            case "vfxoff": lightsOut.ToggleVfx(); break;
            case "vfxlist": lightsOut.DryRunVfx(); break;
            case "memo": movement.CaptureSpawn(0); break;   // record a spawn point for the current map (== the Set spawn button)
            case "spawn": movement.ReturnToSpawn(); break;  // teleport back to the current map's spawn (== 「回到出生点」)
            case "join":
                if (arg == null) { chat.Print("[HMSync] 用法：/hms join <密码>"); return; }
                DoJoin(arg); break;
            case "load":
            {
                if (arg == null) { chat.Print("[HMSync] 用法：/hms load <地图 ID | 地图名 | 过场名或标签>"); return; }
                // v0.7.363: use DoQuickLoad (solo-if-idle → load), the same path the zone chips and recent-map chips
                // take. The command used to call DoLoad directly, which refuses when idle ("Not in a session") - an
                // inconsistency, not a safeguard: clicking a chip from idle has always started solo automatically.
                if (uint.TryParse(arg, out var zoneId)) { DoQuickLoad(zoneId); break; }
                // 8.0 抢先地图：区域码、舞台路径和中文名直接锁定，不让地图名查找抢先匹配。
                int eaIdx = cutscene.ResolveStageText(arg);
                if (eaIdx >= 0)
                {
                    var ea = cutscene.Stages[eaIdx];
                    chat.Print("[HMSync] 正在加载 " + SceneNames.Stage(ea) + "（" + ea.Code + "）。");
                    ui.OnLoadCutscene?.Invoke(eaIdx);
                    break;
                }
                // v0.7.362: cutscene stages resolve in TWO passes around the zone lookup, deliberately:
                //   (a) an exact TAG match ("o1e1") wins outright - tags never collide with place names;
                //   (b) zones are tried next, so real place names win. Several stage names ARE real zone names
                //       ("Limsa Lominsa", "Kholusia", "Baelsar's Wall", "The Burn"), and someone typing those means
                //       the zone, not the cutscene;
                //   (c) only then do stage NAMES match, catching stage-only names like "ship cabin".
                int csIdx = cutscene.ResolveStage(arg, out var csName, out var csTag, out var csOthers);
                bool exactTag = csIdx >= 0 && string.Equals(csTag, arg.Trim(), StringComparison.OrdinalIgnoreCase);
                if (exactTag)
                {
                    chat.Print("[HMSync] 正在加载 " + csName + "（" + csTag + "）。");
                    ui.OnLoadCutscene?.Invoke(csIdx);   // same path as the UI chip: solo-if-idle, donor = current zone
                    break;
                }
                if (ui.ResolveZoneByName(arg, out var namedId, out var resolvedName, out var others))
                {
                    chat.Print("[HMSync] 正在加载 " + resolvedName + "（" + namedId + "）" +
                        (others > 0 ? "（另有 " + others + " 个匹配）" : "") + "。");
                    DoQuickLoad(namedId);
                    break;
                }
                if (csIdx >= 0)
                {
                    chat.Print("[HMSync] 正在加载 " + csName + "（" + csTag + "）" +
                        (csOthers > 0 ? "（另有 " + csOthers + " 个匹配）" : "") + "。");
                    ui.OnLoadCutscene?.Invoke(csIdx);
                    break;
                }
                chat.Print("[HMSync] 没有找到与“" + arg + "”匹配的地图或过场。");
                break;
            }
            case "reload": DoReload(); break;
            case "leave": DoLeave(); break;
            case "stop": DoStop(); break;
            case "fly": movement.ToggleFly(); break;
            case "noclip": movement.ToggleNoclip(); break;
            case "carpet": movement.ToggleCarpet(); break;   // S315: ground-carpet - walk on unwired surfaces
            case "emote": cosmetics.PlayEmote(arg); break;        // S322: play + sync an emote (locked ones gated to in-session)
            case "minion": cosmetics.SummonMinion(arg); break;      // S322: summon + sync a minion (locked ones gated to in-session)
            case "accessory": cosmetics.EquipAccessory(arg); break; // S322k: equip + sync a fashion accessory (ornament)
            case "mapweather": mapControl.SetWeather(arg); break; // S326: host set forced weather (broadcast + apply)
            case "maptime": mapControl.SetTime(arg); break;       // S326: host hold/set Eorzea time ("H:M" or "off")
            case "mapbgm": mapControl.SetBgm(arg); break;         // S326: host set BGM (0 = none)
            case "npc": mapControl.SetRemoveNpcs(arg); break;             // S326/S328aa: host despawn all event NPCs ("on"/"off")
            case "qbubble": mapControl.SetHideQuestSigns(arg); break;  // S328aa: host hide over-head quest bubbles ("on"/"off")
            case "roompassword": DoRoomPassword(arg); break; // S326f: room password (enforcement needs relay)
            case "roomlock": DoRoomLock(arg); break;         // S326f: lock room to new joiners (needs relay)
            case "transferhost": if (arg != null) DoTransferHost(arg); break; // S326h: hand host to a peer (needs relay)
            case "status": DoStatus(); break;
            case "mount":
                // S197f ASYNC complete: /hms mount SELF-mounts the local player. The two proven halves,
                // now joined:
                //   (1) Self-view: MountSelf mounts YOU locally (Mode=Mounted) → your own client renders
                //       the mount natively (you see yourself mounted, the self-illusion).
                //   (2) Peer-view: the sender broadcasts your MountId + PLAIN ON-FOOT locomotion (iter 1:
                //       moveMode forced to Ground even while mounted), so every peer applies your mount to
                //       your puppet and drives it through the PROVEN testmount path - native mounted
                //       animation, all restrictions/speed limits respected, skate-free, with the free
                //       native dismount/dismiss animation.
                // They run async and reconcile visually because everyone sees the same world. "/hms mount 0"
                // dismounts you (native dismiss plays); session exit (stop/leave/disconnect/crash) clears it
                // via SanitizePeerStates; the mount PERSISTS across map loads (only session-exit tears down).
                // S326q: mount toggle + bare-arg convenience.
                //   • "/hms mount" (bare) while MOUNTED → dismount; while unmounted → mount the MOST RECENT.
                //   • "/hms mount <id>" while THAT mount (or any, engine-toggle) is out → dismount; else mount it.
                // This makes the dynamic Mount/Dismount button and a repeated row-click both dismount as expected.
                {
                    var curMount = cosmetics.CurrentMountId();
                    short reqMount;
                    var marg = arg?.Trim() ?? "";
                    if (marg.Length == 0)
                    {
                        // Bare: dismount if mounted, else most-recent from history.
                        if (curMount != 0) reqMount = 0;
                        else
                        {
                            var recent = config.RecentMounts;
                            if (recent.Count == 0)
                            { chat.Print("[HMSync] 没有最近使用的坐骑。请用 /hms mount <ID>，或在“角色 → 坐骑”中选择。"); break; }
                            reqMount = (short)recent[0];
                        }
                    }
                    else if (!short.TryParse(marg, out reqMount))
                    {
                        chat.Print("[HMSync] 用法：/hms mount [ID]（不带参数 = 骑最近的坐骑，已骑乘时下坐骑；0 = 下坐骑）。");
                        break;
                    }
                    // Toggle: clicking the mount that's already out (or "0") dismounts.
                    if (reqMount != 0 && curMount == (ushort)reqMount) reqMount = 0;

                    var result = stateApply.MountSelf(reqMount);
                    switch (result)
                    {
                        case StateApplyService.MountResult.Mounted:
                            noclip.EnableFlight();
                            config.PushRecentMount((ushort)reqMount);
                            chat.Print("[HMSync] 已骑乘坐骑 " + reqMount + "。");
                            break;
                        case StateApplyService.MountResult.Dismounted:
                            noclip.DisableFlight();
                            chat.Print("[HMSync] 已下坐骑。");
                            break;
                        case StateApplyService.MountResult.InvalidId:
                            chat.Print("[HMSync] 坐骑 ID " + reqMount + " 无效，不存在该坐骑。");
                            break;
                        case StateApplyService.MountResult.NoLocalPlayer:
                            chat.Print("[HMSync] 无法骑乘：未找到本地角色。");
                            break;
                    }
                }
                break;
            case "maps":
                // S240: open the consolidated window on the Zones tab.
                ui.OpenZones();
                chat.Print("[HMSync] 已打开 HMSync 窗口（地图页）。");
                break;
            case "displayarms": cosmetics.ToggleDisplayArms(); break;
            case "displayhead": cosmetics.ToggleDisplayHead(); break;
            case "visor": cosmetics.ToggleVisor(); break;
            default:
                if (!TryRunDebugCommand(sub, arg)) chat.Print("[HMSync] 未知命令：" + sub);
                break;
        }
    }

    // ── Commands ──────────────────────────────────

    private void DoStart(string? code = null)
    {
        // Force-clear stale connection state (b285: including an auto-reconnect in flight)
        if (relay.IsConnected || relay.Reconnecting)
        {
            DoLeaveInternal(silent: true);
        }

        var localPlayer = objectTable.LocalPlayer;
        if (localPlayer == null) { chat.Print("[HMSync] 未找到本地角色。"); return; }

        // Guard: if the heartbeat sig didn't resolve (a patch broke the signature), starting a session would suppress
        // the heartbeat too and disconnect you. Fail loudly here instead. (The one opcode/sig failure mode - §14.)
        if (!packetFilter.HeartbeatResolved)
        {
            chat.Print("[HMSync] 无法开房：游戏更新改变了心跳包特征码。");
            chat.Print("[HMSync] 现在开始会话会导致掉线，需要等插件更新修复特征码。");
            return;
        }

        // The typed value is the room PASSWORD (the relay generates the opaque RoomId). Blank → auto-generate a short,
        // shareable one (shown in-session so the host can read it out); a custom /hms start <pw> still works.
        var password = (code ?? "").Trim();
        if (password.Length == 0) { password = GenerateShortPassword(); chat.Print("[HMSync] 房间密码：" + password); }

        DoStartAsync(password, LocalContentId(), localPlayer.EntityId, localPlayer.Name.TextValue);
    }

    // S328f - SOLO SESSION. Runs the full map-authoring feature set (zone load, time/weather/BGM, NPC, cosmetics,
    // movement, packet filter) with NO relay and no peers - the same client-side loop Hyperborea does. It's the
    // DoStartAsync engage sequence MINUS relay.Connect, with SoloMode set so HasMapAuthority/IsSessionActive are true.
    // The peer apply loop, roster, and all transmit are naturally inert without a connection (transmit gates on
    // IsConnected; the apply loop has no peers). Teardown reuses DoLeaveInternal verbatim (relay-independent).
    private void DoStartSolo()
    {
        if (relay.IsConnected || relay.SoloMode)
        {
            DoLeaveInternal(silent: true);
        }

        var localPlayer = objectTable.LocalPlayer;
        if (localPlayer == null) { chat.Print("[HMSync] 未找到本地角色。"); return; }

        // Same heartbeat guard as a networked session - solo still engages the packet filter, so a broken heartbeat sig
        // would disconnect. Fail loudly instead. (§14.)
        if (!packetFilter.HeartbeatResolved)
        {
            chat.Print("[HMSync] 无法开始单人会话：游戏更新改变了心跳包特征码。");
            chat.Print("[HMSync] 现在开始会导致掉线，需要等插件更新修复特征码。");
            return;
        }

        // Solo lobby: set the flag so HasMapAuthority/IsSessionActive are true, but DON'T engage the synthetic
        // session yet - that fires on zone-load (EngageSyntheticSession in DoLoad), same as a hosted session. Until
        // then you're a normal player.
        relay.SoloMode = true;

        ui.SetStatus("Solo");
        chat.Print("[HMSync] 单人会话已就绪。加载一张地图即可开始，/hms stop 结束。");
    }

    // b263/b266: the lab dressings join the stage list; TT-backed ones show in the zone tree under their territory, TT-less ones in the Cutscenes chip.
    private void PublishDressingStages() =>
        cutscene.SetLabStages(dressing.Catalog.Lab.Select(l => new CutsceneStageService.Stage(l.Name, l.Bg, true, l.Quest, l.TerritoryId, DressingRow: l.Row, SetPiece: l.SetPiece)));

    // b272: DressingIngest callback (background thread) -> adopt on the framework thread, then log how it differs from
    // what was in use (the shipped data on a first run), so a patch's effect on the set is visible.
    private void OnDressingIngested(DressingCatalog.FileDto curated, DressingCatalog.FileDto lab, string source)
    {
        if (disposed) return;   // the derive outlived the plugin (reloaded or updated mid-derive): nothing to adopt into
        framework.RunOnFrameworkThread(() =>
        {
            if (disposed) return;
            try
            {
                var prev = dressing.Catalog;
                var next = new DressingCatalog(log, curated, lab, source);
                var prevLab = prev.Lab.Select(l => l.Row).ToHashSet();
                var nextLab = next.Lab.Select(l => l.Row).ToHashSet();
                int propDiff = 0;
                foreach (var r in nextLab.Intersect(prevLab))
                    if (prev.TryGet(r, out var a) && next.TryGet(r, out var b) && a.Props.Count != b.Props.Count) propDiff++;
                log.Information("[DressingIngest] vs " + prev.Source + ": lab " + prevLab.Count + " -> " + nextLab.Count +
                                " (+" + nextLab.Except(prevLab).Count() + " / -" + prevLab.Except(nextLab).Count() + ", " + propDiff + " with a different prop count)");
                dressing.ReplaceCatalog(next);
                PublishDressingStages();
            }
            catch (Exception ex) { log.Error("[DressingIngest] adopt failed, keeping " + dressing.Catalog.Source + ": " + ex); }
        });
    }

    private string GetGameVersion()
    {
        try { unsafe { return FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance()->GameVersionString ?? ""; } }
        catch { return ""; }
    }

    // S327f: clear all targets before the packet filter engages on session start. A queued/hard/focus target on an
    // INTERACTABLE (e.g. a door) can start an interaction whose server response the filter then DROPS, leaving the
    // character "occupied"-locked (only alt-F4 recovers - even logout shows "you're occupied"). Nulling the target
    // pointers means no interactable is queued, so nothing can get stuck. Safe: just clears selection state.
    private unsafe void ClearTargetsOnStart()
    {
        try
        {
            var ts = FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem.Instance();
            if (ts == null) return;
            ts->Target = null;
            ts->SoftTarget = null;
            ts->FocusTarget = null;
            ts->MouseOverTarget = null;
            ts->MouseOverNameplateTarget = null;
        }
        catch (Exception ex) { log.Warning("[HMSync] ClearTargetsOnStart failed: " + ex.Message); }
    }

    // S327: read the local player's stable ContentId (Character.ContentId @0x2358). Used as our identity on the wire.
    private unsafe ulong LocalContentId()
    {
        var lp = objectTable.LocalPlayer;
        if (lp == null) return 0;
        var ch = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)lp.Address;
        return ch == null ? 0 : ch->ContentId;
    }

    private async void DoStartAsync(string password, ulong contentId, uint entityId, string charName)
    {
        try
        {
            // Host: relay generates the opaque RoomId (we send it empty), CreateIfMissing=true, and stores the
            // password. The party joins by nearby-resolution + this password.
            var ok = await relay.Connect(config.RelayUrl, "", createIfMissing: true, password: password, nearbyContentIds: null, contentId, entityId, charName);
            RunOnMainThread(() =>
            {
                // Success ("Lobby open") now waits for the relay's RoomJoined (see OnRoomJoined) - connect-ok only
                // means the socket opened and JoinRoom was sent; a refusal (e.g. AlreadyHosting) still arrives after.
                if (!ok) chat.Print("[HMSync] 连接中继失败。");
            });
        }
        catch (Exception ex) { RunOnMainThread(() => chat.Print("[HMSync] 出错：" + ex.Message)); }
    }

    private void DoJoin(string code)
    {
        var localPlayer = objectTable.LocalPlayer;
        if (localPlayer == null) { chat.Print("[HMSync] 未找到本地角色。"); return; }

        if (!packetFilter.HeartbeatResolved)
        {
            chat.Print("[HMSync] 无法加入：游戏更新改变了心跳包特征码。");
            chat.Print("[HMSync] 现在加入会导致掉线，需要等插件更新修复特征码。");
            return;
        }

        if (relay.IsConnected || relay.Reconnecting)
        {
            chat.Print("[HMSync] 正在离开当前会话。");
            DoLeaveInternal(silent: true);
        }

        var password = (code ?? "").Trim();
        if (password.Length == 0) { chat.Print("[HMSync] 请输入房间密码再加入。"); return; }

        DoJoinAsync(password, LocalContentId(), localPlayer.EntityId, localPlayer.Name.TextValue);
    }

    private async void DoJoinAsync(string password, ulong contentId, uint entityId, string charName)
    {
        try
        {
            // Join: the relay resolves WHICH room from the ContentIds we can see (the presence gate) + the password -
            // no target, no picker. Send everyone visible; the relay disambiguates multiple candidate rooms by the
            // password. If nobody's visible there's no one to resolve against - say so before connecting.
            var nearby = EnumerateNearbyContentIds();
            if (nearby.Length == 0)
            {
                RunOnMainThread(() => chat.Print("[HMSync] 附近没有人在开房。加入时需要在房主的可视范围内。"));
                return;
            }
            var ok = await relay.Connect(config.RelayUrl, "", createIfMissing: false, password: password, nearbyContentIds: nearby, contentId, entityId, charName);
            RunOnMainThread(() =>
            {
                // Success ("Joined") now waits for RoomJoined (see OnRoomJoined). Connect-ok is just socket+JoinRoom; a
                // wrong-password / no-host-nearby refusal arrives as an Error after this and must NOT read as "joined".
                if (!ok) chat.Print("[HMSync] 无法连接到中继。");
            });
        }
        catch (Exception ex) { RunOnMainThread(() => chat.Print("[HMSync] 出错：" + ex.Message)); }
    }

    // The ContentIds of every player character currently in our object table (visual range), sent on Join so the relay
    // can resolve which room we mean by intersecting with live session members - the presence gate. ContentId is read
    // natively (same as LocalContentId); our own is excluded. Everyone visible is included - the relay disambiguates
    // multiple candidate rooms by password, so we don't filter to one group.
    private unsafe ulong[] EnumerateNearbyContentIds()
    {
        var ids = new System.Collections.Generic.List<ulong>();
        ulong self = LocalContentId();
        foreach (var obj in objectTable)
        {
            if (obj is Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter pc)
            {
                var ch = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)pc.Address;
                if (ch == null) continue;
                ulong cid = ch->ContentId;
                if (cid != 0 && cid != self) ids.Add(cid);
            }
        }
        return ids.ToArray();
    }

    // COSM_1_016: bridge for StateApplyService.SkillReplay - an unsafe method (not a lambda) because the delegate
    // takes a Character*, which can't be an implicitly-typed lambda parameter in this non-unsafe class.
    private unsafe void SkillReplayBridge(FFXIVClientStructs.FFXIV.Client.Game.Character.Character* caster,
        uint actionId, byte actionType, System.Numerics.Vector3 targetPos,
        FFXIVClientStructs.FFXIV.Client.Game.Character.Character* target)
        => skillSync.ReplayOn(caster, actionId, actionType, targetPos, target);

    // Quick-load from the Recent list: if idle, silently start a solo lobby first (so there's map authority), then
    // load; if already in a session, just load. The load itself goes synthetic (EngageSyntheticSession in DoLoad) -
    // the filter comes up before the zone changes, so nothing is exposed.
    private void DoQuickLoad(uint territoryId)
    {
        if (!relay.IsSessionActive) DoStartSolo();
        if (relay.IsSessionActive) DoLoad(territoryId);
    }

    // Engage the synthetic session - the packet filter plus everything that isolates you from the real server and
    // drives peers as puppets. This is phase two: it fires on ZONE-LOAD (host DoLoad, guest OnZoneLoadReceived), NOT
    // on host/join/solo start, so the lobby stays a normal-player gather where friends are real characters and Mare
    // can cache them. Idempotent - a second zone-load while already synthetic no-ops. Returns false (aborting the
    // load) if the heartbeat signature is unresolved, so the filter can never fail to come up while the zone changes.
    private unsafe bool EngageSyntheticSession()
    {
        if (packetFilter.IsActive) return true;   // already synthetic - don't re-engage on a subsequent load
        // 节日活动区域不能作为起点：结束会话时要在本地重新加载起点区域，活动区域重载会在场景创建里崩溃
        // （区域 1265 朱诺下层，IntendedUse 32，0xC0000005）。只拦首次进入，会话中换图不受影响。
        uint originUse = ResolveIntendedUse(clientState.TerritoryType);
        if (SeasonalIntendedUses.Contains(originUse))
        {
            AbortPendingLoad();
            chat.PrintError("[HMSync] 当前在节日活动区域，退出时无法安全返回原地，可能导致游戏崩溃。请先离开活动区域再加载地图。");
            chat.Print("[HMSync] 建议在房屋、旅馆或军营里使用 HMS。");
            return false;
        }
        // v0.7.461 (P1, Codex QA): gate on CanEnable (all critical hooks created AND heartbeat resolved), not just
        // HeartbeatResolved. A patch that broke only the send-packet sig would pass the old heartbeat-only check and
        // engage the session with outbound traffic UNFILTERED to the live server. CanEnable closes that exposure.
        if (!packetFilter.CanEnable)
        {
            AbortPendingLoad();
            chat.Print("[HMSync] 无法开始私人会话：游戏更新改变了数据包特征码。");
            chat.Print("[HMSync] 现在加载会把你的真实动作暴露给服务器，需要等插件更新修复特征码。");
            return false;
        }
        if (!RecommendedOriginUses.Contains(originUse))
            chat.Print("[HMSync] 提示：建议在房屋、旅馆或军营里使用，结束时返回原地更稳定。");
        ClearTargetsOnStart();   // S327f: prevent focus-target interaction softlock behind the filter
        // b327/b329: 锁死心跳包里的坐标为起跳原点，避免虚拟地图坐标上报服务器
        {
            var lp = objectTable.LocalPlayer;
            if (lp != null) packetFilter.SetHeartbeatPin(lp.Position, lp.Rotation);
            else packetFilter.SetHeartbeatPin(null, 0f);
        }
        packetFilter.Enable();
        sayFilter.Active = true;   // S328v: hide non-session /say + range-cull members
        sayPassthrough.Prepare();   // S328p: version-check + configure opcodes + arm (fail-closed if unverified/patched)
        // D-16: arm the read-only room roster. Resolve PlayerSpawn/DespawnCharacter by NAME from the opcode map (the
        // durable identity - numbers rotate per patch) and push them in. A name absent from the loaded map yields an
        // empty set → tracking is inert for that packet (fail-closed). The register only READS the spawn/despawn keys to
        // know who's physically in the firewalled room; it never passes a packet through, so nothing is instantiated.
        packetFilter.RoomTrackingEnabled = true;
        // D-16.2/.3: also PASS validated player spawn/despawn through (inbound only) so the object table stays truthful -
        // a real walk-in is instantiated (hidden by ActorVisibility until they join) and a leaver is removed (no
        // phantom). Enables live late-join binding + phantom cleanup with no new render code. Torn down at session end.
        packetFilter.RoomPassthrough = true;
        packetFilter.ConfigureRosterOpcodes(
            opcodeMap.InboundOpcodesForNames("PlayerSpawn"),
            opcodeMap.InboundOpcodesForNames("DespawnCharacter"),
            opcodeMap.InboundOpcodesForNames("ActorMove", "ActorSetPos"));   // b255: mirror a tracked walk-in's movement so they're at their true spot on session end, not frozen at the door
        // Cache our own entity id for the network-thread despawn re-learn correlation (a despawn's a2 == local player).
        // Framework thread here; read as an atomic uint off-thread. Stable for the session, so a one-shot cache is enough.
        packetFilter.LocalPlayerEntityId = objectTable.LocalPlayer?.EntityId ?? 0u;
        stateCapture.Start();
        stateApply.Start();
        detector.Reset();   // baselines from the LIVE actor (v0.7.413) - must precede the stand-up below

        // v0.7.419 - capture the origin posture BEFORE SanitiseLocalPosture clears it. If the player
        // entered seated, the server still thinks they're in InPositionLoop for the whole session. On
        // exit, we need to tell the server via a native standup emote. Capture here; act in post-settle.
        // v0.7.420: also capture the emote ID for origin restore (50=chair-sit, 52=ground-sit, 203=lean).
        {
            var lp = objectTable.LocalPlayer;
            if (lp != null)
            {
                var ch = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)lp.Address;
                originMode = ch->Mode;
                originModeParam = ch->ModeParam;
                originEmoteId = ch->EmoteController.EmoteId;
                log.Debug("[HMSync] [POSE] origin captured: Mode=" + originMode + "/" + originModeParam +
                    " EmoteId=" + originEmoteId);
            }
            else
            {
                originMode = CharacterModes.Normal;
                originModeParam = 0;
                originEmoteId = 0;
            }
        }

        SanitiseLocalPosture("engage");
        actorVisibility.Start();
        // Bridge peers that bound during the LOBBY (before actorVisibility was running) into its visible set.
        // actorVisibility.Start() hides all non-self players, and the OnPeerBound→RegisterPeer path only fires for
        // peers that bind via the apply loop (which wasn't running in the lobby) - so without this the co-located
        // peers stay hidden after we go synthetic. The apply loop re-registers them on their next transform (idempotent).
        foreach (var idx in stateApply.GetPeerObjectIndices())
            actorVisibility.RegisterPeer(idx);
        // (v0.7.261: dropped the "Private session active" line - redundant with "Solo/Lobby ready" + the zone-load line.)
        return true;
    }

    // 节日活动区域的 TerritoryIntendedUse：Seasonal / SeasonalInstancedArea / Seasonal2 / Seasonal3。
    private static readonly HashSet<uint> SeasonalIntendedUses = new() { 32, 34, 40, 63 };
    // 推荐的起点：旅馆 (2)、房屋室外 / 室内 (13 / 14)、军营 (30)。
    private static readonly HashSet<uint> RecommendedOriginUses = new() { 2, 13, 14, 30 };

    // TerritoryType → TerritoryIntendedUse.RowId；查不到时返回 uint.MaxValue，不会误判成任何类型。
    private uint ResolveIntendedUse(uint territoryId)
    {
        try
        {
            var row = dataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()?.GetRowOrDefault(territoryId);
            return row != null ? row.Value.TerritoryIntendedUse.RowId : uint.MaxValue;
        }
        catch { return uint.MaxValue; }
    }

    // 首次进入被拒时，撤掉调用方已经布置好的换图状态，避免下一次真实的区域切换被换成过场舞台或读到 8.0 资源。
    private void AbortPendingLoad()
    {
        zoneLoad.PendingStageBg = null;
        zoneLoad.PendingStageKey = null;
        zoneLoad.ActiveStageBg = null;
        pendingEx6Load = false;
        pendingAutoCarpetForEx6 = false;
        bookmarks.CancelPending();
    }

    // v0.7.348: extract the short stage tag from a cutscene bg path - "ffxiv/ocn_o1/evt/o1e1/level/o1e1" → "o1e1"
    // (the last '/'-segment). Used to label a cutscene load by its stage tag instead of the donor territory id.
    private static string StageTagFromBg(string bg)
    {
        if (string.IsNullOrEmpty(bg)) return "";
        int i = bg.LastIndexOf('/');
        return i >= 0 && i < bg.Length - 1 ? bg.Substring(i + 1) : bg;
    }

    private void DoLoad(uint territoryId)
    {
        if (!relay.IsSessionActive) { chat.Print("[HMSync] 当前不在会话中。"); return; }
        if (!relay.HasMapAuthority) { chat.Print("[HMSync] 只有房主可以加载地图。"); return; }
        if (!zoneLoad.IsValidTerritory(territoryId)) { chat.Print("[HMSync] 地图 ID 无效。"); return; }
        lastKeyZone = 0;   // an ordinary load is the default layout; ArmKeyAndLoad records its key after the load

        // NB-20: NPC hides are per-map (durable store: config.MapNpcHide). Restore the OUTGOING map's NPCs at load start;
        // the INCOMING map's saved prefs (hide-all / hide-markers / granular set) are re-applied from config once the load
        // settles - LoadNpcHideCache runs in the post-load reassert block, then PushMapState broadcasts + engages them.
        npcVisibility.Stop();

        // v0.7.227: resolve the active swap-stage bg. LoadStage sets BOTH PendingStageBg and ActiveStageBg together for
        // a swap; a plain zone load sets neither. So PendingStageBg==null at entry means this is a plain load → clear
        // any stale ActiveStageBg from a prior swap. ActiveStageBg is otherwise PERSISTENT (survives the load) so a
        // later "Set spawn" capture keys by the same bg. When set, spawns key by STAGE BG (unique) instead of the
        // shared donor territoryId - the fix for the "custom spawn applies to every map" leak.
        if (zoneLoad.PendingStageBg == null)
            zoneLoad.ActiveStageBg = null;
        var stageBg = zoneLoad.ActiveStageBg;
        if (!EarlyAccessEx6.IsEx6StageBg(stageBg))
        {
            pendingAutoCarpetForEx6 = false;   // 普通地图 / 其他舞台不自动开浮空地板
            pendingEx6Load = false;
        }

        // v0.7.340: name the CUTSCENE stage, not the donor territory. For a swap stage the territoryId is the donor
        // (e.g. the apartment), so GetZoneName(territoryId) printed "Ingleside Apartment" instead of the stage. Prefer
        // the stage name when this is a swap load; fall back to the territory name for a plain zone load.
        var zoneName = (stageBg != null ? cutscene.GetStageName(stageBg) : null) ?? zoneLoad.GetZoneName(territoryId);

        // Spawn resolution (shared with 「回到出生点」, see MovementController.ResolveSpawn). The dressing armed for this load counts.
        var spawn = movement.ResolveSpawn(territoryId, stageBg, dressing.ArmedRow, out var spawnFacing);

        // v0.7.348: for a cutscene swap stage the parenthetical should read the STAGE tag (e.g. "o1e1"), not the donor
        // territory id (999). Derive the tag from the stage bg's last path segment; fall back to the territory id for a
        // plain zone load.
        string loadTag = stageBg != null ? StageTagFromBg(stageBg) : territoryId.ToString();
        chat.Print("[HMSync] 正在加载 " + zoneName + "（" + loadTag + "）。");

        // Go synthetic BEFORE the zone changes - the filter must be up before we leave the real map, or the server
        // sees us at the synthetic coordinates. Idempotent (no-op if already synthetic on a subsequent load); aborts
        // the load if the filter can't engage.
        if (!EngageSyntheticSession()) return;

        // NB-32: CLEAN-SPAWN ON HOP (host). Stand THIS client up BEFORE the zone changes - the same relative timing
        // as the first-engage standup inside EngageSyntheticSession, which is exactly what makes peers spawn upright
        // on initial session load. EngageSyntheticSession does this once then early-returns on every subsequent hop,
        // so a mid-session hop needs the explicit call here. By stopping the seated broadcast BEFORE LoadZone, the
        // idle state propagates during peers' own load window, so they rebuild this body clean by construction rather
        // than squatting mid-air then being swept to idle post-settle (the old NB-31 approach). Mount-safe:
        // SanitiseLocalPosture no-ops on Mounted (not InPositionLoop/EmoteLoop). Purely local/behind the filter, so
        // the origin posture captured at first engage - and thus exit-time server reconciliation - is untouched.
        SanitiseLocalPosture("map-hop");

        var peerIndices = stateApply.GetPeerObjectIndices();
        zoneLoad.LoadZone(territoryId, peerIndices, spawn, spawnFacing);
        actorVisibility.Refresh();
        config.PushRecentZone(territoryId);   // legacy list (kept for migration)
        // v0.7.231: unified recent - a swap cutscene stage records by its bg (stageBg), a plain zone by territoryId.
        // This is why "I just visited the Correction Chamber" now shows up in Recent instead of the donor zone.
        // b271: a dressed load records the stage KEY (bg#row, as chips/favourites use) so the Recent chip reloads the
        // dressed version (furnished Valens, Valnain, ...) instead of the plain stage/territory.
        string? recentKey = stageBg;
        if (dressing.ActiveRow != 0)
            foreach (var st in cutscene.Stages) if (st.DressingRow == dressing.ActiveRow) { recentKey = st.Key; break; }
        config.PushRecentPlace(territoryId, recentKey);

        // v0.7.475 (was v0.7.429, supersedes S326u): reset the WEATHER (and BGM) pick per load.
        // The reset is still right but the REASON changed and the old wording is now false - PushMapState no
        // longer resolves a pick, it broadcasts the LIVE sky. Which is what makes the reset safe: on a fresh
        // load the live sky IS the new zone's native weather, so clearing the pick and reading reality agree.
        // (Under the old resolver the justification was "pick if legal, else native"; that ladder is gone.)
        // pick=0 is safe and correct:
        // it means "follow the new zone's own sky". Without this reset, a pick from map A (e.g. Snow) rode
        // into map B's broadcast; the host legality-gated it locally in Reassert (fell back to native - sunny),
        // but peers mirrored the illegal id verbatim → invalid render → the "peers stuck on none/atmospheric
        // while the host sees sunny skies" desync. Map load resets everyone to the zone default; subsequent
        // host picks sync as before.
        mapControl.ResetPicksForLoad();   // weather + BGM picks and the guest apply latches (see the BGM note below)
        // WEATHER-CRAM (2026-08-16): a crammed foreign sky (WeatherCramService restamp) must NOT ride across a map
        // change. The restamp hook keeps stamping the captured donor block every frame regardless of zone, so without
        // this the new map loads under the old zone's crammed sky (user report: "not cleared by map change"). Stop the
        // replay on load; the new zone's native recompute then owns the sky. (No-op if nothing was replaying.)
        mapSettings.TeardownWeatherForZoneChange();   // b295: undo the cram while the departing scene is still loaded
        mapSettings.ClearPreset();
        // b171: the b170 keyframe day-night GRAFT is a SEPARATE per-frame override from the static cram above — ClearPreset
        // only stops ReplayActive (the static restamp), not kfActive (the day-night graft). Like the static cram, the graft
        // restamps EnvState every frame regardless of zone, so without this a chip-tapped travelling-sun sky rode into the
        // next virtual map (operator report: "weather doesn't reset between weathers on a map hop"). Stop the graft here
        // exactly as the native zone-change poll does (StopKfGraftForZoneChange) — it KEEPS the captured set so the
        // donor→target travel flow (wxkfload → hop → wxkfreplay) still works; only the live graft stops. Once the override
        // is gone the pick-reset above + post-load reassert resolve the NEW zone's own default sky, which IS the "cycle to
        // the map's default weather on a map hop" behaviour the operator asked for.
        mapSettings.StopKfGraftForZoneChange();
        // NB-39: hand the reassert the active cutscene stage bg so it resolves the load-time native weather from the
        // STAGE's own authored .lvb, not the borrowed donor territory (interior donor = weather 0 = the "cutscenes all
        // pop as None/atmospheric" bug). null on a plain zone load → unchanged donor/TT resolution.
        mapSettings.ActiveStageBgForWeather = stageBg;

        mapControl.ArmReassert();   // S326: re-apply host map-state once the load settles (load clobbers weather/time)
        mapReveal.Arm();     // v0.7.448: reveal this map's HUD fog once the load settles (local; restored on exit)

        // v0.7.332: if this load is a cutscene stage (ActiveStageBg set by CutsceneStageService.LoadStage), carry the
        // stage bg path + name so peers run the same donor-load-with-bg-swap instead of loading only the donor territory.
        string bcastStageBg = zoneLoad.ActiveStageBg ?? "";
        string bcastStageName = "";
        if (bcastStageBg.Length > 0)
            foreach (var st in cutscene.Stages) if (st.Bg == bcastStageBg) { bcastStageName = st.Name; break; }

        _ = relay.SendZoneLoad(new ZoneLoadData
        {
            TerritoryId = territoryId,
            SpawnX = spawn.X, SpawnY = spawn.Y, SpawnZ = spawn.Z,
            StageBg = bcastStageBg,
            StageName = bcastStageName,
            DressingRow = dressing.ActiveRow,   // b260: promoted by ZoneWillChange inside LoadZone above (0 = plain)
        });

        ui.SetStatus("Zone: " + zoneName);
        // Only mention peers when there actually are some (solo sessions have none - "broadcast sent to peers" was a lie).
        chat.Print(stateApply.Peers.Count > 0 ? "[HMSync] 加载完成，已同步给成员。" : "[HMSync] 加载完成。");
    }

    private void DoReload()
    {
        if (!zoneLoad.IsZoneLoaded) { chat.Print("[HMSync] 当前没有加载地图。"); return; }
        var peerIndices = stateApply.GetPeerObjectIndices();
        zoneLoad.ReloadZone(peerIndices);
        actorVisibility.Refresh();
        chat.Print("[HMSync] 已重新加载地图。");
    }

    private void DoLeave()
    {
        if (!relay.IsSessionActive) { chat.Print("[HMSync] 当前不在会话中。"); return; }
        DoLeaveInternal(silent: false);
    }

    private void DoLeaveInternal(bool silent)
    {
        EndReconnect();   // b285: any teardown (stop, leave, error, give-up) ends an auto-reconnect in flight
        pendingAutoCarpetForEx6 = false;
        pendingEx6Load = false;
        // S289: AIRBORNE-STOP FIX. Do NOT revoke flight while still airborne over the foreign zone -
        // the moment IsFlightProhibited flips back to prohibited, the GAME force-relocates the airborne
        // actor to a "valid" position, which over flyable-but-not-walkable space (e.g. the Clyteum)
        // resolves to a point ~1000 yalms out. That was the air-stop-only OOB (ground stop never hit it
        // because there's no airborne actor to relocate). So we keep flight state intact through the
        // reload; Revert dismounts cleanly, and the deferred home-restore (S288) is the final authority
        // on position. Movement state is fully sanitized via noclip.Disable() BEFORE the reload (S292).
        // v0.7.328: snapshot peer origin positions before SanitizePeerStates clears the roster, so we can write them
        // back onto the frozen actors once the return settles (undoing the synthetic-coord freeze).
        retPeerOrigins = stateApply.SnapshotPeerOrigins();
        // b211: revert every own-body HDM disguise we applied to a peer's REAL body BEFORE the roster is cleared below.
        // Whole-session teardown (host SessionEnd / our stop-leave / disconnect) all land here rather than the per-peer
        // OnPeerLeft path, and disguiseSync.Reset() (later, after the roster clear) only despawns MIRROR PUPPETS — the
        // peer's real co-located body keeps the stale scene disguise until this explicit revert. Must precede
        // SanitizePeerStates (which clears the roster ResolveObjectIndex needs) and zoneLoad.Revert (peer object still live).
        // b212: capture the reverted indices so OnHomeRestoreComplete can RE-REVERT them after the reload settles — the
        // reload rebuilds each peer's real body and HDM re-asserts the disguise on that rebuild, stomping this pre-clear
        // revert (the "needs a manual HDM revert tap" residual). Indices survive the reload (firewall-pinned real peers).
        retDisguisedIndices = disguiseSync.RevertAllPeerDisguises();
        stateApply.SanitizePeerStates();
        sayFilter.Active = false;            // S328v: chat returns fully to normal once the session ends (stop/leave/crash all route here)
        packetFilter.RoomTrackingEnabled = false; packetFilter.RoomPassthrough = false; packetFilter.ClearRoster();   // D-16: stop tracking + pass-through, drop the register on session end

        // S328u - reset the host's per-session map overrides to neutral so nothing (experimental weather especially)
        // leaks into a LATER session. These are only ever SET by the map* handlers and were never reset, so a value
        // chosen in one session would persist in config and get re-broadcast to the next session's peers even after
        // the host's live state reset on zone load. Reset regardless of whether it was the weather-bug cause - a
        // set-but-never-reset value is a latent cross-session leak. Neutral defaults mirror the config initializers.
        config.MapWeatherId = 0;         // 0 = default/atmospheric
        config.MapWeatherDonor = 0;      // b183: clear the day/night graft donor (cross-session leak guard)
        config.MapWeatherForced = false; // NB-44: no explicit pick carries into a later session (cross-session leak guard)
        mapSettings.WeatherForced = false;
        config.MapTimeForced = false;
        config.MapEorzeaHour = 12;       // config default is noon, not 0
        config.MapEorzeaMinute = 0;
        config.MapBgmId = 0;             // 0 = none/default
        config.MapRemoveNpcs = false;
        config.MapHideQuestSigns = false;   // S328aa
        config.MapHiddenNpcDataIds.Clear();  // NB-20: reset the effective granular cache (durable per-map store is kept)
        npcVisibility.Stop();               // S328aa: restore all NPCs on session end
        config.Save();
        packetFilter.PassSayChat = false;    // S328i: stop passing spatial-chat packets once the session ends
        packetFilter.PassSayChatOut = false; // S328k: stop passing outbound chat once the session ends
        relay.SoloMode = false;              // S328f: clear solo flag on any teardown (stop/leave/crash all route here)
        mapSettings.DisableTimeOverride();   // S326v: never leave the player's clock frozen after a session ends
        mapSettings.TeardownWeatherForZoneChange();   // b295: undo (not just stop) any cram BEFORE the return reload below
        mapSettings.ToggleWxReplay(false);   // WEATHER-CRAM b97: never leave a crammed foreign sky replaying after a session ends
        // b156 AMBIENT-BLEED FIX: the handle-swap crams (wxcyclecram/wxskyswap/wxambswap/wxstarforce, incl. wxcity) are held
        // per-frame by their Tick* holders and are NOT covered by ToggleWxReplay above (that's the OLD b97 restamp cram, a
        // different mechanism). If not torn down HERE — before zoneLoad.Revert() below reloads the origin zone — ambActive
        // stays true across the return, so TickAmbientSwap crams the donor ambient into the returning apartment's fresh
        // EnvLocation, stranding it there (the "apt immersed in new ambient light" bleed). The per-frame territory poll only
        // catches this a few frames too late. Tear all four down now, in reverse-arm order (mirror of the zone-change poll).
        if (weatherCram.StarForceActive) weatherCram.StopStarForce();
        if (weatherCram.AmbientActive)  weatherCram.RestoreAmbientSet();
        if (weatherCram.SkyActive)      weatherCram.RestoreSkyCubemap();
        if (weatherCram.CycleActive)    weatherCram.StopCycleCram();
        // b171: the b170 keyframe day-night GRAFT is covered by NONE of the teardowns above — ToggleWxReplay(false) stops
        // the static restamp cram, and the four Stop*/Restore* calls handle the handle-swap crams; the graft (kfActive) is
        // a third, independent per-frame override. Left active, it keeps restamping EnvState and bleeds the grafted sky into
        // the RETURNING apartment the moment Revert() (below) reloads the origin zone — the exact "sanitise on exit
        // regardless of what it is" gap the operator flagged. Full-reset it here (mirrors the logout sanitise): stop the
        // graft, cancel any in-flight sweep, and drop the in-memory set. The saved keyframe LIBRARY persists on disk, so a
        // re-host re-grafts instantly via a chip tap / wxkfload — nothing durable is lost.
        mapSettings.ResetKeyframeGraftForSession();
        mapSettings.RestoreBgm();            // S327s: release our forced BGM so the real zone's music resumes (not a stuck synthetic track)
        config.MapBgmId = 0;                 // S327v: clear the stored pick so a re-host starts from the zone default, not a stale custom track
        mapControl.ResetGuestLatches();      // S327s / b184: a re-join re-engages BGM and the graft cleanly

        stateCapture.Stop();
        stateApply.Stop();
        detector.Stop();
        actorVisibility.Stop();
        disguiseSync.Reset();   // FEAT-R2: despawn every mirror puppet we spawned + clear the disguise caches on teardown
        lobbyNameplate.Reset();   // b195: revert any lobby-applied nameplates + forget cached peer names on session teardown
        lightsOut.RestoreAll();   // Q-0010: restore any suppressed dungeon lights/flames + clear intent on session teardown

        // S292: clear ALL movement state (flight, noclip, flat) BEFORE Revert. The flying mount's
        // movement controller writes the actor position EVERY frame while flight is active - it was
        // overwriting our restore SetPosition each tick (drift frozen at 72.4 for 30 frames). Flight
        // MUST be off before the restore poll runs, or the restore can never land. The S289 concern
        // (revoking flight while airborne triggers the game's relocate) is moot here: we reload the zone
        // immediately, and the held packet filter + deferred restore own the landing.
        // v0.7.259: no notification on auto-disable - movement modes dropping on leave is expected, not news.
        // S320: carpet is a session/map convenience - drop it on stop|leave too (notifies via its own
        // StatusReport; idempotent, so the ZoneWillChange fired by Revert's reload won't double-notify).
        movement.DisableAll();

        // v0.7.419 - POSTURE SANITISE ON EXIT. Same pattern as the mount/minion/ornament teardown:
        // clear any posture the player is in (whether inherited from origin or acquired during the
        // session) so it doesn't leak through Revert. Without this, a chair-sit acquired during HMS
        // persists → actor at origin in InPositionLoop with no furniture anchor → sunk into floor,
        // MoveController locked by mode → frozen for peers.
        // Covers both InPositionLoop (sit/groundsit/sleep) and EmoteLoop (lean/dance/cheers).
        SanitiseLocalPosture("exit");

        // v0.7.448 - MAP-REVEAL SANITISE ON EXIT. Restore every map we auto-revealed this session to its
        // recorded original discovery bytes (restore-to-snapshot, never to zero - genuine progress is
        // preserved), and delete the crash-recovery file. All stop/leave paths funnel here, so a clean exit
        // always sanitises; only a hard crash bypasses it, which the on-load crash-recovery sweep handles.
        mapReveal.SanitiseRevealedMaps();

        // v0.7.419 - release any locked gaze. DriveGazeSlot's release path (LookMode=0) fires in the
        // per-frame loop, but Stop() killed that loop above - so a Locked gaze that was on at Stop()
        // never gets its release call. ClearAll resets the static flags so the next session starts clean
        // and the zone reload's DrawObject rebuild doesn't inherit a stale look-at target.
        FaceControlState.ClearAll();

        // Q-0007b (b201): HDM OWN-BODY SANITISE ON SESSION TEARDOWN. disguiseSync.Reset() above dropped PEER mirror
        // puppets, but the DM's OWN-body HDM disguise — Scale + a vertical DrawOffset on our GameObject, plus any
        // in-progress possession pin — is HDM-owned and untouched by it. Those are plain GameObject fields that SURVIVE
        // the zone reload below (Revert rebuilds the DRAW object, not the logical GameObject), so on a session STOP (the
        // edge a DM hits constantly, which the b200 logout-only wiring missed) a wisp's downscale + raised elevation
        // stranded the DM mini + floating at origin. "Fine on relog" is NOT acceptable — baseline must return on session
        // end. Every stop/leave/host-end/disconnect funnels through DoLeaveInternal, so this is the right chokepoint.
        // Share IsZoneLoaded with the Revert on the next line so both read the same flag: pass restoreVisual=FALSE when a
        // zone is loaded (the reload reverts the MODEL, so we need only the cheap leak-field zeroing and must NOT queue a
        // redraw that races the reload); pass TRUE when no zone is loaded (Revert is skipped, so HDM reverts the model
        // itself via its own redraw — safe: HDM excludes the local index from model re-assertion, GuiseService.cs:1027).
        // Sub-ms field writes on the common (zone-loaded) path → no exit stutter. Additive + HDM-optional (guarded).
        if (hdm.SanitizeSelfSupported)
        {
            bool restoreVisual = !zoneLoad.IsZoneLoaded;
            hdm.SanitizeSelf(restoreVisual);
            log.Information("[HMSync] HDM own-body sanitised on session teardown (restoreVisual=" + restoreVisual + ").");
        }

        dressing.Clear();   // b260: Revert reloads via loadZoneHook.Original (no ZoneWillChange) - tear down while the scene lives
        if (zoneLoad.IsZoneLoaded) zoneLoad.Revert();

        // S301: filter must end OFF after any stop/leave, via exactly one owner: the deferred restore poll
        // (OnHomeRestoreComplete → Disable once settled) OR an inline disable here. Skip inline ONLY when
        // the poll is armed and will own it. Idempotent (IsActive-gated), safe from any entry path.
        if (packetFilter.IsActive && !zoneLoad.HomeRestoreArmed)
        {
            packetFilter.Disable();
            if (!silent) chat.Print("[HMSync] 封包过滤已关闭。");
        }

        _ = relay.Disconnect();

        if (!silent)
        {
            ui.SetStatus("Disconnected");
            chat.Print("[HMSync] 已离开会话。");
        }
    }

    // /hms stop - slash-command ONLY (never wired to the GUI), so it's always a deliberate keystroke. For the HOST
    // this now TERMINATES the session for EVERYONE: it emits the SessionEnd control frame (every peer receives it and
    // runs DoLeaveInternal → "Host ended the session"), then tears down locally. For a non-host (or solo) it's just a
    // leave - same as the GUI button and /hms leave. The GUI's leave/stop button stays DoLeave (you leave, session
    // lives on; if you were host, relay auto-transfers to the next peer). This gives the host a deliberate, explicit
    // "end it for all" lever that a stray button-tap can't trigger.
    private void DoStop()
    {
        if (!relay.IsSessionActive) { chat.Print("[HMSync] 当前不在会话中。"); return; }
        if (relay.IsConnected && relay.IsHost)
        {
            chat.Print("[HMSync] 正在为所有人结束会话…");
            // Send SessionEnd and let it flush BEFORE local teardown - DoLeaveInternal calls Disconnect(), which
            // closes the socket, so a fire-and-forget SessionEnd could be dropped before peers receive it. Chain the
            // teardown onto the send's completion (back on the main thread). Bounded: SendSessionEnd is best-effort.
            _ = relay.SendSessionEnd().ContinueWith(_ => RunOnMainThread(() => DoLeaveInternal(silent: false)));
            return;
        }
        DoLeaveInternal(silent: false);   // non-host / solo → plain leave (same as the GUI button and /hms leave)
    }

    private void DoStatus()
    {
        chat.Print("[HMSync] === 状态 ===");
        chat.Print("[HMSync] 中继连接：" + (relay.IsConnected ? "已连接" : "未连接"));
        chat.Print("[HMSync] 房间：" + (relay.RoomId.Length > 0 ? relay.RoomId : "无"));
        chat.Print("[HMSync] 房主：" + (relay.IsHost ? "是" : "否"));
        chat.Print("[HMSync] 封包过滤：" + (packetFilter.IsActive ? "开" : "关"));
        chat.Print("[HMSync] 飞行：" + (noclip.FlightActive ? "开" : "关") + "　穿墙：" + (noclip.NoclipActive ? "开" : "关"));
        // NB-37: name/id-tag a loaded cutscene by ITS stage (Doma castle finale / e3e4), not the donor territory it swapped
        // into — uniform with the Zone: header and the "Loading …" notice. Plain zone loads keep territory name + id.
        string statusZone;
        if (!zoneLoad.IsZoneLoaded) statusZone = "none";
        else if (zoneLoad.ActiveStageBg != null)
            statusZone = (cutscene.GetStageName(zoneLoad.ActiveStageBg) ?? zoneLoad.GetZoneName(zoneLoad.CurrentLoadedZone))
                + " (" + StageTagFromBg(zoneLoad.ActiveStageBg) + ")";
        else
            statusZone = zoneLoad.GetZoneName(zoneLoad.CurrentLoadedZone) + " (" + zoneLoad.CurrentLoadedZone + ")";
        chat.Print("[HMSync] 地图：" + statusZone);
        chat.Print("[HMSync] 成员数：" + stateApply.Peers.Count);
    }

    // 已在某张 8.0 地图（或正在加载它）时再点同一张：同一舞台路径重跑 CreateScene 会在原生场景重建中访问已释放的对象而崩溃
    // （2026-12-08 v7t1 → v7t1）。不同 8.0 地图之间互跳不受影响。已加载完成时改为回到出生点，加载中则忽略这次点击。
    private bool TryReuseLoadedEx6Stage(CutsceneStageService.Stage stage)
    {
        if (!stage.EarlyAccess || !relay.IsSessionActive) return false;
        if (!string.Equals(zoneLoad.ActiveStageBg, stage.Bg, StringComparison.Ordinal)) return false;
        if (zoneLoad.IsTransitioning || (pendingEx6Load && !zoneLoad.IsZoneLoaded))
        {
            chat.Print("[HMSync] 该地图正在加载，请稍候。");
            return true;
        }
        if (!zoneLoad.IsZoneLoaded) return false;
        chat.Print("[HMSync] 已在该地图中，不重新加载场景，改为回到出生点。");
        movement.ReturnToSpawn();
        return true;
    }

    // ── v0.7.415: clear the local posture at session engage. QUIETLY. ─────────────────────────────
    //
    // v0.7.413/414 played the get-up timeline (644/655) to make the transition observable to the
    // detector, so it would emit a StandupEpoch. That worked - the detector saw it - but it was the
    // wrong shape twice over:
    //   • it played a visible stand-up animation nobody asked for, and
    //   • the receiver could not act on the standup anyway: its gate is
    //         if (data.StandupTimelineId > 0 && info.EmoteActive)
    //     and EmoteActive is set in exactly ONE place - when HMS itself applies an emote. A peer whose
    //     puppet is seated because the player GENUINELY WAS seated has EmoteActive false, so the
    //     standup is received, the epoch is consumed, and nothing happens.
    //
    // The real situation: A is not standing up. A is ALREADY STANDING - B just does not know, because
    // B's puppet inherited a true seated state from before the session and HMS has no path to clear a
    // pose it did not create. That is a RECEIVER problem, fixed at bind (see
    // StateApplyService.ReconcileInheritedPose), so the sender does not need to perform anything.
    //
    // So this is now the minimum: drop the posture locally, no animation, no broadcast theatre.
    // v0.7.419 - sanitise the local player's posture to standing/idle. Used at BOTH engage (clear
    // origin posture before loading the synthetic zone) and exit (clear any posture acquired during
    // the session before Revert). Covers both posture families:
    //   • InPositionLoop (ConditionMode 11): Sit, Sit on Ground, Sleep, Stand Up - 15 rows
    //   • EmoteLoop (ConditionMode 3): dances, cheers, /lean, persistent emotes - 97 rows
    // Do NOT widen to "any non-Normal mode." Mounted, Crafting, Gathering have their own tested
    // teardown paths (mount sanitise, noclip.Disable). The two loop families are the posture families.
    //
    // When force=true (post-settle), clear Mode/EmoteId/DrawOffset/BaseOverride UNCONDITIONALLY.
    // The zone reload in Revert rebuilds the actor from the client's internal character cache, which
    // may hold the PRE-SESSION state (seated) even though the entry sanitise cleared it - the entry
    // sanitise wrote Mode=Normal onto the live object, but the cache was never updated. So after the
    // reload, Mode can be InPositionLoop again even though the player was standing throughout the
    // session. The post-settle call fires after the rebuild, on the settled actor, and must clear
    // regardless of what the isPosture guard thinks.
    // v0.7.449 - evictBaseLane: whether to stomp the base lane to idle (PlayTimeline(3)) to evict a
    // lingering seated/emote pose clip. null = follow isPosture (the default: a real seated/emote posture
    // needs the evict; a plain standing state does not). Callers pass false to force-clear mode/emote/
    // draw-offset over a STANDING cpose without the idle stomp that would flicker folded-arms on exit.
    private unsafe void SanitiseLocalPosture(string context, bool force = false, bool? evictBaseLane = null)
    {
        var player = objectTable.LocalPlayer;
        if (player == null) { log.Debug("[HMSync] [POSE] " + context + ": no local player"); return; }
        var ch = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address;
        if (ch == null) { log.Debug("[HMSync] [POSE] " + context + ": null character"); return; }

        var currentMode = ch->Mode;
        var currentParam = ch->ModeParam;

        bool isPosture = currentMode == CharacterModes.InPositionLoop
                      || currentMode == CharacterModes.EmoteLoop;

        if (!isPosture && !force)
        {
            log.Debug("[HMSync] [POSE] " + context + ": no posture to clear (Mode=" + currentMode + "/" + currentParam + ")");
            return;
        }

        ch->EmoteController.EmoteId = 0;
        ch->SetMode(CharacterModes.Normal, 0);
        ch->Timeline.BaseOverride = 0;
        ((FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)player.Address)->SetDrawOffset(0f, 0f, 0f);

        // v0.7.417 - CLEAR THE BASE LANE TOO, or we broadcast a seated emote one frame later.
        //
        // Clearing Mode is instant; the base-lane CLIP is not. TimelineIds[0] keeps holding 3132
        // (emote/s_pose01_loop - the chair-sit POSE variant) for a frame or two. detector.Reset() has
        // just baselined lastTimelineId to that same 3132, so on the next tick:
        //   • timelineChanged is FALSE  -> the standup branch cannot fire, and
        //   • the modeChanged branch finds 3132 in emoteTimelineIds (it belongs to emote 95) and
        //     broadcasts emote 95. Its EmoteMode's ConditionMode is InPositionLoop, so the receiver
        //     does SetMode(InPositionLoop) - a visible SIT-DOWN animation, and the puppet sticks.
        // That is the "loads standing, then sits back down" symptom exactly.
        //
        // PlayTimeline(3) = normal/idle. Verified against the sheet: NO emote lists timeline 3 among
        // its ActionTimelines, so it cannot be misread as an emote - the detector falls through to
        // emoteId = 0. Base-lane eviction is correct here; we are deliberately dropping the pose, and
        // idle is what the game settles on by itself a frame later anyway. No visible animation.
        //
        // v0.7.449 - but the eviction is only wanted when there's a SEATED/EMOTE clip to evict. When
        // force-clearing on exit while the player is merely STANDING in a cpose (e.g. folded arms),
        // PlayTimeline(3) pushes neutral idle for one cycle and the game's cpose reasserts folded-arms
        // the next cycle - a one-cycle arms-drop flicker. A numeric timeline-id gate does NOT work: the
        // standing cpose clips (idle_sp/*, ids 210…11271) and the seated emote-pose clips (emote/*_pose,
        // ids 1065+) overlap in id space with no clean boundary. So the caller decides: evictBaseLane is
        // passed true only when the posture being cleared is genuinely seated/emote (a real posture, or
        // the forced exit case where the ORIGIN was seated), and false when force-clearing over a plain
        // standing cpose. When not forced, isPosture already implies a real seated/emote posture, so the
        // default follows isPosture.
        if (evictBaseLane ?? isPosture)
            ch->Timeline.TimelineSequencer.PlayTimeline(3);

        log.Debug("[HMSync] [POSE] " + context + ": cleared posture (was " + currentMode + "/" + currentParam +
            (force ? ", forced" : "") + ")");
    }

    // v0.7.420 - SERVER-ACK + ORIGIN RESTORE. Two jobs in one:
    // 1. Tell the server we left the origin posture (the filter prevented it hearing the standup).
    // 2. Re-enter the origin posture so the player returns to exactly where they started.
    //
    // For InPositionLoop (sit/groundsit/sleep): two-step via AgentEmote.
    //   Step 1: re-enter the posture client-side → execute emote 50 (/sit toggle) → from
    //           InPositionLoop this is a standup → server clears InPositionLoop → both agree standing.
    //   Step 2: re-execute the origin emote (50/52/88) → normal sit-down → server processes it →
    //           both agree seated → player is back where they started.
    // For EmoteLoop (lean/dance): server doesn't track these - just re-execute the origin emote.
    private unsafe void ServerAckStandup()
    {
        try
        {
            var lp = objectTable.LocalPlayer;
            if (lp == null) return;
            var ch = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)lp.Address;
            var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentEmote.Instance();
            if (agent == null) return;

            if (originMode == CharacterModes.InPositionLoop)
            {
                // Step 1: re-enter the posture the server thinks we're in, then toggle to standup.
                ch->SetMode(originMode, originModeParam);
                log.Debug("[HMSync] [POSE] server-ack: re-entered " + originMode + "/" + originModeParam);

                agent->ExecuteEmote(50, addToHistory: false);
                log.Debug("[HMSync] [POSE] server-ack: step 1 - standup (emote 50 toggle)");

                // Step 2: re-execute the origin emote to restore the pose.
                // Both sides now agree we're standing, so this is a normal sit-down.
                if (originEmoteId > 0)
                {
                    agent->ExecuteEmote(originEmoteId, addToHistory: false);
                    log.Debug("[HMSync] [POSE] server-ack: step 2 - restore (emote " + originEmoteId + ")");
                }
            }
            else if (originMode == CharacterModes.EmoteLoop)
            {
                // EmoteLoop (lean, dance) - server doesn't track these. Just re-execute.
                if (originEmoteId > 0)
                {
                    agent->ExecuteEmote(originEmoteId, addToHistory: false);
                    log.Debug("[HMSync] [POSE] server-ack: restored EmoteLoop (emote " + originEmoteId + ")");
                }
                else
                {
                    ch->SetMode(CharacterModes.Normal, 0);
                    log.Debug("[HMSync] [POSE] server-ack: cleared EmoteLoop (no emote ID)");
                }
            }
        }
        catch (Exception ex)
        {
            log.Warning("[HMSync] [POSE] server-ack failed: " + ex.Message);
        }
    }

    // ── S326f: session participants (Wholist-style) + host per-peer actions ──────────────────────────────────────
    // Resolves each registered peer to its live PlayerObject for name/world/FC/distance. Runs per-frame from the UI;
    // kept cheap (object-table lookups, no allocation beyond the list). Unresolved peers (not yet streamed in) show
    // their last-known name with blank world/FC and distance -1.
    private System.Collections.Generic.List<HMSync.UI.HMSyncUI.ParticipantRow> BuildParticipantList()
    {
        var rows = new System.Collections.Generic.List<HMSync.UI.HMSyncUI.ParticipantRow>();
        var local = objectTable.LocalPlayer;

        // Entry #1 is always the local player (the host, or yourself if you joined) - full designator, no actions on
        // self. This replaces the old "just you so far" placeholder text with a real first row.
        if (local != null)
        {
            var selfRow = new HMSync.UI.HMSyncUI.ParticipantRow
            {
                PeerId = "",                       // empty = self, UI shows no action buttons
                Name = local.Name.TextValue,
                World = WorldName(local.HomeWorld.RowId),
                Fc = "",
                Distance = 0f,
                Resolved = true,
                IsSelf = true,
            };
            unsafe
            {
                var lc = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)local.Address;
                selfRow.Fc = lc->FreeCompanyTagString;
            }
            rows.Add(selfRow);
        }

        // Remote peers, in join order (stable per peer via JoinSequence).
        var ordered = new System.Collections.Generic.List<PeerInfo>(stateApply.Peers.Values);
        ordered.Sort((a, b) => a.JoinSequence.CompareTo(b.JoinSequence));
        foreach (var info in ordered)
        {
            var row = new HMSync.UI.HMSyncUI.ParticipantRow
            {
                PeerId = info.PeerId,
                Name = info.CharacterName,
                World = "",
                Fc = "",
                Distance = -1f,
                Resolved = false,
                IsSelf = false,
            };
            if (info.ObjectIndex.HasValue)
            {
                var obj = objectTable[info.ObjectIndex.Value];
                if (obj is Dalamud.Game.ClientState.Objects.SubKinds.IPlayerCharacter pc)
                {
                    row.Name = pc.Name.TextValue;
                    row.World = WorldName(pc.HomeWorld.RowId);
                    unsafe
                    {
                        var chara = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)pc.Address;
                        row.Fc = chara->FreeCompanyTagString;
                    }
                    if (local != null)
                        row.Distance = (local.Position - pc.Position).Length();
                    // v0.7.430 - camera-relative bearing for the compass arrow (Wholist's formula,
                    // DataStructures/PlayerInfoSlim.cs CameraRelativeDirection): the vector FROM the peer
                    // TO the local player, atan2(Δz,Δx), rotated into screen space by the active camera's
                    // horizontal angle + π. Camera-relative (not player-facing) so the arrow points the way
                    // you'd turn the screen to look at them - the intuitive "which way is my friend" readout.
                    // Works on synthetic maps because peer bodies carry real positions under the firewall.
                    unsafe
                    {
                        try
                        {
                            var cam = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager.Instance();
                            var active = cam != null ? cam->GetActiveCamera() : null;
                            if (active != null && local != null)
                            {
                                var d = local.Position - pc.Position;
                                row.Bearing = Math.Atan2(d.Z, d.X) + active->DirH + Math.PI;
                            }
                        }
                        catch { row.Bearing = null; }
                    }
                    row.Resolved = true;
                }
            }
            rows.Add(row);
        }

        // Mark the host and pin them to #1. Host is self when we hold it; otherwise the transfer-tracked host, falling
        // back to the earliest peer by join order (covers succession and fresh joins before any transfer is seen).
        int hostIdx = -1;
        if (relay.IsHost) hostIdx = rows.FindIndex(r => r.IsSelf);
        else if (!string.IsNullOrEmpty(currentHostPeerId)) hostIdx = rows.FindIndex(r => r.PeerId == currentHostPeerId);
        if (hostIdx < 0) hostIdx = rows.FindIndex(r => !r.IsSelf);
        if (hostIdx >= 0)
        {
            var hr = rows[hostIdx]; hr.IsHost = true; rows[hostIdx] = hr;
            if (hostIdx != 0) { rows.RemoveAt(hostIdx); rows.Insert(0, hr); }
        }
        return rows;
    }

    // World-name cache (RowId → name), built lazily from the World sheet.
    private System.Collections.Generic.Dictionary<uint, string>? worldNames;
    private string WorldName(uint worldRowId)
    {
        if (worldNames == null)
        {
            worldNames = new System.Collections.Generic.Dictionary<uint, string>();
            try
            {
                var sheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.World>();
                if (sheet != null)
                    foreach (var w in sheet)
                    {
                        var n = w.Name.ToString();
                        if (!string.IsNullOrWhiteSpace(n)) worldNames[w.RowId] = n;
                    }
            }
            catch { /* fall through */ }
        }
        return worldNames.TryGetValue(worldRowId, out var name) ? name : "";
    }

    // Host summons a peer to their position. NOTE: requires a relay message the peer acts on (teleport-to-coords via
    // the same SetPosition path). The relay wire for this is NOT yet implemented - this is a stub that reports the
    // intent so the UI is present; the actual summon lands with the relay-side command. (§E session-management.)
    private void DoSummonPeer(string peerId)
    {
        if (!relay.IsHost) { chat.Print("[HMSync] 只有房主可以召唤成员。"); return; }
        if (config.ShowDebugCommands)
            chat.Print("[HMSync] 已请求召唤成员 " + peerId + "，但中继暂不支持召唤。");
        // TODO(§E): relay.SendSummon(peerId, hostPosition); peer applies via SetPosition on receipt.
    }

    // Host removes + bans a peer. The relay drops their connection, bans the ContentId for the room's life, and
    // broadcasts PeerLeft; the kicked client receives Error code 5 and tears down.
    private void DoKickPeer(string peerId)
    {
        if (!relay.IsHost) { chat.Print("[HMSync] 只有房主可以移出成员。"); return; }
        chat.Print("[HMSync] 正在将 " + PeerName(peerId) + " 移出房间。");
        _ = relay.SendKick(peerId);
    }

    private void DoRoomPassword(string? arg)
    {
        if (!relay.IsHost) { chat.Print("[HMSync] 只有房主可以设置房间密码。"); return; }
        var pw = arg?.Trim() ?? "";
        chat.Print("[HMSync] 房间密码" + (pw.Length == 0 ? "已清除" : "已设置") +
            "，但中继暂不支持，目前不生效。");
        // TODO(§E): relay.SetRoomPassword(pw); server rejects joins without the matching password.
    }

    private void DoRoomLock(string? arg)
    {
        if (!relay.IsHost) { chat.Print("[HMSync] 只有房主可以锁定房间。"); return; }
        var on = (arg?.Trim() ?? "").Equals("on", StringComparison.OrdinalIgnoreCase);
        chat.Print("[HMSync] 房间锁定" + (on ? "已开启" : "已关闭") +
            "，但中继暂不支持，目前不生效。");
        // TODO(§E): relay.SetRoomLocked(on); server refuses new joiners while locked.
    }

    // Host hands the session to a specific peer. The relay reassigns the host role and broadcasts HostTransfer; we
    // drop IsHost when that broadcast returns. (Explicit pick - distinct from leave-driven auto-succession.)
    private void DoTransferHost(string peerId)
    {
        if (!relay.IsHost) { chat.Print("[HMSync] 只有房主可以转让房主。"); return; }
        chat.Print("[HMSync] 正在把房主转让给 " + PeerName(peerId) + "。");
        _ = relay.SendHostTransfer(peerId);
    }

    // Resolve a relay PeerId to a display name for notifications/menus; falls back to the id if not yet resolved.
    private string PeerName(string peerId)
        => stateApply.Peers.TryGetValue(peerId, out var pi) && !string.IsNullOrEmpty(pi.CharacterName) ? pi.CharacterName : peerId;

    // ── Relay events (background thread → main thread) ──

    private void OnPeerJoined(string peerId, ulong contentId, string characterName)
    {
        RunOnMainThread(() =>
        {
            // Register in the roster immediately so the participant list reflects the peer in the LOBBY (pre-load) -
            // the roster used to be built only from the transform stream, which no longer flows before zone-load. The
            // relay now stamps identity (ContentId + CharacterName) on PeerJoined, so a co-located lobby peer resolves
            // to their real character (name/world/FC) at once via RegisterPeer's ContentId bind. entityId is derived on
            // resolve, so 0 here is fine; the transform path later updates this same entry in place (preserving order).
            stateApply.RegisterPeer(peerId, contentId, 0, characterName);

            // S327: binding is now driven by the transform stream (each peer's transforms carry their stable ContentId;
            // StateApplyService creates the peerInfos entry and the per-frame resolve loop binds by ContentId once the
            // character is in render range). So we no longer guess a body from the object table here - that was the
            // fragile positional/name path (the residential-district misattribution). Just announce the connection; the
            // participant list will fill in the name once the peer's identity resolves.
            chat.Print("[HMSync] " + (string.IsNullOrEmpty(characterName) ? "一位成员" : characterName) + " 加入了会话。");

            // S331 (late-join signal fix): when a peer joins, re-send our FULL current state once so the newcomer
            // catches up on everything set-once-static - our Moniker name, held emote/cpose stance, mount, minion,
            // ornament, weapon-drawn, and (if we're the host) map-state. WARM/COLD are strictly change-gated (no
            // heartbeat), so anything we set BEFORE they joined is invisible to them without this re-offer. EVERY peer
            // does this (not just the host) - a guest's appearance/pose/mount matters to the newcomer too. Existing
            // peers are unaffected (one-shots are epoch-gated, level-states are idempotent). Also re-send the zone
            // (host only) so the newcomer loads the right map - see RequestZoneResend below.
            stateCapture.RequestFullResend();
            if (relay.IsHost) RequestZoneResend();
            disguiseSync.BroadcastFullState();   // FEAT-R2: re-offer our current disguise + puppets so the newcomer catches up
            lobbyNameplate.RequestRebroadcast();   // b195: re-offer our lobby nameplate so the newcomer sees our chosen name
            lightsOut.BroadcastFullState();   // Q-0010: re-offer any active dungeon lights-out so the newcomer blacks out too
        });
    }

    // S331 (late-join signal fix): the host re-broadcasts the CURRENT zone-load so a newcomer loads the right map.
    // Zone-load is a one-shot EVENT (ZoneLoadExecute), not lane state, so it isn't caught by the WARM/COLD/HOST
    // re-send - it needs its own re-offer. The receiver skip-guard (OnZoneLoadReceived) makes this safe to broadcast:
    // a peer ALREADY in the target zone ignores it (no disruptive reload), while the newcomer (not yet there) loads it.
    private void RequestZoneResend()
    {
        if (!relay.IsHost) return;
        uint territory = zoneLoad.CurrentLoadedZone;
        if (territory == 0 || !zoneLoad.IsZoneLoaded) return;   // no zone loaded → nothing to catch up

        // Re-resolve the spawn the same way DoLoad did (user spawn for this territory, else curated/LGB spawn).
        System.Numerics.Vector3 spawn;
        if (config.UserSpawns.TryGetValue(territory, out var us) && us.Length >= 3)
            spawn = new System.Numerics.Vector3(us[0], us[1], us[2]);
        else
            spawn = zoneLoad.ResolveSpawnPoint(territory);

        // v0.7.332: carry the stage bg + name for a cutscene so a late-joiner runs the donor-load-with-bg-swap too.
        string rsStageBg = zoneLoad.ActiveStageBg ?? "";
        string rsStageName = "";
        if (rsStageBg.Length > 0)
            foreach (var st in cutscene.Stages) if (st.Bg == rsStageBg) { rsStageName = st.Name; break; }

        _ = relay.SendZoneLoad(new ZoneLoadData
        {
            TerritoryId = territory,
            SpawnX = spawn.X, SpawnY = spawn.Y, SpawnZ = spawn.Z,
            StageBg = rsStageBg,
            StageName = rsStageName,
            DressingRow = dressing.ActiveRow,   // b260: a late joiner layers the same dressing
        });
        log.Information("[HMSync] Re-sent zone-load (territory " + territory + ") to catch up a joining peer.");
    }

    private void OnPeerLeft(string peerId) => RemovePeerFromSession(peerId, "离开了会话。");

    // b248: shared departing-peer teardown. Both the relay's clean LeaveRoom (OnPeerLeft) AND the heartbeat-timeout
    // reaper (below) funnel here, so a silent drop the relay never announced is cleaned up identically to a graceful
    // leave. Early-returns if the peer is already gone, so a leave + a timeout for the same peer can't double-chat.
    // `reason` is the chat tail.
    private void RemovePeerFromSession(string peerId, string reason)
    {
        RunOnMainThread(() =>
        {
            // S322: announce by name (was a nameless "Peer disconnected."). Grab the name before unregister.
            if (!stateApply.Peers.TryGetValue(peerId, out var info)) return;   // already removed - nothing to tear down
            string who = string.IsNullOrEmpty(info.CharacterName) ? "一位成员" : info.CharacterName;
            if (info.ContentId != 0) disguiseSync.OnPeerDeparted(info.ContentId);   // FEAT-R2: revert disguise + despawn their mirror puppets (before unregister drops the roster entry)
            if (info.ContentId != 0) lobbyNameplate.OnPeerDeparted(info.ContentId);   // b195: forget their cached lobby nameplate (ClearName below restores the real plate)
            if (info.ObjectIndex.HasValue)
            {
                actorVisibility.UnregisterPeer(info.ObjectIndex.Value);
                moniker.ClearName(info.ObjectIndex.Value);   // S328x: restore the departing peer's real nameplate
            }
            stateApply.UnregisterPeer(peerId);
            chat.Print("[HMSync] " + who + " " + reason);
        });
    }

    // b248: heartbeat-timeout reaper cadence + threshold. A live peer sends a HOT frame at least every KeepaliveSecs (2s)
    // during a session, so ~15s of silence (7.5 missed keepalives) means a genuine drop the relay never sent a leave
    // for - NOT normal lag. Only run while a map is loaded (HOT flows only then); a bare lobby is legitimately silent.
    private long lastPeerReapTick;
    private const long PeerReapCheckMs = 2000;
    private const long PeerHeartbeatTimeoutMs = 15000;
    private void ReapTimedOutPeers()
    {
        if (!relay.IsConnected || !zoneLoad.IsZoneLoaded) return;   // HOT only flows in an active (map-loaded) session
        long nowTick = Environment.TickCount64;
        if (nowTick - lastPeerReapTick < PeerReapCheckMs) return;
        lastPeerReapTick = nowTick;
        var timedOut = stateApply.CollectTimedOutPeerIds(PeerHeartbeatTimeoutMs);
        for (int i = 0; i < timedOut.Count; i++)
            RemovePeerFromSession(timedOut[i], "长时间没有信号，已移出会话。");
    }

    // The current host's relay PeerId - tracked so the roster can pin + amber-tint the host on everyone's screen. Set
    // to self when we hold host and updated on explicit HostTransfer; succession-on-leave and fresh joins fall back to
    // first-by-join-order in BuildParticipantList.
    private string currentHostPeerId = "";

    private void OnHostTransfer(string newHostId)
    {
        RunOnMainThread(() =>
        {
            currentHostPeerId = newHostId;
            if (newHostId == relay.LocalPeerId)
            {
                // S330c (Stage 2b): INHERIT map-state on promotion. Before becoming host, this client was a guest
                // applying the old host's HostUpdates. If we now stamp our OWN MapState (which is default/empty - we
                // never authored map-state as a guest), our first HostUpdate would wipe the scene's weather/time/BGM
                // AND restart the epoch. So seed our MapState from the last map-state we APPLIED - same values, and
                // the epoch continues from where the old host left off (our next change is inheritedEpoch+1).
                var inherited = stateApply.LastAppliedMapState;
                if (inherited != null) mapControl.InheritHostState(inherited);
                relay.IsHost = true;
                chat.Print("[HMSync] 你现在是房主，可以用 /hms load 切换地图。");
            }
            else
            {
                // v0.7.431 - DEMOTION: the missing half of the transfer. If we currently hold host and
                // the role is moving to someone else, drop authority. Everything downstream (GUI host
                // view, host-command guards, weather/BGM authority via HasMapAuthority, CanLoad) reads
                // relay.IsHost live, so they revert to guest behaviour the instant this flips - no
                // per-consumer plumbing. Pure authority swap: no map movement, we keep the zone we're on.
                // Symmetric with the promotion branch above. Also reset the map-state apply gate: as the
                // prior host our lastAppliedMapEpoch tracked our OWN outbound epoch, and the new host's
                // epoch continues that sequence - so its next change could land at an epoch we already
                // equal and get ignored, leaving our scene stale. ForceMapStateReapply() re-opens the
                // gate so we mirror the new host's next broadcast.
                if (relay.IsHost)
                {
                    relay.IsHost = false;
                    stateApply.ForceMapStateReapply();
                    // NB-45: RELINQUISH MAP-STATE AUTHORITY on demotion. The epoch gate (StateApplyService) has NO
                    // host-identity check — it trusts the invariant "a nonzero epoch only comes from the host; peers
                    // leave it 0". But our stateCapture kept stamping our epoch on every outbound frame, and demotion
                    // never zeroed it, so after a transfer TWO senders carried a nonzero epoch: the new host, and us
                    // frozen at our last epoch E_A (we stop bumping it once HasMapAuthority is false). When E_A collides
                    // with — or sits above — the new host's inherited epoch, peers latch OUR stale map-state (usually the
                    // forced=false native baseline → SetWeatherNativeOnly → zone default) and IGNORE the new host's
                    // same-epoch frames: the scene "resets to default and won't change" until the new host bumps its
                    // epoch clear past E_A (which is exactly why a city-preset / time-shift "kicks weather sync back
                    // in"). Zero our epoch so peers see epoch 0 from us and ignore our map-state, like any other guest.
                    stateCapture.MapState.Epoch = 0;
                    // Also clear our own weather change-guard: ForceMapStateReapply only re-opens the epoch gate; the
                    // (weather,donor) latch inside ApplyMapState is separate, so without this the new host's first
                    // broadcast could be skipped if its (weather,donor) happens to match our stale latch.
                    mapControl.ResetWeatherLatch();
                    log.Information("[HMSync] Demoted from host on transfer - now a guest, mirroring the new host (epoch relinquished).");
                }

                var shortId = newHostId.Length >= 6 ? newHostId[..6] : newHostId;
                // Try to find peer name
                string hostName = shortId;
                foreach (var (id, info) in stateApply.Peers)
                {
                    if (id == newHostId)
                    {
                        hostName = info.CharacterName;
                        break;
                    }
                }
                chat.Print("[HMSync] 房主已转给 " + hostName + "。");
            }
        });
    }

    private void OnRoomJoined(RoomJoinedData data)
    {
        RunOnMainThread(() =>
        {
            log.Information("[HMSync] Room joined. Zone=" + data.CurrentZoneId + " Peers=" + data.PeerIds.Length);
            if (relay.Reconnecting) { CompleteReconnect(); return; }   // b285: rejoined after a drop - no lobby flow

            // Fresh room → drop any roster that survived (e.g. an unclean disconnect that skipped teardown). The
            // fanned PeerJoined frames that populate this room arrive AFTER RoomJoined, so clearing here is safe.
            stateApply.ClearRoster();
            currentHostPeerId = relay.IsHost ? relay.LocalPeerId : "";   // self if we host; else fall back to join order

            // Admission confirmed by the relay (not just connect-ok) - announce the lobby HERE so a refusal
            // (wrong password / no host nearby / already hosting) never prints a false "joined". Host vs peer per
            // the relay's authoritative IsHost.
            if (relay.IsHost)
            {
                ui.SetStatus("Hosting");
                chat.Print("[HMSync] 房间已开启。等成员到齐后加载地图即可开始。");
            }
            else
            {
                ui.SetStatus("Joined");
                chat.Print("[HMSync] 已加入，等待房主加载地图。");
            }

            // S327: no positional pairing here anymore. The old code walked the object table and paired the Nth nearby
            // player with the Nth relay PeerId - random (the orderings are unrelated), stranger-polluted, and it dropped
            // unmatched PeerIds when fewer characters were loaded than peers (exactly the cross-map case). Binding is now
            // driven by the transform stream: each peer's transforms carry their stable ContentId, StateApplyService
            // creates the peerInfos entry, and the per-frame resolve loop binds by ContentId once the character is in
            // render range. Visibility is registered at bind time in the resolve loop, not here.

            // Auto-load zone if room has one active
            if (data.CurrentZoneId > 0)
            {
                var zoneName = zoneLoad.GetZoneName(data.CurrentZoneId);
                chat.Print("[HMSync] 正在自动加载地图：" + zoneName);

                var peerIndices = stateApply.GetPeerObjectIndices();
                zoneLoad.LoadZone(data.CurrentZoneId, peerIndices,
                    new FFXIVClientStructs.FFXIV.Common.Math.Vector3(data.SpawnX, data.SpawnY, data.SpawnZ));
                actorVisibility.Refresh();
                // S328ab: force the host's map-state (weather/time/BGM) to re-apply once THIS join's zone finishes
                // loading. Without this, the host's map-state epoch arrives while the joiner's zone is still loading -
                // ApplyMapState stores the values but SKIPS the live write (gated on IsZoneLoaded) yet still marks the
                // epoch consumed, so it never re-fires once loaded → the joiner is stuck on the real zone's weather
                // (None/atmospheric) and clock. The mid-session host-load path already did this; the JOIN path didn't.
                mapControl.ArmGuestReapply();   // also clears the BGM / graft latches for the new zone

                ui.SetStatus("Zone: " + zoneName);
            }
        });
    }

    private void OnZoneLoadReceived(ZoneLoadData data)
    {
        RunOnMainThread(() =>
        {
            // S331 (late-join signal fix): skip-guard. The host re-broadcasts zone-load when a peer joins (so a
            // latecomer loads the right map). But that broadcast reaches EVERYONE - and a peer already in the target
            // zone must NOT reload (a disruptive flash + re-spawn). If we're already loaded into this territory, this
            // is a redundant catch-up re-send meant for the newcomer, not us - ignore it. The newcomer (not yet in the
            // zone) falls through and loads it. This is what makes the join-time re-broadcast safe to fan to the room.
            // v0.7.332: cutscene stages load via a DONOR territory with a bg-path swap. data.TerritoryId is the donor;
            // data.StageBg (when set) is the actual stage. A stage-aware skip-guard: only skip as a redundant re-send if
            // we're in the same territory AND the same stage (else a cutscene sharing the donor of our current zone, or a
            // different stage on the same donor, would be wrongly skipped).
            bool isStage = data.StageBg.Length > 0;
            if (zoneLoad.IsZoneLoaded && zoneLoad.CurrentLoadedZone == data.TerritoryId
                && (zoneLoad.ActiveStageBg ?? "") == (isStage ? data.StageBg : "")
                && dressing.ActiveRow == data.DressingRow)   // b260: same map, different dressing (hangar I -> II) is a real load
            {
                log.Information("[HMSync] Ignoring zone-load for territory " + data.TerritoryId + " - already loaded (catch-up re-send for a newcomer).");
                return;
            }

            // Print the REAL name - the stage name for a cutscene (the donor's GetZoneName was the "Ingleside Apartment"
            // lie), the territory name otherwise.
            string zoneName = isStage && data.StageName.Length > 0 ? data.StageName : zoneLoad.GetZoneName(data.TerritoryId);
            chat.Print("[HMSync] 房主正在加载地图：" + zoneName);

            // Guest goes synthetic before loading the host's zone - same filter-first-then-load invariant as the host.
            if (!EngageSyntheticSession()) return;

            // NB-32: CLEAN-SPAWN ON HOP (guest). Symmetric with the host DoLoad path - stand this client up BEFORE
            // LoadZone so its idle state broadcasts during peers' load window and they rebuild it clean, mirroring the
            // first-engage standup. Mount-safe; purely local/behind the filter (origin posture untouched).
            SanitiseLocalPosture("map-hop");

            // v0.7.332: for a cutscene, arm the same bg-swap the host used - set BOTH stage fields before the donor load
            // so the guest's CreateScene detour substitutes the stage bg (mirrors CutsceneStageService.LoadStage).
            if (isStage)
            {
                zoneLoad.ActiveStageBg = data.StageBg;
                zoneLoad.PendingStageBg = data.StageBg;
            }
            else zoneLoad.ActiveStageBg = null;   // 房主换回普通地图：不清掉的话，上一张舞台的标记会残留（8.0 公共资源会串进老地图）
            pendingEx6Load = false;   // 房客路径靠 ActiveStageBg 判定，已在 LoadZone 之前写好

            var peerIndices = stateApply.GetPeerObjectIndices();
            dressing.Arm(data.DressingRow);   // b260: rides this load's ZoneWillChange (0 = plain)
            zoneLoad.LoadZone(data.TerritoryId, peerIndices,
                new FFXIVClientStructs.FFXIV.Common.Math.Vector3(data.SpawnX, data.SpawnY, data.SpawnZ));
            dressing.Disarm();
            actorVisibility.Refresh();
            // S327j: the guest just loaded a fresh map. Force the host's current map-state (esp. a HELD time) to
            // re-apply on the next transform - otherwise the new map runs on the real clock until the host next edits
            // time. Deferred a little so the apply lands after the load settles.
            mapControl.ArmGuestReapply();   // S327l / b184: also clears the BGM / graft latches for the new zone
            mapReveal.Arm();           // v0.7.448: guest reveals its own HUD fog for the loaded map (local; restored on exit)

            ui.SetStatus("Zone: " + zoneName);
        });
    }

    private void OnSessionEnded()
    {
        RunOnMainThread(() =>
        {
            chat.Print("[HMSync] 房主结束了会话。");
            DoLeaveInternal(silent: true);
            ui.SetStatus("Session ended by host");
        });
    }

    // v0.7.464: when OnRelayError announces a hard throttle, the close that follows must not print a second,
    // vaguer line about the same event. This is a TIMESTAMP, not a bool latch, and that is deliberate:
    // Error(9) → DoLeaveInternal → relay.Disconnect(), and Disconnect() clears IsConnected SYNCHRONOUSLY, so the
    // receive loop's `if (IsConnected)` tail guard is already false and OnDisconnected NEVER FIRES on that path.
    // A bool would therefore latch true forever and silently swallow the message for the next genuine drop. A
    // timestamp self-expires whether or not the clearing path ever runs - harmless by construction, not by
    // remembering to reset.
    private DateTime throttleAnnouncedAt = DateTime.MinValue;
    private bool ThrottleJustAnnounced => (DateTime.UtcNow - throttleAnnouncedAt).TotalSeconds < 10;

    private void OnDisconnected()
    {
        RunOnMainThread(() =>
        {
            // b285: a reconnect ATTEMPT's socket dropped before it was admitted - the reconnect loop retries.
            if (relay.Reconnecting) { reconnectOutcome?.TrySetResult(false); return; }
            // b285 (Q-0027): an abnormal drop (this handler only fires when the socket died under us; a deliberate
            // Disconnect clears IsConnected first) keeps the session up and rejoins the same room in the background.
            // A hard throttle (4029) is NOT retried: the relay closed us on purpose.
            if (relay.LastCloseCode != HMSync.Wire.WireClose.RateLimitExceeded && TryBeginReconnect()) return;
            // v0.7.464 (RMS QA F3, hard tier): a close carrying 4029 is a throttle disconnect, not a network drop -
            // say so, because "lost connection" sends the user hunting a fault that isn't there. The close code is
            // only present when the relay closed CLEANLY; an aborted socket leaves it null and we fall back to the
            // generic line rather than guessing.
            bool hardThrottle = relay.LastCloseCode == HMSync.Wire.WireClose.RateLimitExceeded;
            if (!ThrottleJustAnnounced)
            {
                if (hardThrottle)
                    chat.PrintError("[HMSync] 已断开：流量过大，中继限制了这个连接。" +
                                    "准备好后可以重新连接。");
                else
                    chat.Print("[HMSync] 与中继的连接已断开。");
            }
            // S193: a hard disconnect must still clear every imposed peer state, or mounts (and
            // future transients) leak - the puppets are still in our local object table even
            // though the relay connection dropped. This was the "mount persists through dc" gap:
            // OnDisconnected printed a message but never ran the sweep. DoLeaveInternal handles
            // the full teardown (sanitize + revert + filter-off + state services), idempotently.
            DoLeaveInternal(silent: true);
            ui.SetStatus("Disconnected");
        });
    }

    // v0.7.464 (RMS QA F3, soft tier). The relay is dropping our excess ingress but keeping the socket open, so this
    // is advisory ONLY - no teardown, no state change, nothing the user must do. Two surfaces, deliberately:
    //   • the status strip lights an amber line for 5 s (re-armed by each notice, so it stays lit through a burst);
    //   • chat gets ONE line at most every 30 s, because the relay may emit up to ~1/3 s and a per-notice print
    //     would bury the log - the sin the diagnostics-noise pass exists to prevent.
    private DateTime lastThrottleChatPrint = DateTime.MinValue;

    // ── b285 (Q-0027): AUTO-RECONNECT after an abnormal relay drop ──
    // A transient on the path to the relay (2026-11-14: a Cloudflare-edge blip, relay + tunnel healthy) used to end the
    // whole session: OnDisconnected ran the full teardown (zone revert, filter off, peers cleared). Now the session stays
    // up - virtual map, packet filter, our own position and mount untouched - while we rejoin the SAME room with the
    // cached opaque RoomId + password (CreateIfMissing=false), backing off 1,2,4,8,16,30,30... s for up to
    // ReconnectWindowSecs. Relay contract (the relay's auto-reconnect spec): the rejoin mints a NEW peer
    // id (others see PeerLeft(old) then PeerJoined(new) and re-bind us by ContentId, as for any joiner); IsHost comes
    // from the fresh RoomJoined (an ex-host whose seat was passed on comes back as a peer and its HOST lane stops, since
    // the lane sender is gated on relay.IsHost); the password is re-checked every rejoin. Outcomes: RoomJoined → full
    // resend of every lane (peers get our exact current state); RoomNotFound as HOST (everyone had left) → re-host a
    // fresh room with the same password so the map keeps going; RoomNotFound as a peer / WrongPassword / Banned /
    // Kicked / NotHosting → end; connect failures and RoomFull → retry. /hms stop, leave, start or join cancel it.
    private static readonly int[] ReconnectBackoffSecs = { 1, 2, 4, 8, 16, 30 };
    private const int ReconnectWindowSecs = 180;
    private const int ReconnectAdmitTimeoutSecs = 10;
    private System.Threading.CancellationTokenSource? reconnectCts;
    private System.Threading.Tasks.TaskCompletionSource<bool>? reconnectOutcome;   // true = admitted (RoomJoined), false = this attempt failed
    private bool reconnectWasHost;
    private bool reconnectRehost;                           // the old room ended and we hosted it: the next attempt re-hosts
    private string reconnectPassword = "";                  // memory only, never logged or persisted (spec 2.2)

    private bool TryBeginReconnect()
    {
        if (relay.SoloMode || relay.Reconnecting) return false;
        string roomId = relay.CachedRoomId;
        if (string.IsNullOrEmpty(roomId)) return false;     // never admitted to a room: nothing to rejoin
        reconnectWasHost = relay.IsHost;
        reconnectRehost = false;
        reconnectPassword = relay.CurrentPassword;
        relay.Reconnecting = true;
        reconnectCts = new System.Threading.CancellationTokenSource();
        chat.Print("[HMSync] 与中继的连接已断开，正在重连…");
        ui.SetStatus("Reconnecting…");
        log.Information("[HMSync] [RECONNECT] abnormal drop - rejoining room " + roomId[..Math.Min(6, roomId.Length)] +
            " as " + (reconnectWasHost ? "host" : "peer") + " (window " + ReconnectWindowSecs + "s)");
        _ = ReconnectLoop(roomId, reconnectCts.Token);
        return true;
    }

    private async System.Threading.Tasks.Task ReconnectLoop(string roomId, System.Threading.CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        for (int attempt = 0; !ct.IsCancellationRequested; attempt++)
        {
            int wait = ReconnectBackoffSecs[Math.Min(attempt, ReconnectBackoffSecs.Length - 1)];
            if ((DateTime.UtcNow - started).TotalSeconds + wait > ReconnectWindowSecs) break;
            try { await System.Threading.Tasks.Task.Delay(wait * 1000, ct); } catch (OperationCanceledException) { return; }

            // Identity on the framework thread (object table). No local player (a loading screen) → try again later.
            (ulong cid, uint eid, string name, ulong[] nearby)? id = null;
            try
            {
                id = await framework.RunOnFrameworkThread(() =>
                {
                    var lp = objectTable.LocalPlayer;
                    if (lp == null) return ((ulong, uint, string, ulong[])?)null;
                    return (LocalContentId(), lp.EntityId, lp.Name.TextValue, EnumerateNearbyContentIds());
                });
            }
            catch { id = null; }
            if (ct.IsCancellationRequested) return;
            if (id == null) continue;

            var outcome = new System.Threading.Tasks.TaskCompletionSource<bool>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            reconnectOutcome = outcome;
            bool rehost = reconnectRehost;
            log.Information("[HMSync] [RECONNECT] attempt " + (attempt + 1) + (rehost ? " (re-hosting a fresh room)" : ""));
            bool sent = await relay.Connect(config.RelayUrl, rehost ? "" : roomId, createIfMissing: rehost, password: reconnectPassword,
                nearbyContentIds: id.Value.nearby, id.Value.cid, id.Value.eid, id.Value.name);
            if (ct.IsCancellationRequested) return;
            if (!sent) continue;   // socket did not open (its error is consumed by HandleReconnectError): back off and retry
            try { await System.Threading.Tasks.Task.WhenAny(outcome.Task, System.Threading.Tasks.Task.Delay(ReconnectAdmitTimeoutSecs * 1000, ct)); }
            catch (OperationCanceledException) { return; }
            if (ct.IsCancellationRequested) return;
            if (outcome.Task.IsCompleted && outcome.Task.Result) return;   // admitted: CompleteReconnect ran
            if (relay.RoomJoinedAcknowledged) return;   // admitted just as the wait expired: CompleteReconnect is queued, don't abort it
        }
        if (ct.IsCancellationRequested) return;
        RunOnMainThread(() =>
        {
            if (!relay.Reconnecting) return;
            log.Information("[HMSync] [RECONNECT] gave up after " + ReconnectWindowSecs + "s");
            chat.Print("[HMSync] 无法重新连接中继，会话已结束。");
            DoLeaveInternal(silent: true);
            ui.SetStatus("Disconnected");
        });
    }

    // A relay refusal while reconnecting. true = handled here (the session continues or the loop retries).
    private bool HandleReconnectError(uint code, string msg)
    {
        switch (code)
        {
            case 0u:                                   // our own connect failure (relay unreachable): retry quietly
            case HMSync.Wire.ErrCode.RoomFull:         // spec 2.3: back off and retry
                log.Information("[HMSync] [RECONNECT] attempt refused (" + code + "), retrying");
                reconnectOutcome?.TrySetResult(false);
                return true;
            case HMSync.Wire.ErrCode.RoomNotFound when reconnectWasHost && !reconnectRehost:
                // Everyone left while we were away, so the relay pruned the room. We were hosting: keep the map going in
                // a fresh room with the same password (anyone can rejoin it the usual way).
                log.Information("[HMSync] [RECONNECT] room ended while away - re-hosting");
                reconnectRehost = true;
                reconnectOutcome?.TrySetResult(false);
                return true;
            default:
                // Terminal (WrongPassword, Banned, Kicked, NotHosting, a peer's RoomNotFound, ...): end the session the
                // normal way; DoLeaveInternal ends the reconnect.
                log.Information("[HMSync] [RECONNECT] terminal refusal (" + code + ")");
                chat.Print("[HMSync] 无法重新加入会话：" + msg);
                DoLeaveInternal(silent: true);
                ui.SetStatus("");
                return true;
        }
    }

    // RoomJoined after a drop: we are back. The roster was rebuilt by OnRoomJoined's caller path below; re-send every
    // lane so the room has our complete current state (position, mount, emote, map-state if host) at once.
    private void CompleteReconnect()
    {
        reconnectOutcome?.TrySetResult(true);
        bool rehosted = reconnectRehost, wasHost = reconnectWasHost;
        EndReconnect();
        stateApply.ClearRoster();                              // the relay re-fans the current members; drops anyone who left meanwhile
        currentHostPeerId = relay.IsHost ? relay.LocalPeerId : "";
        stateCapture.RequestFullResend();
        log.Information("[HMSync] [RECONNECT] rejoined as " + (relay.IsHost ? "host" : "peer") + (rehosted ? " (fresh room)" : ""));
        if (relay.IsHost)
        {
            ui.SetStatus("Hosting");
            chat.Print(rehosted
                ? "[HMSync] 已重新连接。原房间已经结束，已用同一个密码为你重新开房。"
                : "[HMSync] 已重新连接。");
        }
        else
        {
            ui.SetStatus("Joined");
            chat.Print(wasHost
                ? "[HMSync] 已重新连接。你断线期间，房主已由其他成员接任。"
                : "[HMSync] 已重新连接。");
        }
    }

    // Idempotent: stop any reconnect in flight and forget its state.
    private void EndReconnect()
    {
        if (!relay.Reconnecting && reconnectCts == null) return;
        relay.Reconnecting = false;
        try { reconnectCts?.Cancel(); } catch { }
        try { reconnectCts?.Dispose(); } catch { }
        reconnectCts = null;
        reconnectOutcome?.TrySetResult(false);
        reconnectOutcome = null;
        reconnectPassword = "";
    }

    private void OnRelayRateLimited()
    {
        RunOnMainThread(() =>
        {
            ui.NoteThrottled();
            if ((DateTime.UtcNow - lastThrottleChatPrint).TotalSeconds < 30) return;
            lastThrottleChatPrint = DateTime.UtcNow;
            chat.Print("[HMSync] 中继正在限制这个连接的流量，部分同步数据被丢弃。" +
                       "会话不受影响，稍后会自动恢复。");
        });
    }

    private void OnRelayError(uint code, string relayMsg)
    {
        RunOnMainThread(() =>
        {
            // v0.7.464: switched from magic integers to the shared HMSync.Wire.ErrCode constants. The codes used to
            // live ONLY in the relay's Program.cs while this switch re-implemented them as bare literals - the one
            // thing both sides must agree on was the one thing the compiler-enforced contract didn't cover. ErrCode
            // now lives in HMSyncWireTypes.cs alongside WireKind, so a code added on one side is visible on the other.
            string msg = code switch
            {
                HMSync.Wire.ErrCode.RoomNotFound   => "该房间已经结束。",
                HMSync.Wire.ErrCode.NotHosting     => "附近没有人在开房，需要在房主的可视范围内。",
                HMSync.Wire.ErrCode.RoomFull       => "房间已满。",
                HMSync.Wire.ErrCode.NotHost        => "只有房主可以执行此操作。",
                HMSync.Wire.ErrCode.Kicked         => "你已被移出房间。",
                HMSync.Wire.ErrCode.Banned         => "你已被移出这个房间，无法再加入。",
                HMSync.Wire.ErrCode.WrongPassword  => "房间密码错误。",
                HMSync.Wire.ErrCode.AlreadyHosting => "你已经在主持一个房间，请先离开。",
                // HARD throttle: the relay closes the socket immediately after this. Distinct from the SOFT tier
                // (WireKind.RateLimited 0x08), which is advisory and leaves the session running.
                HMSync.Wire.ErrCode.RateLimited    => "流量过大，中继限制了这个连接，" +
                                                     "会话已结束。准备好后可以重新连接。",
                _ => string.IsNullOrEmpty(relayMsg) ? "中继出错。" : relayMsg,
            };
            // b285: during an auto-reconnect a refusal is an attempt outcome, not a session end (Q-0027 spec 2.3).
            if (relay.Reconnecting && HandleReconnectError(code, msg)) return;

            chat.Print("[HMSync] " + msg);

            // The close frame arrives moments after this - and on this path DoLeaveInternal disconnects us first, so
            // OnDisconnected may not run at all. Either way the user gets one message for one cause.
            if (code == HMSync.Wire.ErrCode.RateLimited) throttleAnnouncedAt = DateTime.UtcNow;

            // NotHost is action-refused, NOT session-ending - stay connected. Everything else tears down to idle:
            // a refused join leaves us connected-but-roomless on the relay, and Kicked is a hard close on their side.
            // We never auto-retry - retrying into a ban would just bounce back as Banned.
            //
            // ⚠ NOTE FOR ANY FUTURE ERROR CODE: this fallthrough means an UNRECOGNISED code tears the session down.
            // That is the right default for a refusal channel, but it makes ErrorPayload unusable for advisory
            // signals - a new advisory must ride a new WireKind (which an older client ignores), not a new code.
            if (code != HMSync.Wire.ErrCode.NotHost)
            {
                DoLeaveInternal(silent: true);
                ui.SetStatus("");
            }
        });
    }

    // ── Helpers ──

    private static readonly System.Random pwRng = new System.Random();

    // A short, shareable room password when the host leaves the field blank. 5 chars from an unambiguous alphabet
    // (no 0/O/1/l/I) - easy to read out, and unique enough for a nearby lobby (presence is the real gate, not entropy).
    private static string GenerateShortPassword()
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        var sb = new System.Text.StringBuilder(5);
        for (int i = 0; i < 5; i++) sb.Append(alphabet[pwRng.Next(alphabet.Length)]);
        return sb.ToString();
    }

    public void Dispose()
    {
        mapControl.Flush();
        disposed = true;
        pendingEx6Load = false;
        framework.Update -= OnFrameworkUpdate;
#if HMS_TESTING
        commands.RemoveHandler("/hmst");   // NB-22: testing build registers ONLY /hmst (see AddHandler)
#else
        commands.RemoveHandler("/hms");
#endif
        try { mountHudDismount.Dispose(); } catch { }   // v0.7.339: drop the mount-icon click handler + listeners
        try { deckFloor.Clear(); } catch { }   // v0.7.351: remove any box floor patches
        try { skillSync.Dispose(); } catch { }   // COSM_1_016: drop the UseAction hook
        try { emoteUnlock.Dispose(); } catch { }   // NB-40: drop the IsEmoteUnlocked hook
        pluginInterface.UiBuilder.Draw -= ui.Draw;
        pluginInterface.UiBuilder.Draw -= ui.DrawCarpetOverlay;
        pluginInterface.UiBuilder.Draw -= ui.DrawCarpetBar;
        pluginInterface.UiBuilder.Draw -= ui.DrawFaceControlBar;   // v0.7.461 (P2, Codex QA): was added (480) but never removed - stale callback on reload
        pluginInterface.UiBuilder.Draw -= ui.DrawMovementBar;       // v0.7.465: paired with the += above
        pluginInterface.UiBuilder.Draw -= ui.DrawAppearanceBar;     // v0.7.465: paired with the += above
        pluginInterface.UiBuilder.Draw -= ui.DrawWeatherPresetsWindow;  // b226: paired with the += above
        pluginInterface.UiBuilder.Draw -= ui.DrawBgmPickerWindow;       // b238: paired with the += above
        pluginInterface.UiBuilder.OpenMainUi -= ui.OpenMain;        // paired with the += above
        pluginInterface.UiBuilder.OpenConfigUi -= ui.OpenConfig;    // paired with the += above

        try { mapSettings.DisableTimeOverride(); } catch { }   // S326v: don't leave the clock frozen on unload

        // v0.7.448: restore any auto-revealed maps on plugin unload too (graceful disable mid-session). The
        // crash-recovery file would catch this on next load regardless, but sanitising here cleans up now.
        try { mapReveal.Dispose(); } catch (Exception ex) { log.Warning("[HMSync] map-reveal sanitise on dispose failed: " + ex.Message); }

        try { dressing.Dispose(); } catch (Exception ex) { log.Warning("[HMSync] dressing dispose failed: " + ex.Message); }   // b260: before the revert unloads the scene

        // Safety: revert zone if loaded to prevent character getting stuck
        if (zoneLoad.IsZoneLoaded)
        {
            try { zoneLoad.Revert(unloading: true); }   // b328: write home now; the deferred restore cannot run after unload
            catch (Exception ex) { log.Error("[HMSync] Safety revert failed: " + ex.Message); }
        }

        if (packetFilter.IsActive)
        {
            try { packetFilter.Disable(); }
            catch (Exception ex) { log.Debug("[HMSync] Packet filter disable failed: " + ex.Message); }
        }

        relay.OnTransformReceived -= stateApply.OnTransformReceived;
        relay.OnPeerJoined -= OnPeerJoined;
        relay.OnPeerLeft -= OnPeerLeft;
        relay.OnHostTransfer -= OnHostTransfer;
        relay.OnRoomJoined -= OnRoomJoined;
        relay.OnZoneLoadReceived -= OnZoneLoadReceived;
        relay.OnSessionEnded -= OnSessionEnded;
        relay.OnDisconnected -= OnDisconnected;
        EndReconnect();
        relay.OnError -= OnRelayError;
        relay.OnRateLimited -= OnRelayRateLimited;   // v0.7.464: symmetry (the DrawFaceControlBar leak's lesson)

        stateCapture.Dispose();
        stateApply.Dispose();
        emoteDiag.Dispose();
        actorVisibility.Dispose();
        glamourer.Dispose();
        afkSuppressor.Dispose();
        packetFilter.Dispose();
        sayFilter.Dispose();
        cutscene.Dispose();
        zoneLoad.Dispose();
        try { ex6Redirect.Dispose(); } catch (Exception ex) { log.Warning("[HMSync] ex6 redirect dispose failed: " + ex.Message); }   // 在场景回退之后再摘钩子
        try { questSpoof.Dispose(); } catch { }   // NB-19 Phase 1: unhook the three quest reads
        relayHealth.Dispose();   // stop the background /health poll
        noclip.Dispose();
        timeFreeze.Dispose();   // S327f: unfreeze + dispose the time hook
        try { mapSettings.SanitiseWeather(); } catch { }   // b113: clear any forced sky (cram + native override) on unload
        try { weatherCram.Dispose(); } catch { }   // WEATHER-CRAM b96: drop the UpdateEnvironment restamp hook
        carpet.Dispose();
        moniker.Dispose();   // S328x
        try { hmsProvider.Dispose(); } catch { }   // HMSync.* provider: unregister the accent/version gates
        try { disguiseSync.Dispose(); } catch { }   // FEAT-R2: unsubscribe HDM ⇄ relay bridge (before hdm, which owns the IPC gates)
        try { lobbyNameplate.Dispose(); } catch { }   // b195: unsubscribe the lobby-nameplate lane + revert any applied names
        try { lightsOut.Dispose(); } catch { }   // Q-0010: unsubscribe the lights-out lane + restore any suppressed lights/flames
        try { weatherDtr.Dispose(); } catch { }  // b225: remove the server-info-bar weather entry
        try { trackDtr.Dispose(); } catch { }    // b240: remove the server-info-bar music entry
        try { hdm.Dispose(); } catch { }            // FEAT-R2: unsubscribe HDM IPC event gates
        npcVisibility.Dispose();   // S328aa
        relay.Dispose();

        log.Information("[HMSync] Plugin unloaded");
    }
}

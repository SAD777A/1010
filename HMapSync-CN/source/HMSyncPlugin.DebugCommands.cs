using System;
using System.Linq;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using HMSync.Features.Cosmetics;
using HMSync.Features.CutsceneDressing;
using HMSync.Features.MapControl;
using HMSync.Features.MapReveal;
using HMSync.Features.Movement;
using HMSync.Services;
using HMSync.Sync;
using HMSync.UI;
using Glamourer.Api.Enums;
using CharacterModes = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes;

namespace HMSync;

// 调试和研究命令：命令分派、权限名单和只给这些命令用的辅助方法。普通命令在 HMSyncPlugin.cs 的 OnCommand。
public sealed partial class HMSyncPlugin
{
    // ── Default-deny session gate ──
    // Inverts the old per-handler whitelist (which failed OPEN - most commands fired with no
    // session check). Only these commands are allowed when NOT in a session: the ones that
    // START/ENTER a session, and pure-UI commands that touch no game state. EVERYTHING ELSE
    // returns "not in session". This is fail-closed: a new command is gated by default unless
    // explicitly added here.
    private static readonly HashSet<string> OutOfSessionCommands = new(StringComparer.Ordinal)
    {
        "start",
        "startsolo",
        "starts",
        "join",
        "maps",
        // v0.7.363: allowed out of session - it routes through DoQuickLoad, which starts a solo session first
        // (exactly what clicking a zone/recent chip has always done). The UI never required /hms start first.
        "load",
        "status",
        "visor",   // S320: harmless cosmetic toggles (Glamourer-equivalent) - no session needed
        "displayhead",
        "displayarms",
        "emote",   // S322: client-side self-emote (also useful solo for previewing/testing IDs)
        "minion",   // S322: client-side self-minion (unlocked summonable solo; locked gated in cosmetics.SummonMinion)
        "accessory",   // S322k: client-side self-ornament (fashion accessory; locked gated in cosmetics.EquipAccessory)
        "senddiag",   // v0.7.418: outbound observer - must run OUT of session (that is the window under test)
        "pktcap",   // S327: packet inspector capture - a diagnostic; useful out of session (passes packets through when not filtering)
        "rosterdump",   // b31 (D-16 measurement): read-only spawn/despawn struct dump - MUST run out of session (idle in a populated area, no filter)
        "firecut",   // P1 cutscene probe - arms capture; must run in an inn (out of session)
        "cutprobe",   // b267: read-only live scene dump (path/pos/rot/scale) - run DURING a cutscene replay (out of session)
        "cutstop",   // P1 safety escape - must work anywhere
        "stagelights",   // Q-0010: local dungeon light suppression (broadcasts only if connected; useful solo too)
        "vfxoff",   // Q-0010: local dungeon UNIVERSAL VFX suppression (broadcasts only if connected; useful solo too)
        "vfxlist",   // Q-0010: read-only VFX dry-run — full list to log, flame-token tagged (diagnostic; harmless solo)
        "mapweather",   // b221: local cinematic sky on the REAL zone — purely-local EnvManager write, local when MapControlController.LocalOnly (no session/host needed)
        "maptime",   // b221: local cinematic time freeze — purely-local Brio hook, local when MapControlController.LocalOnly
        "mapbgm",   // b221: local cinematic BGM — purely-local scene-0 write, local when MapControlController.LocalOnly
    };

    // ── Debug-command gate (S328ad) ──
    // Developer/troubleshooting commands hidden behind ShowDebugCommands so the user surface stays clean. With
    // debug off they report the requirement instead of running. Add a new gated debug command by listing it here.
    // 注意：下面 TryRunDebugCommand 里还有一部分研究命令不在这个名单里，不开调试模式也能用（保持原有行为）。
    private static readonly HashSet<string> DebugGatedCommands = new(StringComparer.Ordinal)
    {
        "mapdiag",
        "mapreveal",
        "maprestore",
        "netdiag",
        "lanecensus",
        "wiredump",
        "lgbdump",
        "diag",
        "diagpeer",
        "locodiag",
        "gposediag",
        "dumpstructs",
        "housingdiag",
        "furndiag",
        "casttest",   // NB-18-RETEST: cold-entry layer-filter-key discriminator (Fable)
        "questprobe",   // NB-19 Phase 1: quest-read diagnostic log toggle (Fable)
        "debug",
        "teardownhousing",
        "dressing",   // b260: cutscene-dressing status / clear / reapply / rot / tweak
        "cutprobe",   // b267: read-only live scene dump during a cutscene replay
    };

    // 调试和研究命令的分派。返回 false 表示不是已知命令。
    private bool TryRunDebugCommand(string sub, string? arg)
    {
        switch (sub)
        {
            case "firecut":
                if (arg != null && uint.TryParse(arg, out var _cutId)) zoneLoad.FireCutscene(_cutId);
                else chat.Print("[HMSync] usage: /hms firecut <cutsceneRowId>");
                break;

            case "cutstop":
                zoneLoad.CutStop();
                break;

            case "cutprobe":
                // b267: dump every drawn background model whose path contains <filter> with its LIVE transform, to read the
                // engine's real scale/placement during a cutscene replay (e.g. /hms cutprobe w_cut_530_02a). Read-only.
                {
                    int n = HMSync.World.SceneProbe.Dump(log, arg ?? "");
                    chat.Print("[HMSync] cutprobe: " + n + " match(es) logged - search [SCENEPROBE] in /xllog.");
                }
                break;
            case "dressing":
                // b260 (Features/CutsceneDressing): no arg = status. 'clear' tears it down; 'reapply' re-places it on the
                // current map; 'rot <0-2>' (b262) switches the prop Euler convention and re-places (see RotMode).
                var dArgs = (arg ?? "").Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                switch (dArgs.Length > 0 ? dArgs[0] : "")
                {
                    case "clear": dressing.Clear(); break;
                    case "reapply": dressing.Reapply(); break;
                    case "ingest":   // b272: re-derive the catalog from the installed game now, ignoring the cache
                        dressingIngest.Start(GetGameVersion(), OnDressingIngested, force: true);
                        chat.Print("[HMSync] Dressing ingest started (see the log for the result).");
                        break;
                    case "rot":
                        if (dArgs.Length > 1 && int.TryParse(dArgs[1], out var rm) && rm >= 0 && rm < CutsceneDressingService.RotModeCount)
                        { dressing.RotMode = rm; dressing.Reapply(); }
                        else chat.Print("[HMSync] usage: /hms dressing rot <0|1|2>  (0 ClientStructs, 1 negated yaw, 2 vnavmesh)");
                        break;
                    case "tweak":
                        // b266 (diagnostic): live per-prop experiment. 'tweak <path-substring> scale <x>' multiplies the size,
                        // 'tweak <path-substring> dy <y>' raises it; 'tweak clear' drops all. Re-places the dressing.
                        if (dArgs.Length == 2 && dArgs[1] == "clear") { dressing.ClearTweaks(); dressing.Reapply(); }
                        else if (dArgs.Length == 4 && (dArgs[2] == "scale" || dArgs[2] == "dy")
                                 && float.TryParse(dArgs[3], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var tv))
                        { dressing.SetTweak(dArgs[1], dArgs[2] == "scale" ? tv : 1f, dArgs[2] == "dy" ? tv : 0f); dressing.Reapply(); }
                        else chat.Print("[HMSync] usage: /hms dressing tweak <path-substring> scale <x> | dy <y> | clear");
                        break;
                }
                chat.Print("[HMSync] Dressing: " + dressing.Status());
                break;
            case "facecamdump":
                DoFaceCamDump(); break;
            case "here": DoPrintHere(); break;
            case "casttest": DoCastTest(arg); break;   // NB-18-RETEST: cold-entry layer-filter-key discriminator (Fable)
            case "questprobe": DoQuestProbe(); break;   // NB-19 Phase 1: toggle the quest-read diagnostic log (spoof itself is automatic per-zone)
            case "debug":
                // S262: toggle development/research mode at runtime (no recompile). ON = LoadZone sets
                // up the InstanceContentDirector (re-arms MapEffect/director-update machinery for
                // explorer-mode investigation; the Duty-Info HUD will show). OFF = clean shipping load.
                // Applies on the NEXT /hms load. Resets to OFF on plugin reload.
                {
                    zoneLoad.ResearchMode = !zoneLoad.ResearchMode;
                    LocalStateDetector.Verbose = zoneLoad.ResearchMode; // S304: gate pose/cpose/mode traces too
                    chat.Print("[HMSync] Research mode " + (zoneLoad.ResearchMode ? "ON" : "OFF") +
                        " - director setup " + (zoneLoad.ResearchMode ? "ENABLED (Duty-Info HUD will show on next load)" : "disabled (clean load)") +
                        ". Applies on the next /hms load.");
                }
                break;
            case "lgbdump":
                if (arg != null && uint.TryParse(arg.Trim(), out var lgbTid))
                { zoneLoad.DumpLgb(lgbTid); chat.Print("[HMSync] LGB dump for " + lgbTid + " logged - check [LGBDUMP]."); }
                else chat.Print("[HMSync] Usage: /hms lgbdump <territoryId>");
                break;
            case "stagestate":
                // NB-35: toggle a coplanar-state cutscene venue between its states (the auto de-flicker picks a default; this
                // flips A/B so you can pick the right one in-game). e3e4 Doma finale = intact/destroyed; u5e2 "The Edge of
                // Creation" = event/battle floor. No arg (or "next") cycles; a name jumps to that state. Only works while a
                // 2+ state venue is loaded; the pick rides the same per-frame hold and /hms stop restores everything.
                zoneLoad.SelectStageState(arg);
                chat.Print("[HMSync] stagestate " + (string.IsNullOrWhiteSpace(arg) ? "(cycle)" : arg.Trim())
                    + " - check [STAGEHIDE] in /xllog.");
                break;
            case "battlehide":
                // b178: real-zone battle-rubble hide. Solution Nine (1186) / Tuliyollal (1185) auto-arm on load; this is the
                // manual A/B lever. No arg / "on" re-applies the loaded zone's destruction id-set (reveals the peaceful city);
                // "off" restores.
                zoneLoad.BattleHideCmd(arg);
                chat.Print("[HMSync] battlehide " + (string.IsNullOrWhiteSpace(arg) ? "(on)" : arg.Trim())
                    + " - check [BATTLEHIDE] in /xllog.");
                break;
            case "dropcolliders":
                // b181: universal free-traversal via section-collider drop (Fable brief). No arg / "on" drops every
                // InstanceType.CollisionBox (boss-arena fences, section gates, phase walls, NPC pens) in the layout and
                // keeps re-arming on zone load; "off" restores exactly what was dropped. Meshes remain (ghost-through).
                zoneLoad.DropCollidersCmd(arg);
                config.AutoDropColliders = zoneLoad.AutoDropColliders;   // b185: persist the on/off choice across restarts
                config.Save();
                chat.Print("[HMSync] dropcolliders " + (string.IsNullOrWhiteSpace(arg) ? "(on)" : arg.Trim())
                    + " - check [DROPCOLLIDERS] in /xllog.");
                break;
            case "wallprobe":
            {
                // CN port: 贴着空气墙时运行，列出射线命中的碰撞体（类型、材质、图层、位置、pcb 路径），用于找出飞行撞到的墙。只读。
                var lp = objectTable.LocalPlayer;
                if (lp == null) { chat.Print("[HMSync] 未找到本地角色。"); break; }
                float dist = float.TryParse(arg, out var wd) && wd > 0 ? wd : 15f;
                var probe = zoneLoad.ProbeWall(lp.Position, lp.Rotation, dist);
                log.Information("[HMSync] [WALLPROBE] zone=" + clientState.TerritoryType + " loaded=" + zoneLoad.CurrentLoadedZone
                    + " pos=" + lp.Position.ToString("F1") + " rot=" + lp.Rotation.ToString("F2"));
                foreach (var l in probe) log.Information("[HMSync] [WALLPROBE] " + l);
                chat.Print("[HMSync] wallprobe: " + probe.Count + " 条命中，详情见 /xllog [WALLPROBE]。");
                break;
            }
            case "setweather":
                // UNIFIED weather lever (/hms setweather <id>): the SINGLE user-facing verb. The user doesn't care
                // whether the id is native to this zone or a foreign cram — SetWeatherUnified routes it: in-bank ids
                // (and 0) apply natively (clearing any active restamp first); foreign ids with a baked preset render
                // via the crash-free restamp path; foreign ids with no preset are refused with a bake redirect.
                // b134: BROADCAST when hosting. The local apply is unconditional (host or solo), but if this client
                // holds map authority we ALSO fold the pick into map-state and PushMapState it verbatim, so peers see
                // the crammed sky/doodads via their line-341 SetWeatherUnified receipt path — which is NOT gated by the
                // peer's own debug mode (only by their DoodadsAllowedFor: 207/208 land sky-only, crash-free). This makes
                // setweather a first-class synced lever like the picker, instead of a host-only local preview.
                if (byte.TryParse(arg, out var swid))
                {
                    var swResult = mapSettings.SetWeatherUnified(swid);
                    if (relay.HasMapAuthority)
                    {
                        mapControl.MarkExplicitWeather(swid, 0);   // b183 / NB-44: static explicit pick, forced on peers until the next load
                        mapControl.PushState(swid, 0, weatherForcedOverride: true);   // verbatim id, donor 0 → peers apply via SetWeatherOrGraft(id,0)=static (full-effects, un-gated)
                        chat.Print(swResult + " Displayed now: " + mapSettings.GetActiveWeather() + ". Broadcast to peers.");
                    }
                    else chat.Print(swResult + " Displayed now: " + mapSettings.GetActiveWeather() + ".");
                }
                else chat.Print("[HMSync] usage: /hms setweather <id>  (integer weather id 0-255).");
                break;
            case "senddiag":
                // v0.7.418: OUTBOUND packet observer. Logs every opcode the client emits, with
                // PASS/SUPPRESS, and installs the send hook in pass-through so it works with NO session
                // running - which is the window the exit-freeze needs (does the client resume sending
                // movement after teardown, or stay silent?).
                // Safe to leave on: OnSendPacket returns Original unconditionally while !IsActive.
                {
                    packetFilter.SendDiag = !packetFilter.SendDiag;
                    if (packetFilter.SendDiag) packetFilter.EnableCaptureOnly();
                    else if (!packetFilter.CaptureInbound) packetFilter.DisableCaptureOnly();
                    chat.Print("[HMSync] Outbound packet diagnostic " + (packetFilter.SendDiag ? "ON" : "OFF") +
                        " - watch [SEND-DIAG] in /xllog. Nothing is filtered while out of session.");
                }
                break;
            case "rosterdump":
                // b31 (D-16 opcode-agnostic redesign, measurement step): READ-ONLY full-payload dump of
                // PlayerSpawn/DespawnCharacter so we can measure the 7.55 struct (ContentId/name/customize/length for
                // spawn; leaver-id offset for despawn) before writing the structural validators. Seeds the spawn/despawn
                // opcodes from the live map so the packets are recognised, then installs capture-only (no session
                // needed - idle in a populated area and watch players walk in/out). Nothing is filtered while off-session.
                {
                    packetFilter.RosterDump = !packetFilter.RosterDump;
                    if (packetFilter.RosterDump)
                    {
                        packetFilter.ConfigureRosterOpcodes(
                            opcodeMap.InboundOpcodesForNames("PlayerSpawn"),
                            opcodeMap.InboundOpcodesForNames("DespawnCharacter"));
                        packetFilter.EnableCaptureOnly();
                        chat.Print("[HMSync] Roster struct dump ON - seeded spawn=[" +
                            string.Join(",", packetFilter.SpawnOpcodes) + "] despawn=[" +
                            string.Join(",", packetFilter.DespawnOpcodes) + "]. Idle in a populated area; watch " +
                            "[ROSTER-DUMP] in /xllog as players spawn/despawn. Nothing is filtered out of session.");
                    }
                    else
                    {
                        if (!packetFilter.SendDiag && !packetFilter.CaptureInbound) packetFilter.DisableCaptureOnly();
                        chat.Print("[HMSync] Roster struct dump OFF.");
                    }
                }
                break;
            case "pktcap": DoPktCap(arg); break;
            case "mapdiag": mapReveal.Diagnose(); break;   // S328ab: map-reveal investigation (logs AgentMap + discovery state)
            case "mapreveal": mapReveal.RevealCurrent(); break;   // v0.7.447: TEST - snapshot + reveal the current map's discovery table (research mode)
            case "maprestore": mapReveal.RestoreCurrent(); break; // v0.7.447: TEST - write the snapshot back (undo mapreveal)
            case "netdiag": DoNetDiag(arg); break;   // S328ag: relay bandwidth diag (live rates + reset)
            case "mounthud":
                // v0.7.339 probe: force a mount-HUD attach attempt + dump the addon/node state, so we can see whether
                // _StatusCustom2 is found, whether the node exists, and whether AddEvent takes - independent of the
                // lifecycle listener timing. Run it WHILE MOUNTED.
                mountHudDismount.DebugProbe();
                break;
            case "doordump":
                // v0.7.342 probe: in o1e1, report the gate state + total BgPart count + every BgPart near the two door
                // positions (path/pos/dist/loaded). Tells us whether the door pass runs and whether the doors exist as
                // BgPart instances (cutscene layouts may populate InstancesByType differently than real zones).
                zoneLoad.DumpDoorsO1E1();
                break;
            case "roaddump":
                // v0.7.353b probe (/hms roaddump [term]): list every BgPart whose path contains term (default flo01) with
                // real path/pos/collider-type - to fix the road-clone source match (which found nothing).
                zoneLoad.DumpRoads1345(arg ?? "");
                break;
            case "weatherdiag":
                // v0.7.473: dump the weather picker's inputs for the loaded zone. Read /xllog for [WXDIAG].
                mapSettings.DumpWeatherDiag(zoneLoad.CurrentLoadedZone);
                chat.Print("[HMSync] Weather diagnostic written to /xllog - look for [WXDIAG]. Also reports config.MapWeatherId=" + config.MapWeatherId + ".");
                break;
            case "linevfx":
            {
                // v0.7.466 (/hms linevfx [scan|gfx|one|off|destroy|on]): boss-barrier LINE suppression, type 59.
                // DIAGNOSTIC-FIRST - run with no argument and read /xllog before mutating anything. The scan says
                // which of the three mechanisms is usable; `one` exists so the first SetActive costs one call.
                // NB: named lvSub, not sub - `sub` is the outer dispatcher's subcommand local (line ~772) and
                // C# forbids shadowing it here (CS0136).
                string lvSub = (arg ?? "scan").Trim().ToLowerInvariant();
                switch (lvSub)
                {
                    case "scan":
                        zoneLoad.DumpLineVfx();
                        chat.Print("[HMSync] LineVFX scan written to /xllog - look for [LINEVFX]. Read the last line: it names the mechanism to use.");
                        break;
                    case "gfx":
                        chat.Print("[HMSync] LineVFX: hid graphics leaf on " + zoneLoad.SuppressLineVfx("gfx", 0) + " instance(s).");
                        break;
                    case "one":
                    case "near":
                        // v0.7.468: targets the instance NEAREST the player, so a single-instance test is also a
                        // visual one. On 893 the old first-in-map-order pick was 240 units away.
                        chat.Print("[HMSync] LineVFX: DestroyPrimary on " + zoneLoad.SuppressLineVfx("destroy", 1, nearest: true)
                            + " nearest instance.");
                        break;
                    case "auto":
                        zoneLoad.SetLineVfxAuto(!zoneLoad.LineVfxAuto);
                        chat.Print("[HMSync] LineVFX auto-cadence " + (zoneLoad.LineVfxAuto ? "ON" : "OFF")
                            + (zoneLoad.LineVfxAuto ? " - lines are re-suppressed every frame as they re-stream." : " - lines will return on movement."));
                        break;
                    case "off":
                        chat.Print("[HMSync] LineVFX: SetActive(false) on " + zoneLoad.SuppressLineVfx("setactive", 0) + " instance(s).");
                        break;
                    case "destroy":
                        chat.Print("[HMSync] LineVFX: DestroyPrimary on " + zoneLoad.SuppressLineVfx("destroy", 0)
                            + " instance(s) - NOT reversible without a re-stream.");
                        break;
                    case "on":
                        // Disable the cadence BEFORE restoring - otherwise the very next frame re-destroys
                        // everything we just restored and the command silently appears to do nothing.
                        zoneLoad.SetLineVfxAuto(false);
                        chat.Print("[HMSync] LineVFX: auto-cadence OFF; restored " + zoneLoad.RestoreLineVfx()
                            + " instance(s) (a destroyed primary returns on re-stream, i.e. when you move).");
                        break;
                    default:
                        chat.Print("[HMSync] /hms linevfx [scan|near|gfx|off|destroy|on|auto] - auto-cadence is ON by default.");
                        break;
                }
                break;
            }
            case "vfxdump":
                // v0.7.380 probe (/hms vfxdump [term]): list every VFX instance's real .avfx path in this zone,
                // whether the current suppression patterns would match it, and whether its graphics leaf is
                // reachable. Turns "suppress that effect" into an exact substring instead of a guess, and
                // distinguishes layout VFX (hideable here) from actor/system VFX (not in the layout graph at all).
                zoneLoad.DumpVfxPaths(arg ?? "");
                chat.Print("[HMSync] VFX dump written to /xllog - look for [VFXDUMP]. MATCH = a current pattern hits it.");
                break;
            // v0.7.456: /hms gposemount (the gpose mount-flicker diagnostic probe) REMOVED - a spent v0.7.357
            // investigation tool (its finding is recorded in GPoseMountDrawService). NB-26 (2026-08-03): the deep-clean
            // is now done - the GPoseMountProbe class, the GPoseProbe field, and the five null-safe
            // GPoseProbe?.NoteClear stubs in StateApplyService are all gone. Nothing left to strip.
            // v0.7.456: /hms deckfloor (the manual place-and-see collision-patch authoring tool) REMOVED - it was
            // a one-off used to dial in the o1e1 ship-cabin observation-deck floor, now baked into DeckFloorService
            // (StagePatches) and auto-applied via EnsureStagePatches on stage load. The service + baked patch stay;
            // only the runtime hand-placement command is gone (superseded, and carpet covers the general case).
            case "wiredump":
                // S331 (Stage 4): arm the binary-frame decoder - capture the next N frames (sent+received) and
                // pretty-print kind + decoded msgpack payload as readable JSON. Buys back the eyeball-ability the JSON
                // wire gave for free. Default 10 frames. Usage: /hms wiredump [n]
                {
                    int n = 10;
                    if (!string.IsNullOrWhiteSpace(arg) && int.TryParse(arg.Trim(), out var parsed) && parsed > 0)
                        n = Math.Min(parsed, 200);
                    relay.ArmWireDump(n);
                }
                break;
            case "lanecensus":
                // S329a: print the sync-lane census to chat on demand - verifies the anti-orphan guard without
                // hunting the startup log. Shows the field→lane breakdown, or the error if a field is orphaned.
                {
                    var err = HMSync.Sync.LaneCensus.Validate();
                    if (err != null)
                        chat.PrintError("[HMSync] LANE CENSUS INVALID:\n" + err);
                    else
                    {
                        var lc = HMSync.Sync.LaneCensus.LaneCounts();
                        int total = HMSync.Sync.LaneCensus.Map.Count;
                        chat.Print("[HMSync] Lane census OK - " + total + " render fields mapped: "
                            + "HOT:" + lc.GetValueOrDefault(HMSync.Sync.SyncLane.Hot)
                            + " WARM:" + lc.GetValueOrDefault(HMSync.Sync.SyncLane.Warm)
                            + " COLD:" + lc.GetValueOrDefault(HMSync.Sync.SyncLane.Cold)
                            + " HOST:" + lc.GetValueOrDefault(HMSync.Sync.SyncLane.Host)
                            + ". Wire is lane-split (binary, per-lane change detection).");
                    }
                }
                break;
            case "teardownhousing":
                // CONTINGENCY ONLY (console command, intentionally not in HelpMessage). The normal
                // furniture lifecycle is fully handled by the deferred de-draw (despawn on load) +
                // lean revert (respawn on stop) - this nuclear Dtor(1) territory teardown is NOT in
                // that path and is kept only as a manual fallback if the de-draw ever fails on some
                // map. Clunky to type by design; do not wire into auto-flow.
                DoTeardownHousing();
                break;
            case "gposediag":
                // v0.7.390: audit the object table across a gpose enter->exit cycle. Logs index AND
                // ContentId side by side every frame (change-gated), so a ContentId appearing at two
                // indices identifies the clone, and localIdx disagreeing with our own ContentId's index
                // catches the self-hide in the act. Covers both gpose symptoms in one run.
                actorVisibility.Diag = !actorVisibility.Diag;
                chat.Print("[HMSync] gpose diagnostic " + (actorVisibility.Diag ? "ON" : "OFF") +
                    " - enter gpose, look around, exit. Watch [GPOSEDIAG] in /xllog.");
                break;
            case "locodiag":
                locoDiag.Start();
                chat.Print("[HMSync] Locomotion diagnostic armed - 15s. Jump, dismount, stop, turn near a peer; watch [LOCODIAG] in /xllog.");
                break;
            case "diag":
                emoteDiag.StartLogging();
                chat.Print("[HMSync] Diagnostic logging started (LOCAL) - 15 seconds.");
                break;
            case "diagpeer":
                emoteDiag.StartLogging(15000, peer: true);
                chat.Print("[HMSync] Diagnostic logging started (PEER) - 15 seconds.");
                break;
            case "dumpstructs":
                try
                {
                    var dumpPath = StructDumper.Dump(pluginInterface.ConfigDirectory.FullName);
                    log.Information("[HMSync] Struct dump written to " + dumpPath);
                    chat.Print("[HMSync] Struct dump written to: " + dumpPath);
                }
                catch (Exception ex)
                {
                    log.Error("[HMSync] Struct dump failed: " + ex);
                    chat.Print("[HMSync] Struct dump failed: " + ex.Message);
                }
                break;
            case "housingdiag":
                // S145 [HOUSINGDIAG]: read-only decoration-state dump. "/hms housingdiag" starts,
                // "/hms housingdiag stop" stops early. Walk into the FC room while it runs.
                if (arg != null && arg.Equals("stop", StringComparison.OrdinalIgnoreCase))
                {
                    zoneLoad.StopHousingDiag();
                    chat.Print("[HMSync] HOUSINGDIAG stopped.");
                }
                else
                {
                    zoneLoad.StartHousingDiag();
                    chat.Print("[HMSync] HOUSINGDIAG started - now run the test sequence (see chat/log). Auto-stops in ~20s.");
                }
                break;
            case "furndiag":
                // v0.7.422 [FURNDIAG]: one-shot dump of every furniture-manager object AND every
                // GOM slot in the EventObjectManager range (440-500): kind, RenderFlags, DrawObject,
                // visibility, position. Run once with leaked items VISIBLE (post-hop) and once with
                // them hidden (post-initial-load); the diff names the rendering object + its kind.
                zoneLoad.DumpFurnDiag();
                chat.Print("[HMSync] FURNDIAG dumped - see log.");
                break;
            default:
                return false;
        }
        return true;
    }

    // NB-18-RETEST (2026-08-02, Fable): cold-entry discriminator for the layer-filter-key mechanism. Arms a
    // one-shot key override on the CreateScene detour (see ZoneLoadService.PendingCastKeyOverride), which passes
    // the forced key AND zeroes the territoryId arg - the argument set FindFilter (0x717930) keys on, since it
    // consults the key only when the layout TT is 0. Earlier NB-18 test overrode only the key (left TT=919) so
    // FindFilter(919) always returned the base cast - the confound. This MUST be a COLD entry: a same-zone reload
    // can be served a cached/prefetched layout (0x70cb9b promotion, LoadedLayouts find at 0x70c960) regardless of
    // key. Predicted observable if live: 919 + key 257010 + TT->0 -> war-memorial cenotaph, ~98 NPCs. Debug-gated.
    private void DoCastTest(string? arg)
    {
        var parts = (arg ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || !uint.TryParse(parts[0], out var tt) || !uint.TryParse(parts[1], out var key))
        {
            chat.Print("[HMSync] usage: /hms casttest <territoryId> <key>   (e.g. /hms casttest 919 257010). Load COLD - not the zone you're already in.");
            return;
        }
        if (zoneLoad.CurrentLoadedZone == tt)
        {
            chat.Print("[HMSync] Already in " + tt + " - that would be a WARM reload (cached layout). Leave the zone first, then re-run for a cold entry.");
            return;
        }
        zoneLoad.PendingCastKeyOverride = key;
        chat.Print("[HMSync] [CASTTEST] armed key " + key + " (TT->0) for the next load; loading " + tt + " cold...");
        DoQuickLoad(tt);
    }

    // NB-19 Phase 1 (2026-08-02, Fable): toggle the quest-read DIAGNOSTIC log. The spoof itself is automatic — a
    // per-zone policy arms inside LoadZone and drives populace visibility with NO command needed. This just turns on
    // read-logging so you can watch the real→spoofed quest reads during a virtual load: each distinct (fn,questId,
    // result) logs once, SPOOFED reads annotated, chain ids 4735-4743 flagged. Watch [QUESTSPOOF] in /xllog; auto-
    // closes after ~2 min.
    private void DoQuestProbe()
    {
        bool on = questSpoof.ToggleLogReads();
        if (on)
            chat.Print("[HMSync] [QUESTSPOOF] read-log on (~2 min). Load 1160 to see the spoofed quest reads in /xllog (chain 4735-4743).");
        else
            chat.Print("[HMSync] [QUESTSPOOF] read-log off.");
    }

    private void DoTeardownHousing()
    {
        chat.Print("[HMSync] Attempting IndoorTerritory teardown (Dtor) - watch for furniture removal or crash.");
        zoneLoad.TeardownHousing();
    }

    // S328ag: relay bandwidth diagnostic. Shows live in/out rates, session totals, and the per-message-type
    // breakdown so we can see whether transforms dominate (they will). Sub: "/hms netdiag reset" zeroes the counters
    // to start a clean measurement window. (The old "dirty on|off" A/B toggle was removed at release hardening -
    // change-detection is always on now.)
    private void DoNetDiag(string? arg)
    {
        var a = (arg ?? "").Trim().ToLowerInvariant();
        if (a == "reset") { netStats.Reset(); chat.Print("[HMSync] Net stats reset - measurement window restarted."); return; }

        var (outBps, inBps) = netStats.LiveRates();
        var el = netStats.Elapsed.TotalSeconds;
        double avgOut = el > 0 ? netStats.TotalBytesOut / el : 0;
        double avgIn = el > 0 ? netStats.TotalBytesIn / el : 0;
        chat.Print("[HMSync] === Net diag ===");
        chat.Print(string.Format("[HMSync] LIVE:  out {0:F1} KB/s ({1:F0} kbps) | in {2:F1} KB/s ({3:F0} kbps)",
            outBps / 1024, outBps * 8 / 1000, inBps / 1024, inBps * 8 / 1000));
        chat.Print(string.Format("[HMSync] AVG:   out {0:F1} KB/s | in {1:F1} KB/s  over {2:F0}s",
            avgOut / 1024, avgIn / 1024, el));
        chat.Print(string.Format("[HMSync] TOTAL: out {0:F2} MB ({1} msgs) | in {2:F2} MB ({3} msgs)",
            netStats.TotalBytesOut / 1048576.0, netStats.TotalMsgsOut, netStats.TotalBytesIn / 1048576.0, netStats.TotalMsgsIn));
        // Per-type outbound breakdown (which channel dominates).
        foreach (var kvp in netStats.BytesOutByType)
        {
            netStats.MsgsOutByType.TryGetValue(kvp.Key, out var mc);
            double avgMsg = mc > 0 ? (double)kvp.Value / mc : 0;
            chat.Print(string.Format("[HMSync]   {0}: {1:F2} MB, {2} msgs, {3:F0} B/msg", kvp.Key, kvp.Value / 1048576.0, mc, avgMsg));
        }
    }

    // /hms pktcap [opcodes] - toggle inbound-packet capture. With no arg, toggles logging ALL inbound packets (firehose;
    // use in an inn). With a comma-list (e.g. "103,356"), logs ONLY those opcodes. Logs (opcode, timestamp, payload hex)
    // to the plugin log; packets are still dropped (behavior unchanged). Also driven by the packet-inspector UI.
    private void DoPktCap(string? arg)
    {
        if (packetFilter.CaptureInbound)
        {
            packetFilter.CaptureInbound = false;
            packetFilter.CaptureOpcodes = null;
            packetFilter.DisableCaptureOnly();
            chat.Print("[HMSync] Packet capture OFF.");
            return;
        }
        if (!string.IsNullOrWhiteSpace(arg))
        {
            var set = new HashSet<ushort>();
            foreach (var part in arg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (ushort.TryParse(part, out var op)) set.Add(op);
            packetFilter.CaptureOpcodes = set.Count > 0 ? set : null;
            chat.Print("[HMSync] Packet capture ON (opcodes: " + (set.Count > 0 ? string.Join(",", set) : "ALL") + "). Check the log.");
        }
        else
        {
            packetFilter.CaptureOpcodes = null;
            chat.Print("[HMSync] Packet capture ON (ALL inbound - firehose; use in an inn). Check the log.");
        }
        packetFilter.CaptureInbound = true;
        packetFilter.EnableCaptureOnly();   // enable the receive hook for capture if the full filter isn't already running
    }

    // S205: print the local player's exact world position (entity space) + territory ID. The in-game
    // map only shows XY display coords; spawns need the full XYZ vector for SetPosition. Use this to
    // capture verified spawn points (stand where you want the spawn, /hms here, record the vector).
    private unsafe void DoPrintHere()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) { chat.Print("[HMSync] /hms here: no local player."); return; }
        var terr = zoneLoad.IsZoneLoaded ? zoneLoad.CurrentLoadedZone : 0;

        // Read THREE sources to diagnose the (0,0,0) wrapper result:
        //  - Dalamud wrapper (player.Position) - what /hms here used before; can read stale/zero
        //  - native GameObject.Position @0xB0 - the authoritative live position
        //  - native GameObject.DefaultPosition @0x10 - the game's assigned spawn for this territory
        var wrap = player.Position;
        var go = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)player.Address;
        var nat = go->Position;
        var def = go->DefaultPosition;

        chat.Print("[HMSync] === here ===");
        chat.Print("[HMSync] Territory: " + terr +
            (terr != 0 ? " (" + zoneLoad.GetZoneName(terr) + ")" : ""));
        chat.Print("[HMSync] Native Pos:   X=" + nat.X.ToString("F4") +
            " Y=" + nat.Y.ToString("F4") + " Z=" + nat.Z.ToString("F4"));
        chat.Print("[HMSync] DefaultPos:   X=" + def.X.ToString("F4") +
            " Y=" + def.Y.ToString("F4") + " Z=" + def.Z.ToString("F4"));
        chat.Print("[HMSync] Wrapper Pos:  X=" + wrap.X.ToString("F4") +
            " Y=" + wrap.Y.ToString("F4") + " Z=" + wrap.Z.ToString("F4"));
        chat.Print("[HMSync] Facing (yaw): " + player.Rotation.ToString("F4"));
        log.Information("[HMSync] /hms here - terr=" + terr +
            " NATIVE X=" + nat.X.ToString("R") + " Y=" + nat.Y.ToString("R") + " Z=" + nat.Z.ToString("R") +
            " | DEFAULT X=" + def.X.ToString("R") + " Y=" + def.Y.ToString("R") + " Z=" + def.Z.ToString("R") +
            " | WRAPPER X=" + wrap.X.ToString("R") + " Y=" + wrap.Y.ToString("R") + " Z=" + wrap.Z.ToString("R"));
    }

    // [FACECAMDUMP] byte-diff the LookAt region to see EXACTLY what /facecamera changes on the self-actor.
    // First call: capture BEFORE. Toggle /facecamera on. Second call: capture AFTER + log every changed byte.
    // Ends the guessing about which field/offset is the real switch. LookAt @ Character+0xD80, region 0xB80..0x1980.
    private byte[]? faceCamDumpBefore;
    private unsafe void DoFaceCamDump()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) { chat.Print("[HMSync] no player"); return; }
        byte* baseP = (byte*)player.Address;
        const int start = 0xB80, end = 0x1980;   // covers container header, controller, _params, CameraVector, flag
        int len = end - start;
        var snap = new byte[len];
        for (int i = 0; i < len; i++) snap[i] = baseP[start + i];

        if (faceCamDumpBefore == null)
        {
            faceCamDumpBefore = snap;
            chat.Print("[HMSync] facecamdump: BEFORE captured. Now toggle /facecamera ON, then run /hms facecamdump again.");
            return;
        }

        // diff
        int changes = 0;
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < len; i++)
        {
            if (faceCamDumpBefore[i] != snap[i])
            {
                changes++;
                int off = start + i;
                sb.Append("  char+0x" + off.ToString("X") + " (LookAt+0x" + (off - 0xD80).ToString("X") + "): " +
                    faceCamDumpBefore[i].ToString("X2") + " -> " + snap[i].ToString("X2") + "\n");
            }
        }
        log.Information("[HMSync] [FACECAMDUMP] " + changes + " bytes changed:\n" + sb.ToString());
        chat.Print("[HMSync] facecamdump: " + changes + " changed bytes logged. (run again to reset BEFORE)");
        faceCamDumpBefore = null;   // reset for next round
    }
}

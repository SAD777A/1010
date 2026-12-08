using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using HMSync.Services;

namespace HMSync.Features.MapReveal;

/// <summary>
/// 小地图迷雾揭示：HMS 载入稳定后把当前地图的探索表全部置为已探索，会话结束时按快照写回原值。
/// 每次揭示同时把原始字节写入配置目录的 map-reveal-pending.json，游戏崩溃后下次加载时恢复。
/// 也提供研究用的诊断、手动揭示和恢复命令。纯本地，不发同步消息。由插件主类每帧调用 <see cref="Tick"/>。
/// </summary>
public sealed class MapRevealService : IDisposable
{
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly IDataManager dataManager;
    private readonly IFramework framework;
    private readonly ZoneLoadService zoneLoad;
    private readonly string configDirectory;

    // v0.7.448: settle-gated auto map-reveal countdown. Same ~2.5s lower bound as the map reassert; Tick holds it
    // until the zone + agent are actually ready, so the value is just a floor.
    private int mapRevealCountdown;
    private IFramework.OnUpdateDelegate? recoveryPoll;   // 崩溃恢复轮询；插件在轮询期间卸载时由 Dispose 解除

    public MapRevealService(IChatGui chat, IPluginLog log, IDataManager dataManager, IFramework framework,
        ZoneLoadService zoneLoad, string configDirectory)
    {
        this.chat = chat;
        this.log = log;
        this.dataManager = dataManager;
        this.framework = framework;
        this.zoneLoad = zoneLoad;
        this.configDirectory = configDirectory;
    }

    /// <summary>每次 HMS 载入（房主和成员）后调用，载入稳定后揭示当前地图。</summary>
    public void Arm() => mapRevealCountdown = 150;

    public void Tick()
    {
        // v0.7.448: AUTO MAP REVEAL, settle-gated. Armed on every HMS load (Arm) for host AND guest -
        // both load the zone and each reveals its OWN HUD fog locally. Like the guest re-apply in MapControlController, hold the
        // countdown until the zone is actually loaded AND the agent's CurrentMapId has caught up, so we reveal
        // the RIGHT map (a blind countdown could fire mid-load on the stale/previous map). Purely local; the
        // original bytes are snapshotted for restore-on-exit + crash recovery inside AutoRevealMap.
        if (mapRevealCountdown > 0)
        {
            mapRevealCountdown--;
            if (mapRevealCountdown == 0)
            {
                if (zoneLoad.IsZoneLoaded)
                {
                    uint mapId = 0;
                    unsafe
                    {
                        var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMap.Instance();
                        if (agent != null) mapId = agent->CurrentMapId;
                    }
                    if (mapId != 0) AutoRevealMap(mapId);
                    else mapRevealCountdown = 1;   // agent not ready - check again next frame
                }
                else
                {
                    mapRevealCountdown = 1;        // zone not loaded yet - hold
                }
            }
        }
    }

    public unsafe void Diagnose()
    {
        try
        {
            var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMap.Instance();
            if (agent == null) { chat.Print("[HMSync] [MAPDIAG] AgentMap null."); return; }
            log.Information("[HMSync] [MAPDIAG] === AgentMap ===");
            log.Information("[HMSync] [MAPDIAG] CurrentTerritoryId=" + agent->CurrentTerritoryId
                + " CurrentMapId=" + agent->CurrentMapId
                + " CurrentMapDiscoveryFlag=0x" + agent->CurrentMapDiscoveryFlag.ToString("X"));
            log.Information("[HMSync] [MAPDIAG] SelectedTerritoryId=" + agent->SelectedTerritoryId
                + " SelectedMapId=" + agent->SelectedMapId
                + " SelectedMapDiscoveryFlag=0x" + agent->SelectedMapDiscoveryFlag.ToString("X"));

            var disc = FFXIVClientStructs.FFXIV.Client.Game.MapDiscoveryManager.Instance();
            if (disc == null) { chat.Print("[HMSync] [MAPDIAG] MapDiscoveryManager null (see log for AgentMap)."); return; }
            uint mapId = agent->CurrentMapId;
            log.Information("[HMSync] [MAPDIAG] === MapDiscoveryManager (map " + mapId + ") ===");
            log.Information("[HMSync] [MAPDIAG] IsDiscoveryEnabledForMap(" + mapId + ")=" + disc->IsDiscoveryEnabledForMap(mapId));
            // Probe the first several region indices - the persistent per-region reveal bits. All-false on an unvisited
            // map; some-true once explored. If the HUD shows the map while these stay false, the gate is TRANSIENT (safe).
            var sb = new System.Text.StringBuilder("[HMSync] [MAPDIAG] IsMapRegionDiscovered region0..15: ");
            for (byte r = 0; r < 16; r++) sb.Append(disc->IsMapRegionDiscovered(mapId, r) ? '1' : '0');
            log.Information(sb.ToString());

            // v0.7.447: also dump the RAW discovery-table bytes for this map, resolved by DiscoveryIndex +
            // DiscoveryArrayByte from the Map sheet. This confirms our indexing before any write: the raw
            // bytes should agree with IsMapRegionDiscovered above (1 where discovered). Layout (from CS):
            //   16-region table: base + 0x000, stride 0x10, DiscoveryIndex-indexed, 16 bytes of bool
            //   32-region table: base + 0xA20, stride 0x20, DiscoveryIndex-indexed, 32 bytes of bool
            var dr = ResolveDiscoveryTable(mapId, out var tablePtr, out int regionCount, out int discoveryIndex, out bool use16);
            if (dr == DiscResolve.Ok)
            {
                var raw = new System.Text.StringBuilder();
                for (int i = 0; i < regionCount; i++) raw.Append(((byte*)tablePtr)[i] != 0 ? '1' : '0');
                log.Information("[HMSync] [MAPDIAG] RAW table (DiscoveryIndex=" + discoveryIndex + " use16=" + use16
                    + " regions=" + regionCount + " @0x" + ((nint)tablePtr).ToString("X") + "): " + raw);
            }
            else
            {
                log.Information("[HMSync] [MAPDIAG] RAW table: " + DescribeDiscResolve(dr, discoveryIndex, use16) + ".");
            }
            chat.Print("[HMSync] [MAPDIAG] logged AgentMap + discovery state for map " + mapId + ". See the log. Run in a real zone AND in a private session to compare.");
        }
        catch (Exception ex)
        {
            log.Error("[HMSync] [MAPDIAG] failed: " + ex);
            chat.Print("[HMSync] [MAPDIAG] error - see log.");
        }
    }

    // Result of ResolveDiscoveryTable. Was a bool, which collapsed five distinct exits into one caller message
    // ("DiscoveryIndex -1") - misleading when the real cause is a STALE BUILD (the game's discovery array grew
    // past our measured bound after a patch). IndexOutOfRange is the case worth naming: reveal would otherwise
    // write nowhere and the fog would silently stay. See DescribeDiscResolve + docs/mapdiscovery-remeasure.md.
    private enum DiscResolve
    {
        Ok,              // resolved: tablePtr / regionCount / discoveryIndex / use16 are valid
        ManagerNull,     // MapDiscoveryManager isn't live yet
        SheetNull,       // the Map sheet is unavailable
        RowMissing,      // mapId isn't in the Map sheet
        NoTable,         // DiscoveryIndex == -1: this map legitimately has no fog table
        IndexOutOfRange, // DiscoveryIndex >= this build's measured array bound: STALE BUILD, re-measure
    }

    // MapDiscoveryManager array bounds, MEASURED from ffxiv_dx11.exe (recipe: docs/mapdiscovery-remeasure.md).
    // These are NOT taken from FFXIVClientStructs: as of 7.55 CS still declares Size 0x1024 / FixedSizeArray48,
    // stale for the current game. Ground truth is the disassembly of MapDiscoveryManager.IsRegionDiscovered.
    //   _mapsWithUpTo16Regions @0x000, stride 0x10, each = 16 bool
    //   _mapsWithUpTo32Regions @0xA20, stride 0x20, each = 32 bool
    private const int Disc16Base = 0x000;
    private const int Disc16Stride = 0x10;
    private const int Disc16Count = 162;    // 0xA2 (mov eax, imm32) in 7.55; the Map sheet's max 16-region DiscoveryIndex is 159
    private const int Disc32Base = 0xA20;   // 0x51 * 0x20
    private const int Disc32Stride = 0x20;
    private const int Disc32Count = 49;     // 0x31 (cmp dx, imm8) in 7.55; was 48 - The North Horn (map 1346) uses DiscoveryIndex 48, the 49th slot

    // v0.7.447: resolve the raw discovery-table pointer + region count for a map, from the Map sheet's
    // DiscoveryIndex (which row in the table) and DiscoveryArrayByte (16- vs 32-region table). Raw byte access
    // (not the generated FixedSizeArray accessor) per the "prefer offset reads for unproven bindings" rule - the
    // offsets are measured and stable. Returns a DiscResolve describing success or the specific failure class.
    private unsafe DiscResolve ResolveDiscoveryTable(uint mapId, out void* tablePtr, out int regionCount, out int discoveryIndex, out bool use16)
    {
        tablePtr = null; regionCount = 0; discoveryIndex = -1; use16 = true;
        var disc = FFXIVClientStructs.FFXIV.Client.Game.MapDiscoveryManager.Instance();
        if (disc == null) return DiscResolve.ManagerNull;
        var mapSheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Map>();
        if (mapSheet == null) return DiscResolve.SheetNull;
        var row = mapSheet.GetRowOrDefault(mapId);
        if (row == null) return DiscResolve.RowMissing;
        discoveryIndex = row.Value.DiscoveryIndex;
        if (discoveryIndex < 0) return DiscResolve.NoTable;   // map legitimately has no discovery table
        use16 = row.Value.DiscoveryArrayByte;
        byte* baseP = (byte*)disc;
        if (use16)
        {
            if (discoveryIndex >= Disc16Count) return DiscResolve.IndexOutOfRange;
            tablePtr = baseP + Disc16Base + (discoveryIndex * Disc16Stride);
            regionCount = 16;
        }
        else
        {
            if (discoveryIndex >= Disc32Count) return DiscResolve.IndexOutOfRange;
            tablePtr = baseP + Disc32Base + (discoveryIndex * Disc32Stride);
            regionCount = 32;
        }
        return DiscResolve.Ok;
    }

    // Human-readable reason for a non-Ok ResolveDiscoveryTable result, for a log/chat line. IndexOutOfRange is the
    // load-bearing one: it means a game patch grew the discovery array past this build's measured bound, so a
    // reveal write would land nowhere and the fog would silently persist - we say so and point at the fix.
    private static string DescribeDiscResolve(DiscResolve r, int discoveryIndex, bool use16)
    {
        switch (r)
        {
            case DiscResolve.ManagerNull: return "the map-discovery manager isn't live yet";
            case DiscResolve.SheetNull:   return "the Map sheet is unavailable";
            case DiscResolve.RowMissing:  return "the map isn't in the Map sheet";
            case DiscResolve.NoTable:     return "it has no discovery table (DiscoveryIndex -1)";
            case DiscResolve.IndexOutOfRange:
                return "it uses DiscoveryIndex " + discoveryIndex + ", but this build measured the "
                    + (use16 ? "16" : "32") + "-region array as holding only " + (use16 ? Disc16Count : Disc32Count)
                    + " entries - this build is stale for the current game version; re-measure MapDiscoveryManager (docs/mapdiscovery-remeasure.md)";
            default: return "resolved";
        }
    }

    // v0.7.447: snapshot of the current map's discovery table, captured by DoMapReveal so DoMapRestore
    // (and, later, an automatic sanitise-on-exit) can write it back byte-for-byte. Null = nothing captured.
    private byte[]? mapRevealSnapshot;
    private uint mapRevealSnapshotMapId;

    // v0.7.447: STEP-2 TEST. Snapshot the current map's raw discovery table, then set every region byte to
    // 1 (discovered) and log before/after. You then eyeball whether the HUD map reveals. Undo with
    // /hms maprestore. Research-mode gated (writes memory). The persistence question (does this survive a
    // relog?) is answered by NOT restoring and relogging - see the test plan.
    public unsafe void RevealCurrent()
    {
        if (!zoneLoad.ResearchMode)
        {
            chat.Print("[HMSync] /hms mapreveal is not available.");
            return;
        }
        try
        {
            var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMap.Instance();
            if (agent == null) { chat.Print("[HMSync] [MAPREVEAL] AgentMap null."); return; }
            uint mapId = agent->CurrentMapId;
            var dr = ResolveDiscoveryTable(mapId, out var tablePtr, out int regionCount, out int discoveryIndex, out bool use16);
            if (dr != DiscResolve.Ok)
            {
                chat.Print("[HMSync] [MAPREVEAL] map " + mapId + " not revealed: " + DescribeDiscResolve(dr, discoveryIndex, use16) + ".");
                return;
            }
            // Snapshot BEFORE writing.
            var snap = new byte[regionCount];
            for (int i = 0; i < regionCount; i++) snap[i] = ((byte*)tablePtr)[i];
            mapRevealSnapshot = snap;
            mapRevealSnapshotMapId = mapId;

            var before = new System.Text.StringBuilder();
            for (int i = 0; i < regionCount; i++) before.Append(snap[i] != 0 ? '1' : '0');

            // Reveal: set every region byte to 1.
            for (int i = 0; i < regionCount; i++) ((byte*)tablePtr)[i] = 1;

            var after = new System.Text.StringBuilder();
            for (int i = 0; i < regionCount; i++) after.Append(((byte*)tablePtr)[i] != 0 ? '1' : '0');

            // v0.7.479: post-write confirmation. We wrote through a pointer computed from measured constants; this asks
            // the GAME (via its own mapId->slot resolution) whether a region we just set now reads as discovered. It
            // prevents nothing and gates nothing - if the base offset ever drifts, reveal would write to the wrong slot
            // and the fog would simply stay with no error, and this line is the difference between "wrong address" and
            // "render didn't refresh" without an investigation.
            // v0.7.480: probe region 1, not region 0. DiscoveryFlag bit 0 is clear on every one of the 501 discovery
            // maps in the 7.55 sheet - region numbering starts at 1 (North Horn 0x1FFFFFFE, South Horn 0x7FFFFFFE), so
            // slot 0 is dead space no map owns. It only reads back today because the write loop above is unconditional;
            // if that ever masks to DiscoveryFlag, a region-0 probe would cry "UNDISCOVERED" on every successful reveal.
            // Bit 1 is the lowest set region on every discovery map, so it is always written and always a valid slot.
            const byte probeRegion = 1;
            bool agrees = false;
            try { var d = FFXIVClientStructs.FFXIV.Client.Game.MapDiscoveryManager.Instance(); if (d != null) agrees = d->IsMapRegionDiscovered(mapId, probeRegion); } catch { }
            log.Information("[HMSync] [MAPREVEAL] game reads region " + probeRegion + " as "
                + (agrees ? "discovered - address confirmed" : "UNDISCOVERED - our address may not be the game's slot"));

            log.Information("[HMSync] [MAPREVEAL] map=" + mapId + " DiscoveryIndex=" + discoveryIndex + " use16=" + use16
                + " regions=" + regionCount + " @0x" + ((nint)tablePtr).ToString("X"));
            log.Information("[HMSync] [MAPREVEAL] before: " + before);
            log.Information("[HMSync] [MAPREVEAL] after:  " + after);
            chat.Print("[HMSync] [MAPREVEAL] set " + regionCount + " regions on map " + mapId
                + ". Check the HUD map. /hms maprestore to undo. (Snapshot saved.)");
        }
        catch (Exception ex)
        {
            log.Error("[HMSync] [MAPREVEAL] failed: " + ex);
            chat.Print("[HMSync] [MAPREVEAL] error - see log.");
        }
    }

    // v0.7.447: STEP-2 TEST. Write the snapshot captured by DoMapReveal back to the same map's table,
    // restoring the original fog state. Confirms the reveal→restore round trip is clean before we wire
    // any automatic sanitise-on-exit.
    public unsafe void RestoreCurrent()
    {
        if (mapRevealSnapshot == null)
        {
            chat.Print("[HMSync] [MAPRESTORE] no snapshot - run /hms mapreveal first.");
            return;
        }
        try
        {
            if (ResolveDiscoveryTable(mapRevealSnapshotMapId, out var tablePtr, out int regionCount, out _, out _) != DiscResolve.Ok)
            {
                chat.Print("[HMSync] [MAPRESTORE] could not resolve the table for the snapshotted map " + mapRevealSnapshotMapId + ".");
                return;
            }
            int n = Math.Min(regionCount, mapRevealSnapshot.Length);
            for (int i = 0; i < n; i++) ((byte*)tablePtr)[i] = mapRevealSnapshot[i];

            var restored = new System.Text.StringBuilder();
            for (int i = 0; i < regionCount; i++) restored.Append(((byte*)tablePtr)[i] != 0 ? '1' : '0');
            log.Information("[HMSync] [MAPRESTORE] map=" + mapRevealSnapshotMapId + " restored: " + restored);
            chat.Print("[HMSync] [MAPRESTORE] restored " + n + " regions on map " + mapRevealSnapshotMapId + ". Check the HUD map re-fogged.");
            mapRevealSnapshot = null;
        }
        catch (Exception ex)
        {
            log.Error("[HMSync] [MAPRESTORE] failed: " + ex);
            chat.Print("[HMSync] [MAPRESTORE] error - see log.");
        }
    }

    // ============================================================================================
    // v0.7.448: AUTOMATIC MAP REVEAL (session-scoped, with crash recovery).
    //
    // On an HMS map load we reveal that map's HUD fog, recording its ORIGINAL discovery bytes first.
    // On session end (DoLeaveInternal - the stop/leave/crash-cleanup chokepoint) we write those originals
    // back, so nothing artificial persists past the session. Because a hard game CRASH bypasses that
    // chokepoint, the same original bytes are mirrored to a small JSON file on each reveal; on the next
    // plugin load we replay any pending restores (deferred until MapDiscoveryManager is live), cleaning up
    // a crashed session's leaked reveals.
    //
    // SAFETY: we snapshot-before-reveal and restore-to-SNAPSHOT, never restore-to-zero. A map the player
    // genuinely explored either is never revealed by us (so untouched) or, if revealed, its snapshot
    // already holds the real bits - so restore preserves genuine progress. First-snapshot-wins: re-revealing
    // a map already recorded this session does NOT overwrite its original snapshot with revealed bytes.
    // ============================================================================================

    private readonly Dictionary<uint, byte[]> revealSnapshots = new();   // mapId -> original bytes, this session
    private string MapRevealPendingPath => System.IO.Path.Combine(configDirectory, "map-reveal-pending.json");

    // Reveal the given map (default: the current map), recording its original bytes first. Idempotent per
    // map per session. Persists the pending record to disk so a crash can be recovered on next load.
    private unsafe void AutoRevealMap(uint mapId)
    {
        try
        {
            if (mapId == 0) return;
            var dr = ResolveDiscoveryTable(mapId, out var tablePtr, out int regionCount, out int discoveryIndex, out bool use16);
            if (dr != DiscResolve.Ok)
            {
                // The stale-build case (the game's discovery array outgrew our measured bound) is the one worth
                // shouting about: auto-reveal would otherwise fail silently and the fog would just stay. Everything
                // else (no table / manager not live yet) is an ordinary "nothing to do".
                if (dr == DiscResolve.IndexOutOfRange)
                    log.Warning("[HMSync] [MAPREVEAL] auto-reveal SKIPPED for map " + mapId + ": " + DescribeDiscResolve(dr, discoveryIndex, use16));
                return;
            }

            // First-snapshot-wins: only record the original if we haven't already touched this map.
            if (!revealSnapshots.ContainsKey(mapId))
            {
                var snap = new byte[regionCount];
                bool anyUnrevealed = false;
                for (int i = 0; i < regionCount; i++) { snap[i] = ((byte*)tablePtr)[i]; if (snap[i] == 0) anyUnrevealed = true; }
                // If the map is already fully discovered, there's nothing to reveal and nothing to clean up
                // later - skip recording it so we don't carry no-op entries (and never risk a needless write).
                if (!anyUnrevealed) return;
                revealSnapshots[mapId] = snap;
                PersistPendingReveals();
            }

            // Reveal: set every region byte to 1.
            for (int i = 0; i < regionCount; i++) ((byte*)tablePtr)[i] = 1;
            if (zoneLoad.ResearchMode) log.Information("[HMSync] [MAPREVEAL] auto-revealed map " + mapId + " (" + regionCount + " regions).");
        }
        catch (Exception ex) { log.Warning("[HMSync] [MAPREVEAL] auto-reveal failed for map " + mapId + ": " + ex.Message); }
    }

    // Session-end sanitise: restore every revealed map to its recorded original bytes, clear the record,
    // and delete the disk file. Called from DoLeaveInternal (stop/leave). Safe to call with nothing pending.
    public unsafe void SanitiseRevealedMaps()
    {
        if (revealSnapshots.Count == 0) { DeletePendingFile(); return; }
        int restored = 0;
        foreach (var kv in revealSnapshots)
        {
            try
            {
                if (ResolveDiscoveryTable(kv.Key, out var tablePtr, out int regionCount, out _, out _) != DiscResolve.Ok) continue;
                int n = Math.Min(regionCount, kv.Value.Length);
                for (int i = 0; i < n; i++) ((byte*)tablePtr)[i] = kv.Value[i];
                restored++;
            }
            catch (Exception ex) { log.Warning("[HMSync] [MAPREVEAL] sanitise failed for map " + kv.Key + ": " + ex.Message); }
        }
        if (zoneLoad.ResearchMode) log.Information("[HMSync] [MAPREVEAL] sanitised " + restored + " revealed map(s) on session end.");
        revealSnapshots.Clear();
        DeletePendingFile();
    }

    // Write the current pending records to disk (map id -> original bytes, base64). Overwrites. Called on
    // each new reveal so a crash always has an up-to-date record to recover from.
    private void PersistPendingReveals()
    {
        try
        {
            var payload = new Dictionary<string, string>();
            foreach (var kv in revealSnapshots)
                payload[kv.Key.ToString()] = Convert.ToBase64String(kv.Value);
            var json = System.Text.Json.JsonSerializer.Serialize(payload);
            System.IO.File.WriteAllText(MapRevealPendingPath, json);
        }
        catch (Exception ex) { log.Warning("[HMSync] [MAPREVEAL] failed to persist pending reveals: " + ex.Message); }
    }

    private void DeletePendingFile()
    {
        try { if (System.IO.File.Exists(MapRevealPendingPath)) System.IO.File.Delete(MapRevealPendingPath); }
        catch (Exception ex) { log.Warning("[HMSync] [MAPREVEAL] failed to delete pending file: " + ex.Message); }
    }

    // Crash recovery: if a pending file exists at load, a prior session crashed with reveals still applied.
    // Read it and restore each recorded map to its original bytes, then delete the file. DEFERRED until the
    // discovery manager is live (a load-time write could race the save load or hit an uninitialised struct),
    // via a short framework poll. No-op if the file is absent.
    public void ArmCrashRecovery()
    {
        try
        {
            if (!System.IO.File.Exists(MapRevealPendingPath)) return;
        }
        catch { return; }

        int ticks = 0;
        DetachRecoveryPoll();
        void Poll(IFramework fw)
        {
            ticks++;
            bool done = false;
            try
            {
                unsafe
                {
                    var disc = FFXIVClientStructs.FFXIV.Client.Game.MapDiscoveryManager.Instance();
                    if (disc != null)
                    {
                        RecoverPendingReveals();
                        done = true;
                    }
                }
            }
            catch (Exception ex) { log.Warning("[HMSync] [MAPREVEAL] crash-recovery poll error: " + ex.Message); done = true; }

            if (done || ticks > 600)   // give up after ~10s; the file stays for the next attempt if we never settled
            {
                DetachRecoveryPoll();
                if (!done) log.Warning("[HMSync] [MAPREVEAL] crash-recovery timed out waiting for the discovery manager.");
            }
        }
        recoveryPoll = Poll;
        framework.Update += recoveryPoll;
    }

    private unsafe void RecoverPendingReveals()
    {
        int restored = 0;
        try
        {
            var json = System.IO.File.ReadAllText(MapRevealPendingPath);
            var payload = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (payload != null)
            {
                foreach (var kv in payload)
                {
                    if (!uint.TryParse(kv.Key, out var mapId)) continue;
                    byte[] orig;
                    try { orig = Convert.FromBase64String(kv.Value); } catch { continue; }
                    if (ResolveDiscoveryTable(mapId, out var tablePtr, out int regionCount, out _, out _) != DiscResolve.Ok) continue;
                    int n = Math.Min(regionCount, orig.Length);
                    for (int i = 0; i < n; i++) ((byte*)tablePtr)[i] = orig[i];
                    restored++;
                }
            }
            log.Information("[HMSync] [MAPREVEAL] crash recovery: restored " + restored + " map(s) from a prior session.");
        }
        catch (Exception ex) { log.Warning("[HMSync] [MAPREVEAL] crash recovery read failed: " + ex.Message); }
        DeletePendingFile();
    }

    /// <summary>卸载时恢复已揭示的地图，并解除未完成的崩溃恢复轮询。</summary>
    public void Dispose()
    {
        DetachRecoveryPoll();
        SanitiseRevealedMaps();
    }

    private void DetachRecoveryPoll()
    {
        if (recoveryPoll == null) return;
        framework.Update -= recoveryPoll;
        recoveryPoll = null;
    }
}

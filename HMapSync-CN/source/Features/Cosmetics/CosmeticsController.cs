using System;
using System.Collections.Generic;
using Dalamud.Plugin.Services;
using Glamourer.Api.Enums;
using HMSync.Services;
using HMSync.Sync;
using Lumina.Excel;
using CharacterModes = FFXIVClientStructs.FFXIV.Client.Game.Character.CharacterModes;

namespace HMSync.Features.Cosmetics;

/// <summary>
/// 本地角色的外观操作：表情、宠物、时尚配饰，以及收刀时武器、头部装备、面罩的显示开关。
/// 只改自己的角色，同步由 LocalStateDetector 读取状态后走正常的采集和广播流程。
/// 未解锁的表情、宠物、配饰只能在会话中使用。由插件主类转发命令和界面回调。
/// </summary>
public sealed class CosmeticsController
{
    private readonly IObjectTable objectTable;
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly IDataManager dataManager;
    private readonly HMSyncConfig config;
    private readonly RelaySyncService relay;
    private readonly StateApplyService stateApply;
    private readonly GlamourerIpc glamourer;
    private readonly EmoteUnlockService emoteUnlock;
    private readonly Action appearanceChanged;   // 显示开关变化后刷新界面上的 Glamourer 状态

    // S247: HMS-tracked INTENDED state for the cosmetic display toggles. We must NOT read "current"
    // from the DrawData bit to decide the next toggle: when Glamourer owns the state (S246), it sets
    // VisorState/WeaponState in its OWN state and does NOT reliably flip the IsVisorToggled/
    // IsWeaponHidden DrawData bits, so reading them back gives a stale value and the toggle pushes
    // the same state every click (the "visor only ever turns on" / "arms only ever shows" bug).
    // Headgear happened to work because HideHeadgear writes its bit through. Tracking our own
    // intent makes all three flip correctly regardless of whether Glamourer or DrawData is backing.
    // hidden-semantics for hat/arms (true = hidden), toggled-semantics for visor (true = visor up).
    private bool headgearHidden;
    private bool weaponHidden;
    private bool visorToggled;

    public CosmeticsController(IObjectTable objectTable, IChatGui chat, IPluginLog log, IDataManager dataManager,
        HMSyncConfig config, RelaySyncService relay, StateApplyService stateApply, GlamourerIpc glamourer,
        EmoteUnlockService emoteUnlock, Action appearanceChanged)
    {
        this.objectTable = objectTable;
        this.chat = chat;
        this.log = log;
        this.dataManager = dataManager;
        this.config = config;
        this.relay = relay;
        this.stateApply = stateApply;
        this.glamourer = glamourer;
        this.emoteUnlock = emoteUnlock;
        this.appearanceChanged = appearanceChanged;
    }

    public unsafe void ToggleDisplayArms()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) return;
        var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address;

        // S248: when Glamourer is authoritative, flip from ITS current state (so the click always
        // matches the badge - no HMS-tracked bool to desync). WeaponState is VISIBILITY (true=shown).
        if (glamourer.Available && glamourer.TryGetMeta(0, out var curWpnVis, out _, out _))
        {
            glamourer.SetMeta(0, MetaFlag.WeaponState, !curWpnVis);
            weaponHidden = curWpnVis; // keep the fallback bool in step for if Glamourer drops later
            chat.Print("[HMSync] 收刀时武器" + (curWpnVis ? "隐藏" : "显示") + "。");
        }
        else
        {
            // Fallback: no Glamourer - flip OUR tracked intent and write DrawData.
            weaponHidden = !weaponHidden;
            character->DrawData.HideWeapons(weaponHidden);
            chat.Print("[HMSync] 收刀时武器" + (weaponHidden ? "隐藏" : "显示") + "。");
        }
        appearanceChanged();
    }

    public unsafe void ToggleDisplayHead()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) return;
        var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address;

        // S248: flip from Glamourer's current state when authoritative (HatState = visibility).
        if (glamourer.Available && glamourer.TryGetMeta(0, out _, out var curHatVis, out _))
        {
            glamourer.SetMeta(0, MetaFlag.HatState, !curHatVis);
            headgearHidden = curHatVis;
            chat.Print("[HMSync] 头部装备" + (curHatVis ? "隐藏" : "显示") + "。");
        }
        else
        {
            // Fallback: method ONLY - HideHeadgear owns the bit; pre-setting no-ops the redraw (S245).
            headgearHidden = !headgearHidden;
            character->DrawData.HideHeadgear(0, headgearHidden);
            chat.Print("[HMSync] 头部装备" + (headgearHidden ? "隐藏" : "显示") + "。");
        }
        appearanceChanged();
    }

    public unsafe void ToggleVisor()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) return;
        var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address;

        // S248: flip from Glamourer's current state when authoritative (VisorState = toggled sense).
        if (glamourer.Available && glamourer.TryGetMeta(0, out _, out _, out var curVisor))
        {
            glamourer.SetMeta(0, MetaFlag.VisorState, !curVisor);
            visorToggled = !curVisor;
            chat.Print("[HMSync] 面罩" + (!curVisor ? "放下" : "收起") + "。");
        }
        else
        {
            // Fallback: native SetVisor + bit.
            visorToggled = !visorToggled;
            character->DrawData.SetVisor(visorToggled);
            character->DrawData.IsVisorToggled = visorToggled;
            chat.Print("[HMSync] 面罩" + (visorToggled ? "放下" : "收起") + "。");
        }
        appearanceChanged();
    }

    // /hms emote <id|name> - play an emote on the local player and sync it to peers.
    //   • Usable now → AgentEmote.ExecuteEmote - the same agent the in-game emote menu drives, so it owns
    //     the full lifecycle (stance, loop mode, movement-cancel) AND natively cancels whatever was already
    //     playing. The resulting state is read by LocalStateDetector → the existing capture→
    //     ApplyEmoteFromSheet pipeline syncs it. (S322a–e tried the lower-level EmoteManager.ExecuteEmote +
    //     a manual mode-clear; the agent path is what finally makes emote→emote transitions clean.)
    //   • Locked / gated (the RP point - unowned or item-gated emotes the agent won't play) → bypass by
    //     driving the emote's ActionTimeline / mode directly (the SAME mechanism the peer side uses on
    //     puppets), first cancelling any active loop so it doesn't dominate the forced animation.
    // Either path is client-side only (no server roundtrip - correct, peers are in other instances).
    // Validated against the Emote sheet first (a bad ID must never reach the game).
    public unsafe void PlayEmote(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            chat.Print("[HMSync] 用法：/hms emote <ID|名称|stop>（例如 /hms emote 21、/hms emote stop）。在自己身上播放，会话中同步给成员。未解锁的表情只能在会话中使用。");
            return;
        }

        // S322: stop/cancel the current emote → idle (and sync the stop to peers). Mirrors the mount Dismount
        // and minion Dismiss. Checked before the sheet lookup so it never collides with an emote name.
        var trimmed = arg.Trim();
        if (trimmed.Equals("stop", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("cancel", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            StopEmoteSelf();
            return;
        }

        var sheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>();
        if (sheet == null) { chat.Print("[HMSync] 无法读取表情数据表。"); return; }

        // Resolve by ID or name, capturing the intro (AT[1]) + loop (AT[0]) timelines for the bypass.
        var q = trimmed;
        if (!TryResolveRow(sheet, q, r => r.Name.ToString(), out var row, out var label))
        { chat.Print(NotFound(q, "表情")); return; }
        ushort emoteId = (ushort)row.RowId;
        ushort introTl = (ushort)row.ActionTimeline[1].RowId;
        ushort loopTl = (ushort)row.ActionTimeline[0].RowId;

        // S322: locked emotes only play INSIDE a session, where peers actually see them. Outside one, forcing
        // a locked emote would just fool the local player into thinking they'd unlocked it (HaselDebug-style
        // gating). Unlocked emotes play normally anywhere. The Emotes tab greys locked rows out of session to
        // match; this guard also covers the typed command.
        if (!CanUseEmote(emoteId) && !relay.IsSessionActive)
        {
            chat.Print("[HMSync] “" + label + "”尚未解锁。未解锁的表情只能在 HMS 会话中使用。");
            return;
        }

        config.PushRecentEmote(emoteId);
        PlayResolvedEmote(emoteId, introTl, loopTl, label);
    }

    // S322: does the local player have this emote unlocked? UI uses this (via the CanUseEmote hook) to grey
    // locked rows; PlayEmote uses it to gate forcing outside a session. Mirrors HaselDebug's CanUseEmote check.
    public unsafe bool CanUseEmote(ushort emoteId)
    {
        var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentEmote.Instance();
        return agent != null && agent->CanUseEmote(emoteId);
    }

    // S322: cancel the current emote on the local player → idle, letting the change sync to peers. This is the
    // breaker block from PlayResolvedEmote in isolation: clear the emote owner so the game stops re-stamping a
    // loop, force Mode=Normal (the field the detector reads), release the base override. The detector then sees
    // Normal + idle and broadcasts a standup (emoteId=0) so peers drop the emote too. Idempotent when already
    // idle. Mirrors the mount line's Dismount and the minion Dismiss.
    private unsafe void StopEmoteSelf()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) { chat.Print("[HMSync] 未找到本地角色。"); return; }
        var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address;

        // Only cancel when an emote is actually running - a loop (EmoteLoop/InPositionLoop) or a persistent/
        // one-shot with a live EmoteController.EmoteId. Without this guard, Stop would force Mode=Normal out of
        // an unrelated mode (e.g. mounted) and glitch it. No emote ⇒ no-op.
        bool emoteActive = character->Mode == CharacterModes.EmoteLoop
            || character->Mode == CharacterModes.InPositionLoop
            || character->EmoteController.EmoteId != 0;
        if (!emoteActive)
            return;

        character->EmoteController.EmoteId = 0;
        character->SetMode(CharacterModes.Normal, 0);
        character->Mode = CharacterModes.Normal;
        character->ModeParam = 0;
        character->Timeline.BaseOverride = 0;
    }

    // S322: /hms minion <id|name> - summon a minion on yourself (synced to peers in a session). Mirror of
    // PlayEmote. Locked minions only summon INSIDE a session (otherwise it just fakes a local unlock); unlocked
    // minions summon anywhere. "0" / "off" / "dismiss" clears it. The detector captures the summon + broadcasts.
    public unsafe void SummonMinion(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            chat.Print("[HMSync] 用法：/hms minion <ID|名称>（例如 /hms minion 52）。召唤到自己身边，会话中同步给成员；0 = 收回。未解锁的宠物只能在会话中召唤。");
            return;
        }

        var q = arg.Trim();
        if (q == "0" || q.Equals("off", StringComparison.OrdinalIgnoreCase) || q.Equals("dismiss", StringComparison.OrdinalIgnoreCase))
        {
            stateApply.SummonMinionSelf(0);
            return;
        }

        var sheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Companion>();
        if (sheet == null) { chat.Print("[HMSync] 无法读取宠物数据表。"); return; }

        if (!TryResolveRow(sheet, q, r => r.Singular.ToString(), out var row, out var label))
        { chat.Print(NotFound(q, "宠物")); return; }
        ushort minionId = (ushort)row.RowId;

        if (!CanUseMinion(minionId) && !relay.IsSessionActive)
        {
            chat.Print("[HMSync] “" + label + "”尚未解锁。未解锁的宠物只能在 HMS 会话中召唤。");
            return;
        }

        // S322: a repeated click/command on the already-summoned minion DISMISSES it (toggle). A DIFFERENT
        // minion replaces the current one (SetupCompanion handles the swap). The live minion is read from the
        // spawned companion object (CompanionData.CompanionId is not the live id).
        if (CurrentMinionId() == minionId)
        {
            stateApply.SummonMinionSelf(0);
            return;
        }

        if (stateApply.SummonMinionSelf((short)minionId))
            config.PushRecentMinion(minionId);
    }

    // S322: the live summoned minion id (Companion sheet row), or 0 if none is out. Read from the spawned
    // companion object's BaseId - the same field HaselDebug uses; CompanionData.CompanionId is not the live id.
    public unsafe ushort CurrentMinionId()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) return 0;
        var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address;
        return character->CompanionData.CompanionObject != null
            ? (ushort)character->CompanionData.CompanionObject->BaseId : (ushort)0;
    }

    // S322k: does the local player have this minion unlocked? UI uses this (via CanUseMinion) to grey locked
    // rows; SummonMinion uses it to gate forcing outside a session. UIState.IsCompanionUnlocked is the analog.
    public unsafe bool CanUseMinion(ushort minionId)
    {
        var ui = FFXIVClientStructs.FFXIV.Client.Game.UI.UIState.Instance();
        return ui != null && ui->IsCompanionUnlocked(minionId);
    }

    public unsafe bool CanUseMount(ushort mountId)
    {
        var ps = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
        return ps != null && ps->IsMountUnlocked(mountId);
    }

    // S322k: /hms accessory <id|name> - equip + sync a fashion accessory (ornament). Direct mirror of SummonMinion:
    // numeric or name match against the Ornament sheet, repeated-same toggles off, locked ones gated to a
    // session. Ornaments are skeletally attached so they ride the puppet natively once SetupOrnament seats them.
    public unsafe void EquipAccessory(string? arg)
    {
        if (string.IsNullOrWhiteSpace(arg))
        {
            chat.Print("[HMSync] 用法：/hms accessory <ID|名称>（例如 /hms accessory 3 为阳伞）。装备到自己身上，会话中同步给成员；0 = 卸下。未解锁的时尚配饰只能在会话中装备。");
            return;
        }

        var q = arg.Trim();
        if (q == "0" || q.Equals("off", StringComparison.OrdinalIgnoreCase) || q.Equals("remove", StringComparison.OrdinalIgnoreCase))
        {
            stateApply.SummonOrnamentSelf(0);
            return;
        }

        var sheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Ornament>();
        if (sheet == null) { chat.Print("[HMSync] 无法读取时尚配饰数据表。"); return; }

        if (!TryResolveRow(sheet, q, r => r.Singular.ToString(), out var row, out var label))
        { chat.Print(NotFound(q, "时尚配饰")); return; }
        ushort ornamentId = (ushort)row.RowId;

        if (!CanUseOrnament(ornamentId) && !relay.IsSessionActive)
        {
            chat.Print("[HMSync] “" + label + "”尚未解锁。未解锁的时尚配饰只能在 HMS 会话中装备。");
            return;
        }

        // Repeated command on the already-equipped ornament REMOVES it (toggle); a different one swaps. The live
        // ornament is read from the spawned object (OrnamentData.OrnamentId reads 0, the CompanionId trap).
        if (CurrentOrnamentId() == ornamentId)
        {
            stateApply.SummonOrnamentSelf(0);
            return;
        }

        if (stateApply.SummonOrnamentSelf((short)ornamentId))
            config.PushRecentOrnament(ornamentId);
    }

    // S322k: the live equipped ornament id (Ornament sheet row), or 0 if none. Read from the spawned object's
    // OrnamentId - the container-side OrnamentData.OrnamentId reads 0, the same trap as CompanionData.CompanionId.
    public unsafe ushort CurrentOrnamentId()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) return 0;
        var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address;
        // S323b: the LIVE worn ornament is the CONTAINER's OrnamentId (@0x18). While equipped, the ornament OBJECT's
        // own OrnamentId reads 0 (the opposite of intuition) - matching LocalStateDetector's proven read.
        return character->OrnamentData.OrnamentId;
    }

    // S326p: the local player's current mount id (0 = not mounted). MountContainer @Character 0x670, MountId @+0x18.
    // Powers the dynamic Mount/Dismount button.
    public unsafe ushort CurrentMountId()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) return 0;
        var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address;
        return character->Mount.MountId;
    }

    // S326p: is an emote/pose currently playing on the local player (for the dynamic Play/Stop button).
    public unsafe bool IsEmotePlaying()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) return false;
        var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address;
        return character->EmoteController.EmoteId != 0;
    }

    // S322k: does the local player have this ornament unlocked? Gates forcing outside a session.
    // PlayerState.IsOrnamentUnlocked is the analog of UIState.IsCompanionUnlocked.
    public unsafe bool CanUseOrnament(ushort ornamentId)
    {
        var ps = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState.Instance();
        return ps != null && ps->IsOrnamentUnlocked(ornamentId);
    }

    // Plays the emote on the local player. Three paths, picked by emote kind and current state:
    //   1. Usable emote from a clean (non-looping) state → AgentEmote.ExecuteEmote, the in-game menu path -
    //      owns the full lifecycle and natively interrupts a prior one-shot (/wave → /point).
    //   2. Anything interrupting a LOOP, or a genuinely locked emote → break the old loop (the receiver's
    //      move-cancel, which also forces Mode=Normal so the detector observes the change) then drive the new
    //      emote directly via SetMode + PlayTimeline. The agent is NOT usable for (2): clearing the loop's
    //      emote state the same frame makes its execute silently no-op. Both persistent and one-shot use
    //      PlayTimeline (not PlayActionTimeline) so the id lands in TimelineIds[0] where the detector reads it.
    // All client-side only; the resulting state is read by LocalStateDetector and synced through the normal
    // capture → ApplyEmoteFromSheet pipeline.
    // NB-40 wrapper: HMS's own emote play must judge on GENUINE ownership, exactly as prod does - but
    // EmoteUnlockService hooks UIState.IsEmoteUnlocked / EmoteManager.CanExecuteEmote to lie "unlocked/usable" in
    // session so the game's NATIVE emote path (/confirm etc.) fires locked emotes. Those hooks honour a SelfCall
    // flag: while it's set they return the truth. Setting it across this whole method makes the spoof invisible
    // to HMS's own branch selection (so `hms emote <locked>` keeps taking its proven force-play path) while
    // leaving the spoof active for the game's own reads. One flag, no per-read plumbing.
    private unsafe void PlayResolvedEmote(ushort emoteId, ushort introTl, ushort loopTl, string label)
    {
        emoteUnlock.SelfCall = true;
        try { PlayResolvedEmoteCore(emoteId, introTl, loopTl, label); }
        finally { emoteUnlock.SelfCall = false; }
    }

    // NB-40: force-play a GENUINELY-LOCKED emote by id through HMS's own client-force path. Called from
    // EmoteUnlockService's executor redirect when a native trigger (/confirm, emote menu, hotbar) fires a locked
    // emote in-session - the game's own executor would refuse it silently, so we resolve its timelines (exactly as
    // PlayEmote does: intro = ActionTimeline[1], loop = ActionTimeline[0]) and drive PlayResolvedEmote, which takes
    // the proven direct-play branch for locked emotes. Returns true when it dispatched a play (the redirect then
    // suppresses the engine's refusing executor). Runs on the framework thread (the executor detour does).
    // PlayResolvedEmote sets SelfCall, so this never re-enters the redirect.
    public unsafe bool TryForcePlayLockedEmote(ushort emoteId)
    {
        try
        {
            var sheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>();
            var row = sheet?.GetRowOrDefault(emoteId);
            if (row == null) return false;
            ushort introTl = (ushort)row.Value.ActionTimeline[1].RowId;
            ushort loopTl = (ushort)row.Value.ActionTimeline[0].RowId;
            string label = row.Value.Name.ToString();
            if (string.IsNullOrEmpty(label)) label = "#" + emoteId;
            config.PushRecentEmote(emoteId);
            PlayResolvedEmote(emoteId, introTl, loopTl, label);
            return true;
        }
        catch (Exception ex)
        {
            log.Error("[HMSync] [EMOTE-REDIR] force-play failed for id=" + emoteId + ": " + ex.Message);
            return false;
        }
    }

    private unsafe void PlayResolvedEmoteCore(ushort emoteId, ushort introTl, ushort loopTl, string label)
    {
        var player = objectTable.LocalPlayer;
        if (player == null) { chat.Print("[HMSync] 未找到本地角色。"); return; }
        var character = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)player.Address;

        // Is a looped emote currently running that this new emote has to interrupt? Decided up front because
        // it changes BOTH whether we break the old loop and how we play the new emote.
        //
        // v0.7.388 - POSTURES ARE NOT LOOPS TO BREAK. This used to include InPositionLoop, which is the mode
        // the game uses for SITTING, GROUND-SITTING and SLEEPING (EmoteMode.ConditionMode = 11: Sit, Sit on
        // Ground, Sleep, Stand Up - 15 rows). Treating a posture as an interruptible loop sent every emote
        // played while seated down the breaker branch, and the breaker forces Mode=Normal - which STANDS THE
        // CHARACTER UP before playing the standing variant. That is why `/hms emote airquotes` stood you up
        // while the native `/airquotes` correctly played the seated version.
        //
        // Only ConditionMode = 3 (EmoteLoop - the 97 dances/cheers/persistent emotes) is a genuine loop that
        // the agent cannot interrupt and that therefore needs the breaker. A posture must be PRESERVED: the
        // game plays the emote's seated variant over it and returns to the pose afterwards, which is exactly
        // what AgentEmote.ExecuteEmote does natively. Ruleset §5.2 - drive the engine's own path rather than
        // reconstructing the presentation.
        //
        // (This also fixes the posture-variant problem generally: the agent picks the right
        // ActionTimeline slot for the current posture - ground-sit [2], chair-sit [3], upper-body [4] -
        // whereas the direct-play branch below only ever knows about slot 0/1.)
        bool interruptingLoop = character->Mode == CharacterModes.EmoteLoop;

        var agent = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentEmote.Instance();
        bool usable = agent != null && agent->CanUseEmote(emoteId);

        // ── ANIM: replicate the ENGINE's condition restrictions (v0.7.392) ────────────────────────
        // The direct-play branch below is a deliberate bypass - it is how HMS lets you play emotes you
        // have not unlocked, inside a session. But it bypassed EVERY refusal, not just the unlock one:
        // when CanUseEmote said no for a STATE reason, HMS fell through and forced the emote anyway.
        //
        // That is the Gulp bug. Gridanian/Ul'dahn/Lominsan Gulp (301/302/303) do not fire in the real
        // game while seated - the engine refuses. HMS forced them, and since those three carry no
        // posture variants at all (ConditionMode 3, slots 0 and 1 only), the standing loop played
        // wherever the body already was, i.e. on top of the chair. The visible symptom looked like a
        // positioning bug; the actual fault was invoking something the game had declined.
        //
        // Fix: tell the two refusals apart, and let the ENGINE be the authority for the second - no
        // hand-tuned condition table, no per-emote special cases.
        //   UIState.IsEmoteUnlocked(id)        - do you own it
        //   EmoteManager.CanExecuteEmote(id)   - can you do it RIGHT NOW (engine-level, not the UI agent)
        // unlocked && !executable  ->  the game is refusing on state grounds. Refuse too.
        // !unlocked                ->  HMS's in-session bypass stands, exactly as designed.
        //
        // (Restrictions we may WANT to lift later - mount actions in particular - are a separate case
        // and should be lifted explicitly here, not by leaving the whole gate open.)
        //
        // NB-40: this whole method runs inside emoteUnlock.SelfCall (see the PlayResolvedEmote wrapper), so the
        // two in-session emote-unlock hooks are INERT for these reads - HMS's own path judges on genuine
        // ownership exactly as prod does. The hooks exist only to open the game's NATIVE emote path (/confirm).
        var uiState = FFXIVClientStructs.FFXIV.Client.Game.UI.UIState.Instance();
        var emoteMgr = FFXIVClientStructs.FFXIV.Client.Game.Control.EmoteManager.Instance();
        bool unlocked = uiState != null && uiState->IsEmoteUnlocked(emoteId);
        bool executable = emoteMgr == null || emoteMgr->CanExecuteEmote(emoteId);

        log.Debug("[HMSync] [EMOTEGATE] id=" + emoteId + " '" + label + "' unlocked=" + unlocked +
            " canExecute=" + executable + " canUse=" + usable +
            " mode=" + character->Mode + "/" + character->ModeParam);


        // Usable emote from a clean (non-looping) state → AgentEmote.ExecuteEmote, the in-game menu path: it
        // owns the full lifecycle and natively interrupts a prior one-shot (proven: /wave → /point). It is
        // NOT used to interrupt a LOOP: force-clearing the loop's emote state the same frame makes the agent's
        // execute silently no-op (the "looped → non-looped doesn't register" bug). Those go through the direct
        // play below, which survives the breaker (proven: forced-loop → forced-loop interrupts cleanly).
        // ── v0.7.395: congruency by default, better where we can ──────────────────────────────────
        // The game's own emote window shows each emote's legal conditions, and it is right: Gridanian
        // Gulp (301) is STANDING-ONLY. Its sheet row has slots 0 and 1 only - no posture variants at
        // all - so refusing it while seated is correct behaviour, not a bug. Confirmed in the live
        // game: it will not fire seated on a bench or on a chair, HMS session or not.
        //
        // But HMS can do better here, and it costs nothing. Both gulp timelines are
        // ActionTimeline.Slot=3 - the ADD lane, not the base lane. An additive animation LAYERS OVER a
        // held pose instead of replacing it, so direct-playing the standing drink while the sit pose
        // holds underneath produces a genuine seated drink. SE authored the motion on a lane that
        // composes; they simply never wired a seated entry point for it.
        //
        // The rule, derived from the sheet rather than hand-tuned per emote:
        //   in a posture AND the emote has NO posture variant  ->  direct play (layer it over the pose)
        //   otherwise                                          ->  the agent, which picks the right
        //                                                          posture slot when one exists
        // So 301 seated gains a seated drink, 301 standing is unchanged, and Drink Tea (239) - which
        // DOES ship a seated form, u_sp39 in slots 2/3/4 - keeps going through the agent so the game's
        // own stock variant is used rather than one we improvised.
        // ── v0.7.397: congruency. `/hms emote X` behaves like `/X`. ───────────────────────────────
        // The game's emote window publishes each emote's legal conditions and it is correct: Gridanian
        // Gulp (301) is STANDING-ONLY. Its sheet row carries slots 0 and 1 only - no posture variant -
        // and the live game refuses it from a bench or a chair, HMS session or not.
        //
        // Neither engine predicate detects this. CanUseEmote and CanExecuteEmote BOTH returned true for
        // 301 while seated, and the agent then stood the character up to play it. So the authority here
        // has to be the SHEET, which states the fact plainly: no variant in slots 2/3/4 means no seated
        // form exists.
        //
        //   in a posture AND no posture variant  ->  refuse, exactly as the slash command does
        //
        // ⚠ WE CAN DO BETTER THAN THIS, and it is written up - see
        // "Synthetic emotes via additive-lane compositing" (2026-07-23). These clips are
        // ActionTimeline.Slot=3 (Add lane), so driving them through PlayActionTimeline with NO SetMode
        // layers them over a held pose and yields a seated drink the game never shipped. That was built
        // in v0.7.396 and REMOVED here on purpose: it is local-only, because LocalStateDetector reads
        // TimelineIds[0] and Mode to recognise a one-shot and the layering path deliberately changes
        // neither, so peers see nothing. A synthetic emote only the performer can see is worthless for
        // RP. Re-landing it needs the emote id carried as an epoch event so the receiver can run the
        // same PlayActionTimeline - a scoped wire change, post-release, tracked as peer visibility.
        bool inPosture = character->Mode == CharacterModes.InPositionLoop;
        bool hasPostureVariant = false;
        {
            var esheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>();
            var erow = esheet?.GetRowOrDefault(emoteId);
            if (erow != null)
            {
                var baseTl = erow.Value.ActionTimeline[0].RowId;
                for (int i = 2; i <= 4; i++)
                {
                    var v = erow.Value.ActionTimeline[i].RowId;
                    if (v != 0 && v != baseTl) { hasPostureVariant = true; break; }
                }
            }
        }

        log.Debug("[HMSync] [EMOTEGATE] id=" + emoteId + " mode=" + character->Mode + "/" +
            character->ModeParam + " inPosture=" + inPosture +
            " hasPostureVariant=" + hasPostureVariant);

        if (inPosture && !hasPostureVariant)
        {
            // Silent, deliberately. The native slash command says nothing when it refuses either, so a
            // chat line would be MORE noise than the behaviour we are replicating - and it would double
            // up once the compositing blend lands. The debug line above records it.
            return;
        }

        // Congruency gate for everything the engine itself declines (unlock is exempt - playing locked
        // emotes in-session is the deliberate RP bypass, per PlayEmote's own note).
        if (unlocked && !executable)
        {
            chat.Print("[HMSync] " + label + " 现在无法使用。");
            return;
        }

        if (usable && !interruptingLoop)
        {
            // addToHistory:false - scripted play, keep it out of the player's recent-emote history.
            agent->ExecuteEmote(emoteId, addToHistory: false);
        }
        else
        {
            // BREAKER: dismiss the running loop before replacing it - the same state reset the game does on
            // move. Clear the emote owner so the game stops re-stamping the mode from EmoteController, reset
            // the mode, release the base override. This is the receiver's proven move-cancel (ApplyEmoteState);
            // a bare SetMode(Normal) is overwritten next frame, leaving the old loop to resume.
            if (interruptingLoop)
            {
                character->EmoteController.EmoteId = 0;
                character->SetMode(CharacterModes.Normal, 0);
                // Force the mode FIELD to Normal too. LocalStateDetector reads character->Mode directly, and a
                // one-shot following this sets no mode of its own - so unless Mode reads Normal the detector
                // treats the new timeline as a sustained pose and never broadcasts it (peer misses the
                // interrupt). EmoteId=0 above stops the game re-stamping the loop, so this value holds.
                character->Mode = CharacterModes.Normal;
                character->ModeParam = 0;
                character->Timeline.BaseOverride = 0;
            }

            // Direct play - genuinely locked emotes, AND any emote interrupting a loop. Mirrors the receiver's
            // ApplyEmoteFromSheet.
            var sheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Emote>();
            var entry = sheet.GetRow(emoteId);

            // 318 "divine arm" etc. auto-draw the weapon (native /bm); while sheathed the animation no-ops.
            // Mirror the peer-side draw: flag + base-evict (34) + class-resolved draw flourish.
            if (entry.DrawsWeapon && !character->Timeline.IsWeaponDrawn)
            {
                character->Timeline.IsWeaponDrawn = true;
                character->Timeline.TimelineSequencer.PlayTimeline(34);
                character->Timeline.TimelineSequencer.PlayTimeline(LocomotionData.WeaponDraw);
            }

            var conditionMode = (CharacterModes)entry.EmoteMode.Value.ConditionMode;
            if (conditionMode != 0)
            {
                // Persistent emote → SetMode sustains the loop + drives mode-based sync + lets the game cancel
                // on movement. (Proven for forced-loop → forced-loop.)
                character->Timeline.BaseOverride = 0;
                character->SetMode(conditionMode, (byte)entry.EmoteMode.RowId);
                character->Timeline.IsWeaponDrawn = entry.DrawsWeapon;
                character->Timeline.TimelineSequencer.PlayTimeline(introTl > 0 ? introTl : loopTl);
            }
            else
            {
                // One-shot - from idle OR interrupting a loop (the breaker above already returned us to a
                // clean Normal state, so it's the same case either way).
                //
                // v0.7.398 - POSTURE-AWARE SLOT SELECTION.
                // This branch used to play ActionTimeline[0] unconditionally: the STANDING clip. For an
                // emote with a stock seated form that is simply wrong, and it is why `/hms emote 239`
                // (Drink Tea) stood the character up - 239 ships 8058 `sp39` standing in slot 0 and 8064
                // `u_sp39` seated in slots 2/3/4, and only slot 0 was ever read.
                //
                // Why this branch and not the agent: the agent refuses emotes the character has not
                // unlocked, which is exactly the RP case HMS exists to serve. So the bypass has to do the
                // posture selection itself - the agent is not available to do it for us.
                //
                //   ModeParam is the EmoteMode row: 1 = Sit on Ground -> slot 2 (j_)
                //                                   2 = Sit (chair)   -> slot 3 (s_)
                //   Mounted                                           -> slot 4 (u_)
                // Slot 4 is the general upper-body fallback, so an emote carrying only that still resolves.
                ushort postureTl = 0;
                if (inPosture || character->Mode == CharacterModes.Mounted)
                {
                    int slot = character->Mode == CharacterModes.Mounted ? 4
                             : character->ModeParam == 1 ? 2
                             : character->ModeParam == 2 ? 3
                             : 4;
                    postureTl = (ushort)entry.ActionTimeline[slot].RowId;
                    if (postureTl == 0) postureTl = (ushort)entry.ActionTimeline[4].RowId;
                    if (postureTl == loopTl) postureTl = 0;   // no distinct variant - nothing gained
                }

                if (postureTl != 0)
                {
                    // The seated/mounted variants are authored to COMPOSE over the held pose, so they go
                    // on the ACTION lane. PlayTimeline would land them in TimelineIds[0] and evict the
                    // pose - the same base-lane mistake that produced the cpose regression in the visor
                    // arc, and the same one standing the character up here.
                    //
                    // ⚠ TRADE-OFF, deliberate: LocalStateDetector recognises a one-shot by reading
                    // TimelineIds[0], which this path does not touch, so the seated form is LOCAL-ONLY.
                    // Before this change the emote synced - but synced the WRONG animation, having first
                    // stood the character up. Correct-and-unsynced beats wrong-and-synced for a pose the
                    // player is deliberately holding. Syncing it properly is the same epoch-carried
                    // emote-id wire change already scoped post-release for the compositing work; both
                    // land together.
                    character->Timeline.PlayActionTimeline(postureTl);
                    log.Debug("[HMSync] [EMOTEGATE] posture variant tl=" + postureTl +
                        " (base " + loopTl + ") mode=" + character->Mode + "/" + character->ModeParam);
                }
                else
                {
                    // PlayTimeline both plays the animation AND lands the id in
                    // TimelineSequencer.TimelineIds[0] - the exact field LocalStateDetector reads to
                    // recognise and broadcast a one-shot, so the peer gets it. (PlayActionTimeline(tl,34)
                    // plays the same animation on the ACTION lane, leaving TimelineIds[0] unchanged, so the
                    // detector never saw it and the peer missed the interrupt. The receiver only needs the
                    // action lane because IT doesn't clear the mode first; we do.)
                    character->Timeline.TimelineSequencer.PlayTimeline(loopTl);
                }
            }
        }
    }

    // 按 ID 或名称在数据表中找一行：数字按行号精确匹配；名称先精确匹配（忽略大小写），再退到包含匹配
    // （例如 "battle" → "Battle Stance"）。跳过 0 号行和超出 ushort 的行。label 为 "#ID" 或匹配到的名称。
    private static bool TryResolveRow<T>(IEnumerable<T> sheet, string q, Func<T, string> name, out T found, out string label)
        where T : struct, IExcelRow<T>
    {
        bool numeric = ushort.TryParse(q, out var parsed);
        foreach (var row in sheet)
        {
            if (row.RowId == 0 || row.RowId > ushort.MaxValue) continue;
            if (numeric ? row.RowId == parsed : string.Equals(name(row), q, StringComparison.OrdinalIgnoreCase))
            {
                found = row;
                label = numeric ? "#" + row.RowId : name(row);
                return true;
            }
        }
        if (!numeric)
        {
            foreach (var row in sheet)
            {
                if (row.RowId == 0 || row.RowId > ushort.MaxValue) continue;
                var nm = name(row);
                if (!string.IsNullOrEmpty(nm) && nm.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    found = row;
                    label = nm;
                    return true;
                }
            }
        }
        found = default;
        label = q;
        return false;
    }

    private static string NotFound(string q, string kind)
        => "[HMSync] 没有" + (ushort.TryParse(q, out _) ? " ID 为 " + q + " 的" + kind : "与“" + q + "”匹配的" + kind) + "。";
}

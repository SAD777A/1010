using System;
using Dalamud.Plugin.Services;
using HMSync.Services;

namespace HMSync.Features.SayPassthrough;

/// <summary>
/// 会话中的 /say 聊天放行：开会话时按游戏版本检查 opcode 是否仍有效并开启放行（未确认时保持关闭），
/// 聊天包结构漂移时自动关闭，以及在设置页手动确认或重新学习两个 /say opcode。
/// </summary>
public sealed class SayPassthroughController
{
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly HMSyncConfig config;
    private readonly PacketFilterService packetFilter;
    private readonly Func<string> gameVersion;
    private readonly Action<Action> runOnMainThread;

    private bool relearnGotOut, relearnGotIn;   // S328q: symmetric re-learn - track which direction's opcode has been captured

    public SayPassthroughController(IChatGui chat, IPluginLog log, HMSyncConfig config, PacketFilterService packetFilter,
        Func<string> gameVersion, Action<Action> runOnMainThread)
    {
        this.chat = chat;
        this.log = log;
        this.config = config;
        this.packetFilter = packetFilter;
        this.gameVersion = gameVersion;
        this.runOnMainThread = runOnMainThread;
    }

    /// <summary>S328p: 放行因漂移或游戏更新自动关闭，在设置页和会话条上提示。</summary>
    public bool DriftBanner { get; private set; }

    public void DismissDriftBanner() => DriftBanner = false;

    // S328p - say-passthrough pre-flight, run at every session start. Checks the game version against the stamp the
    // opcodes were confirmed on; if the game has patched since, the opcodes are UNVERIFIED → the passthrough stays
    // shut and the user is prompted to re-learn (fail-closed on patch). Otherwise loads the configured opcodes and
    // arms the passthrough. Wires the drift handler so a mid-session rotation (validator failures) also shuts it.
    public bool Prepare()
    {
        // Wire drift → shut + notify (idempotent; safe to set each start).
        packetFilter.OnDriftDetected = () => runOnMainThread(() =>
        {
            packetFilter.PassSayChat = false;
            packetFilter.PassSayChatOut = false;
            config.SayOpcodesVerified = false;
            config.Save();
            DriftBanner = true;
            chat.PrintError("[HMSync] /say 聊天放行已自动关闭：聊天数据包的结构不再像聊天，通常是游戏更新改了它。" +
                "重新学习之前，你的 /say 不会传给会话成员" +
                "（设置 → 聊天放行：opcode → 重新学习）。其他功能不受影响。");
        });

        string version = gameVersion();
        // F1: only run the patch-detection when we could actually READ the live version. An empty read (CS not ready /
        // exception) is NOT evidence of a patch - comparing "" against a real stamp would falsely trip the drift branch
        // and shut a perfectly-good passthrough. Skip the check and leave the current verified state untouched.
        if (string.IsNullOrEmpty(version))
        {
            log.Warning("[HMSync] /say passthrough: could not read the live game version; skipping patch-change check " +
                "and leaving the current opcode state as-is.");
        }
        // If the game has patched since these opcodes were confirmed, treat them as unverified until re-learned.
        else if (!string.IsNullOrEmpty(config.SayOpcodesGameVersion) && config.SayOpcodesGameVersion != version && config.SayOpcodesVerified)
        {
            config.SayOpcodesVerified = false;
            config.Save();
            DriftBanner = true;
            chat.PrintError("[HMSync] /say opcode 上次确认后游戏已更新（" + config.SayOpcodesGameVersion +
                " → " + version + "）。重新学习之前 /say 聊天放行保持关闭（设置 → 聊天放行：opcode → 重新学习），" +
                "以免误放行错误的数据包。其他功能正常。");
        }

        if (!config.SayOpcodesVerified)
        {
            packetFilter.PassSayChat = false;
            packetFilter.PassSayChatOut = false;
            // F4: say WHY it's shut so the closed state is diagnosable from the log, not silent.
            log.Information("[HMSync] /say passthrough stays off: opcodes are not verified for this game version. " +
                "Re-learn them (Config tab → Say opcodes → Re-learn) to enable it.");
            return false;   // stay shut until re-learned
        }

        // v0.7.462 (P2): belt-and-suspenders - never arm with an EMPTY version stamp. A stamp is only written
        // by Re-learn (which captures live opcodes for the running version). Empty means "never learned on any
        // known version", so even if Verified somehow reads true, the opcodes aren't trustworthy for THIS game
        // version. Fail closed. (The default is now unverified, so this is a second guard, not the primary one.)
        if (string.IsNullOrEmpty(config.SayOpcodesGameVersion))
        {
            packetFilter.PassSayChat = false;
            packetFilter.PassSayChatOut = false;
            config.SayOpcodesVerified = false;
            config.Save();
            // F4: this branch means Verified read true but there's no version stamp - the opcodes were never captured
            // for any known version. Log it (rare, but otherwise invisible) instead of shutting silently.
            log.Warning("[HMSync] /say passthrough stays off: opcodes were marked verified but carry no game-version " +
                "stamp, so they can't be trusted for this version. Re-learn them to enable it.");
            return false;
        }

        packetFilter.ConfigureSayOpcodes(config.SayOutboundOpcode, config.SayInboundOpcode);
        packetFilter.PassSayChat = true;
        packetFilter.PassSayChatOut = true;
        return true;
    }

    /// <summary>设置页的“确认”：把当前填写的 opcode 标记为适用于当前游戏版本，会话中立刻重新开启放行。</summary>
    public void VerifyManually()
    {
        MarkVerified(gameVersion());
        chat.Print("[HMSync] 已将 /say opcode 标记为适用于游戏版本 " + config.SayOpcodesGameVersion +
            (packetFilter.IsActive ? "，聊天放行已重新开启。" : "，聊天放行将在下次会话开启。"));
    }

    // 设置页的“重新学习”：用生成的标记文本自动捕获两个 /say opcode，捕获齐后自动确认。
    // Symmetric re-learn: BOTH opcodes can rotate on a patch, and they're found on different hooks by
    // different observers. Outbound (your submission) is captured when YOU say the marker. Inbound (delivery)
    // is captured when a CO-LOCATED partner says the marker - your own say is local echo, never inbound.
    public void StartRelearn()
    {
        var marker = "HMSRELEARN" + Environment.TickCount % 10000;
        relearnGotOut = false;
        relearnGotIn = false;

        packetFilter.RelearnArmed = true;
        // Outbound capture (you say the marker):
        packetFilter.SayFinderTextOut = marker;
        packetFilter.OnSayOutOpcodeFound = found => runOnMainThread(() =>
        {
            config.SayOutboundOpcode = found;
            config.Save();
            relearnGotOut = true;
            chat.Print("[HMSync] 重新学习：已捕获发送 /say opcode = " + found + " (0x" + found.ToString("X3") + ")。");
            RelearnMaybeFinish();
        });
        // Inbound capture (a co-located partner says the marker):
        packetFilter.SayFinderText = marker;
        packetFilter.OnSayOpcodeFound = found => runOnMainThread(() =>
        {
            config.SayInboundOpcode = found;
            config.Save();
            relearnGotIn = true;
            chat.Print("[HMSync] 重新学习：已捕获接收 /say opcode = " + found + " (0x" + found.ToString("X3") + ")。");
            RelearnMaybeFinish();
        });

        packetFilter.EnableCaptureOnly();
        chat.Print("[HMSync] 重新学习已就绪（需在会话外进行）：");
        chat.Print("[HMSync]   1. 你自己原样 /say：" + marker + "   → 捕获发送 opcode");
        chat.Print("[HMSync]   2. 站在同一位置的好友 /say 同一句 → 捕获接收 opcode（/em 使用同一个 opcode）");
        chat.Print("[HMSync] （接收必须由别人发：你自己的 /say 只是本地回显，不会从服务器收到。）两者捕获后自动确认。");
    }

    // S328q - called after each re-learn capture. When BOTH opcodes are captured, verify + re-arm the passthrough.
    // If only one is in so far, report what's still needed (the two captures may arrive seconds apart, or the inbound
    // may need a partner).
    private void RelearnMaybeFinish()
    {
        if (relearnGotOut && relearnGotIn)
        {
            // F2: don't stamp/verify against an empty version. The live version can read "" (CS not ready), and a
            // verified state with a blank stamp is exactly what Prepare's empty-stamp guard fails closed on next
            // start. Keep the captured opcodes but refuse to verify; ask the user to retry so we stamp a real version.
            // The re-learn stays armed so a moment later (CS ready) it can complete.
            string learnedVersion = gameVersion();
            if (string.IsNullOrEmpty(learnedVersion))
            {
                log.Warning("[HMSync] Re-learn captured both opcodes but the live game version could not be read; " +
                    "not verifying to avoid an empty stamp.");
                chat.PrintError("[HMSync] 两个 /say opcode 都已捕获，但暂时读不到游戏版本，" +
                    "因此没有确认。请稍后再重新学习一次。");
                relearnGotOut = false;
                relearnGotIn = false;
                return;
            }
            packetFilter.RelearnArmed = false;
            packetFilter.OnSayOpcodeFound = null;
            packetFilter.OnSayOutOpcodeFound = null;
            MarkVerified(learnedVersion);
            chat.Print("[HMSync] 重新学习完成：两个 opcode 已捕获，并确认适用于游戏版本 " + config.SayOpcodesGameVersion +
                "（发送 " + config.SayOutboundOpcode + "，接收 " + config.SayInboundOpcode + "）。/em 使用同一个接收 opcode。");
        }
        else if (relearnGotOut)
        {
            chat.Print("[HMSync] 已捕获发送 opcode。还需要接收 opcode：请站在同一位置的好友 /say 同一个标记。");
        }
        else if (relearnGotIn)
        {
            chat.Print("[HMSync] 已捕获接收 opcode。还需要发送 opcode：请你自己 /say 这个标记。");
        }
    }

    // 记为已确认并盖上游戏版本，会话中立刻用新的 opcode 重新开启放行。
    private void MarkVerified(string version)
    {
        config.SayOpcodesVerified = true;
        config.SayOpcodesGameVersion = version;
        config.Save();
        DriftBanner = false;
        packetFilter.ConfigureSayOpcodes(config.SayOutboundOpcode, config.SayInboundOpcode);
        if (packetFilter.IsActive) { packetFilter.PassSayChat = true; packetFilter.PassSayChatOut = true; }
    }
}

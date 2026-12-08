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

// 设置页。
public partial class HMSyncUI
{
    private void DrawConfigTab()
    {
        var tabFlags = ImGuiTabItemFlags.None;
        if (focusConfigTab) { tabFlags = ImGuiTabItemFlags.SetSelected; focusConfigTab = false; }   // installer "Settings" jump
        if (!ImGui.BeginTabItem("设置", tabFlags)) return;
        BeginTabBody("##configbody");

        // 三个分段：常规（日常设置）、聊天放行（/say opcode）、开发者（调试模式、开发中继、数据包、调试命令）。
        // /say 放行被自动关闭时，「聊天放行」分段名前加一个圆点提示。
        bool drift = SayDriftBanner?.Invoke() ?? false;
        int seg = SegmentedBar("cfg", new[] { "常规", (drift ? "● " : "") + "聊天放行", "开发者" }, configSegment);
        if (seg >= 0) configSegment = seg;
        ImGui.Spacing();

        switch (configSegment)
        {
            case 0:
                DrawSayDriftBanner();   // 漂移横幅在常规页也显示，避免错过
                DrawConfigRelayPanel();
                DrawConfigAppearancePanel();
                DrawConfigFavoritesPanel();
                DrawConfigDtrPanel();
                DrawConfigModulesPanel();
                DrawConfigAboutPanel();
                break;
            case 1:
                DrawSayDriftBanner();
                DrawConfigSayOpcodePanel();
                break;
            default:
                DrawConfigDeveloperPanel();
                if (DebugMode?.Invoke() ?? false)
                {
                    int dseg = SegmentedBar("dev", new[] { "调试命令", "数据包检查器" }, devSegment);
                    if (dseg >= 0) devSegment = dseg;
                    ImGui.Spacing();
                    if (devSegment == 0) DrawConfigDebugCommandsPanel();
                    else DrawPacketsBody();
                }
                break;
        }

        EndTabBody();
        ImGui.EndTabItem();
    }

    private int configSegment;   // 0 = 常规，1 = 聊天放行，2 = 开发者
    private int devSegment;      // 开发者分段里：0 = 调试命令，1 = 数据包检查器
    private bool modulesPanelOpen;   // 常规 → 模块，默认收起

    // ── Relay service (v0.7.248 UX pass) ── Normal mode: one relay (Enceladeum), name + status on one line, a
    // key field, and the closed-beta note. The dropdown, localhost, and custom-service controls are DEBUG-ONLY
    // (nobody self-hosts this architecture for multibox) - they live in the Developer panel below.
    private void DrawConfigRelayPanel()
    {
        bool debugMode = DebugMode?.Invoke() ?? false;
        BeginPanel("中继");
        {
            var services = config.RelayServices;
            int sel = config.SelectedRelayService;
            if (sel < 0 || sel >= services.Count) sel = 0;
            var keyStat = RelayKeyStatusGet?.Invoke() ?? RelayKeyStatus.NoKey;

            // The status dot reflects the KEY-handshake result (green only once the relay actually upgrades us to a
            // WebSocket): grey = no key, green = accepted (HTTP 101), amber = the handshake failed - which is bad key
            // OR server down (indistinguishable over the Cloudflare tunnel, so we don't assert "invalid key"), red =
            // the configured URL couldn't be parsed to even try. Draws next to the relay name.
            void KeyStatusDot()
            {
                switch (keyStat)
                {
                    case RelayKeyStatus.Accepted: ImGui.TextColored(new Vector4(0.35f, 0.85f, 0.42f, 1f), "● 密钥有效"); break;
                    case RelayKeyStatus.Invalid:
                        ImGui.TextColored(new Vector4(0.90f, 0.68f, 0.30f, 1f), "● 无法连接");
                        if (ImGui.IsItemHovered()) ImGui.SetTooltip("请检查密钥，或者服务器可能已离线。");
                        break;
                    case RelayKeyStatus.Unreachable: ImGui.TextColored(new Vector4(0.85f, 0.42f, 0.42f, 1f), "● 无法访问"); break;
                    case RelayKeyStatus.Checking: ImGui.TextDisabled("○ 检测中…"); break;
                    default: ImGui.TextDisabled("○ 无密钥"); break;
                }
            }

            if (debugMode)
            {
                // Full picker (debug): choose among Enceladeum / Local / custom.
                string preview = services.Count > 0 ? services[sel].Name : "(none)";
                ImGui.SetNextItemWidth(-PanelPad);
                if (ImGui.BeginCombo("##relaysvc", preview))
                {
                    for (int i = 0; i < services.Count; i++)
                    {
                        bool isSel = i == sel;
                        if (ImGui.Selectable(services[i].Name + (services[i].BuiltIn ? "" : "  （自定义）"), isSel))
                        { config.SelectedRelayService = i; config.SyncSelectedRelayUrl(); config.Save(); relayKeyLocked = false; }
                        if (isSel) ImGui.SetItemDefaultFocus();
                    }
                    ImGui.EndCombo();
                }
                KeyStatusDot();
            }
            else
            {
                // Normal: the Enceladeum name + key status on one line.
                ImGui.AlignTextToFramePadding();
                ImGui.TextUnformatted("Enceladeum");
                ImGui.SameLine(0f, 10f);
                KeyStatusDot();
            }

            // Key field + confirm button. Paste the key, hit the confirm arrow → the field locks (non-editable) and
            // the key is probed against /health?k=<key> to light the status. Editing again (unlock) re-opens it.
            if (sel >= 0 && sel < services.Count)
            {
                var svc = services[sel];
                // NB-5: on the first draw after a client restart, relayKeyLocked is a fresh runtime bool (false), so a
                // saved-and-validated key showed as editable again. Derive the lock once from the saved key: if a key is
                // already stored, start locked (confirmed). Manual edit/confirm/service-switch drive it thereafter.
                if (!relayKeyLockInit)
                {
                    relayKeyLocked = !string.IsNullOrWhiteSpace(svc.Key);
                    relayKeyLockInit = true;
                }
                string keyEdit = svc.Key ?? "";
                float btnW = 30f;
                ImGui.SetNextItemWidth(-(PanelPad + btnW + 6f));
                ImGui.BeginDisabled(relayKeyLocked);
                if (ImGui.InputTextWithHint("##svckey", "粘贴你的密钥", ref keyEdit, 256))
                { svc.Key = keyEdit.Trim(); config.SyncSelectedRelayUrl(); config.Save(); }
                ImGui.EndDisabled();
                ImGui.SameLine(0f, 6f);
                if (relayKeyLocked)
                {
                    // Locked → show an edit (unlock) button to re-open the field.
                    if (ImGuiComponents.IconButton("##keyedit", FontAwesomeIcon.Pen)) { relayKeyLocked = false; ResetRelayKeyEdit?.Invoke(); }
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("编辑密钥");
                }
                else
                {
                    // Unlocked → confirm (link) button: lock the field + probe the key.
                    bool canConfirm = !string.IsNullOrWhiteSpace(svc.Key);
                    ImGui.BeginDisabled(!canConfirm);
                    if (ImGuiComponents.IconButton("##keyconfirm", FontAwesomeIcon.Link)) { relayKeyLocked = true; ConfirmRelayKey?.Invoke(); }
                    ImGui.EndDisabled();
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip("确认密钥并向中继校验");
                }
            }

            // v0.7.338 (#5): muted effective-connection line - the RESOLVED endpoint actually in use, so there's no
            // confusion about which relay you're on (the friend was silently on localhost). Parse the composed
            // RelayUrl; show the host, and call out localhost distinctly (dev-only, won't reach the beta relay).
            {
                string eff = config.RelayUrl ?? "";
                string host = eff;
                try { var u = new System.Uri(eff); host = u.Host + (u.IsDefaultPort || u.Port <= 0 ? "" : ":" + u.Port); } catch { }
                bool isLocal = host.Contains("localhost") || host.Contains("127.0.0.1");
                ImGui.Spacing();
                ImGui.TextDisabled("连接：");
                ImGui.SameLine();
                if (isLocal)
                    ImGui.TextColored(new Vector4(0.85f, 0.68f, 0.30f, 1f), host + "（本地开发，不是中继）");
                else
                    ImGui.TextColored(new Vector4(0.50f, 0.55f, 0.62f, 1f), host);
            }

            // Closed-beta note.
            ImGui.Spacing();
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + panelWidth - PanelPad * 2f);
            ImGui.TextColored(new Vector4(0.62f, 0.66f, 0.74f, 1f),
                "HMS 目前处于封闭测试。有密钥请粘贴到上方，没有也可以先用单人会话探索地图！");
            ImGui.PopTextWrapPos();
        }
        EndPanel();
    }

    // Drift/patch banner - shown prominently if the say passthrough auto-shut. A rounded box sized to its
    // content (mirrors BeginPanel/EndPanel, with a red wash). Was a fixed-height BeginChild that clipped its
    // text and grew a scrollbar; now the content flows naturally and the fill+border are drawn on a lower
    // draw-list channel so the wash sits BEHIND the immediate-mode text (whose height isn't known up front).
    private void DrawSayDriftBanner()
    {
        if (SayDriftBanner?.Invoke() ?? false)
        {
            var dl = ImGui.GetWindowDrawList();
            dl.ChannelsSplit(2);
            dl.ChannelsSetCurrent(1);                                            // content on the top channel
            var bStart = ImGui.GetCursorScreenPos();
            float bWidth = ImGui.GetContentRegionAvail().X;
            ImGui.Dummy(new Vector2(0f, 3f + ImGui.GetStyle().ItemSpacing.Y));    // top inner padding (mirrors BeginPanel)
            ImGui.Indent(PanelPad);
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + bWidth - PanelPad * 2f);
            ImGui.TextColored(new Vector4(1f, 0.6f, 0.4f, 1f), "⚠ /say 放行已关闭");
            ImGui.TextColored(new Vector4(0.85f, 0.86f, 0.90f, 1f), "聊天 opcode 不再像聊天数据，通常是游戏更新改了它。在下方重新学习即可恢复会话成员间的 /say，其他功能不受影响。");
            ImGui.PopTextWrapPos();
            ImGui.Spacing();
            if (ImGui.Button("忽略")) DismissSayDriftBanner?.Invoke();
            ImGui.Unindent(PanelPad);
            ImGui.Dummy(new Vector2(0f, 3f));                                     // bottom inner padding
            var bEnd = ImGui.GetCursorScreenPos();
            dl.ChannelsSetCurrent(0);                                            // background + border on the bottom channel
            var bMax = new Vector2(bStart.X + bWidth, bEnd.Y);
            dl.AddRectFilled(bStart, bMax, ImGui.GetColorU32(new Vector4(0.35f, 0.12f, 0.12f, 0.5f)), 6f);
            dl.AddRect(bStart, bMax, ImGui.GetColorU32(new Vector4(0.55f, 0.28f, 0.28f, 0.85f)), 6f);
            dl.ChannelsMerge();
            ImGui.Spacing();
        }
    }

    // ── Accent colour ── the action-button & active-toggle colour. Neutral (grey) and Danger (warm-red) stay
    // fixed; hover and text-on-accent are derived, so any accent you pick stays legible.
    private void DrawConfigAppearancePanel()
    {
        BeginPanel("外观");
        {
            bool velvetOn = config.UseVelvetRoseTheme;
            if (ImGui.Checkbox("启用「柔雾玫瑰」黑粉皮肤", ref velvetOn))
            {
                config.UseVelvetRoseTheme = velvetOn;
                config.Save();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("暗莓黑底 + 柔雾玫瑰粉强调，作用于主窗口和全部独立小窗口；关闭后恢复 Dalamud 原版配色。");
            ImGui.Spacing();

            ImGui.TextDisabled("强调色");
            var acc = config.AccentColor is { Length: >= 4 } a0 ? a0 : HMSyncConfig.VelvetRoseAccent;
            var accV = new Vector4(acc[0], acc[1], acc[2], 1f);

            void PresetAccent(Vector4 c)
            {
                // Ring the currently-selected swatch (mockup style).
                bool isSel = Math.Abs(c.X - accV.X) < 0.01f && Math.Abs(c.Y - accV.Y) < 0.01f && Math.Abs(c.Z - accV.Z) < 0.01f;
                var p0 = ImGui.GetCursorScreenPos();
                if (ImGui.ColorButton("##pa" + c.X.ToString("F2") + c.Y.ToString("F2"), c, ImGuiColorEditFlags.NoTooltip, new Vector2(26, 26)))
                { config.AccentColor = new[] { c.X, c.Y, c.Z, 1f }; config.Save(); AccentChanged?.Invoke(); }
                if (isSel)
                    ImGui.GetWindowDrawList().AddRect(new Vector2(p0.X - 2, p0.Y - 2), new Vector2(p0.X + 28, p0.Y + 28),
                        ImGui.GetColorU32(new Vector4(0.95f, 0.95f, 0.98f, 1f)), 4f);
                ImGui.SameLine(0f, 8f);
            }
            var rose = HMSyncConfig.VelvetRoseAccent;
            var gold = HMSyncConfig.ClassicGoldAccent;
            PresetAccent(new Vector4(rose[0], rose[1], rose[2], 1f));   // 柔雾玫瑰粉 #F080A8（默认）
            PresetAccent(new Vector4(gold[0], gold[1], gold[2], 1f));   // 原版金
            PresetAccent(new Vector4(0.55f, 0.48f, 0.85f, 1f));   // violet
            PresetAccent(new Vector4(0.32f, 0.60f, 0.86f, 1f));   // azure
            PresetAccent(new Vector4(0.30f, 0.72f, 0.58f, 1f));   // emerald
            // Free picker kept, sized to match the preset swatches (26px).
            ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(0f, 0f));
            var customV = accV;
            if (ImGui.ColorButton("##accentcustom", customV, ImGuiColorEditFlags.NoTooltip | ImGuiColorEditFlags.NoAlpha, new Vector2(26, 26)))
                ImGui.OpenPopup("##accentpick");
            ImGui.PopStyleVar();
            if (ImGui.BeginPopup("##accentpick"))
            {
                if (ImGui.ColorPicker4("##accentpicker", ref accV, ImGuiColorEditFlags.NoAlpha))
                { config.AccentColor = new[] { accV.X, accV.Y, accV.Z, 1f }; config.Save(); AccentChanged?.Invoke(); }
                ImGui.EndPopup();
            }
            ImGui.SameLine(); ImGui.AlignTextToFramePadding(); ImGui.TextDisabled("自定义");
        }
        EndPanel();
    }

    // ── 拍照收藏夹 ── 打开方式与一键载入的行为。
    private void DrawConfigFavoritesPanel()
    {
        BeginPanel("收藏夹");
        {
            bool favDefault = config.DefaultToFavoritesTab;
            if (ImGui.Checkbox("打开主窗口默认进入「地图 → ★ 收藏夹」", ref favDefault))
            { config.DefaultToFavoritesTab = favDefault; config.Save(); }
            bool favSolo = config.FavoriteAutoStartSolo;
            if (ImGui.Checkbox("加载收藏时自动开启单人会话", ref favSolo))
            { config.FavoriteAutoStartSolo = favSolo; config.Save(); }
            bool favApply = config.FavoriteAutoApplySceneState;
            if (ImGui.Checkbox("加载收藏后自动还原机位、天气、时间与机关", ref favApply))
            { config.FavoriteAutoApplySceneState = favApply; config.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("关闭后加载收藏只切换场景，不改机位、天气、时间、氛围与机关。");
        }
        EndPanel();
    }

    // ── Server info bar ── b225: optional weather readout in the DTR bar (Dalamud's server-info strip), like the
    // Weatherman plugin. Off by default. Flipping it calls ReloadWeatherDtr so the entry appears/disappears at once.
    private void DrawConfigDtrPanel()
    {
        BeginPanel("服务器信息栏");
        {
            bool wxDtr = config.ShowWeatherDtr;
            if (ImGui.Checkbox("显示天气", ref wxDtr))
            {
                config.ShowWeatherDtr = wxDtr;
                config.Save();
                ReloadWeatherDtr?.Invoke();
            }
            ImGui.SameLine(); ImGui.TextDisabled("在服务器信息栏显示当前天气");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("在 Dalamud 服务器信息栏（右上角）显示当前天气，点击可弹出天气预设。");

            // b240: matching music readout - the current track name in the DTR bar; click it to open the BGM picker.
            bool trkDtr = config.ShowTrackDtr;
            if (ImGui.Checkbox("显示音乐", ref trkDtr))
            {
                config.ShowTrackDtr = trkDtr;
                config.Save();
                ReloadTrackDtr?.Invoke();
            }
            ImGui.SameLine(); ImGui.TextDisabled("在服务器信息栏显示当前曲目");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("在 Dalamud 服务器信息栏（右上角）显示当前音乐，点击可打开音乐选择器。");
        }
        EndPanel();
    }

    // ── Modules ── display-only availability. Installed modules are CLICKABLE: the name opens that plugin's own
    // window via Dalamud's IExposedPlugin.OpenMainUi, so there's no need to type its command.
    private void DrawConfigModulesPanel()
    {
        // Moniker - HMS integrates with it for real, so prefer its own IPC-backed availability flag; fall back to
        // plugin presence if the delegate isn't wired.
        bool mk = MonikerAvailable?.Invoke() ?? ModulePresent?.Invoke("Moniker") ?? false;
        bool hdm = HdmAvailable?.Invoke() ?? ModulePresent?.Invoke("HDM") ?? false;
        string summary = "Moniker " + (mk ? "已安装" : "未安装") + " · HDM " + (hdm ? "已安装" : "未安装");
        if (!PanelHeader("modules", "模块", ref modulesPanelOpen, summary)) { ImGui.Spacing(); return; }
        BeginPanelBody();
        {
            DrawModuleRow("Moniker", "Moniker", mk, "在会话中同步自定义角色名。");

            // b195: nameplate sync in the LOBBY (out of a loaded map). Inside a map, Moniker names already ride
            // the session sync; this extends it to peers gathered in the lobby before anyone loads a map. ON by default
            // (b198) so it matches in-session behaviour; user can untick.
            ImGui.Indent(18f);
            if (!mk) ImGui.BeginDisabled();
            bool lobbyNames = config.SyncLobbyNameplates;
            if (ImGui.Checkbox("在大厅同步名牌", ref lobbyNames))
            {
                config.SyncLobbyNameplates = lobbyNames;
                config.Save();
            }
            if (!mk) ImGui.EndDisabled();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("在大厅集合、尚未加载地图时，互相显示 Moniker 自定义名称。需要 Moniker 插件。");

            // b200: also replace the name shown in CHAT (not just the nameplate). Chat lines carry the real character
            // name; this restamps shown say/yell/shout AND /em emotes with the synced Moniker name so chat matches the plate.
            if (!mk) ImGui.BeginDisabled();
            bool chatNames = config.ReplaceChatNames;
            if (ImGui.Checkbox("聊天中使用自定义名称", ref chatNames))
            {
                config.ReplaceChatNames = chatNames;
                config.Save();
            }
            if (!mk) ImGui.EndDisabled();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("除了名牌，也在聊天记录（说话 / 呼喊 / 喊话和 /em 情感动作）中显示 Moniker 名称，对你和会话成员都生效。需要 Moniker 插件。");

            // b209: per-channel-group granularity — untick a bucket to exclude those channels from the restamp (e.g.
            // keep the disguise name in IC party/CWLS but show your real name in OOC /say). All gated under the master
            // toggle above; disabled when Moniker is absent OR the master is off.
            ImGui.Indent(18f);
            bool subDisabled = !mk || !chatNames;
            if (subDisabled) ImGui.BeginDisabled();
            bool rSay = config.RestampMapAudibles;
            if (ImGui.Checkbox("地图聊天（说话 / 呼喊 / 喊话 / 情感动作）", ref rSay)) { config.RestampMapAudibles = rSay; config.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("在附近频道（/say、/yell、/shout）和 /em 情感动作中替换为自定义名称。如果你用 /say 聊场外话题，请关闭。");
            bool rParty = config.RestampParty;
            if (ImGui.Checkbox("小队", ref rParty)) { config.RestampParty = rParty; config.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("在小队和跨服小队聊天中替换为自定义名称。");
            bool rCwls = config.RestampCwls;
            if (ImGui.Checkbox("跨服通讯贝", ref rCwls)) { config.RestampCwls = rCwls; config.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("在 8 个跨服通讯贝中替换为自定义名称。");
            bool rOther = config.RestampOther;
            if (ImGui.Checkbox("其他频道", ref rOther)) { config.RestampOther = rOther; config.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("在部队、团队、通讯贝 1-8、新人频道和 PVP 战队中替换为自定义名称。");
            if (subDisabled) ImGui.EndDisabled();
            ImGui.Unindent(18f);
            ImGui.Unindent(18f);

            // HDM (mob disguise) - HMS integrates with it via IPC (the disguise-sync bridge), so prefer its own
            // handshake-backed availability flag, falling back to plugin presence. Supersedes the old "Outfits" row
            // (HOutfits had only limited NPC support; HDM is the full appearance + spawnable-NPC module now).
            ImGui.Spacing();
            DrawModuleRow("HDM", "HDM", hdm, "应用外观，生成并管理 NPC。");

            // World Editor - placeholder for a not-yet-released module. Grey dot, "coming soon" tagline.
            ImGui.Spacing();
            ImGui.TextColored(new Vector4(0.5f, 0.5f, 0.5f, 1f), "●"); ImGui.SameLine(0, 6);
            ImGui.TextUnformatted("世界编辑器");
            ImGui.SameLine();
            ImGui.TextDisabled("  未安装");
            ImGui.Indent(18f);
            ImGui.TextDisabled("在会话中编辑、导出和加载游戏地图（即将推出）。");
            ImGui.Unindent(18f);
        }
        EndPanel();
    }

    // ── Developer ── debug toggle + the advanced relay controls (localhost, custom services) that don't belong in
    // front of a normal user. Renamed from "General" (a one-item false category).
    private void DrawConfigDeveloperPanel()
    {
        BeginPanel("开发者");
        {
            bool dbg = DebugMode?.Invoke() ?? false;
            if (ImGui.Checkbox("调试模式", ref dbg)) SetDebugMode?.Invoke(dbg);
            ImGui.SameLine(); ImGui.TextDisabled("详细日志、数据包查看、开发中继");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("在本分段显示调试命令和数据包检查器，以及下方的本地 / 自定义中继设置。");

            if (dbg)
            {
                var services = config.RelayServices;
                int sel = config.SelectedRelayService;
                if (sel < 0 || sel >= services.Count) sel = 0;

                ImGui.Spacing();
                ImGui.TextDisabled("中继服务（高级）");
                // Show the selected service's base URL (editable) - for localhost / custom endpoints.
                if (sel >= 0 && sel < services.Count)
                {
                    string urlEdit = services[sel].Url ?? "";
                    ImGui.SetNextItemWidth(-PanelPad);
                    if (ImGui.InputTextWithHint("##svcurledit", "wss://relay.example.com/", ref urlEdit, 256))
                    { services[sel].Url = urlEdit; config.SyncSelectedRelayUrl(); config.Save(); }
                }
                // Add a custom service.
                if (ImGui.TreeNode("添加自定义服务"))
                {
                    ImGui.SetNextItemWidth(-PanelPad);
                    ImGui.InputTextWithHint("##newsvcurl", "wss://relay.example.com/", ref customServiceUrl, 256);
                    ImGui.SetNextItemWidth(-PanelPad);
                    ImGui.InputTextWithHint("##newsvcname", "服务名称", ref customServiceName, 64);
                    bool canAdd = !string.IsNullOrWhiteSpace(customServiceUrl) && !string.IsNullOrWhiteSpace(customServiceName);
                    if (!canAdd) ImGui.BeginDisabled();
                    if (PrimaryButton("添加服务", new Vector2(140f, 0f)))
                    {
                        config.RelayServices.Add(new RelayService { Name = customServiceName.Trim(), Url = customServiceUrl.Trim(), BuiltIn = false });
                        config.SelectedRelayService = config.RelayServices.Count - 1;
                        config.SyncSelectedRelayUrl(); config.Save();
                        customServiceUrl = ""; customServiceName = "";
                    }
                    if (!canAdd) ImGui.EndDisabled();
                    if (sel >= 0 && sel < services.Count && !services[sel].BuiltIn)
                    {
                        ImGui.SameLine();
                        if (ImGui.Button("删除选中", new Vector2(140f, 0f)))
                        { services.RemoveAt(sel); config.SelectedRelayService = 0; config.SyncSelectedRelayUrl(); config.Save(); }
                    }
                    ImGui.TreePop();
                }
            }
        }
        EndPanel();
    }

    // ── Say passthrough - opcodes ──
    private void DrawConfigSayOpcodePanel()
    {
        BeginPanel("聊天放行：opcode");
        {
            var st = SayOpcodeState?.Invoke() ?? (300u, 912u, true, "");
            if (!opcodeFieldsInit) { opcodeInOut = st.Item1; opcodeInIn = st.Item2; opcodeFieldsInit = true; }

            // Header row: advisory note + verified/unverified pill (inline, no right-align math).
            ImGui.TextDisabled("高级 · 仅在 /say 同步失效时修改");
            ImGui.SameLine();
            {
                var pill = st.Item3 ? new Vector4(0.30f, 0.72f, 0.58f, 1f) : new Vector4(1f, 0.6f, 0.35f, 1f);
                string pillText = st.Item3 ? "verified" : "unverified";
                var p0 = ImGui.GetCursorScreenPos();
                var tsz = ImGui.CalcTextSize(pillText);
                ImGui.GetWindowDrawList().AddRect(new Vector2(p0.X - 1f, p0.Y - 1f),
                    new Vector2(p0.X + tsz.X + 12f, p0.Y + tsz.Y + 3f),
                    ImGui.GetColorU32(new Vector4(pill.X, pill.Y, pill.Z, 0.8f)), 8f);
                ImGui.Dummy(new Vector2(6f, 0f)); ImGui.SameLine(0f, 0f);
                ImGui.TextColored(pill, pillText);
                ImGui.SameLine(0f, 8f); ImGui.Dummy(new Vector2(1f, 0f));
            }

            ImGui.TextWrapped("这些 opcode 让会话成员能互相听到 /say、/yell 和 /shout。游戏更新可能改变它们，那时聊天放行会自动关闭，需要在这里重新学习。");
            ImGui.Spacing();

            // CURRENT - aligned rows (label | value | hex | purpose).
            ImGui.TextDisabled("当前");
            void OpRow(string label, uint val, string purpose)
            {
                float c0 = ImGui.GetCursorPosX();
                ImGui.TextUnformatted(label);
                ImGui.SameLine(); ImGui.SetCursorPosX(c0 + 90f);
                ImGui.TextColored(Lighten(Accent(), 1.05f), val.ToString());
                ImGui.SameLine(); ImGui.SetCursorPosX(c0 + 140f);
                ImGui.TextDisabled("(0x" + val.ToString("X3") + ")");
                ImGui.SameLine(); ImGui.SetCursorPosX(c0 + 200f);
                ImGui.TextDisabled(purpose);
            }
            OpRow("发送", st.Item1, "发送你的 /say");
            OpRow("接收", st.Item2, "接收他人的 /say");
            if (!string.IsNullOrEmpty(st.Item4)) ImGui.TextDisabled("已在游戏版本确认：" + st.Item4);

            ImGui.Spacing();

            // Recovery block. When BROKEN (unverified), show the full plain-language two-person procedure as visible
            // body text (not a tooltip) - auto-capture is the ONLY recovery path (there's no community chat-opcode list),
            // and it strictly needs a second person, so that requirement is stated up front, not buried.
            if (!st.Item3)
            {
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + panelWidth - PanelPad * 2f);
                ImGui.TextColored(new Vector4(1f, 0.6f, 0.35f, 1f), "/say 同步已关闭：游戏更新改变了聊天 opcode。");
                ImGui.TextColored(new Vector4(0.80f, 0.82f, 0.88f, 1f), "重新学习需要一位和你站在同一位置的好友。游戏不会把你自己的 /say 发回给你，所以“接收” opcode 无法单人捕获。");
                ImGui.PopTextWrapPos();
                ImGui.Spacing();
                ImGui.TextDisabled("1.  你们俩都不在任何会话中（过滤器关闭）。");
                ImGui.TextDisabled("2.  点“重新学习”，会显示一条 /say 标记。");
                ImGui.TextDisabled("3.  你输入这条标记，好友也输入同样的内容。");
                ImGui.TextDisabled("4.  插件会自动捕获并校验。");
                ImGui.Spacing();
                if (PrimaryButton("重新学习", new Vector2(120f, 0f))) RelearnSayOpcodes?.Invoke();
            }
            else
            {
                // Working - compact, but the procedure is VISIBLE (short line beside/above the button), not tooltip-only,
                // so the button isn't a lone wide control with hidden meaning.
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + panelWidth - PanelPad * 2f);
                ImGui.TextDisabled("版本更新导致同步失效时重新学习：你和站在同一位置的好友各 /say 一次显示的标记（你捕获发送，对方捕获接收）。");
                ImGui.PopTextWrapPos();
                ImGui.Spacing();
                if (PrimaryButton("重新学习", new Vector2(120f, 0f))) RelearnSayOpcodes?.Invoke();
            }

            ImGui.Spacing();
            if (ImGui.TreeNode("手动输入 opcode"))
            {
                ImGui.TextDisabled("适合已经知道当前 opcode 的高级用户。");
                int oOut = (int)opcodeInOut, oIn = (int)opcodeInIn;
                ImGui.SetNextItemWidth(120);
                if (ImGui.InputInt("发送##op", ref oOut)) opcodeInOut = (uint)Math.Max(0, oOut);
                ImGui.SetNextItemWidth(120);
                if (ImGui.InputInt("接收##op", ref oIn)) opcodeInIn = (uint)Math.Max(0, oIn);
                if (PrimaryButton("应用并校验", new Vector2(140f, 0f)))
                {
                    SetSayOpcodes?.Invoke(opcodeInOut, opcodeInIn);
                    VerifySayOpcodes?.Invoke();
                }
                ImGui.SameLine();
                if (ImGui.Button("校验当前", new Vector2(140f, 0f)))
                    VerifySayOpcodes?.Invoke();
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("将当前 opcode 标记为本游戏版本可用，并重新开启聊天放行。");
                ImGui.TreePop();
            }
        }
        EndPanel();
    }

    // v0.7.457: DEBUG COMMANDS REFERENCE - the full inventory, documented so they don't have to be
    // remembered (typed in chat; shown only when Debug mode is on). Placed LAST in Config, after the
    // opcode panel. Grouped by what they do; the log tags (in [BRACKETS]) are where their output lands.
    private void DrawConfigDebugCommandsPanel()
    {
        if (DebugMode?.Invoke() ?? false)
        {
            BeginPanel("调试命令");
            {
                ImGui.TextWrapped("完整命令列表，在聊天框输入即可。诊断输出写入 /xllog，带方括号标签。此面板只在调试模式显示，下方标签注明每条命令的实际条件：(debug) 需要调试模式；(out-of-session) 无需会话；(host) 需要房主权限；(testing) 仅测试版可用。无标签 = 需要处于会话中。");
                ImGui.Spacing();

                void CmdRow(string cmd, string desc)
                {
                    float c0 = ImGui.GetCursorPosX();
                    ImGui.TextColored(Lighten(Accent(), 1.05f), cmd);
                    ImGui.SameLine(); ImGui.SetCursorPosX(c0 + 190f);
                    // v0.7.460: wrap the description a PanelPad short of the panel's right edge so it doesn't
                    // brush the border (mirrors the left inset BeginPanel's Indent gives). panelWidth is the
                    // panel's content width captured by BeginPanel; c0 is the row's left, so the wrap x is the
                    // right inner margin in the same cursor space.
                    ImGui.PushTextWrapPos(c0 + panelWidth - PanelPad * 2f);
                    ImGui.TextDisabled(desc);
                    ImGui.PopTextWrapPos();
                }

                ImGui.TextDisabled("会话与生命周期");
                CmdRow("/hms start [code]", "开始 / 主持会话（无需会话）；不带房间码 = 新建房间");
                CmdRow("/hms starts", "开始单人会话（别名 startsolo）（无需会话）");
                CmdRow("/hms join <code>", "用房间码加入会话（无需会话）");
                CmdRow("/hms load <tt|name|stage>", "快速加载地图 / 过场（空闲时自动单人）（无需会话）");
                CmdRow("/hms reload", "重新加载当前地图");
                CmdRow("/hms leave", "离开会话（保持连接）");
                CmdRow("/hms stop", "彻底退出：还原所有调试改动并卸载");
                CmdRow("/hms status", "输出会话 / 连接状态（无需会话）");
                CmdRow("/hms maps", "打开 HMapSync 窗口的地图页（无需会话）");
                CmdRow("/hms memo", "记录当前地图的出生点");
                CmdRow("/hms spawn", "回到当前地图的出生点");
                CmdRow("/hms here", "输出当前位置和地图");

                ImGui.Spacing();
                ImGui.TextDisabled("房主控制");
                CmdRow("/hms mapweather <id>", "强制设置房间天气（广播并应用）（房主）");
                CmdRow("/hms maptime <H:M|off>", "锁定 / 设置艾欧泽亚时间（房主）");
                CmdRow("/hms mapbgm <id>", "设置房间音乐，0 = 无（房主）");
                CmdRow("/hms npc <on|off>", "移除所有事件 NPC（房主）");
                CmdRow("/hms qbubble <on|off>", "隐藏头顶任务气泡（房主）");
                CmdRow("/hms roompassword <pw>", "设置房间密码（房主）");
                CmdRow("/hms roomlock <on|off>", "锁定房间，禁止新成员加入（房主）");
                CmdRow("/hms transferhost <peer>", "把房主权限移交给成员（房主）");

                ImGui.Spacing();
                ImGui.TextDisabled("自身 / 外观");
                CmdRow("/hms emote <id>", "播放并同步情感动作（未解锁的需在会话中）（无需会话）");
                CmdRow("/hms minion <id>", "召唤并同步宠物（未解锁的需在会话中）（无需会话）");
                CmdRow("/hms accessory <id>", "装备并同步时尚配饰（无需会话）");
                CmdRow("/hms mount [id]", "骑乘坐骑；不带参数 = 最近使用或下坐骑，0 = 下坐骑");
                CmdRow("/hms visor", "切换面罩（无需会话）");
                CmdRow("/hms displayhead", "切换头部装备显示（无需会话）");
                CmdRow("/hms displayarms", "切换武器显示（无需会话）");

                ImGui.Spacing();
                ImGui.TextDisabled("移动");
                CmdRow("/hms fly", "切换飞行（需已加载地图 / 过场或调试模式）");
                CmdRow("/hms noclip", "切换穿墙（无视所有墙）");
                CmdRow("/hms carpet", "在无碰撞的表面行走（地毯）");
                CmdRow("/hms facecamdump", "导出面部镜头 / 头部追踪状态");

                ImGui.Spacing();
                ImGui.TextDisabled("诊断");
                CmdRow("/hms diag", "本地状态快照（调试）");
                CmdRow("/hms diagpeer", "各成员同步状态（调试）");
                CmdRow("/hms netdiag", "中继带宽（实时速率 + 重置）（调试）");
                CmdRow("/hms lanecensus", "通信通道字段映射 HOT/WARM/COLD/HOST（调试）");
                CmdRow("/hms locodiag", "接收端移动解析追踪（调试）");
                CmdRow("/hms gposediag", "GPose 状态诊断（调试）");
                CmdRow("/hms housingdiag", "房屋 / 家具管理器状态（调试）");
                CmdRow("/hms furndiag", "家具隐藏详情（调试）");
                CmdRow("/hms mapdiag", "地图探索：AgentMap + 区域标记位（调试）");
                CmdRow("/hms mounthud", "坐骑 HUD 挂接探测（骑乘时运行）");
                CmdRow("/hms pktcap", "数据包查看器捕获（无需会话）");
                CmdRow("/hms senddiag", "发送数据包观察，不拦截（无需会话）");
                CmdRow("/hms rosterdump", "只读导出生成 / 消失结构（无需会话）");
                CmdRow("/hms wiredump [n]", "捕获 N 个二进制通信帧，发送 / 接收（调试）");
                CmdRow("/hms dumpstructs", "把 ClientStructs 结构偏移写入日志（调试）");

                ImGui.Spacing();
                ImGui.TextDisabled("场景 / 图层导出");
                CmdRow("/hms lgbdump <tt>", "导出本地图的布局（LGB）实例（调试）");
                CmdRow("/hms layerscan [path]", "运行时图层状态（按 LayerId 显示 / 隐藏 / 缺失）");
                CmdRow("/hms layerhide <substr>", "按资源名片段隐藏流式加载的模型（例如 dst）");
                CmdRow("/hms layershow <substr>", "恢复被 layerhide 隐藏的模型（或用 /hms stop）");
                CmdRow("/hms sgdump [substr]", "SharedGroup 时间轴 / 阶段状态（重建中的建筑）");
                CmdRow("/hms idprobe <ids>", "探测文件 InstanceId 到运行时的对应（759 场景桥接，只读）");
                CmdRow("/hms idshowall", "恢复所有被调试 / 战斗改动隐藏的内容（与会话无关）");
                CmdRow("/hms adv759drive", "759 干净推进：强制显示 8 座设施的子物体（不循环、不播放时间轴），加载 759 时自动执行");
                CmdRow("/hms battlehide [on|off]", "隐藏战斗废墟，显示和平时的城市（1185/1186 自动启用）");
                CmdRow("/hms dropcolliders [on|off]", "移除所有碰撞盒以便自由穿行（跨地图保留）");
                CmdRow("/hms doordump", "门 / 事件物体清单");
                CmdRow("/hms roaddump [term]", "道路 / 路径（BgPart）实例导出");
                CmdRow("/hms vfxdump [term]", "特效 .avfx 路径及屏蔽匹配");
                CmdRow("/hms vfxlist", "试运行：把地图所有特效写入日志，火焰类会标注（无需会话）");
                CmdRow("/hms stagelights", "副本关灯开关（主持时广播）（无需会话）");
                CmdRow("/hms vfxoff", "副本通用特效屏蔽（主持时广播）（无需会话）");

                ImGui.Spacing();
                ImGui.TextDisabled("过场动画 / 场景");
                CmdRow("/hms firecut <rowId>", "准备捕获过场，请在旅馆运行（无需会话）");
                CmdRow("/hms cutstop", "过场安全退出，任何地方可用（无需会话）");
                CmdRow("/hms stagestate [name|next]", "切换过场场景的共面 A/B 布景");
                CmdRow("/hms casttest <tt> <key>", "用强制图层筛选键冷加载地图，显示受键控制的模型 / 预设（例如隐藏布景）。先离开地图；在此测量后写入 ForcedCastKeys（调试）");
                CmdRow("/hms questprobe", "切换任务读取诊断日志（伪装按地图自动进行）（调试）");
                CmdRow("/hms debug", "切换调试模式：下次加载时创建副本控制器并显示任务信息栏（调试）");

                ImGui.Spacing();
                ImGui.TextDisabled("地图全开");
                CmdRow("/hms mapreveal", "揭开当前地图迷雾，会先保存快照（调试）");
                CmdRow("/hms maprestore", "撤销揭开，恢复快照（调试）");

                ImGui.Spacing();
                ImGui.TextDisabled("天气");
                // b134: setweather is an UNGATED prod verb (works with debug off), listed for reference. Applies any
                // weather id on the current zone - native in-bank, or a crammed foreign sky/doodads via preset; when
                // hosting it also broadcasts to peers. The wx* family below is the research pipeline behind it.
                CmdRow("/hms setweather <id>", "设置任意天气 ID（原生或强制）；主持时广播给成员");

                ImGui.Spacing();
                // Weather-cram research family (~40 levers). Folded so the common surface above stays readable; the
                // exhaustive list + provenance lives in WORKING-CHANGELOG.md Appendix A.
                if (InsetCollapsingHeader("天气强制套用研究 (wx*)##wxfamily"))
                {
                    ImGui.TextDisabled("探测（只读）");
                    CmdRow("/hms weatherdiag", "导出天气选择器的输入 [WXDIAG]");
                    CmdRow("/hms envbprobe", "运行时 .envb / EnvScene.WeatherIds 探测 [ENVB-PROBE]");
                    CmdRow("/hms envsetdump", "查找解析后的分组参数存储 [ENVSET]");
                    CmdRow("/hms wxresolve", "渲染路径解析钩子，每次过渡触发 [WXRESOLVE]（测试版）");
                    CmdRow("/hms wxenvprobe", "来源天气库注入点映射 [WXENV]");
                    CmdRow("/hms wxloadverify [path]", "验证 GetResourceSync 能加载 .envb [WXLOAD]");
                    CmdRow("/hms wxskydiag", "+0x90 强制套用遗漏的天空 / 环境资源 [WXSKY]");
                    CmdRow("/hms wxstardiag", "星空 / 云层渲染器实时状态 [WXSTAR]");
                    CmdRow("/hms wxstarsrc", "查找星空亮度输入 [WXSRC]");
                    CmdRow("/hms wxenvdump", "查找随时间变化的 EnvState 浮点值 [WXENVDUMP]");
                    CmdRow("/hms wxsimdump", "查找 EnvSimulator 重新插值的开关 [WXSIMDUMP]");
                    CmdRow("/hms wxfreezeprobe [sweep]", "重新插值冻结的决定性测试 [WXFREEZE]");
                    CmdRow("/hms wxtimescan", "找出随时钟变化的 EnvState 偏移 [WXTIMESCAN]");

                    ImGui.Spacing();
                    ImGui.TextDisabled("捕获 / 烘焙");
                    CmdRow("/hms wxcapture", "为当前 EnvState 拍快照（配合 wxreplay）");
                    CmdRow("/hms wxbake [id]", "把当前 EnvState 存为烘焙预设（本地库）");
                    CmdRow("/hms wxbakeall [force|stop]", "无人值守批量烘焙本地图所有天气 [WXBAKEALL]");
                    CmdRow("/hms wxkfcap", "在当前时刻捕获一个 EnvState 昼夜关键帧");
                    CmdRow("/hms wxkfsweep [min|stop]", "自动捕获来源地图一整天的关键帧");
                    CmdRow("/hms wxkfsave [name]", "把内存中的关键帧组烘焙到本地库");
                    CmdRow("/hms wxkfload <id>", "把已保存的关键帧组载入内存");
                    CmdRow("/hms wxkflist", "列出已保存的关键帧组");
                    CmdRow("/hms wxkfclear", "丢弃捕获的关键帧组并停止嫁接");
                    CmdRow("/hms wxkfdecim <N|full>", "保真度测试：用 N 个关键帧重放密集帧组");
                    CmdRow("/hms wxkftour [N|force|stop]", "无人值守捕获整座城市的昼夜变化，逐个天气");

                    ImGui.Spacing();
                    ImGui.TextDisabled("应用 / 重放");
                    CmdRow("/hms wxpreset <id>|off", "按天气 ID 渲染已烘焙的外来天空");
                    CmdRow("/hms wxreplay [on|off]", "在本地图逐帧重放捕获的 EnvState");
                    CmdRow("/hms wxkfreplay [on|off]", "在本地图嫁接昼夜关键帧（至少 2 帧）");
                    CmdRow("/hms wxcyclecram <path> [id] [spd]|off", "句柄替换：原生采样来源 .envb，得到完整周期和特效 [WXCYCLE]");
                    CmdRow("/hms wxskyswap <tex>|off", "替换残留的天空立方体贴图 [WXSKY]");
                    CmdRow("/hms wxambswap <amb>|off", "替换残留的环境组 [WXSKY]");
                    CmdRow("/hms wxstarforce [off]", "强制使用黄金港夜晚的星空亮度参数 [WXSTAR]");
                    CmdRow("/hms wxcity [off]", "一键启用强制套用的黄金港晴夜天空");
                    CmdRow("/hms wxcoldtest [strip]", "用自建描述符生成场景装饰 [WXCOLD]");
                    CmdRow("/hms wxtrans <id> [fade]", "调用真实的 WeatherManager 过渡（特效路径，可能崩溃）");
                    CmdRow("/hms wxnative <id>", "直接写入原生天气，无保护和强制套用（仅限特效安全的 ID）");

                    ImGui.Spacing();
                    ImGui.TextDisabled("场景装饰 / 扫描");
                    CmdRow("/hms wxdood [id|off <id>|clear]", "管理特效安全的原生场景装饰白名单");
                    CmdRow("/hms wxdoodall [on|off]", "总开关：开关所有预设场景装饰（207/208 始终拒绝）");
                    CmdRow("/hms wxsweep [start [unguarded]|stop|status]", "可在崩溃后续跑的场景装饰天气自动扫描");
                    CmdRow("/hms wxdooddiag [arm|off|status]", "207/208 崩溃的 VEH 异常取证 [WXFAULT]");
                    CmdRow("/hms linevfx [scan|near|gfx|off|destroy|on|auto]", "屏蔽 Boss 场地边界线（类型 59）[LINEVFX]");

                    ImGui.Spacing();
                    ImGui.TextDisabled("采集巡游（仅测试版）");
                    CmdRow("/hms wxbaketour [force|stop]", "跨地图覆盖式烘焙扫描 [WXTOUR]（测试版）");
                    CmdRow("/hms wxkftourall [force|stop]", "跨地图城市关键帧巡游 [CITYKF]（测试版）");
                    CmdRow("/hms wxkfcities [force|stop]", "全城市来源标记主干嫁接巡游 [CITYGRAFT]（测试版）");
                    CmdRow("/hms wxdifftour [stop|report]", "跨城市主干天气差异对比 [WXDIFF]（测试版）");
                    CmdRow("/hms wxmissing", "烘焙覆盖报告：还缺哪些 ID 及来源地图（测试版）");
                }

                ImGui.Spacing();
                ImGui.TextDisabled("维护");
                CmdRow("/hms teardownhousing", "强制卸载室内地图（仅应急）（调试）");
            }
            EndPanel();
        }
    }

    private void DrawConfigAboutPanel()
    {
        BeginPanel("关于与支持");
        ImGui.TextDisabled("如果 HMapSync-CN 帮你拍到了喜欢的照片，欢迎在爱发电请作者喝杯咖啡～");
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(HeartColor, "爱发电");
        ImGui.SameLine();
        ImGui.TextUnformatted(AfdianUrl);
        ImGui.SameLine();
        if (ImGui.SmallButton("打开网页##afdianOpen")) Dalamud.Utility.Util.OpenLink(AfdianUrl);
        ImGui.SameLine();
        if (ImGui.SmallButton("复制链接##afdianCopy")) { ImGui.SetClipboardText(AfdianUrl); afdianCopiedAt = DateTime.UtcNow; }
        if (DateTime.UtcNow - afdianCopiedAt < TimeSpan.FromSeconds(2)) { ImGui.SameLine(); ImGui.TextDisabled("已复制"); }
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("插件库");
        ImGui.SameLine();
        ImGui.TextUnformatted(PublicRepoUrl);
        ImGui.SameLine();
        if (ImGui.SmallButton("打开网页##repoOpen")) Dalamud.Utility.Util.OpenLink(PublicRepoUrl);
        EndPanel();
    }

    // 爱发电赞助页（右上角小爱心和设置页「关于与支持」共用）。
    private const string AfdianUrl = "https://afdian.com/a/sad1010";
    // 公开插件库（安装地址所在的仓库）。
    private const string PublicRepoUrl = "https://github.com/SAD777A/1010";
    // 小爱心的颜色（柔和粉红，与其他插件一致）。
    private static readonly Vector4 HeartColor = new(0.95f, 0.48f, 0.62f, 1f);
    private DateTime afdianCopiedAt = DateTime.MinValue;
}

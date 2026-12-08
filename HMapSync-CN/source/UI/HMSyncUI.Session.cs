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

// 会话页：开房/加入/房主/成员视图、会话状态条、最近地图、成员列表、开发者工具。
public partial class HMSyncUI
{
    // Tab 1: Session - a STATE MACHINE, not a wall of controls. Three faces:
    //   • Idle   (not connected): the only decision is Host / Join (+ Solo under Host). Nothing else shown.
    //   • Hosting (you own the room, incl. solo): the full authoring surface - room, time & weather, this-map,
    //     maps loader, participants. State is VISIBLE (the status strip), so there's no Status button.
    //   • Guest  (you joined): a stripped surface - participants + a note that the host owns the world.
    private void DrawSessionTab()
    {
        // S329c: honour a pending "default to Session" request (window just opened) - force this tab selected once.
        var sessFlags = ImGuiTabItemFlags.None;
        if (focusSessionTab)
        {
            sessFlags = ImGuiTabItemFlags.SetSelected;
            focusSessionTab = false;
        }
        if (!ImGui.BeginTabItem("会话", sessFlags))
            return;
        BeginTabBody("##sessbody");

        var connected = relay.IsSessionActive;   // S328f: true in solo too, so the authoring surface shows

        // Persistent top - the status strip is ALWAYS present, so pressing a mode/starting a session swaps the panel
        // beneath it without the layout shifting.
        DrawSessionStatusStrip();
        ImGui.Spacing();

        if (!connected) DrawSessionIdle();
        else if (relay.HasMapAuthority) DrawSessionHosting();   // host OR solo → full authoring surface
        else DrawSessionGuest();

        // Debug/dev tools live at the very bottom, behind a checkbox, regardless of state.
        DrawSessionDevTools();

        EndTabBody();
        ImGui.EndTabItem();
    }

    // Streamlined status header. Line 1 is the headline - relay reachability from the /health probe (online / offline
    // / checking). Line 2 appears only in a session: your role (Host / Peer / Solo) and the packet filter state.
    // Idle shows just the relay line - "not connected / not in session" was redundant. Dots carry state colour; text
    // is white when active, grey when dormant. The session-exit controls (Leave / Stop) live in the Room section.
    private void DrawSessionStatusStrip()
    {
        var white = new Vector4(0.92f, 0.92f, 0.94f, 1f);
        var grey  = new Vector4(0.52f, 0.52f, 0.55f, 1f);   // dormant - dot and text
        var green = new Vector4(0.30f, 0.85f, 0.40f, 1f);   // active
        var red   = new Vector4(0.90f, 0.38f, 0.38f, 1f);   // relay down

        bool pf = PacketFilterActive?.Invoke() ?? false;
        bool solo = relay.SoloMode;
        bool inSession = relay.IsSessionActive;
        var lightState = RelayLightFn?.Invoke() ?? RelayLight.Grey;

        // "● label" with independently-coloured dot and text, drawn inline.
        void Ind(Vector4 dot, Vector4 txt, string label)
        {
            ImGui.TextColored(dot, "●");
            ImGui.SameLine(0f, 4f);
            ImGui.TextColored(txt, label);
        }

        // 紧凑两行：第 1 行 名称版本 · 中继；第 2 行 封包过滤 · 会话角色（· 限流提示）。会话角色和当前场景
        // 另有顶部常驻状态条显示，这里保留完整的连接信息，不丢信息但不再占四行。
        ImGui.PushTextWrapPos(-1f);   // 横排的几段不要被全局换行边界拆开
        ImGui.TextColored(grey, WindowTitle);
        ImGui.SameLine(0f, 12f);
        if (lightState == RelayLight.Green) Ind(green, white, "中继：在线");
        else if (lightState == RelayLight.Red)
        {
            Ind(red, red, "中继：离线");
            ImGui.SameLine(0f, 6f); ImGui.TextColored(grey, "（只能使用单人会话）");
        }
        else Ind(grey, grey, "中继：检测中…");

        Ind(pf ? green : grey, pf ? white : grey, pf ? "封包过滤：开" : "封包过滤：关");
        ImGui.SameLine(0f, 12f);
        if (inSession) Ind(green, white, solo ? "单人" : (relay.IsHost ? "房主" : "成员"));
        else Ind(grey, grey, "无会话");

        // SOFT relay throttle. CONDITIONAL: only while a throttle is live, so the strip's normal height is unchanged.
        if (DateTime.UtcNow < throttleUntil)
        {
            var amber = new Vector4(0.95f, 0.72f, 0.25f, 1f);
            ImGui.SameLine(0f, 12f);
            Ind(amber, amber, "中继限流，部分更新被丢弃");
        }
        ImGui.PopTextWrapPos();

        ImGui.Separator();
    }

    // Single exit control (Stop == Leave). Leaving hands host to the next peer if you're the host; the room closes
    // when the last person leaves. Restrained warm-red - destructive, but not shouting.
    private void DrawSessionExitControls()
    {
        var red  = new Vector4(0.42f, 0.20f, 0.20f, 1f);
        var redH = new Vector4(0.52f, 0.26f, 0.26f, 1f);
        ImGui.PushStyleColor(ImGuiCol.Button, red);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, redH);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, redH);
        if (ImGui.Button("离开会话", new Vector2(-1, 0f))) RunCommand?.Invoke("leave", null);
        ImGui.PopStyleColor(); ImGui.PopStyleColor(); ImGui.PopStyleColor();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("离开房间。你是房主时会移交给下一位成员；最后一人离开后房间关闭。");
    }

    // IDLE - Host (Solo | Group) / Join. Fixed-height boxes, no scrollbars. Solo and Group are separate flows:
    // Group opens a room others join (password required - it's the room's identifier); Solo is local-only, no relay,
    // and skips password/lock entirely (there's no room to join). Solo's backend (local-no-relay) is a P0 item not
    // built yet, so its button is disabled with a note - the affordance is visible without faking capability.
    // IDLE - one shared "Room password" field, then Host / Solo / Join as an equal-width row. The password IS the
    // room's key: Host opens a room keyed by it, Join enters a friend's, Solo ignores it. Declaring it up front
    // (not after opening) means you land in the lobby already secured, not idling behind the firewall while you
    // configure. Host and Join need the field; Solo doesn't.
    private void DrawSessionIdle()
    {
        // Segmented mode selector (iPhone-style): one tap picks the mode; the panel below swaps to only that mode's
        // fields. Every mode's panel is one line + one button, so the action button never jumps between modes.
        // v0.7.405: avail/3 three times rounds UP past the available width, which pushed the third
        // segment over the edge and clipped "Join". Floor the first two and give the last the exact
        // remainder, so the row fits the content region precisely.
        float segAvail = ImGui.GetContentRegionAvail().X;
        float segW = MathF.Floor(segAvail / 3f);
        float segLastW = segAvail - segW * 2f;
        void Segment(string label, IdleMode mode, float w)
        {
            bool sel = idleMode == mode;
            var acc = Accent();
            ImGui.PushStyleColor(ImGuiCol.Button,        sel ? Darken(acc, 0.42f) : new Vector4(0.15f, 0.16f, 0.18f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, sel ? Darken(acc, 0.52f) : new Vector4(0.21f, 0.22f, 0.25f, 1f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  sel ? Darken(acc, 0.52f) : new Vector4(0.21f, 0.22f, 0.25f, 1f));
            ImGui.PushStyleColor(ImGuiCol.Text,          sel ? Lighten(acc, 1.05f) : new Vector4(0.72f, 0.74f, 0.78f, 1f));
            if (ImGui.Button(label, new Vector2(w, 0f))) idleMode = mode;
            ImGui.PopStyleColor(4);
        }
        Segment("单人", IdleMode.Solo, segW);
        ImGui.SameLine(0f, 0f); Segment("房主", IdleMode.Host, segW);
        ImGui.SameLine(0f, 0f); Segment("加入", IdleMode.Join, segLastW);

        ImGui.Spacing();

        if (idleMode == IdleMode.Solo)
        {
            ImGui.TextDisabled("一个人直接进，不需要房间和房间码。");
            if (PrimaryButton("开始单人会话", new Vector2(-1, 0f))) RunCommand?.Invoke("startsolo", null);
        }
        else if (idleMode == IdleMode.Host)
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##roomsecret", "房间密码（留空自动生成）", ref roomPasswordInput, 64);
            if (PrimaryButton("创建房间", new Vector2(-1, 0f))) RunCommand?.Invoke("start", roomPasswordInput.Trim());
        }
        else // Join
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##roomsecret", "房间码", ref roomPasswordInput, 64);
            bool hasPw = roomPasswordInput.Trim().Length > 0;
            if (PrimaryButton("加入房间", new Vector2(-1, 0f), hasPw)) RunCommand?.Invoke("join", roomPasswordInput.Trim());
        }
        // 三种模式共用，放在按钮下方，切换模式时按钮位置不变。
        ImGui.TextDisabled("建议在房屋、旅馆或军营里开始；节日活动区域里不能加载地图。");

        ImGui.Spacing(); ImGui.Separator();
        DrawPinnedFavoritesRow();
        DrawRecentMaps();
    }

    // 会话页的自身快捷开关：移动三连 + 外观三连；面部控制只留标题（点击弹出小窗），完整版在「角色 → 移动与外观」。
    private void DrawSelfQuickControls()
    {
        DrawMovementToggles();
        ImGui.Spacing();
        PopOutHeader("外观", ref showAppearanceBar, "弹出外观控制窗口");
        DrawAppearanceBody();
        ImGui.Spacing();
        PopOutHeader("面部控制", ref showFaceBar, "弹出面部控制窗口（完整面板在「角色 → 移动与外观」）");
    }

    // 置顶收藏的一键加载行；没有置顶收藏时不占位置。
    private void DrawPinnedFavoritesRow()
    {
        if (!config.PhotoBookmarks.Any(b => b.Pinned)) return;
        ImGui.TextDisabled("置顶收藏");
        DrawPinnedFavoriteChips(6);
        ImGui.Spacing();
    }

    // HOSTING - the full authoring surface. Order: status strip → room → time & weather → this map → maps → participants.
    private void DrawSessionHosting()
    {
        // (the status strip + session title are drawn by DrawSessionTab, so the top stays stable across states)

        // Room password (host only - solo has no room). The shareable key, auto-generated on Host if you left the
        // field blank - read it out or copy it to your party.
        if (!relay.SoloMode)
        {
            ImGui.TextDisabled("密码");
            ImGui.SameLine();
            var pw = relay.CurrentPassword.Length > 0 ? relay.CurrentPassword : "-";
            ImGui.TextColored(new Vector4(0.55f, 0.80f, 0.55f, 1f), pw);
            ImGui.SameLine();
            if (ImGui.SmallButton("复制##roompw") && relay.CurrentPassword.Length > 0) ImGui.SetClipboardText(relay.CurrentPassword);
            ImGui.Spacing();
        }
        DrawSessionExitControls();

        // 飞行 / 穿墙 / 浮空地板和外观是会话中最常用的，紧跟在房间操作下面，成员再多也不用滚动。
        ImGui.Spacing(); ImGui.Separator();
        DrawSelfQuickControls();

        // Participants - host only (solo is just you; the list is redundant).
        if (!relay.SoloMode)
        {
            ImGui.Spacing(); ImGui.Separator();
            DrawParticipantsSection();
        }

        // 置顶收藏 + 最近地图（一键加载）
        ImGui.Spacing(); ImGui.Separator();
        DrawPinnedFavoritesRow();
        DrawRecentMaps();

        // v0.7.446: Map control (time/weather/BGM/NPC) and Spawn point moved OUT of the Session tab to
        // their own "Map Control" tab - the Session tab had grown too busy. See DrawMapControlTab.
    }

    // GUEST - stripped to what a guest can actually do. No time/weather/maps (host owns those).
    private void DrawSessionGuest()
    {
        // (status strip + session title drawn by DrawSessionTab)
        DrawSessionExitControls();

        // 与房主视图同序：自己的移动和外观开关在前，成员列表在后。
        ImGui.Spacing(); ImGui.Separator();
        DrawSelfQuickControls();

        ImGui.Spacing(); ImGui.Separator();
        DrawParticipantsSection();

        // NB-16: the read-only map state mirror (zone / weather / time / music) that used to live here moved to the
        // Map Control tab, next to where the host's authoring surface sits - see DrawGuestMapReadOnly. A guest's
        // "what's the scene" lookup now lives in one predictable place rather than split across two tabs.
    }

    // NB-16: read-only sight on the synced map state (zone / weather / time / music) for a guest. Mirrors the live game
    // state so a peer can SEE the scene settings even though the host owns them. Rendered inside the Map Control tab's
    // "Map control" panel, mirroring the host's DrawTimeAndWeather layout but non-interactive.
    private void DrawGuestMapReadOnly()
    {
        if (MapSettings == null)
            return;

        // Zone header - identical to the host's "Zone: <name> (ID)".
        uint gz = CurrentLoadedZone?.Invoke() ?? 0;
        if (gz != 0)
        {
            string? stg = CurrentStageName?.Invoke();
            string? stgTag = CurrentStageTag?.Invoke();
            string gzn = !string.IsNullOrEmpty(stg) ? stg : MapSettings.GetZoneName(gz);
            string gzId = !string.IsNullOrEmpty(stgTag) ? stgTag! : gz.ToString();   // NB-37: cutscene's tag, not donor id
            ImGui.TextDisabled("地图："); ImGui.SameLine();
            ImGui.TextUnformatted((string.IsNullOrEmpty(gzn) ? "未命名" : gzn) + " (" + gzId + ")");
            ImGui.Spacing();
        }
        byte liveW = MapSettings.GetActiveWeather();
        string wName = liveW == 0 ? "无 / 环境" : MapSettings.WeatherName(liveW);
        ImGui.TextDisabled("天气："); ImGui.SameLine(); ImGui.TextUnformatted(wName);

        bool tOverride = MapSettings.IsTimeOverridden();
        var (eh, em) = MapSettings.GetEorzeaTimeOfDay();
        // Read-only time slider for visual orientation (guests can't edit - the host drives it). Shows the same
        // value the host sees once time-sync is holding.
        int gTotal = (eh * 60 + em) % 1440;
        string gLabel = eh.ToString("D2") + ":" + em.ToString("D2") + (tOverride ? " (frozen)" : "");
        ImGui.BeginDisabled();
        ImGui.SetNextItemWidth(240);
        ImGui.SliderInt("##guesttime", ref gTotal, 0, 1439, gLabel);
        ImGui.EndDisabled();

        // Peer Music display: read the LIVE playing track (what's actually audible here) - the peer's config pick is
        // not synced to the host, so reading it showed a stale/wrong name that never refreshed. The live read always
        // reflects reality and updates as the host changes the track.
        uint peerLive = MapSettings.GetCurrentBgm();
        string bgm = peerLive != 0 ? MapSettings.BgmName(peerLive) : "无";
        ImGui.TextDisabled("音乐："); ImGui.SameLine(); ImGui.TextUnformatted(bgm);
    }

    // Recent-5 quick-load. Tapping a row loads that map; from idle it silently starts a solo session first (see
    // DoQuickLoad). Names resolve via MapSettings; unknown ids fall back to the number.
    private void DrawRecentMaps()
    {
        ImGui.TextDisabled("最近地图");
        if (config.RecentPlaces.Count == 0)
        {
            ImGui.TextDisabled("（空；加载过的地图会显示在这里）");
        }
        else DrawRecentPlaceChips(5);
        // From idle, tapping a recent map spins up a solo session first (see DoQuickLoad); in a session it just loads.
        if (!relay.IsSessionActive)
            ImGui.TextDisabled("点击地图会在单人会话中加载。");
    }

    // Clickable chips - tap a place to load it (natural-width, wrapping to new lines). A place is either a plain
    // zone (StageBg==null → GetZoneName + OnQuickLoad) or a swap cutscene stage (StageBg set → resolve its name
    // from CutsceneEntries and load by index via OnLoadCutscene). From the user's view both are just "places I
    // visited" - the load routing is invisible. 会话页和精简模式共用；返回画出的数量。
    private int DrawRecentPlaceChips(int max)
    {
        int chipN = 0;
        if (MapSettings == null) return 0;
        {
            float avail = ImGui.GetContentRegionAvail().X;
            float x = 0f; const float gap = 6f;
            bool first = true;
            foreach (var place in config.RecentPlaces.Take(max))
            {
                string label; int csIndex = -1;
                if (place.StageBg != null)
                {
                    // Match the recorded bg to a cutscene entry for its display name + load index.
                    int found = -1;
                    for (int i = 0; i < CutsceneEntries.Count; i++)
                        if (CutsceneEntries[i].Bg == place.StageBg) { found = i; break; }
                    if (found >= 0)
                    {
                        // v0.7.352: show the stage TAG in parens (e.g. "o1e1") to match zone chips' "name (id)" format.
                        // Tag = the bg path's last '/'-segment.
                        string bg = place.StageBg;
                        int hash = bg.IndexOf('#'); if (hash >= 0) bg = bg[..hash];   // b271: dressed key bg#row -> show the stage tag only
                        int slash = bg.LastIndexOf('/');
                        string tag = slash >= 0 && slash < bg.Length - 1 ? bg.Substring(slash + 1) : bg;
                        label = CutsceneEntries[found].Name + "  (" + tag + ")";
                        csIndex = CutsceneEntries[found].Index;
                    }
                    else continue;   // stage no longer in the catalog - skip rather than show a broken chip
                }
                else
                {
                    string name = MapSettings.GetZoneName(place.TerritoryId);
                    label = (string.IsNullOrEmpty(name) ? ("Zone " + place.TerritoryId) : name) + "  (" + place.TerritoryId + ")";
                }

                float cw = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2f;
                if (!first)
                {
                    if (x + gap + cw > avail) x = 0f;                 // wrap to a new line
                    else { ImGui.SameLine(0f, gap); x += gap; }
                }
                ImGui.PushStyleColor(ImGuiCol.Button, ChipRest());
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ChipHover());
                ImGui.PushStyleColor(ImGuiCol.ButtonActive, ChipHover());
                if (ImGui.Button(label + "##recent" + chipN))
                {
                    if (csIndex >= 0) OnLoadCutscene?.Invoke(csIndex);
                    else OnQuickLoad?.Invoke(place.TerritoryId);
                }
                ImGui.PopStyleColor(3);
                x += cw;
                first = false;
                chipN++;
            }
        }
        return chipN;
    }

    // Participants table (shared by host & guest). Host sees per-peer right-click actions; guest sees just the roster.
    private void DrawParticipantsSection()
    {
        var parts = SessionParticipants?.Invoke() ?? new List<ParticipantRow>();
        int cap = relay.RoomCap;   // relay-authoritative; 0 = don't show a ceiling
        string occ = cap > 0 ? parts.Count + "/" + cap : parts.Count.ToString();
        if (!ImGui.CollapsingHeader("成员（" + occ + " 在会话中）###members", ImGuiTreeNodeFlags.DefaultOpen))
            return;
        var tableH = config.DashParticipantsHeight;
        var pflags = ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.ScrollY
                     | ImGuiTableFlags.Resizable | ImGuiTableFlags.Reorderable | ImGuiTableFlags.Sortable;
        if (ImGui.BeginTable("##participants", 5, pflags, new Vector2(0f, tableH)))
        {
            SuspendWrap();   // v0.7.432
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 28f);
            ImGui.TableSetupColumn("名称", ImGuiTableColumnFlags.WidthStretch, 2.4f);
            ImGui.TableSetupColumn("服务器", ImGuiTableColumnFlags.WidthStretch, 1.2f);
            ImGui.TableSetupColumn("部队", ImGuiTableColumnFlags.WidthStretch, 1f);
            ImGui.TableSetupColumn("距离", ImGuiTableColumnFlags.WidthFixed, 68f);
            ImGui.TableHeadersRow();
            if (parts.Count == 0)
            {
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.TextDisabled("-");
                ImGui.TableNextColumn(); ImGui.TextDisabled("等待成员加入…");
                ImGui.TableNextColumn(); ImGui.TextDisabled("-");
                ImGui.TableNextColumn(); ImGui.TextDisabled("-");
                ImGui.TableNextColumn(); ImGui.TextDisabled("-");
            }
            else
            {
                int n = 0;
                foreach (var p in parts)
                {
                    n++;
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); ImGui.TextDisabled(n.ToString());
                    ImGui.TableNextColumn();
                    var display = string.IsNullOrWhiteSpace(p.Name) ? "(resolving…)" : p.Name;
                    if (p.IsHost) display += "  (host)";
                    if (p.IsHost) ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.85f, 0.65f, 0.25f, 1f));
                    ImGui.Selectable(display + "##row" + (string.IsNullOrEmpty(p.PeerId) ? "自己" + n : p.PeerId),
                        false, ImGuiSelectableFlags.SpanAllColumns);
                    if (p.IsHost) ImGui.PopStyleColor();
                    // Right-click menu. "Teleport to" is a purely local self-move (no host authority, no relay), so
                    // it's offered to every member - guests get lost on the big map too. Host-only actions (transfer
                    // host / kick) sit below a separator, gated on relay.IsHost inside the same popup.
                    if (!p.IsSelf && ImGui.BeginPopupContextItem("##ctx" + p.PeerId))
                    {
                        // Gate on the SAME condition as fly/noclip/carpet (MovementResearchAllowed: a loaded HMS map/
                        // cutscene, sandboxed behind the packet filter, OR research mode via /hms debug). On the bare
                        // live server zone teleporting to a peer is a real-server teleport cheat, so it's blocked there
                        // unless the debug magic is on. Still greys until the peer's live body is resolved this frame.
                        bool tpAllowed = MovementResearchAllowed?.Invoke() ?? false;
                        bool tpEnabled = p.Resolved && tpAllowed;
                        if (!tpEnabled) ImGui.BeginDisabled();
                        if (ImGui.MenuItem("传送到")) TeleportToPeer?.Invoke(p.PeerId);
                        if (!tpEnabled) ImGui.EndDisabled();
                        if (!tpAllowed && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                            ImGui.SetTooltip("请先加载地图或过场场景。");
                        if (relay.IsHost)
                        {
                            ImGui.Separator();
                            if (ImGui.MenuItem("移交房主")) TransferHost?.Invoke(p.PeerId);
                            if (ImGui.MenuItem("踢出")) KickPeer?.Invoke(p.PeerId);
                        }
                        ImGui.EndPopup();
                    }
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(p.World ?? "");
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(string.IsNullOrWhiteSpace(p.Fc) ? "-" : p.Fc);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(p.Distance >= 0 ? p.Distance.ToString("F0") + "y" : "-");
                    // v0.7.430 - compass arrow after the distance, same baseline (alignment rule). Points the
                    // way to turn the screen to face the peer. Adapted from Wholist DrawDirectionArrow.
                    if (p.Bearing is { } bearing)
                    {
                        ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
                        DrawCompassArrow(bearing);
                    }
                }
            }
            ResumeWrap();
            ImGui.EndTable();
        }
        GridResizeHandle("##partsresize", () => config.DashParticipantsHeight,
            v => config.DashParticipantsHeight = v, () => config.Save());
        if (parts.Count > 1)
            ImGui.TextDisabled(relay.IsHost
                ? "右键成员可传送到其身边，或执行房主操作（移交房主 / 踢出）。"
                : "右键成员可传送到其身边。");
    }

    // v0.7.430 - compass arrow, adapted from Wholist (UserInterface/.../NearbyPlayers.window.cs
    // DrawDirectionArrow). Draws a filled triangle inside a text-height square, rotated to `bearing`
    // (radians, camera-relative). Reserves a Dummy of one text line so it shares the row baseline with
    // the distance number (the HMSync alignment rule). Colour follows the current text colour so it
    // inherits the host-amber tint when on the host row.
    private static void DrawCompassArrow(double bearing)
    {
        const double AngleShift = 0.5235987755982988;   // 30° half-spread of the arrowhead
        ImGui.Dummy(new Vector2(ImGui.GetTextLineHeight()));
        var col = ImGui.GetColorU32(ImGuiCol.Text);
        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var mid = Vector2.Lerp(rectMin, rectMax, 0.5f);
        var half = (rectMax - rectMin) * 0.4f;
        var main = ArrowUnit(bearing);
        var head = mid + (half * main);
        var tail = mid - (half * main * 0.3333333f);
        var dl = ImGui.GetWindowDrawList();
        dl.AddTriangleFilled(head, tail, mid - (half * ArrowUnit(bearing + AngleShift)), col);
        dl.AddTriangleFilled(tail, head, mid - (half * ArrowUnit(bearing - AngleShift)), col);
    }

    private static Vector2 ArrowUnit(double angle)
    {
        var (sin, cos) = Math.SinCos(angle);
        return new Vector2((float)cos, (float)sin);
    }

    // Debug/dev tools - behind a checkbox, at the very bottom, any state.
    // Command reference at the base of the Session tab - the common user commands always, the dev/debug set as a
    // quiet list (not the old button grid) when Debug mode is on. Reference only; type them in chat.
    private void DrawSessionDevTools()
    {
        ImGui.Spacing(); ImGui.Separator();
        // v0.7.432: dropped the faint "Commands" / "Debug commands (toggle…)" caption lines - the command
        // references below are self-explanatory and the captions were redundant helper text.
        ImGui.TextDisabled("/hms start · /hms join <房间码> · /hms starts");
        ImGui.TextDisabled("/hms load <地图> · /hms leave · /hms stop");
        // v0.7.456: the debug-command list moved to a documented "Debug commands" panel at the bottom of the
        // Config tab (shown when Debug mode is on). The Session tab keeps just the everyday user commands.
    }

    // Tab: Config - settings, say-opcode management, debug-mode toggle (S328p).
    private uint opcodeInOut, opcodeInIn;   // manual key-in scratch fields
    private bool opcodeFieldsInit;
}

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

// 角色页：移动与外观、表情、坐骑、宠物、时尚配饰的目录和网格，以及浮空地板分段。
public partial class HMSyncUI
{
    // Tab: Emotes - laid out like the in-game emote menu: two columns, icon + name, with the id appended for
    // reference. Favourites + Recently-played sit on top as collapsible two-column grids; the full searchable
    // catalogue fills the rest. Click a name to play it (routes through /hms emote → synced in a session).
    // Locked emotes are greyed + inert out of session. This whole tab is the layout template for the mount list.
    // Tab: Character - 2×2 quadrant grid of the collectible pickers, replacing the old flat stack of collapsibles
    // (which got noisy). Layout: Emotes | Mounts on top, Minions | Accessories below. Each quadrant is a bordered,
    // titled fixed-height box holding its search row + nested All/Fav/History. The TOP row height is adjustable via a
    // divider handle; the bottom row fills the remainder, so dragging trades space between the vertical neighbours.
    // 「角色」页的分段：移动与外观（含浮空地板设置）、四个收藏品目录。summonsChip 存的就是这里的序号。
    private const int CharChipMove = 0;
    private static readonly string[] CharacterChips = { "移动与外观", "情感动作", "坐骑", "宠物", "时尚配饰" };

    // 跳到「角色」页的指定分段（浮空地板工具栏的「设置」等）。
    private void FocusCharacterChip(int chip)
    {
        focusCharacterTab = true;
        focusSessionTab = false;
        focusZonesTab = false;
        summonsChip = chip;
    }

    private void DrawCharacterTab()
    {
        var tabFlags = ImGuiTabItemFlags.None;
        if (focusCharacterTab) { tabFlags = ImGuiTabItemFlags.SetSelected; focusCharacterTab = false; }
        if (!ImGui.BeginTabItem("角色", tabFlags))
            return;
        BeginTabBody("##summonsbody");

        // Chip-selected single sheet (mirrors the Zones chip pattern - same styling). Each collectible body is
        // self-contained (its own search + action button via DrawCollectibleBody), so they slot into one sheet cleanly.
        summonsChip = ChipRow(CharacterChips, 0, CharacterChips.Length, summonsChip, "summonchip");
        ImGui.Separator();

        // The selected sheet fills the remaining space.
        switch (summonsChip)
        {
            case CharChipMove: DrawMovementAndAppearanceBody(); break;
            default: DrawCollectibleSheet(summonsChip); break;
        }

        EndTabBody();
        ImGui.EndTabItem();
    }

    // 一行选择 chip（labels[from..to) ，返回新的选中序号）。角色页和精简模式的「动作 / 坐骑」小窗共用。
    private int ChipRow(IReadOnlyList<string> labels, int from, int to, int selected, string id)
    {
        var acc = Accent();
        for (int i = from; i < to; i++)
        {
            bool on = selected == i;
            ImGui.PushStyleColor(ImGuiCol.Button, on ? Darken(acc, 0.5f) : ChipRest());
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, ChipHover());
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, ChipHover());
            ImGui.PushStyleColor(ImGuiCol.Text, on ? Lighten(acc, 1.05f) : ChipText());
            if (ImGui.Button(labels[i] + "##" + id + i)) selected = i;
            ImGui.PopStyleColor(4);
            if (i < to - 1) ImGui.SameLine(0f, 6f);
        }
        return selected;
    }

    // 四个收藏品目录（序号同 CharacterChips：1 情感动作、2 坐骑、3 宠物、4 时尚配饰）。
    private void DrawCollectibleSheet(int chip)
    {
        switch (chip)
        {
            case 1: DrawEmotesBody(); break;
            case 2: DrawMountsBody(); break;
            case 3: DrawMinionsBody(); break;
            case 4: DrawAccessoriesBody(); break;
        }
    }

    // Tab: Packets - inbound packet inspector, modeled on Dalamud's Network Monitor. Lets us learn what specific opcodes
    // carry on the live client (e.g. the 103/356 that Hyperborea/AnoMech allow through) without an external tool. Capture
    // OBSERVES only: in a session it still drops after logging; out of session it passes packets through. Use in an inn
    // (clean stream) and optionally filter to specific opcodes.
    private string pktFilterInput = "";
    private string pktDisplayFilter = "";
    private bool pktLocalOnly;
    // One quadrant: a titled, bordered child region of the given height wrapping a body draw. The body scrolls within.
    private void DrawQuadrant(string title, string id, float height, System.Action body, string? hint = null)
    {
        ImGui.TextColored(new Vector4(0.85f, 0.85f, 0.90f, 1f), title);
        if (!string.IsNullOrEmpty(hint))
        {
            ImGui.SameLine();
            ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.55f, 0.55f, 0.58f, 1f));   // fainter than TextDisabled
            ImGui.TextUnformatted(hint);
            ImGui.PopStyleColor();
        }
        if (ImGui.BeginChild(id, new Vector2(0f, height), true))
            body();
        ImGui.EndChild();
    }

    // Fixed-width action button whose LABEL flips with state (Play/Stop, Summon/Dismiss, Mount/Dismount). Fixed size so
    // the swap doesn't make the button swell when the "off" word is longer. `active` = something is currently out:
    // pressing it runs the OFF command (id "0"/"stop"); when inactive it runs the ON command with the search text.
    private const float ActionBtnW = 84f;
    private void ActionButton(string idTag, bool active, string onLabel, string offLabel, string onArg, string cmd, string offArg)
    {
        var label = (active ? offLabel : onLabel) + "##act" + idTag;
        if (ImGui.Button(label, new Vector2(ActionBtnW, 0f)))
        {
            if (active) RunCommand?.Invoke(cmd, offArg);
            else if (onArg.Trim().Length > 0) RunCommand?.Invoke(cmd, onArg.Trim());
        }
    }

    // Option A merged list: search box + one dynamic action button, then a SINGLE list - Recent-then-All when the search
    // is empty (a faint "Recent" / "All" divider between), or just filtered results (no divider) when searching. The
    // quadrant child is the only scroll surface - the grid renders at natural height (0), so there is NO nested scroll.
    // `recent` is the history list (most-recent-first); `catalog` yields (id,name) for the full set + filter.
    private void DrawCollectibleBody(
        string idTag, string searchHint, ref string searchBuf,
        bool active, string onLabel, string offLabel, string cmd, string offArg,
        IEnumerable<(ushort id, string name)> catalog,
        IReadOnlyList<uint> recent,
        System.Action<string, IReadOnlyList<uint>, bool, string, float> drawGrid,
        bool inSession)
    {
        // Search + dynamic action button on one row. Fixed button width keeps the row stable across the label swap.
        ImGui.SetNextItemWidth(-(ActionBtnW + 8f));
        ImGui.InputTextWithHint("##search" + idTag, searchHint, ref searchBuf, 64);
        ImGui.SameLine();
        ActionButton(idTag, active, onLabel, offLabel, searchBuf, cmd, offArg);
        ImGui.Spacing();

        // 列表放进填满剩余高度的子区域里单独滚动，搜索框和分段 chip 固定在上方，不会被滚走。
        // 网格本身仍按自然高度绘制（height 0、无 ScrollY），所以只有这一层滚动。
        ImGui.BeginChild("##collist" + idTag, new Vector2(0f, 0f), false);
        DrawCollectibleList(idTag, searchBuf, catalog, recent, drawGrid, inSession);
        ImGui.EndChild();
    }

    private static void DrawCollectibleList(
        string idTag, string searchBuf,
        IEnumerable<(ushort id, string name)> catalog,
        IReadOnlyList<uint> recent,
        System.Action<string, IReadOnlyList<uint>, bool, string, float> drawGrid,
        bool inSession)
    {
        var q = searchBuf.Trim();
        bool numeric = ushort.TryParse(q, out var qid);

        if (q.Length == 0)
        {
            // Browsing: Recent pinned on top (short), then All beneath - one continuous scroll.
            if (recent.Count > 0)
            {
                ImGui.TextDisabled("最近");
                drawGrid("##recent" + idTag, recent, inSession, "r" + idTag, 0f);
                ImGui.Dummy(new Vector2(0f, 2f));
                ImGui.TextDisabled("全部");
            }
            var all = new List<uint>();
            foreach (var e in catalog) all.Add(e.id);
            drawGrid("##all" + idTag, all, inSession, "a" + idTag, 0f);
        }
        else
        {
            // Searching: hunting, not browsing - drop the Recent header, just show filtered matches.
            var filtered = new List<uint>();
            foreach (var e in catalog)
            {
                bool match = numeric ? e.id == qid : e.name.Contains(q, StringComparison.OrdinalIgnoreCase);
                if (match) filtered.Add(e.id);
            }
            if (filtered.Count == 0) ImGui.TextDisabled("没有匹配项。");
            else drawGrid("##filt" + idTag, filtered, inSession, "f" + idTag, 0f);
        }
    }

    // 「角色 → 移动与外观」：飞行 / 穿墙 / 浮空地板，外观开关和面部控制。标题点一下都能弹出独立小窗。
    private void DrawMovementAndAppearanceBody()
    {
        DrawMovementToggles();

        // 浮空地板设置紧跟在移动开关下面：开启浮空地板时自动展开，不用再切分段去调坡度和高度。
        bool carpetOn = CarpetActive?.Invoke() ?? false;
        if (carpetOn && !carpetWasOn) carpetSettingsOpen = true;
        carpetWasOn = carpetOn;
        ImGui.Spacing();
        if (PanelHeader("carpetset", "浮空地板设置", ref carpetSettingsOpen, carpetOn ? "已开启" : "未开启"))
            DrawCarpetBody();

        ImGui.Spacing();
        DrawAppearanceToggles();   // 外观 + 面部控制
    }

    private bool carpetSettingsOpen;   // 「移动与外观」里的浮空地板设置，开启浮空地板时自动展开
    private bool carpetWasOn;

    private void DrawEmotesBody()
    {
        BuildEmoteCatalog();
        bool inSession = relay.IsSessionActive;
        DrawCollectibleBody(
            "E", "名称或 ID…", ref emoteSearch,
            EmotePlaying?.Invoke() ?? false, "播放", "停止", "emote", "stop",
            emoteCatalog!.Select(e => (e.id, e.name)),
            HMSyncConfig.BuildPinnedRecent(config.FavouriteEmotes, config.RecentEmotes),
            (id, ids, s, tag, h) => DrawEmoteGrid(id, ids, s, tag, h),
            inSession);
    }

    // S322: two-column emote grid (icon + name + id per cell), replicating the in-game menu layout. Used by the
    // full catalogue AND the Favourites / Recently-played sections, and the row template for the mount list.
    // height 0 = fill remaining space; >0 = fixed height with its own scroll. idTag keeps ImGui ids unique
    // across the three grids (the same emote can appear in all of them).
    private void DrawEmoteGrid(string tableId, IReadOnlyList<uint> ids, bool inSession, string idTag, float height)
    {
        // height 0 = grow naturally and let the parent (the quadrant child) scroll - NO ScrollY, or we'd nest scrolls.
        // height >0 = a self-contained scroll region (legacy callers).
        var flags = ImGuiTableFlags.RowBg | (height > 0 ? ImGuiTableFlags.ScrollY : ImGuiTableFlags.None);
        if (!ImGui.BeginTable(tableId, 2, flags, new Vector2(0, height)))
            return;

        SuspendWrap();   // v0.7.432
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch);

        int shown = 0;
        foreach (var id in ids)
        {
            if (shown % 2 == 0) ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawEmoteCell((ushort)id, inSession, idTag);
            shown++;
        }

        ResumeWrap();
        ImGui.EndTable();
    }

    // S322: one emote as a grid cell - [star] [icon] Name #id. The star toggles favourite; the name plays on
    // click. A locked emote out of session is greyed + inert (forcing it would only fake a local unlock; in a
    // session it syncs to peers). idTag disambiguates the ImGui ids between the favourites/recents/full grids.
    private void DrawEmoteCell(ushort id, bool inSession, string idTag)
    {
        if (emoteById == null || !emoteById.TryGetValue(id, out var info))
            return;

        DrawFavStar(id, idTag);
        ImGui.SameLine(0, 3);
        if (info.icon > 0)
        {
            DrawEmoteIcon(info.icon, 18f);
            ImGui.SameLine(0, 4);
        }

        bool unlocked = CanUseEmote?.Invoke(id) ?? true;
        ImGui.AlignTextToFramePadding();
        if (inSession || unlocked)
        {
            if (ImGui.Selectable(info.name + "  #" + id + "##cell" + idTag + id))
                RunCommand?.Invoke("emote", id.ToString());
        }
        else
        {
            ImGui.TextDisabled(info.name + "  #" + id);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("不在会话中");
        }
    }

    // S322: clickable star toggling an emote's favourite state (gold = favourited, hollow = not). Fixed width
    // so it sits inline before the icon/name. idTag keeps the id unique across the favourites/recents/full grids.
    private void DrawFavStar(ushort id, string idTag)
    {
        bool fav = config.FavouriteEmotes.Contains(id);
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text,
            fav ? new Vector4(1f, 0.82f, 0.2f, 1f) : new Vector4(0.45f, 0.45f, 0.45f, 1f));
        if (ImGui.Selectable((fav ? "\u2605" : "\u2606") + "##fav" + idTag + id, false, ImGuiSelectableFlags.None, new Vector2(16, 0)))
            config.ToggleFavouriteEmote(id);
        ImGui.PopStyleColor();
    }

    // S322: draw an emote's game icon at a square size (no-op if missing).
    private void DrawEmoteIcon(uint icon, float size)
    {
        if (icon > 0
            && textureProvider.TryGetFromGameIcon(new GameIconLookup(icon), out var sharedTex)
            && sharedTex.TryGetWrap(out var wrap, out _))
            ImGui.Image(wrap.Handle, new Vector2(size, size));
    }

    // S322: a thin full-width handle drawn directly under a fixed-height grid; drag it to resize that grid.
    // The height is mutated live while dragging (get/set close over the section's config field) and persisted
    // once on release (onRelease). Clamped to a sane band. Reused by both quick grids on both tabs.
    private void GridResizeHandle(string id, Func<float> get, System.Action<float> set, System.Action onRelease)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.32f, 0.32f, 0.36f, 0.55f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.45f, 0.45f, 0.52f, 0.85f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, new Vector4(0.55f, 0.55f, 0.62f, 1f));
        ImGui.Button(id, new Vector2(-1f, 4f));
        ImGui.PopStyleColor(3);

        if (ImGui.IsItemHovered() || ImGui.IsItemActive())
            ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeNs);
        if (ImGui.IsItemActive())
            set(Math.Clamp(get() + ImGui.GetIO().MouseDelta.Y, 40f, 400f));
        if (ImGui.IsItemDeactivated())
            onRelease();
    }

    private void BuildEmoteCatalog()
    {
        if (emoteCatalog != null) return;
        emoteCatalog = new List<(ushort, string, uint, bool)>();
        emoteById = new Dictionary<ushort, (string, uint, bool)>();

        var sheet = dataManager.GetExcelSheet<Emote>();
        if (sheet == null) return;

        // v0.7.389 - exclude POSTURE-EXIT TRANSITIONS from the clickable list.
        // EmoteMode rows pair a posture with its exit: {StartEmote 50 Sit, EndEmote 51 Stand Up} and
        // {StartEmote 52 Sit on Ground, EndEmote 53 Stand Up}. 51 and 53 are not standalone emotes -
        // they are the second half of a state-machine transition, they carry NO TextCommand (the game
        // never lets a player invoke them directly), and firing one from the grid initiates a hidden
        // stand-up whose FIRST FRAME is seated. The engine then finishes it and tries to return to a
        // "default" that is now corrupted: the character re-seats itself and slides on movement.
        //
        // That is engine behaviour rather than an HMS bug - nobody stands up via an emote in normal
        // play, they use movement keys, jump or mouse - so the fix is to stop offering the button.
        // Still reachable via `/hms emote 51` for anyone deliberately probing.
        //
        // Derived, not hardcoded: any emote that appears as an EmoteMode.EndEmote and never as a
        // StartEmote. Across the whole sheet that is exactly {51, 53, 89} - 89 being a nameless row
        // already dropped by the name check below. Self-maintaining if a new posture pair is added.
        var exitTransitions = new HashSet<uint>();
        var starts = new HashSet<uint>();
        var modes = dataManager.GetExcelSheet<EmoteMode>();
        if (modes != null)
        {
            foreach (var m in modes) { if (m.StartEmote.RowId != 0) starts.Add(m.StartEmote.RowId); }
            foreach (var m in modes)
            {
                var end = m.EndEmote.RowId;
                if (end != 0 && !starts.Contains(end)) exitTransitions.Add(end);
            }
        }

        foreach (var row in sheet)
        {
            if (row.RowId == 0 || row.RowId > ushort.MaxValue) continue;
            if (exitTransitions.Contains(row.RowId)) continue;   // posture-exit half - see above
            var name = row.Name.ToString();
            if (string.IsNullOrWhiteSpace(name)) continue;
            // Skip placeholder rows with no animation timeline.
            if (row.ActionTimeline[0].RowId == 0) continue;

            bool looped = (row.EmoteMode.ValueNullable?.ConditionMode ?? 0) != 0;
            emoteCatalog.Add(((ushort)row.RowId, name, (uint)row.Icon, looped));
            emoteById[(ushort)row.RowId] = (name, (uint)row.Icon, looped);
        }
    }

    // S322: Minions tab - same interface as Emotes (favourites + recently-summoned grids over the full
    // Companion catalogue). Summoning routes through /hms minion, syncs to peers via the MinionId wire field,
    // and the host's already-summoned minion replicates on join through the same capture path. Locked minions
    // are greyed + inert out of session; summonable + synced inside one. (Shares the row shape with the Emotes
    // tab - both fold into one shared picker at the character-management consolidation.)
    private void DrawMinionsBody()
    {
        BuildMinionCatalog();
        bool inSession = relay.IsSessionActive;
        DrawCollectibleBody(
            "M", "名称或 ID…", ref minionSearch,
            MinionOut?.Invoke() ?? false, "召唤", "收回", "minion", "0",
            minionCatalog!.Select(e => (e.id, e.name)),
            HMSyncConfig.BuildPinnedRecent(config.FavouriteMinions, config.RecentMinions),
            (id, ids, s, tag, h) => DrawMinionGrid(id, ids, s, tag, h),
            inSession);
    }

    // S322: two-column minion grid - mirror of DrawEmoteGrid. Folds into the shared picker at consolidation.
    private void DrawMinionGrid(string tableId, IReadOnlyList<uint> ids, bool inSession, string idTag, float height)
    {
        var flags = ImGuiTableFlags.RowBg | (height > 0 ? ImGuiTableFlags.ScrollY : ImGuiTableFlags.None);
        if (!ImGui.BeginTable(tableId, 2, flags, new Vector2(0, height)))
            return;

        SuspendWrap();   // v0.7.432
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch);

        int shown = 0;
        foreach (var id in ids)
        {
            if (shown % 2 == 0) ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawMinionCell((ushort)id, inSession, idTag);
            shown++;
        }

        ResumeWrap();
        ImGui.EndTable();
    }

    // S322: one minion as a grid cell - [star] [icon] Name #id. Mirror of DrawEmoteCell, against the minion
    // favourites + the minion unlock hook + the /hms minion verb. Reuses DrawEmoteIcon (generic icon draw).
    private void DrawMinionCell(ushort id, bool inSession, string idTag)
    {
        if (minionById == null || !minionById.TryGetValue(id, out var info))
            return;

        bool fav = config.FavouriteMinions.Contains(id);
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text,
            fav ? new Vector4(1f, 0.82f, 0.2f, 1f) : new Vector4(0.45f, 0.45f, 0.45f, 1f));
        if (ImGui.Selectable((fav ? "\u2605" : "\u2606") + "##fav" + idTag + id, false, ImGuiSelectableFlags.None, new Vector2(16, 0)))
            config.ToggleFavouriteMinion(id);
        ImGui.PopStyleColor();

        ImGui.SameLine(0, 3);
        if (info.icon > 0)
        {
            DrawEmoteIcon(info.icon, 18f);
            ImGui.SameLine(0, 4);
        }

        bool unlocked = CanUseMinion?.Invoke(id) ?? true;
        ImGui.AlignTextToFramePadding();
        if (inSession || unlocked)
        {
            if (ImGui.Selectable(info.name + "  #" + id + "##cell" + idTag + id))
                RunCommand?.Invoke("minion", id.ToString());
        }
        else
        {
            ImGui.TextDisabled(info.name + "  #" + id);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("不在会话中");
        }
    }

    private void BuildMinionCatalog()
    {
        if (minionCatalog != null) return;
        minionCatalog = new List<(ushort, string, uint, bool)>();
        minionById = new Dictionary<ushort, (string, uint)>();

        var sheet = dataManager.GetExcelSheet<Companion>();
        if (sheet == null) return;

        foreach (var row in sheet)
        {
            if (row.RowId == 0 || row.RowId > ushort.MaxValue) continue;
            var name = row.Singular.ToString();
            if (string.IsNullOrWhiteSpace(name)) continue;
            // Minion icons live in the 64000+ range (HaselDebug ref: 64000 + Companion.Icon).
            uint icon = 64000u + (uint)row.Icon;
            minionCatalog.Add(((ushort)row.RowId, name, icon, false));
            minionById[(ushort)row.RowId] = (name, icon);
        }
    }

    // S322k: ornament catalogue for the Accessories tab - id + name from the Ornament sheet. Minimal filter
    // (valid id + non-empty name) so nothing real is hidden; the whole point is finding ids Hasel doesn't show.
    private void BuildOrnamentCatalog()
    {
        if (ornamentCatalog != null) return;
        ornamentCatalog = new List<(ushort, string, uint)>();
        ornamentById = new Dictionary<ushort, (string, uint)>();

        var sheet = dataManager.GetExcelSheet<Ornament>();
        if (sheet == null) return;

        foreach (var row in sheet)
        {
            if (row.RowId == 0 || row.RowId > ushort.MaxValue) continue;
            var name = row.Singular.ToString();
            if (string.IsNullOrWhiteSpace(name)) continue;
            uint icon = (uint)row.Icon;   // Ornament sheet stores the full icon id (unlike Companion's 64000+offset)
            ornamentCatalog.Add(((ushort)row.RowId, name, icon));
            ornamentById[(ushort)row.RowId] = (name, icon);
        }
    }

    // S322k: Accessories (fashion accessory / ornament) tab - same layout as Emotes/Minions: favourites +
    // history grids over the full catalogue, two columns, icons, star-to-bookmark. Hasel doesn't expose ornament
    // ids, so this doubles as the id reference. Equipping routes through /hms accessory and syncs via OrnamentId.
    private void DrawAccessoriesBody()
    {
        BuildOrnamentCatalog();
        bool inSession = relay.IsSessionActive;
        DrawCollectibleBody(
            "O", "名称或 ID…", ref ornamentSearch,
            OrnamentOut?.Invoke() ?? false, "装备", "卸下", "accessory", "0",
            ornamentCatalog!.Select(e => (e.id, e.name)),
            HMSyncConfig.BuildPinnedRecent(config.FavouriteOrnaments, config.RecentOrnaments),
            (id, ids, s, tag, h) => DrawOrnamentGrid(id, ids, s, tag, h),
            inSession);
    }

    // S322k: two-column ornament grid - mirror of DrawMinionGrid. Folds into the shared picker at consolidation.
    private void DrawOrnamentGrid(string tableId, IReadOnlyList<uint> ids, bool inSession, string idTag, float height)
    {
        var flags = ImGuiTableFlags.RowBg | (height > 0 ? ImGuiTableFlags.ScrollY : ImGuiTableFlags.None);
        if (!ImGui.BeginTable(tableId, 2, flags, new Vector2(0, height)))
            return;

        SuspendWrap();   // v0.7.432
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch);

        int shown = 0;
        foreach (var id in ids)
        {
            if (shown % 2 == 0) ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawOrnamentCell((ushort)id, inSession, idTag);
            shown++;
        }

        ResumeWrap();
        ImGui.EndTable();
    }

    // S322k: one ornament as a grid cell - [star] [icon] Name #id. Mirror of DrawMinionCell, against the ornament
    // favourites + the ornament unlock hook + the /hms accessory verb. Reuses DrawEmoteIcon (generic icon draw).
    private void DrawOrnamentCell(ushort id, bool inSession, string idTag)
    {
        if (ornamentById == null || !ornamentById.TryGetValue(id, out var info))
            return;

        bool fav = config.FavouriteOrnaments.Contains(id);
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text,
            fav ? new Vector4(1f, 0.82f, 0.2f, 1f) : new Vector4(0.45f, 0.45f, 0.45f, 1f));
        if (ImGui.Selectable((fav ? "\u2605" : "\u2606") + "##fav" + idTag + id, false, ImGuiSelectableFlags.None, new Vector2(16, 0)))
            config.ToggleFavouriteOrnament(id);
        ImGui.PopStyleColor();

        ImGui.SameLine(0, 3);
        if (info.icon > 0)
        {
            DrawEmoteIcon(info.icon, 18f);
            ImGui.SameLine(0, 4);
        }

        bool unlocked = CanUseOrnament?.Invoke(id) ?? true;
        ImGui.AlignTextToFramePadding();
        if (inSession || unlocked)
        {
            if (ImGui.Selectable(info.name + "  #" + id + "##cell" + idTag + id))
                RunCommand?.Invoke("accessory", id.ToString());
        }
        else
        {
            ImGui.TextDisabled(info.name + "  #" + id);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("不在会话中");
        }
    }

    // S323c: mount catalogue for the Mounts tab - id + name + icon from the Mount sheet. Minimal filter
    // (valid id + non-empty name) so nothing real is hidden; mirrors BuildMinionCatalog / BuildOrnamentCatalog.
    private void BuildMountCatalog()
    {
        if (mountCatalog != null) return;
        mountCatalog = new List<(ushort, string, uint)>();
        mountById = new Dictionary<ushort, (string, uint)>();

        var sheet = dataManager.GetExcelSheet<Mount>();
        if (sheet == null) return;

        foreach (var row in sheet)
        {
            if (row.RowId == 0 || row.RowId > ushort.MaxValue) continue;
            var name = row.Singular.ToString();
            if (string.IsNullOrWhiteSpace(name)) continue;
            uint icon = (uint)row.Icon;   // Mount sheet stores the full icon id (like Ornament; unlike Companion)
            mountCatalog.Add(((ushort)row.RowId, name, icon));
            mountById[(ushort)row.RowId] = (name, icon);
        }
    }

    // S323c: Mounts tab - same layout as Emotes/Minions/Accessories: favourites + history grids over the full
    // catalogue, two columns, icons, star-to-bookmark. Mounting routes through /hms mount and syncs via MountId;
    // the front-page mount line stays as the quick id entry. Folds into the shared picker at consolidation.
    private void DrawMountsBody()
    {
        BuildMountCatalog();
        bool inSession = relay.IsSessionActive;
        DrawCollectibleBody(
            "T", "名称或 ID…", ref mountSearch,
            MountOut?.Invoke() ?? false, "骑乘", "下坐骑", "mount", "0",
            mountCatalog!.Select(e => (e.id, e.name)),
            HMSyncConfig.BuildPinnedRecent(config.FavouriteMounts, config.RecentMounts),
            (id, ids, s, tag, h) => DrawMountGrid(id, ids, s, tag, h),
            inSession);
    }

    // S323c: two-column mount grid - mirror of DrawMinionGrid. Folds into the shared picker at consolidation.
    private void DrawMountGrid(string tableId, IReadOnlyList<uint> ids, bool inSession, string idTag, float height)
    {
        var flags = ImGuiTableFlags.RowBg | (height > 0 ? ImGuiTableFlags.ScrollY : ImGuiTableFlags.None);
        if (!ImGui.BeginTable(tableId, 2, flags, new Vector2(0, height)))
            return;

        SuspendWrap();   // v0.7.432
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthStretch);

        int shown = 0;
        foreach (var id in ids)
        {
            if (shown % 2 == 0) ImGui.TableNextRow();
            ImGui.TableNextColumn();
            DrawMountCell((ushort)id, inSession, idTag);
            shown++;
        }

        ResumeWrap();
        ImGui.EndTable();
    }

    // S323c: one mount as a grid cell - [star] [icon] Name #id. Mirror of DrawMinionCell, against the mount
    // favourites + the mount unlock hook + the /hms mount verb. Reuses DrawEmoteIcon (generic icon draw).
    private void DrawMountCell(ushort id, bool inSession, string idTag)
    {
        if (mountById == null || !mountById.TryGetValue(id, out var info))
            return;

        bool fav = config.FavouriteMounts.Contains(id);
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text,
            fav ? new Vector4(1f, 0.82f, 0.2f, 1f) : new Vector4(0.45f, 0.45f, 0.45f, 1f));
        if (ImGui.Selectable((fav ? "\u2605" : "\u2606") + "##fav" + idTag + id, false, ImGuiSelectableFlags.None, new Vector2(16, 0)))
            config.ToggleFavouriteMount(id);
        ImGui.PopStyleColor();

        ImGui.SameLine(0, 3);
        if (info.icon > 0)
        {
            DrawEmoteIcon(info.icon, 18f);
            ImGui.SameLine(0, 4);
        }

        bool unlocked = CanUseMount?.Invoke(id) ?? true;
        ImGui.AlignTextToFramePadding();
        if (inSession || unlocked)
        {
            if (ImGui.Selectable(info.name + "  #" + id + "##cell" + idTag + id))
                RunCommand?.Invoke("mount", id.ToString());
        }
        else
        {
            ImGui.TextDisabled(info.name + "  #" + id);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("不在会话中");
        }
    }
}

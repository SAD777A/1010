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

// 收藏夹页：拍照场景库的卡片、表单、标签和导入导出。
public partial class HMSyncUI
{
    // 「地图」页的分段：false = 地图目录，true = ★ 收藏夹。
    private bool mapsShowFavorites;

    // 跳到「地图 → ★ 收藏夹」（打开窗口的默认页、「★ 收藏当前」、地图行的「已收藏」共用）。
    private void FocusFavorites()
    {
        focusZonesTab = true;
        focusSessionTab = false;
        mapsShowFavorites = true;
    }

    // ── ★ 收藏夹：拍照场景库（「地图」页的第二个分段）──────────────────────────────────────────────────────────────
    // 搜索 + 标签筛选 + 内联新建表单 + 卡片列表（加载 / 用现场覆盖 / 分享 / 编辑 / 删除）+ 分享码导入导出。
    private void DrawFavoritesBody()
    {
        var all = config.PhotoBookmarks;
        var style = ImGui.GetStyle();

        // 搜索框 +「+ 收藏当前」（再点一次收起表单）。
        const string addLabel = "+ 收藏当前";
        float addW = ImGui.CalcTextSize(addLabel).X + style.FramePadding.X * 2f;
        ImGui.SetNextItemWidth(-(addW + 6f));
        ImGui.InputTextWithHint("##favsearch", "搜索名称、地图、标签、备注或 ID…", ref favSearch, 64);
        ImGui.SameLine(0f, 6f);
        if (favFormOpen)
        {
            if (ImGui.Button("收起##favadd", new Vector2(addW, 0f))) favFormOpen = false;
        }
        else if (PrimaryButton(addLabel + "##favadd", new Vector2(addW, 0f))) OpenFavoriteForm();

        // 标签筛选胶囊：全部 + 已有标签 + 仅看置顶。
        var tags = PhotoBookmarkCodec.DistinctTags(all);
        if (favActiveTag != PhotoBookmarkCodec.AllTag && !tags.Contains(favActiveTag)) favActiveTag = PhotoBookmarkCodec.AllTag;
        {
            float avail = ImGui.GetContentRegionAvail().X, x = 0f; const float gap = 6f;
            bool first = true;
            bool Chip(string label, string id, bool on)
            {
                float w = ImGui.CalcTextSize(label).X + style.FramePadding.X * 2f + 4f;
                if (!first) { if (x + gap + w > avail) x = 0f; else { ImGui.SameLine(0f, gap); x += gap; } }
                first = false;
                PushChipColors(on, false);
                bool clicked = ImGui.Button(label + "##" + id, new Vector2(w, 0f));
                ImGui.PopStyleColor(4);
                x += w;
                return clicked;
            }
            if (Chip(PhotoBookmarkCodec.AllTag, "favtagall", favActiveTag == PhotoBookmarkCodec.AllTag)) favActiveTag = PhotoBookmarkCodec.AllTag;
            for (int i = 0; i < tags.Count; i++)
                if (Chip(tags[i], "favtag" + i, favActiveTag == tags[i])) favActiveTag = tags[i];
            if (Chip("★ 仅看置顶", "favpinned", favOnlyPinned)) favOnlyPinned = !favOnlyPinned;
        }
        ImGui.Spacing();

        if (favFormOpen) DrawFavoriteForm();

        // 临时状态反馈条（导入结果、复制分享码、删除等）。
        if (DateTime.UtcNow < favStatusUntil && favStatus.Length > 0)
        {
            var col = favStatusError ? new Vector4(0.95f, 0.45f, 0.45f, 1f) : new Vector4(0.45f, 0.88f, 0.60f, 1f);
            ImGui.TextColored(col, (favStatusError ? "⚠ " : "● ") + favStatus);
        }

        var shown = PhotoBookmarkCodec.FilterAndSort(all, favSearch, favActiveTag, favOnlyPinned);
        if (all.Count == 0)
        {
            ImGui.Spacing();
            ImGui.TextDisabled("还没有拍照收藏。站到喜欢的机位，调好天气、时间和机关后点「+ 收藏当前」，");
            ImGui.TextDisabled("以后一键就能回到这个场景；也可以在「地图」页给地图或过场点「+收藏」，或导入别人的分享码。");
        }
        else if (shown.Count == 0)
            ImGui.TextDisabled("没有匹配的收藏。");

        PhotoBookmark? toDelete = null;
        foreach (var bm in shown)
            if (DrawFavoriteCard(bm)) toDelete = bm;
        if (toDelete != null)
        {
            all.Remove(toDelete);
            if (favEditId == toDelete.Id) favEditId = null;
            config.Save();
            SetFavStatus("已删除「" + toDelete.Name + "」。", false);
        }

        // 底部工具栏：数量 + 导出全部 + 导入分享码。
        ImGui.Spacing();
        InsetSeparator();
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(shown.Count == all.Count ? "共 " + all.Count + " 个收藏" : "显示 " + shown.Count + " / " + all.Count + " 个收藏");
        ImGui.SameLine(0f, 10f);
        bool any = all.Count > 0;
        if (!any) ImGui.BeginDisabled();
        if (ImGui.Button("导出全部##favexport"))
        {
            ImGui.SetClipboardText(PhotoBookmarkCodec.EncodeShareCode(all));
            SetFavStatus("已复制全部 " + all.Count + " 个收藏的分享码到剪贴板。", false);
        }
        if (!any) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("把全部收藏编码为 HMS1 分享码并复制到剪贴板。");
        ImGui.SameLine(0f, 6f);
        if (ImGui.Button("导入分享码##favimport")) ImportFavoritesFromClipboard();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("读取剪贴板里的 HMS1 分享码并合并进收藏夹（同名同场景的会跳过）。");
    }

    // 置顶收藏的快捷胶囊：点一下直接加载（与卡片上的「加载」同一路径）。精简模式和会话页共用；返回画出的数量。
    // 成员没有换图权，调用方不画这一行。
    private int DrawPinnedFavoriteChips(int max)
    {
        float avail = ImGui.GetContentRegionAvail().X, x = 0f; const float gap = 6f;
        int n = 0;
        foreach (var bm in config.PhotoBookmarks.Where(b => b.Pinned).Take(max))
        {
            string label = "★ " + FitText(bm.Name.Length > 0 ? bm.Name : bm.ZoneDisplayName, 150f);
            float w = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2f;
            if (n > 0) { if (x + gap + w > avail) x = 0f; else { ImGui.SameLine(0f, gap); x += gap; } }
            PushChipColors(false, true);
            if (ImGui.Button(label + "##pinfav" + bm.Id, new Vector2(w, 0f)))
            {
                LoadPhotoBookmark?.Invoke(bm);
                SetFavStatus("正在载入「" + bm.Name + "」…", false);
            }
            ImGui.PopStyleColor(4);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(bm.Name + "\n" + bm.ZoneDisplayName + "\n点击加载这个收藏场景");
            x += w;
            n++;
        }
        return n;
    }

    // 内联“收藏当前拍照场景”表单（套用 BeginPanel 卡片；列表卡片不在面板里，不会嵌套）。
    private void DrawFavoriteForm()
    {
        BeginPanel("★ 收藏当前拍照场景");
        var (sceneName, sceneId) = CurrentSceneInfo();
        ImGui.TextDisabled("当前：" + sceneName + (sceneId.Length > 0 ? " · " + sceneId : ""));

        ImGui.SetNextItemWidth(-PanelPad);
        ImGui.InputTextWithHint("##favformname", "别名（留空则用地图名）", ref favFormName, PhotoBookmarkCodec.MaxNameLength * 4);
        DrawTagPicker("favform", ref favFormTag);
        ImGui.SetNextItemWidth(-PanelPad);
        ImGui.InputTextWithHint("##favformnote", "备注（可选）", ref favFormNote, PhotoBookmarkCodec.MaxNoteLength * 4);

        ImGui.TextDisabled("保存内容");
        ImGui.Checkbox("机位##favformpos", ref favFormPos);
        ImGui.SameLine(0f, 12f);
        ImGui.Checkbox("天气与时间##favformwx", ref favFormWeatherTime);
        ImGui.SameLine(0f, 12f);
        ImGui.Checkbox("BGM与灯光##favformatm", ref favFormAtmos);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("BGM、熄灯、隐藏特效、隐藏 NPC 与任务标记。");
        ImGui.SameLine(0f, 12f);
        ImGui.Checkbox("机关与图层##favformfx", ref favFormEffects);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("机关状态、节日装饰、隐藏的场景图层与机关物体显隐（只对已加载的虚拟地图有效）。");

        ImGui.Spacing();
        if (PrimaryButton("保存收藏##favformsave", new Vector2(110f, 0f)))
        {
            var req = new PhotoBookmarkCaptureRequest
            {
                Name = favFormName, Tag = favFormTag, Note = favFormNote,
                ApplyPosition = favFormPos, ApplyWeatherTime = favFormWeatherTime,
                ApplyAtmosphere = favFormAtmos, ApplyMapEffects = favFormEffects,
                HiddenLayers = CurrentHiddenLayerIds(),
            };
            var bm = CapturePhotoBookmark?.Invoke(req);
            if (bm == null || !PhotoBookmarkCodec.Sanitize(bm))
                SetFavStatus("当前不在任何地图中，无法收藏。", true);
            else
            {
                config.PhotoBookmarks.Insert(0, bm);
                config.Save();
                favFormOpen = false;
                favActiveTag = PhotoBookmarkCodec.AllTag;
                favOnlyPinned = false;
                favSearch = "";
                SetFavStatus("已收藏「" + bm.Name + "」。", false);
            }
        }
        ImGui.SameLine(0f, 8f);
        if (ImGui.Button("取消##favformcancel", new Vector2(80f, 0f))) favFormOpen = false;
        EndPanel();
    }

    // 标签选择：左侧下拉（预设标签 + 已有标签），右侧可直接输入自定义标签。
    private void DrawTagPicker(string id, ref string tag)
    {
        float comboW = 120f * ImGui.GetIO().FontGlobalScale;
        ImGui.SetNextItemWidth(comboW);
        string picked = tag;
        if (ImGui.BeginCombo("##" + id + "tagpick", string.IsNullOrEmpty(tag) ? PhotoBookmarkCodec.DefaultTag : tag))
        {
            var options = new List<string> { PhotoBookmarkCodec.DefaultTag };
            options.AddRange(PhotoBookmarkCodec.DefaultTags);
            foreach (var t in PhotoBookmarkCodec.DistinctTags(config.PhotoBookmarks))
                if (!options.Contains(t)) options.Add(t);
            foreach (var t in options)
                if (ImGui.Selectable(t + "##" + id + "opt" + t, t == tag)) picked = t;
            ImGui.EndCombo();
        }
        tag = picked;
        ImGui.SameLine(0f, 6f);
        ImGui.SetNextItemWidth(-PanelPad);
        ImGui.InputTextWithHint("##" + id + "tagtext", "自定义标签", ref tag, PhotoBookmarkCodec.MaxTagLength * 4);
    }

    // 一张收藏卡片。返回 true 表示用户按住 Ctrl 点了删除（由调用方在遍历结束后移除）。
    private bool DrawFavoriteCard(PhotoBookmark bm)
    {
        var acc = Accent();
        bool velvet = config.UseVelvetRoseTheme;
        var style = ImGui.GetStyle();
        var dl = ImGui.GetWindowDrawList();
        bool delete = false;
        const float pad = 10f;

        var start = ImGui.GetCursorScreenPos();
        float cardW = ImGui.GetContentRegionAvail().X;
        dl.ChannelsSplit(2);
        dl.ChannelsSetCurrent(1);   // 控件在前景通道，卡片底和描边最后补到背景通道
        ImGui.PushID("favcard" + bm.Id);
        ImGui.Dummy(new Vector2(0f, 3f));
        ImGui.Indent(pad);

        // 第一行：置顶星标 + 别名 + 标签徽章 …… 右侧动作组（加载 + 4 个等宽图标按钮）。
        float fh = ImGui.GetFrameHeight();
        float loadW = ImGui.CalcTextSize("加载").X + style.FramePadding.X * 2f;
        const float gap = 4f;
        float groupW = loadW + fh * 4f + gap * 4f;
        float rowX = ImGui.GetCursorPosX();
        float rowAvail = cardW - pad * 2f;

        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, bm.Pinned ? acc : DimGlyph());
        if (ImGui.Selectable((bm.Pinned ? "★" : "☆") + "##pin", false, ImGuiSelectableFlags.None, new Vector2(16f, 0f)))
        {
            bm.Pinned = !bm.Pinned;
            config.Save();
        }
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(bm.Pinned ? "取消置顶" : "置顶");

        ImGui.SameLine(0f, 6f);
        float tagW = ImGui.CalcTextSize(bm.Tag).X + 12f;
        float nameMax = rowAvail - groupW - (16f + 6f) - tagW - 16f;
        string name = FitText(bm.Name, nameMax);
        ImGui.PushTextWrapPos(-1f);
        ImGui.TextColored(velvet ? VelvetText : new Vector4(0.95f, 0.95f, 0.97f, 1f), name);
        ImGui.PopTextWrapPos();
        if (name != bm.Name && ImGui.IsItemHovered()) ImGui.SetTooltip(bm.Name);
        ImGui.SameLine(0f, 8f);
        DrawBadge(bm.Tag, acc);

        ImGui.SameLine();
        ImGui.SetCursorPosX(Math.Max(ImGui.GetCursorPosX(), rowX + rowAvail - groupW));
        bool canLoad = !relay.IsSessionActive || relay.HasMapAuthority;
        if (PrimaryButton("加载##load", new Vector2(loadW, 0f), canLoad))
        {
            LoadPhotoBookmark?.Invoke(bm);
            SetFavStatus("正在载入「" + bm.Name + "」…", false);
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(canLoad ? "加载场景并还原保存的机位、天气、时间与机关" : "只有房主或单人模式下才能加载收藏场景");
        ImGui.SameLine(0f, gap);
        if (ImGuiComponents.IconButton("##upd", FontAwesomeIcon.Sync, new Vector2(fh, fh))) UpdateFavoriteFromScene(bm);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("用当前现场覆盖更新：地图、机位、天气、时间与机关");
        ImGui.SameLine(0f, gap);
        if (ImGuiComponents.IconButton("##share", FontAwesomeIcon.ShareAlt, new Vector2(fh, fh)))
        {
            ImGui.SetClipboardText(PhotoBookmarkCodec.EncodeShareCode(new[] { bm }));
            SetFavStatus("已复制「" + bm.Name + "」的分享码到剪贴板。", false);
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("复制这一条收藏的 HMS1 分享码");
        ImGui.SameLine(0f, gap);
        bool editing = favEditId == bm.Id;
        if (ImGuiComponents.IconButton("##edit", FontAwesomeIcon.Pen, new Vector2(fh, fh)))
        {
            if (editing) favEditId = null;
            else { favEditId = bm.Id; favEditName = bm.Name; favEditTag = bm.Tag; favEditNote = bm.Note; }
            editing = !editing;
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(editing ? "收起编辑" : "编辑名称、标签与备注");
        ImGui.SameLine(0f, gap);
        bool ctrl = ImGui.GetIO().KeyCtrl;
        if (!ctrl) ImGui.BeginDisabled();
        if (ImGuiComponents.IconButton("##del", FontAwesomeIcon.Times, new Vector2(fh, fh))) delete = true;
        if (!ctrl) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip("按住 Ctrl 删除");

        // 第二行：地图/舞台名 + #ID + 类型。
        string idText = bm.TerritoryId != 0 ? "#" + bm.TerritoryId : "#" + StageTag(bm.StageBg);
        string kind = !string.IsNullOrEmpty(bm.StageBg) ? "过场舞台" : bm.LayoutKey != 0 ? "布局版本 " + bm.LayoutKey : "普通地图";
        string zoneName = bm.ZoneDisplayName.Length > 0 ? bm.ZoneDisplayName : (MapSettings?.GetZoneName(bm.TerritoryId) ?? "");
        ImGui.PushTextWrapPos(-1f);
        ImGui.TextDisabled(FitText(zoneName + "  " + idText + "  · " + kind, rowAvail));
        ImGui.PopTextWrapPos();

        // 第三行：只列出勾选生效的内容。
        DrawInfoPills(FavoriteSummary(bm), rowAvail);

        // 第四行：备注，或内联编辑。
        if (editing)
        {
            ImGui.Spacing();
            ImGui.SetNextItemWidth(-pad);
            ImGui.InputTextWithHint("##editname", "别名", ref favEditName, PhotoBookmarkCodec.MaxNameLength * 4);
            DrawTagPicker("favedit", ref favEditTag);
            ImGui.SetNextItemWidth(-pad);
            ImGui.InputTextWithHint("##editnote", "备注（可选）", ref favEditNote, PhotoBookmarkCodec.MaxNoteLength * 4);
            if (PrimaryButton("保存##editsave", new Vector2(80f, 0f)))
            {
                bm.Name = favEditName;
                bm.Tag = favEditTag;
                bm.Note = favEditNote;
                PhotoBookmarkCodec.Sanitize(bm);
                bm.UpdatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                config.Save();
                favEditId = null;
            }
            ImGui.SameLine(0f, 8f);
            if (ImGui.Button("取消##editcancel", new Vector2(80f, 0f))) favEditId = null;
        }
        else if (bm.Note.Length > 0)
        {
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + rowAvail);
            ImGui.TextColored(velvet ? new Vector4(0.80f, 0.72f, 0.78f, 1f) : new Vector4(0.70f, 0.72f, 0.78f, 1f), bm.Note);
            ImGui.PopTextWrapPos();
        }

        ImGui.Unindent(pad);
        ImGui.Dummy(new Vector2(0f, 3f));
        var end = ImGui.GetCursorScreenPos();
        ImGui.PopID();

        dl.ChannelsSetCurrent(0);
        var max = new Vector2(start.X + cardW, end.Y);
        var cardBg = velvet ? VelvetCard : new Vector4(0.12f, 0.13f, 0.15f, 0.90f);
        var border = velvet ? new Vector4(acc.X, acc.Y, acc.Z, 0.24f) : new Vector4(0.32f, 0.34f, 0.40f, 0.85f);
        dl.AddRectFilled(start, max, ImGui.GetColorU32(cardBg), 6f);
        dl.AddRect(start, max, ImGui.GetColorU32(border), 6f);
        if (bm.Pinned)   // 置顶卡片左侧 3px 主色竖条
            dl.AddRectFilled(new Vector2(start.X + 1f, start.Y + 5f), new Vector2(start.X + 4f, end.Y - 5f), ImGui.GetColorU32(acc), 1.5f);
        dl.ChannelsMerge();
        ImGui.Dummy(new Vector2(0f, 2f));
        return delete;
    }

    // 卡片第三行的信息胶囊：只展示该收藏勾选生效的项。
    private List<string> FavoriteSummary(PhotoBookmark bm)
    {
        var pills = new List<string>();
        if (bm.ApplyWeather)
            pills.Add("天气: " + (MapSettings?.WeatherName(bm.WeatherId) ?? bm.WeatherId.ToString()));
        if (bm.ApplyTime)
            pills.Add(bm.TimeFrozen ? "时间: " + bm.EorzeaHour.ToString("D2") + ":" + bm.EorzeaMinute.ToString("D2") : "时间: 自然流动");
        if (bm.ApplyPosition && bm.Position is { Length: >= 3 } p)
            pills.Add("机位: " + p[0].ToString("F0") + ", " + p[1].ToString("F0") + ", " + p[2].ToString("F0"));
        if (bm.ApplyAtmosphere)
        {
            if (bm.BgmId == 1) pills.Add("静音");
            else if (bm.BgmId > 1) pills.Add("BGM: " + (MapSettings?.BgmName(bm.BgmId) ?? bm.BgmId.ToString()));
            if (bm.StageLightsOut) pills.Add("熄灯");
            if (bm.HideVfx) pills.Add("隐藏特效");
            if (bm.RemoveNpcs) pills.Add("隐藏 NPC");
            if (bm.HideQuestSigns) pills.Add("隐藏任务标记");
        }
        if (bm.ApplyMapEffects)
        {
            if (bm.Effects.Count > 0) pills.Add("机关: " + bm.Effects.Count + "项");
            if (bm.HiddenLayers.Count > 0) pills.Add("隐藏图层: " + bm.HiddenLayers.Count);
            if (bm.Festivals.Count > 0) pills.Add("节日: " + bm.Festivals.Count);
        }
        if (pills.Count == 0) pills.Add("仅场景");
        return pills;
    }

    // 圆角胶囊（与文字同一行）。
    private void DrawBadge(string text, Vector4 color)
    {
        var ts = ImGui.CalcTextSize(text);
        var size = new Vector2(ts.X + 12f, ts.Y + 2f);
        float yOff = (ImGui.GetFrameHeight() - size.Y) * 0.5f;
        var pos = ImGui.GetCursorScreenPos() + new Vector2(0f, Math.Max(0f, yOff));
        var dl = ImGui.GetWindowDrawList();
        dl.AddRectFilled(pos, pos + size, ImGui.GetColorU32(new Vector4(color.X, color.Y, color.Z, 0.20f)), size.Y * 0.5f);
        dl.AddText(pos + new Vector2(6f, 1f), ImGui.GetColorU32(Lighten(color, 1.08f)), text);
        ImGui.Dummy(new Vector2(size.X, ImGui.GetFrameHeight()));
    }

    // 一行可折行的信息胶囊。
    private void DrawInfoPills(List<string> pills, float avail)
    {
        var dl = ImGui.GetWindowDrawList();
        var bg = config.UseVelvetRoseTheme ? new Vector4(0.20f, 0.16f, 0.22f, 1f) : new Vector4(0.18f, 0.19f, 0.22f, 1f);
        var fg = config.UseVelvetRoseTheme ? new Vector4(0.88f, 0.80f, 0.85f, 1f) : new Vector4(0.80f, 0.82f, 0.86f, 1f);
        float x = 0f; const float gap = 5f;
        for (int i = 0; i < pills.Count; i++)
        {
            var ts = ImGui.CalcTextSize(pills[i]);
            var size = new Vector2(ts.X + 12f, ts.Y + 4f);
            if (i > 0) { if (x + gap + size.X > avail) x = 0f; else { ImGui.SameLine(0f, gap); x += gap; } }
            var pos = ImGui.GetCursorScreenPos();
            dl.AddRectFilled(pos, pos + size, ImGui.GetColorU32(bg), size.Y * 0.5f);
            dl.AddText(pos + new Vector2(6f, 2f), ImGui.GetColorU32(fg), pills[i]);
            ImGui.Dummy(size);
            x += size.X;
        }
    }

    private static string StageTag(string? key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        int hash = key.IndexOf('#');
        string bg = hash >= 0 ? key[..hash] : key;
        int slash = bg.LastIndexOf('/');
        return slash >= 0 && slash < bg.Length - 1 ? bg[(slash + 1)..] : bg;
    }

    private List<uint> CurrentHiddenLayerIds()
    {
        SyncHiddenLayers();
        return new List<uint>(hiddenLayers.Keys);
    }

    // 跳到收藏夹并展开新建表单，预填当前场景名（状态条「★ 收藏当前」、出生点面板「★ 存为拍照收藏」共用）。
    private void OpenFavoriteForm()
    {
        showMain = true;
        FocusFavorites();
        favFormOpen = true;
        favEditId = null;
        favFormName = CurrentSceneInfo().Name;
        favFormNote = "";
        if (string.IsNullOrWhiteSpace(favFormTag)) favFormTag = PhotoBookmarkCodec.DefaultTag;
    }

    // ↻：用当前现场覆盖该收藏的场景与状态，保留 Id、别名、标签、备注、置顶和创建时间。
    // 从地图库加的“仅场景”收藏没有机位，覆盖时顺带打开机位与天气时间。
    private void UpdateFavoriteFromScene(PhotoBookmark bm)
    {
        bool shortcut = bm.Position == null;
        var req = new PhotoBookmarkCaptureRequest
        {
            Name = bm.Name, Tag = bm.Tag, Note = bm.Note,
            ApplyPosition = bm.ApplyPosition || shortcut,
            ApplyWeatherTime = bm.ApplyWeather || bm.ApplyTime || shortcut,
            ApplyAtmosphere = bm.ApplyAtmosphere,
            ApplyMapEffects = bm.ApplyMapEffects,
            HiddenLayers = CurrentHiddenLayerIds(),
        };
        var fresh = CapturePhotoBookmark?.Invoke(req);
        if (fresh == null || !PhotoBookmarkCodec.Sanitize(fresh))
        {
            SetFavStatus("当前不在任何地图中，无法更新。", true);
            return;
        }
        bm.TerritoryId = fresh.TerritoryId;
        bm.StageBg = fresh.StageBg;
        bm.DressingRow = fresh.DressingRow;
        bm.LayoutKey = fresh.LayoutKey;
        bm.ZoneDisplayName = fresh.ZoneDisplayName;
        bm.ApplyPosition = fresh.ApplyPosition;
        bm.Position = fresh.Position;
        bm.ApplyWeather = fresh.ApplyWeather;
        bm.WeatherId = fresh.WeatherId;
        bm.WeatherDonor = fresh.WeatherDonor;
        bm.WeatherNative = fresh.WeatherNative;
        bm.ApplyTime = fresh.ApplyTime;
        bm.TimeFrozen = fresh.TimeFrozen;
        bm.EorzeaHour = fresh.EorzeaHour;
        bm.EorzeaMinute = fresh.EorzeaMinute;
        bm.ApplyAtmosphere = fresh.ApplyAtmosphere;
        bm.BgmId = fresh.BgmId;
        bm.StageLightsOut = fresh.StageLightsOut;
        bm.HideVfx = fresh.HideVfx;
        bm.RemoveNpcs = fresh.RemoveNpcs;
        bm.HideQuestSigns = fresh.HideQuestSigns;
        bm.ApplyMapEffects = fresh.ApplyMapEffects;
        bm.Effects = fresh.Effects;
        bm.Festivals = fresh.Festivals;
        bm.HiddenLayers = fresh.HiddenLayers;
        bm.ShownSlotObjects = fresh.ShownSlotObjects;
        bm.UpdatedAtUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        config.Save();
        SetFavStatus("已用当前现场更新「" + bm.Name + "」。", false);
    }

    private void ImportFavoritesFromClipboard()
    {
        string raw;
        try { raw = ImGui.GetClipboardText() ?? ""; }
        catch (Exception ex) { log.Warning("[HMSync] 读取剪贴板失败: " + ex.Message); raw = ""; }
        if (!PhotoBookmarkCodec.TryDecodeShareCode(raw, out var items, out var error))
        {
            SetFavStatus("导入失败：" + error, true);
            return;
        }
        int added = PhotoBookmarkCodec.MergeImported(config.PhotoBookmarks, items);
        if (added > 0) config.Save();
        int skipped = items.Count - added;
        SetFavStatus(added > 0
            ? "已导入 " + added + " 个收藏场景" + (skipped > 0 ? "，跳过 " + skipped + " 个重复。" : "。")
            : "分享码里的 " + items.Count + " 个收藏都已在收藏夹中。", false);
    }

    private void SetFavStatus(string text, bool error)
    {
        favStatus = text;
        favStatusError = error;
        favStatusUntil = DateTime.UtcNow.AddSeconds(5);
    }

    // 地图库快捷收藏：把一张地图或一个过场加进收藏夹（只记场景，不记机位与天气）。
    private static string MapBookmarkKey(uint tt, string? stageKey) => string.IsNullOrEmpty(stageKey) ? "t:" + tt : "s:" + stageKey;

    private HashSet<string> MapBookmarkKeys()
    {
        var keys = new HashSet<string>();
        foreach (var b in config.PhotoBookmarks)
            if (b != null) keys.Add(MapBookmarkKey(b.TerritoryId, b.StageBg));
        return keys;
    }

    private void DrawMapBookmarkCell(int column, uint tt, string? stageKey, string name, HashSet<string> keys)
    {
        ImGui.TableSetColumnIndex(column);
        string key = MapBookmarkKey(tt, stageKey);
        bool has = keys.Contains(key);
        ImGui.AlignTextToFramePadding();
        ImGui.PushStyleColor(ImGuiCol.Text, has ? Accent() : ChipText());
        bool clicked = ImGui.SmallButton((has ? "已收藏" : "+收藏") + "##mapfav" + key);
        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(has ? "已在拍照收藏夹中，点击查看" : "加入拍照收藏夹（只记场景，之后可在收藏夹里用 ↻ 记录机位与天气）");
        if (!clicked) return;
        if (has)
        {
            favSearch = name;
            favActiveTag = PhotoBookmarkCodec.AllTag;
            favOnlyPinned = false;
            FocusFavorites();
            return;
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        int hash = stageKey?.IndexOf('#') ?? -1;
        var bm = new PhotoBookmark
        {
            Name = name,
            ZoneDisplayName = name,
            Tag = string.IsNullOrEmpty(stageKey) ? PhotoBookmarkCodec.DefaultTag : "过场舞台",
            TerritoryId = tt,
            StageBg = stageKey,
            DressingRow = hash >= 0 && uint.TryParse(stageKey![(hash + 1)..], out var row) ? row : 0u,
            ApplyPosition = false,
            ApplyWeather = false,
            ApplyTime = false,
            CreatedAtUnix = now,
            UpdatedAtUnix = now,
        };
        if (!PhotoBookmarkCodec.Sanitize(bm)) return;
        config.PhotoBookmarks.Insert(0, bm);
        keys.Add(key);
        config.Save();
        SetFavStatus("已从地图库加入「" + bm.Name + "」。", false);
    }

    /// <summary>拍照收藏载入时由插件调用：把场景图层显隐对齐到收藏，并同步图层列表的勾选状态。</summary>
    public void ApplySceneLayers(uint zone, List<uint> hiddenLayerIds) =>
        ApplyPresetLayers(zone, new MapPhasePreset { HiddenLayers = new List<uint>(hiddenLayerIds) });
}

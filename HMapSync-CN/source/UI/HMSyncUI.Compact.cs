using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace HMSync.UI;

// 精简模式：主窗口收起成一组常用操作——状态行、移动和外观开关、天气和时间、置顶收藏和最近地图。
// 每一行都直接复用完整界面的绘制方法，两边的开关状态和行为完全一致。
public partial class HMSyncUI
{
    private const float CompactWidth = 500f;
    private static readonly Vector2 DefaultWindowSize = new(460, 620);

    // 切换精简模式。收起（on=true）必须在主窗口 Begin/End 之间调用，要读当前窗口尺寸；展开在任何地方调用都可以。
    private void SetCompactMode(bool on)
    {
        if (on == config.CompactMode) return;
        if (on) savedWindowSize = ImGui.GetWindowSize();
        else restoreSizePending = true;
        config.CompactMode = on;
        config.Save();
    }

    // reserveRight：状态行右侧留给爱心/展开/关闭按钮的宽度。
    private void DrawCompactBody(float reserveRight)
    {
        const float gap = 6f;
        bool canMap = !relay.IsSessionActive || relay.HasMapAuthority;

        // 状态行，占 Tab 栏的位置。
        {
            var (dot, full) = SessionStatusLine();
            ImGui.PushTextWrapPos(-1f);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(dot, "●");
            ImGui.SameLine(0f, 4f);
            string shown = FitText(full, ImGui.GetContentRegionAvail().X - reserveRight);
            ImGui.TextUnformatted(shown);
            if (shown != full && ImGui.IsItemHovered()) ImGui.SetTooltip(full);
            ImGui.PopTextWrapPos();
            ImGui.Dummy(new Vector2(0f, 2f));
        }

        // 移动（飞行 / 穿墙 / 浮空地板）+ 外观（武器 / 头盔 / 面甲），一行六个。
        {
            bool blocked = MovementBlocked();
            var mv = MovementStates();
            var ap = AppearanceStates();
            const float groupGap = 16f;
            float w = MathF.Floor((ImGui.GetContentRegionAvail().X - gap * 4f - groupGap) / 6f);
            for (int i = 0; i < 3; i++)
            {
                if (i > 0) ImGui.SameLine(0f, gap);
                MovementPill(i, w, blocked, mv);
            }
            for (int i = 0; i < 3; i++)
            {
                ImGui.SameLine(0f, i == 0 ? groupGap : gap);
                PillToggle(AppearanceLabels[i], AppearanceSubs[i], ap[i], w);
            }
            if (mv[1]) DrawNoclipSpeedSlider();
        }

        // 天气（本图天气下拉 + 天气预设小窗）和时间。成员没有天气、时间和换图的权限，这一组和下面的快捷加载不显示。
        if (canMap && MapSettings != null)
        {
            ImGui.Spacing();
            var (live, local, tt) = SceneControlContext();
            if (!live && !local)
                ImGui.TextDisabled("加载地图后才能调整天气和时间。");
            else
            {
                RefreshWeatherCacheFor(tt);
                const string presetLabel = "天气预设";
                float pw = ImGui.CalcTextSize(presetLabel).X + ImGui.GetStyle().FramePadding.X * 2f;
                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled("天气");
                ImGui.SameLine();
                DrawNativeWeatherCombo(local, Math.Max(80f, ImGui.GetContentRegionAvail().X - pw - gap));
                ImGui.SameLine(0f, gap);
                PushChipColors(weatherPresetsPoppedOut, false);
                if (ImGui.Button(presetLabel + "##cmpwx", new Vector2(pw, 0f))) weatherPresetsPoppedOut = !weatherPresetsPoppedOut;
                ImGui.PopStyleColor(4);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(weatherPresetsPoppedOut ? "关闭天气预设窗口" : "打开天气预设窗口（全部预设和城市天空变体）");

                ImGui.AlignTextToFramePadding();
                ImGui.TextDisabled("时间");
                ImGui.SameLine();
                DrawTimeControls(local, compact: true);
            }
        }

        // 置顶收藏和最近地图：点一下直接加载（未开会话时自动开单人会话）。
        ImGui.Spacing();
        int chips = 0;
        if (canMap)
        {
            chips = DrawPinnedFavoriteChips(4) + (config.RecentPlaces.Count > 0 ? DrawRecentPlaceChips(4) : 0);
            if (chips == 0) ImGui.TextDisabled("置顶的收藏和加载过的地图会显示在这里。");
        }

        // 行尾按钮「★ 收藏当前」需要完整的新建表单，点了会展开完整界面。
        const string favLabel = "★ 收藏当前";
        float favW = ImGui.CalcTextSize(favLabel).X + ImGui.GetStyle().FramePadding.X * 2f;
        if (chips > 0)
        {
            ImGui.SameLine(0f, gap);
            if (ImGui.GetContentRegionAvail().X < favW) ImGui.NewLine();
        }
        if (ImGui.Button(favLabel + "##cmpfav", new Vector2(favW, 0f)))
        {
            SetCompactMode(false);
            OpenFavoriteForm();
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("展开完整界面，把当前场景存为拍照收藏");

        // 窗口右下角：开关情感动作 / 坐骑 / 宠物 / 时尚配饰小窗。单独一行靠右，不和地图按钮混在一起。
        const string sumLabel = "动作 / 坐骑";
        float sumW = ImGui.CalcTextSize(sumLabel).X + ImGui.GetStyle().FramePadding.X * 2f + 12f;
        ImGui.Spacing();
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0f, ImGui.GetContentRegionAvail().X - sumW));
        PushChipColors(showSummonPicker, false);
        if (ImGui.Button(sumLabel + "##cmpsum", new Vector2(sumW, 0f))) showSummonPicker = !showSummonPicker;
        ImGui.PopStyleColor(4);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(showSummonPicker ? "关闭窗口" : "打开情感动作、坐骑、宠物、时尚配饰的选择窗口");
    }

    // 精简模式的「动作 / 坐骑」小窗：情感动作 / 坐骑 / 宠物 / 时尚配饰，内容与「角色」页同一套目录（搜索、最近、收藏星标）。
    // 跟随主窗口显示：主窗口关闭时一起隐藏；展开完整界面后仍可保留，关掉即可。
    private bool showSummonPicker;
    private int summonPickerChip = 1;   // 序号同 CharacterChips，1..4

    private void DrawSummonPickerWindow()
    {
        if (!showSummonPicker) return;
        using var theme = PushWindowTheme(false);
        ImGui.SetNextWindowSize(new Vector2(420, 480), ImGuiCond.FirstUseEver);
        if (ImGui.Begin("动作 / 坐骑##hmssummonpicker", ref showSummonPicker))
        {
            summonPickerChip = ChipRow(CharacterChips, 1, 5, summonPickerChip, "pickchip");
            ImGui.Separator();
            DrawCollectibleSheet(summonPickerChip);
        }
        ImGui.End();
    }
}

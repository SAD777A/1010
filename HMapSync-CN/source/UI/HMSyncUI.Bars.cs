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

// 浮空地板面板（「角色 → 浮空地板」），以及移动、外观、面部控制、浮空地板的弹出小窗和覆盖层。
public partial class HMSyncUI
{
    // v0.7.465: a section header that IS its own pop-out control. Replaces the separate grey "Pop out" button that
    // used to sit under Face Control - the label carries the affordance instead of a competing widget, so the strip
    // keeps one visual weight per section.
    //
    // Resting state is pixel-identical to the plain TextDisabled headers it replaces, so nothing shifts. On hover the
    // label lifts to the accent and gains a one-pixel underline drawn directly (no font glyph - an icon would need an
    // atlas entry we can't verify, and a trailing caret would change the resting layout). While the pop-out is open
    // the label stays lit, so the docked strip always shows whether its tear-off is live.
    //
    // Hover is computed from the text rect BEFORE drawing so the colour is correct this frame rather than one behind,
    // and gated on IsWindowHovered so an overlapping window can't light it through.
    private void PopOutHeader(string label, ref bool popped, string tip)
    {
        var grey = config.UseVelvetRoseTheme ? VelvetTextDim : new Vector4(0.52f, 0.52f, 0.55f, 1f);   // matches TextDisabled's weight in this theme
        var acc  = Accent();
        var pos  = ImGui.GetCursorScreenPos();
        var size = ImGui.CalcTextSize(label);
        bool hov = ImGui.IsWindowHovered() && ImGui.IsMouseHoveringRect(pos, new Vector2(pos.X + size.X, pos.Y + size.Y));
        bool lit = hov || popped;

        var col = lit ? Lighten(acc, 1.05f) : grey;
        ImGui.TextColored(col, label);
        if (hov)
        {
            ImGui.GetWindowDrawList().AddLine(
                new Vector2(pos.X, pos.Y + size.Y),
                new Vector2(pos.X + size.X, pos.Y + size.Y),
                ImGui.GetColorU32(col), 1f);
            ImGui.SetTooltip(popped ? "关闭" + label.ToLower() + " 弹出窗口" : tip);
        }
        if (ImGui.IsItemClicked()) popped = !popped;
    }

    // Quick-access self controls: Fly / Noclip / Carpet + Weapon / Helmet / Visor, ALL as fixed-length dot-indicator
    // buttons - a leading ● that's green when on, red when off, on a neutral button (matching the movement-toggle
    // style). Fixed width so nothing swells. Shown in host & guest (your own state is always yours to drive).
    private void DrawMovementToggles()
    {
        PopOutHeader("移动", ref showMoveBar, "弹出移动控制窗口");
        DrawMovementBody();
    }

    // Body only - shared verbatim by the docked strip and the tear-off window, so the two can't drift.
    private void DrawMovementBody()
    {
        // v0.7.445: fly / noclip / carpet all gate together on MovementResearchAllowed - true on an
        // HMS-loaded map or cutscene (movement is legitimate there) OR under research mode. On the bare
        // live zone they're a teleport-to-target cheat, so they're disabled unless research mode is on.
        bool moveBlocked = MovementBlocked();
        var on = MovementStates();
        FlexButtons(3, 78f, 6f, (i, w) => MovementPill(i, w, moveBlocked, on));
        if (moveBlocked)
            ImGui.TextDisabled("加载地图或过场场景后才能使用移动功能。");
        if (on[1]) DrawNoclipSpeedSlider();
    }

    private static readonly string[] MoveLabels = { "飞行", "穿墙", "浮空地板" };
    private static readonly string[] MoveSubs = { "fly", "noclip", "carpet" };

    private bool MovementBlocked() => !(MovementResearchAllowed?.Invoke() ?? false);

    private bool[] MovementStates() =>
        new[] { FlyActive?.Invoke() ?? false, NoclipActive?.Invoke() ?? false, CarpetActive?.Invoke() ?? false };

    // 单个移动胶囊（飞行 / 穿墙 / 浮空地板），停靠条、弹出小窗和精简模式共用。
    private void MovementPill(int i, float w, bool moveBlocked, bool[] on)
    {
        // A toggle already ON stays interactive so it can always be turned OFF (never trap an active
        // state behind the gate).
        bool blk = moveBlocked && !on[i];
        if (blk) ImGui.BeginDisabled();
        // Carpet: enabling it here also pops the tear-off control bar, so the controls are visible
        // immediately (instant learning - no need to open the tab and read). Only on enable.
        System.Action? extra = (i == 2 && !on[2]) ? () => showCarpetBar = true : null;
        PillToggle(MoveLabels[i], MoveSubs[i], on[i], w, extra);
        if (blk) ImGui.EndDisabled();
        if (blk && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip("加载地图或过场场景后才能使用移动功能。");
    }

    private void DrawNoclipSpeedSlider()
    {
        float speed = config.NoclipSpeedMultiplier;
        ImGui.SetNextItemWidth(160f * ImGui.GetIO().FontGlobalScale);
        if (ImGui.SliderFloat("飞行速度##noclipspeed", ref speed, NoclipService.MinSpeedMultiplier, NoclipService.MaxSpeedMultiplier, "%.1fx"))
            config.NoclipSpeedMultiplier = speed;
        if (ImGui.IsItemDeactivatedAfterEdit()) config.Save();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("1x 约每秒 " + NoclipService.FreeFlyBaseSpeed.ToString("0") + " 米。WASD 按镜头方向移动，空格上升，Shift 下降。\n超过 1x 只在加载的地图里生效。");
    }

    private void DrawAppearanceToggles()
    {
        PopOutHeader("外观", ref showAppearanceBar, "弹出外观控制窗口");
        DrawAppearanceBody();

        // Dynamic Face Control - its own named section, same style/padding as Movement & Appearance. Its header is
        // the pop-out control too (v0.7.465), replacing the grey "Pop out" button that used to sit below the body.
        ImGui.Spacing();
        PopOutHeader("面部控制", ref showFaceBar, "弹出面部控制窗口");
        DrawFaceControlBody(false);
    }

    // Body only - shared verbatim by the docked strip and the tear-off window.
    private void DrawAppearanceBody()
    {
        var on = AppearanceStates();
        FlexButtons(3, 78f, 6f, (i, w) => PillToggle(AppearanceLabels[i], AppearanceSubs[i], on[i], w));
    }

    private static readonly string[] AppearanceLabels = { "武器", "头盔", "面甲" };
    private static readonly string[] AppearanceSubs = { "displayarms", "displayhead", "visor" };

    private bool[] AppearanceStates()
    {
        bool glam = glamourerAvailable && glamourerKnown;
        return new[] { glam && badgeWeaponVisible, glam && badgeHatVisible, glam && badgeVisorToggled };
    }

    // A compact toggle "pill" - the state IS the pill's own colour (a green tint when on, dim when off), so there's
    // no separate lead dot. Equal-width across the row so a set of three fills it and stays aligned.
    private void PillToggle(string label, string sub, bool on, float width, System.Action? extra = null)
    {
        var acc = Accent();
        bool velvet = config.UseVelvetRoseTheme;
        var bg    = on ? Darken(acc, 0.42f) : velvet ? VelvetButton : new Vector4(0.16f, 0.17f, 0.20f, 1f);
        var bgHov = on ? Darken(acc, 0.52f) : velvet ? Blend(VelvetButton, acc, 0.22f) : new Vector4(0.22f, 0.24f, 0.28f, 1f);
        var txt   = on ? Lighten(acc, 1.05f) : velvet ? VelvetTextDim : new Vector4(0.62f, 0.66f, 0.72f, 1f);
        ImGui.PushStyleColor(ImGuiCol.Button, bg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, bgHov);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, bgHov);
        ImGui.PushStyleColor(ImGuiCol.Text, txt);
        if (ImGui.Button(label + "##pill" + sub, new Vector2(width, 0f)))
        {
            RunCommand?.Invoke(sub, null);
            extra?.Invoke();
        }
        ImGui.PopStyleColor();
        ImGui.PopStyleColor();
        ImGui.PopStyleColor();
        ImGui.PopStyleColor();
    }

    // 「角色 → 浮空地板」：the ported HCollider ground-carpet (walk on surfaces with no collision mesh).
    // Toggle + the baked-in flat preset, then finer controls. Sliders bind live to the service so
    // adjustments take effect on the next dropped patch.
    private bool carpetFineOpen;   // 精细控制默认收起
    private void DrawCarpetBody()
    {
        var c = Carpet;
        if (c == null)
        {
            ImGui.TextDisabled("地毯功能不可用。");
            return;
        }

        ImGui.TextWrapped("在没有碰撞的地方行走：界外屋顶、缝隙、虚空。" +
            "每帧在脚下铺一块平面碰撞地板，仅本地可见。");
        ImGui.Spacing();

        bool carpetBlocked = !(MovementResearchAllowed?.Invoke() ?? false);   // v0.7.445: same gate as fly/noclip
        bool on = c.On;

        // A consistent slider+number-box unit used by every tunable: [ slider ][ box ]. Box is wide enough for
        // signed decimals like -0.050. One helper keeps the rhythm identical across all rows.
        float NumBoxW = 68f;
        void SliderRow(string label, string help, System.Func<float> get, System.Action<float> set, float lo, float hi, float clampLo, float clampHi, string fmt)
        {
            ImGui.TextDisabled(label); ImGui.SameLine(); HelpMarker(help);
            float v = get();
            // Reserve PanelPad on the right so the number box doesn't clip the window edge (left already inset by BeginPanel).
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - NumBoxW - 6f - PanelPad);
            if (ImGui.SliderFloat("##sl" + label, ref v, lo, hi, fmt)) { set(v); carpetDirty = true; }
            ImGui.SameLine(0f, 6f);
            ImGui.SetNextItemWidth(NumBoxW);
            if (ImGui.InputFloat("##bx" + label, ref v, 0f, 0f, fmt)) { set(Math.Clamp(v, clampLo, clampHi)); carpetDirty = true; }
        }

        // master toggle: ON/OFF button on the LEFT, status text following. Accent-congruent; state shown on the button.
        BeginPanel(on ? "地毯 开" : "地毯 关");
        {
            if (carpetBlocked) ImGui.BeginDisabled();
            float bw = 60f;
            var tgl = on ? new Vector4(0.30f, 0.72f, 0.42f, 1f) : new Vector4(0.40f, 0.40f, 0.44f, 1f);
            ImGui.PushStyleColor(ImGuiCol.Button, tgl);
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Lighten(tgl, 1.12f));
            ImGui.PushStyleColor(ImGuiCol.ButtonActive, Darken(tgl, 0.9f));
            if (ImGui.Button((on ? "开" : "关") + "##carpettoggle", new Vector2(bw, 0))) c.Toggle();
            ImGui.PopStyleColor(3);
            if (carpetBlocked) ImGui.EndDisabled();
            ImGui.SameLine();
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled(carpetBlocked ? "请先加载地图或过场场景" : (on ? "正在脚下铺设地板" : "点击启用"));
        }
        EndPanel();

        // Rings toggle + pop-out, grouped together on the left (no far-apart stray controls).
        bool showRings = c.ShowRings;
        if (ImGui.Checkbox("显示圆圈", ref showRings)) { c.ShowRings = showRings; carpetDirty = true; }
        ImGui.SameLine(); HelpMarker("在每块生成的地板处画圈（红 = 脚下，绿 = 前方）。熟悉后可以关掉。");
        ImGui.SameLine(0f, 16f);
        {
            string popLabel = showCarpetBar ? "关闭工具栏" : "弹出工具栏";
            if (ImGui.Button(popLabel)) showCarpetBar = !showCarpetBar;
        }

        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.62f, 0.66f, 0.74f, 1f));
        ImGui.TextWrapped("骑上坐骑飞到想要的高度，开启后下坐骑走路，地毯会在脚下延伸。");
        ImGui.PopStyleColor();
        ImGui.Spacing();

        // Pitch: walking slope. Preset buttons in the SAME order as the bar (Downhill, Uphill, Flat, Drop here),
        // equal-width cells, active preset highlighted. Then the fine slider+box unit.
        BeginPanel("坡度：行走斜坡");
        {
            float g = 6f;
            // Reserve PanelPad on the right so the 4th button (Drop here) doesn't clip the panel edge.
            float pbw = (ImGui.GetContentRegionAvail().X - g * 3f - PanelPad) / 4f;
            bool isFlat = Math.Abs(c.Pitch - CarpetService.DefaultPitch) < 0.001f;
            bool isUp = Math.Abs(c.Pitch - CarpetService.UphillPitch) < 0.001f;
            bool isDown = Math.Abs(c.Pitch - CarpetService.DownhillPitch) < 0.001f;
            // Status-dot buttons (matching the tear-off bar): neutral button, an accent dot marks the active pitch -
            // no full-button colour fill.
            var accP = Accent();
            var dimP = new Vector4(0.42f, 0.44f, 0.48f, 1f);
            void PitchBtn(string label, bool active, bool showDot, string id, System.Action onClick)
            {
                var p0 = ImGui.GetCursorScreenPos();
                if (ImGui.Button((showDot ? "   " : "") + label + id, new Vector2(pbw, 0))) onClick();
                if (showDot)
                    ImGui.GetWindowDrawList().AddCircleFilled(new Vector2(p0.X + 10f, p0.Y + ImGui.GetFrameHeight() * 0.5f), 3.5f,
                        ImGui.GetColorU32(active ? accP : dimP));
            }
            PitchBtn("下坡 \u25BC", isDown, true, "##pdown", () => c.SetPitchDownhill()); ImGui.SameLine(0f, g);
            PitchBtn("上坡 \u25B2", isUp, true, "##pup", () => c.SetPitchUphill()); ImGui.SameLine(0f, g);
            PitchBtn("平地", isFlat, true, "##pflat", () => c.SetPitchFlat()); ImGui.SameLine(0f, g);
            PitchBtn("在此放下", false, false, "##pdrop", () => c.AdjustActiveTileY());
            ImGui.Spacing();
            SliderRow("微调", "每块地板相对脚下的高度。-0.05 = 平地；正值上升，负值下降。在当前半径和步长下，±0.40 是能跨过的最陡台阶。",
                () => c.Pitch, x => c.Pitch = x, -1f, 1f, -50f, 50f, "%.3f");
        }
        EndPanel();

        // Drop offset: first patch only.
        BeginPanel("下沉偏移：仅第一块");
        {
            SliderRow("脚下高度", "第一块地板相对脚下的高度（-0.05 = 脚下）。设得远低于脚下，可以从高空电影般落地；之后的地板按坡度延续。",
                () => c.DropOffset, x => c.DropOffset = x, -50f, 5f, -1000f, 1000f, "%.3f");
            var a = Accent();
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(a.X, a.Y, a.Z, 0.20f));
            if (ImGui.Button("重置到脚下", new Vector2(140f, 0f))) c.ResetDropOffset();
            ImGui.PopStyleColor();
        }
        EndPanel();

        // 精细控制默认收起，标题行显示当前半径 / 步长 / 轨迹。
        string fineSummary = "半径 " + c.Radius.ToString("F2") + " · 步长 " + c.Step.ToString("F2") + " · 轨迹 " + c.Trail;
        if (PanelHeader("carpetfine", "精细控制", ref carpetFineOpen, fineSummary))
        {
            BeginPanelBody();
            SliderRow("半径", "地板大小（米）。最小 1.0；太小时横移会走出边缘掉下去。",
                () => c.Radius, x => c.Radius = x, 1.0f, 10f, 1.0f, 100f, "%.2f");
            SliderRow("步长", "每移动这么远放一块新地板。最小 1.0。",
                () => c.Step, x => c.Step = x, 1.0f, 6f, 1.0f, 50f, "%.2f");
            // Trail is an int: slider+int box unit.
            ImGui.TextDisabled("轨迹"); ImGui.SameLine(); HelpMarker("身后最多保留的地板块数。");
            int trail = c.Trail;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - NumBoxW - 6f - PanelPad);
            if (ImGui.SliderInt("##sltrail", ref trail, 2, 12)) { c.Trail = trail; carpetDirty = true; }
            ImGui.SameLine(0f, 6f);
            ImGui.SetNextItemWidth(NumBoxW);
            if (ImGui.InputInt("##bxtrail", ref trail, 0, 0)) { c.Trail = Math.Clamp(trail, 1, 64); carpetDirty = true; }
            SliderRow("基础前置", "静止时地板中心在脚前多远。",
                () => c.LeadBase, x => c.LeadBase = x, 0f, 5f, 0f, 50f, "%.2f");
            SliderRow("速度前置", "每单位速度额外前置的距离（快速移动时保证地板边缘在前方）。",
                () => c.LeadPerSpeed, x => c.LeadPerSpeed = x, 0f, 2f, 0f, 10f, "%.2f");
            ImGui.Spacing();
            var ra = Accent();
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(ra.X, ra.Y, ra.Z, 0.20f));
            if (ImGui.Button("恢复默认", new Vector2(160f, 0f))) c.ResetToDefaults();
            ImGui.PopStyleColor();
            EndPanel();
        }

        // Persist once the user finishes interacting (not every frame mid-drag).
        if (carpetDirty && !ImGui.IsAnyItemActive())
        {
            c.SaveTunables();
            carpetDirty = false;
        }
    }

    private void DrawFaceControlBody(bool compact)
    {
        if (!compact)
            ImGui.TextDisabled("按准星按钮让部位朝向你的视角，会广播给所有人。");

        // Aligned columns across the three rows: [label] [crosshair] [XYZ] [x]. Label column fixed width so the
        // crosshair/drag/x line up row-to-row (GUI standing rule). Crosshair = set-to-camera; x = clear that slot.
        float labelCol = 52f;
        void Row(string label, ref bool on, ref System.Numerics.Vector3 vec)
        {
            // Align the label text to the frame padding so its baseline lines up with the icon button + drag on the
            // same row (the standard ImGui idiom - no manual Y juggling). Fixed label column keeps rows aligned.
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(label);
            ImGui.SameLine(labelCol);
            if (ImGuiComponents.IconButton(label + "cam", FontAwesomeIcon.LocationCrosshairs))
            {
                vec = CameraEyeWorld();
                on = true;
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("瞄准 " + label.ToLower() + " 朝向镜头");
            ImGui.SameLine();
            var v = vec;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 32);
            if (ImGui.DragFloat3("##facexyz" + label, ref v, 0.1f)) { vec = v; on = true; }
            ImGui.SameLine();
            if (ImGuiComponents.IconButton(label + "clr", FontAwesomeIcon.Times)) { on = false; vec = default; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("清除 " + label.ToLower());
        }

        bool e = FaceControlState.EyesOn; var ev = FaceControlState.Eyes;
        Row("眼睛", ref e, ref ev); FaceControlState.EyesOn = e; FaceControlState.Eyes = ev;
        bool b = FaceControlState.BodyOn; var bv = FaceControlState.Body;
        Row("身体", ref b, ref bv); FaceControlState.BodyOn = b; FaceControlState.Body = bv;
        bool h = FaceControlState.HeadOn; var hv = FaceControlState.Head;
        Row("头部", ref h, ref hv); FaceControlState.HeadOn = h; FaceControlState.Head = hv;

        // "Hold coords": lock the gaze to its world-point so it tracks through walking/pivoting (aim at an airship,
        // portrait, star, and keep looking at it as you move). Off = fire-and-forget (moving clears the gaze).
        bool locked = FaceControlState.Locked;
        if (ImGui.Checkbox("锁定坐标", ref locked)) FaceControlState.Locked = locked;
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("移动时一直注视固定点（不自动取消）");

        // v0.7.465: the docked view's "Pop out" button is gone - the section header itself is the pop-out control
        // (PopOutHeader), so there's no second widget competing with it. `compact` still earns its keep above: it
        // suppresses the one-line help text in the tear-off, where the window title already supplies the context.
    }

    // v0.7.465: the tear-off Movement and Appearance windows. Same chrome as the Face Control tear-off (accented title
    // bar, first-use width, close via the window's own X) so the three read as one family. Each renders the SAME body
    // method the docked strip calls - one implementation, two mounts, no chance of the pair drifting.
    public void DrawMovementBar()
    {
        if (!showMoveBar) return;
        using var theme = PushWindowTheme(false);
        ImGui.SetNextWindowSize(new Vector2(300, 0), ImGuiCond.FirstUseEver);
        var flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        if (!ImGui.Begin("移动##hmsmovebar", ref showMoveBar, flags))
        {
            ImGui.End();
            return;
        }
        DrawMovementBody();
        ImGui.End();
    }

    public void DrawAppearanceBar()
    {
        if (!showAppearanceBar) return;
        using var theme = PushWindowTheme(false);
        ImGui.SetNextWindowSize(new Vector2(300, 0), ImGuiCond.FirstUseEver);
        var flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        if (!ImGui.Begin("外观##hmsappearancebar", ref showAppearanceBar, flags))
        {
            ImGui.End();
            return;
        }
        DrawAppearanceBody();
        ImGui.End();
    }

    // The tear-off Face Control window. Separate floating window; renders only when showFaceBar.
    public void DrawFaceControlBar()
    {
        if (!showFaceBar) return;
        using var theme = PushWindowTheme(false);
        ImGui.SetNextWindowSize(new Vector2(360, 0), ImGuiCond.FirstUseEver);
        if (!ImGui.Begin("面部控制##hmsface", ref showFaceBar))
        {
            ImGui.End();
            return;
        }
        DrawFaceControlBody(true);
        ImGui.End();
    }

    // v0.7.252: the tear-off carpet control bar. Separate floating window; renders only when showCarpetBar. The five
    // controls from the design: Carpet toggle · Downhill · Uphill · Rings · Settings (opens the main window's Carpet tab).
    public void DrawCarpetBar()
    {
        if (!showCarpetBar) return;
        var c = Carpet;
        if (c == null) return;

        // 窗口皮肤：柔雾玫瑰色板或原版标题栏强调色，using 在 End() 之后配对弹出。
        using var theme = PushWindowTheme(false);
        ImGui.SetNextWindowSize(new Vector2(330, 0), ImGuiCond.FirstUseEver);
        var flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse;
        if (!ImGui.Begin("浮空地板##hmsbar", ref showCarpetBar, flags))
        {
            ImGui.End();
            return;
        }

        bool carpetBlocked = !(MovementResearchAllowed?.Invoke() ?? false);   // v0.7.445: same gate as fly/noclip
        bool on = c.On;

        // Accent-congruent with the main GUI. Active state is shown by a small STATUS-LIGHT dot in the label, NOT a
        // full-button colour fill (which read too rich). Buttons keep standard styling; the dot carries state.
        float gap = 6f;
        float colW = (ImGui.GetContentRegionAvail().X - gap * 2f) / 3f;
        var accent = Accent();
        var dimDot = new Vector4(0.42f, 0.44f, 0.48f, 1f);
        var onDot = new Vector4(0.35f, 0.85f, 0.45f, 1f);

        // A button with a leading status dot: [● label]. dotOn picks the lit colour; when off, a dim grey dot.
        bool DotButton(string label, string id, bool lit, Vector4 litColor, float width, bool disabled)
        {
            if (disabled) ImGui.BeginDisabled();
            var p0 = ImGui.GetCursorScreenPos();
            bool clicked = ImGui.Button("   " + label + id, new Vector2(width, 0));   // leading space reserves room for the dot
            var dl = ImGui.GetWindowDrawList();
            float r = 3.5f;
            var dc = new Vector2(p0.X + 10f, p0.Y + ImGui.GetFrameHeight() * 0.5f);
            dl.AddCircleFilled(dc, r, ImGui.GetColorU32(lit ? litColor : dimDot));
            if (disabled) ImGui.EndDisabled();
            return clicked;
        }

        // Row 1: Carpet toggle · Rings · Settings.
        if (DotButton("浮空地板", "##bartog", on, onDot, colW, carpetBlocked)) c.Toggle();
        ImGui.SameLine(0f, gap);
        if (DotButton("圆圈", "##barrings", c.ShowRings, onDot, colW, false)) { c.ShowRings = !c.ShowRings; carpetDirty = true; }
        ImGui.SameLine(0f, gap);
        if (ImGui.Button("设置##barset", new Vector2(colW, 0))) { showMain = true; FocusCharacterChip(CharChipMove); carpetSettingsOpen = true; SetCompactMode(false); }

        // Row 2: Downhill · Uphill · Flat (sequence matches the tab; active pitch shows an accent dot).
        bool isFlat = Math.Abs(c.Pitch - CarpetService.DefaultPitch) < 0.001f;
        bool isUp = Math.Abs(c.Pitch - CarpetService.UphillPitch) < 0.001f;
        bool isDown = Math.Abs(c.Pitch - CarpetService.DownhillPitch) < 0.001f;
        if (DotButton("下坡 \u25BC", "##bardown", isDown, accent, colW, carpetBlocked)) c.SetPitchDownhill();
        ImGui.SameLine(0f, gap);
        if (DotButton("上坡 \u25B2", "##barup", isUp, accent, colW, carpetBlocked)) c.SetPitchUphill();
        ImGui.SameLine(0f, gap);
        if (DotButton("平地", "##barflat", isFlat, accent, colW, carpetBlocked)) c.SetPitchFlat();

        if (carpetBlocked)
        {
            ImGui.Spacing();
            ImGui.TextDisabled("请先加载地图或过场场景");
        }

        ImGui.End();
    }

    // S316: in-world orientation rings for the carpet patches (renders even when the main window is closed).
    public void DrawCarpetOverlay()
    {
        var c = Carpet;
        if (c == null || !c.On || !c.ShowRings) return;

        int n = c.SnapshotCenters(carpetRingBuf);
        if (n == 0) return;

        float radius = c.Radius;
        var dl = ImGui.GetBackgroundDrawList();
        for (int i = 0; i < n; i++)
        {
            var center = carpetRingBuf[i];
            uint ringCol = i == 0 ? 0xFF4040FFu : 0xFF40FF40u; // oldest (standing-on) red-ish, leads green
            Vector2 prev = default;
            bool havePrev = false;
            for (int a = 0; a <= 24; a++)
            {
                float ang = a / 24f * MathF.Tau;
                var wp = new Vector3(center.X + MathF.Cos(ang) * radius, center.Y, center.Z + MathF.Sin(ang) * radius);
                if (gameGui.WorldToScreen(wp, out var sp))
                {
                    if (havePrev) dl.AddLine(prev, sp, ringCol, 1.5f);
                    prev = sp;
                    havePrev = true;
                }
                else havePrev = false;
            }
        }
    }
}

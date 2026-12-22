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

// 配色与皮肤：强调色、窗口主题、面板、按钮和折叠头等通用样式。
public partial class HMSyncUI
{
    // ── Accent palette ──────────────────────────────────────────────────────────────────────────────────────────
    // Primary is the user-set accent (action buttons, active toggles); Neutral (grey) and Danger (warm-red) are fixed
    // in the UI. Hover and text-on-accent are DERIVED so any accent the user picks stays legible.
    private Vector4 Accent()
    {
        var a = config.AccentColor;
        if (a != null && a.Length >= 4) return new Vector4(a[0], a[1], a[2], a[3]);
        var d = HMSyncConfig.VelvetRoseAccent;
        return new Vector4(d[0], d[1], d[2], d[3]);
    }

    // ── 柔雾玫瑰（Velvet Rose）皮肤 ──────────────────────────────────────────────────────────────────────────────
    // 只作用于推入它的 HMSync 窗口：窗口 Begin 之前 using 一个 ThemeScope，End 之后自动按推入数量弹出，
    // 任何提前 return 的路径都不会泄漏样式栈。关闭皮肤时只推原版的标题栏强调色，保持旧外观。
    private static readonly Vector4 VelvetBerry = new(0.082f, 0.067f, 0.090f, 0.99f);       // #151117 暗莓黑（近实心，不透背后游戏画面）
    private static readonly Vector4 VelvetBerrySolid = new(0.082f, 0.067f, 0.090f, 1f);
    private static readonly Vector4 VelvetHeaderActive = new(0.145f, 0.114f, 0.165f, 1f);   // 选中 Tab 透出的卡片亮莓色
    private static readonly Vector4 VelvetButton = new(0.149f, 0.122f, 0.169f, 1f);
    private static readonly Vector4 VelvetTabRest = new(0.067f, 0.055f, 0.082f, 1f);        // 未选中 Tab 深暗莓凹槽
    private static readonly Vector4 VelvetCard = new(0.129f, 0.106f, 0.145f, 0.98f);        // #211B25 实心卡片底
    private static readonly Vector4 VelvetText = new(0.957f, 0.925f, 0.941f, 1f);           // #F4ECF0 柔白
    private static readonly Vector4 VelvetTextDim = new(0.659f, 0.588f, 0.643f, 1f);        // #A896A4 柔紫灰

    private readonly struct ThemeScope : IDisposable
    {
        private readonly int colors;
        private readonly int vars;
        public ThemeScope(int colors, int vars) { this.colors = colors; this.vars = vars; }
        public void Dispose()
        {
            if (colors > 0) ImGui.PopStyleColor(colors);
            if (vars > 0) ImGui.PopStyleVar(vars);
        }
    }

    private ThemeScope PushWindowTheme(bool isMainWindow)
    {
        var acc = Accent();
        if (!config.UseVelvetRoseTheme)
        {
            ImGui.PushStyleColor(ImGuiCol.TitleBg, Darken(acc, 0.32f));
            ImGui.PushStyleColor(ImGuiCol.TitleBgActive, Darken(acc, 0.55f));
            return new ThemeScope(2, 0);
        }

        int colors = 0, vars = 0;
        void C(ImGuiCol col, Vector4 v) { ImGui.PushStyleColor(col, v); colors++; }
        void V(ImGuiStyleVar sv, float f) { ImGui.PushStyleVar(sv, f); vars++; }
        Vector4 A(float alpha) => new(acc.X, acc.Y, acc.Z, alpha);

        C(ImGuiCol.WindowBg, VelvetBerry);
        C(ImGuiCol.ChildBg, VelvetBerry);
        C(ImGuiCol.PopupBg, new Vector4(0.106f, 0.086f, 0.118f, 0.98f));
        C(ImGuiCol.TitleBg, new Vector4(0.098f, 0.078f, 0.110f, 1f));
        C(ImGuiCol.TitleBgCollapsed, new Vector4(0.098f, 0.078f, 0.110f, 1f));
        C(ImGuiCol.TitleBgActive, Blend(VelvetBerrySolid, acc, 0.24f));
        C(ImGuiCol.Border, A(0.24f));
        C(ImGuiCol.Separator, A(0.22f));
        C(ImGuiCol.SeparatorHovered, A(0.50f));
        C(ImGuiCol.SeparatorActive, acc);
        C(ImGuiCol.Text, VelvetText);
        C(ImGuiCol.TextDisabled, VelvetTextDim);
        C(ImGuiCol.TextSelectedBg, A(0.35f));
        C(ImGuiCol.FrameBg, new Vector4(0.086f, 0.071f, 0.102f, 1f));
        C(ImGuiCol.FrameBgHovered, new Vector4(0.145f, 0.118f, 0.165f, 1f));
        C(ImGuiCol.FrameBgActive, new Vector4(0.180f, 0.135f, 0.200f, 1f));
        C(ImGuiCol.Button, VelvetButton);
        C(ImGuiCol.ButtonHovered, Blend(VelvetButton, acc, 0.28f));
        C(ImGuiCol.ButtonActive, Blend(VelvetButton, acc, 0.42f));
        C(ImGuiCol.Header, A(0.15f));
        C(ImGuiCol.HeaderHovered, A(0.28f));
        C(ImGuiCol.HeaderActive, A(0.38f));
        C(ImGuiCol.CheckMark, acc);
        C(ImGuiCol.SliderGrab, acc);
        C(ImGuiCol.SliderGrabActive, Lighten(acc, 1.12f));
        C(ImGuiCol.ScrollbarBg, new Vector4(0.055f, 0.045f, 0.065f, 0.65f));
        C(ImGuiCol.ScrollbarGrab, A(0.32f));
        C(ImGuiCol.ScrollbarGrabHovered, A(0.58f));
        C(ImGuiCol.ScrollbarGrabActive, acc);
        C(ImGuiCol.ResizeGrip, A(0.20f));
        C(ImGuiCol.ResizeGripHovered, A(0.45f));
        C(ImGuiCol.ResizeGripActive, A(0.70f));
        C(ImGuiCol.Tab, VelvetTabRest);
        C(ImGuiCol.TabHovered, A(0.28f));
        C(ImGuiCol.TabActive, new Vector4(0.130f, 0.106f, 0.145f, 1f));
        C(ImGuiCol.TabUnfocused, VelvetTabRest);
        C(ImGuiCol.TabUnfocusedActive, new Vector4(0.130f, 0.106f, 0.145f, 1f));
        C(ImGuiCol.TableHeaderBg, new Vector4(0.118f, 0.094f, 0.133f, 1f));
        C(ImGuiCol.TableBorderStrong, A(0.22f));
        C(ImGuiCol.TableBorderLight, A(0.12f));
        C(ImGuiCol.TableRowBgAlt, new Vector4(1f, 0.85f, 0.95f, 0.025f));

        V(ImGuiStyleVar.WindowRounding, 6f);
        V(ImGuiStyleVar.ChildRounding, 5f);
        V(ImGuiStyleVar.FrameRounding, 4f);
        V(ImGuiStyleVar.PopupRounding, 5f);
        V(ImGuiStyleVar.ScrollbarRounding, 4f);
        V(ImGuiStyleVar.GrabRounding, 3f);
        // 主窗口的 Tab 另外压成直角（见 Draw），防止首个 Tab 的圆角在左侧漏出系统分割线。
        V(ImGuiStyleVar.TabRounding, isMainWindow ? 0f : 4f);
        return new ThemeScope(colors, vars);
    }

    // 线性混合（alpha 取 a 的），用于“主色按比例混进底色”的悬停/按下色。
    private static Vector4 Blend(Vector4 a, Vector4 b, float t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, a.W);

    // 中性按钮/胶囊的底色：柔雾玫瑰模式下用暗莓色，原版保持冷灰。
    private Vector4 ChipRest() => config.UseVelvetRoseTheme ? VelvetButton : new Vector4(0.15f, 0.16f, 0.19f, 1f);
    private Vector4 ChipHover() => config.UseVelvetRoseTheme ? Blend(VelvetButton, Accent(), 0.22f) : new Vector4(0.24f, 0.25f, 0.29f, 1f);
    private Vector4 ChipText() => config.UseVelvetRoseTheme ? new Vector4(0.80f, 0.74f, 0.78f, 1f) : new Vector4(0.72f, 0.75f, 0.80f, 1f);
    private Vector4 SectionRowBg(bool pinned) => config.UseVelvetRoseTheme
        ? (pinned ? Blend(VelvetBerrySolid, Accent(), 0.20f) : new Vector4(0.118f, 0.094f, 0.133f, 1f))
        : (pinned ? new Vector4(0.20f, 0.16f, 0.06f, 1f) : new Vector4(0.14f, 0.15f, 0.18f, 1f));
    private Vector4 DimGlyph() =>config.UseVelvetRoseTheme ? new Vector4(0.42f, 0.36f, 0.41f, 1f) : new Vector4(0.34f, 0.35f, 0.39f, 1f);
    private static Vector4 Lighten(Vector4 c, float f) => new Vector4(Math.Min(c.X * f, 1f), Math.Min(c.Y * f, 1f), Math.Min(c.Z * f, 1f), c.W);
    private static Vector4 Darken(Vector4 c, float f) => new Vector4(c.X * f, c.Y * f, c.Z * f, c.W);
    // Auto-contrast ink: dark on a light accent, light on a dark one (perceptual luminance).
    private static Vector4 TextOn(Vector4 bg)
    {
        float lum = 0.299f * bg.X + 0.587f * bg.Y + 0.114f * bg.Z;
        return lum > 0.55f ? new Vector4(0.10f, 0.09f, 0.04f, 1f) : new Vector4(0.97f, 0.97f, 0.99f, 1f);
    }
    // Primary (accent) action button. Returns true only on a real (enabled) click.
    private bool PrimaryButton(string label, Vector2 size, bool enabled = true)
    {
        if (!enabled) ImGui.BeginDisabled();
        var a = Accent();
        ImGui.PushStyleColor(ImGuiCol.Button, a);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Lighten(a, 1.12f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, Lighten(a, 1.12f));
        ImGui.PushStyleColor(ImGuiCol.Text, TextOn(a));
        bool clicked = ImGui.Button(label, size);
        ImGui.PopStyleColor(4);
        if (!enabled) ImGui.EndDisabled();
        return clicked && enabled;
    }

    // Weather-chip tint (extra presets + city sky variants). Both grids speak ONE hue — the user's accent — with state
    // expressed as a GRADIENT of it, per UX convention (don't pit two saturated colours against each other):
    //   • ACTIVE (the live pick)                       → full accent — the brightest step;
    //   • AVAILABLE but not active (baked preset /      → a darkened accent — same family, recedes behind the active one;
    //     captured donor set)
    //   • UNAVAILABLE (no baked preset)                → neutral grey — deliberately OUTSIDE the accent family, so
    //     "can't back this" reads as absence of accent, not a dim accent that could be mistaken for available.
    // Text auto-contrasts (TextOn) so any accent the user picks stays legible on the fill. Caller pops 4 colours.
    private void PushChipColors(bool active, bool available)
    {
        var acc = Accent();
        Vector4 btn = active ? acc : available ? Darken(acc, 0.42f) : ChipRest();
        Vector4 hov = active ? Lighten(acc, 1.12f) : available ? Darken(acc, 0.60f) : ChipHover();
        ImGui.PushStyleColor(ImGuiCol.Button, btn);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, hov);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, hov);
        ImGui.PushStyleColor(ImGuiCol.Text, (active || available) ? TextOn(btn) : ChipText());
    }

    // 分类胶囊：「全部」加列表里实际出现的分类（带数量），放不下自动换行。只有一种分类时不显示。
    // active 为空表示全部；换图后原分类不存在时自动回到全部。
    private void DrawGroupChips(string id, IReadOnlyList<string> order, IEnumerable<string> itemGroups, ref string active)
    {
        var counts = new Dictionary<string, int>();
        int total = 0;
        foreach (var g in itemGroups) { counts[g] = counts.GetValueOrDefault(g) + 1; total++; }
        if (!counts.ContainsKey(active)) active = "";
        if (counts.Count < 2) return;

        const float gap = 6f;
        float avail = ImGui.GetContentRegionAvail().X - PanelPad, x = 0f;
        bool Chip(string label, string key, bool on)
        {
            float w = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2f + 4f;
            if (x > 0f) { if (x + gap + w > avail) x = 0f; else { ImGui.SameLine(0f, gap); x += gap; } }
            PushChipColors(on, false);
            bool clicked = ImGui.Button(label + "##" + id + key, new Vector2(w, 0f));
            ImGui.PopStyleColor(4);
            x += w;
            return clicked;
        }
        if (Chip("全部 " + total, "all", active.Length == 0)) active = "";
        foreach (var g in order)
            if (counts.TryGetValue(g, out int n) && Chip(g + " " + n, g, active == g)) active = active == g ? "" : g;
    }

    // 等宽分段切换条（会话页空闲时的 单人/房主/加入 同款样式）：整行平分，前几段取整、最后一段吃掉余数，避免末段被裁。
    // 返回被点击的段号，没点击返回 -1。labels 里的「##id」后缀只影响 ImGui ID，不显示。
    private int SegmentedBar(string id, IReadOnlyList<string> labels, int active)
    {
        float avail = ImGui.GetContentRegionAvail().X;
        int n = labels.Count;
        float w = MathF.Floor(avail / n);
        var acc = Accent();
        int clicked = -1;
        for (int i = 0; i < n; i++)
        {
            if (i > 0) ImGui.SameLine(0f, 0f);
            bool sel = i == active;
            ImGui.PushStyleColor(ImGuiCol.Button,        sel ? Darken(acc, 0.42f) : ChipRest());
            ImGui.PushStyleColor(ImGuiCol.ButtonHovered, sel ? Darken(acc, 0.52f) : ChipHover());
            ImGui.PushStyleColor(ImGuiCol.ButtonActive,  sel ? Darken(acc, 0.52f) : ChipHover());
            ImGui.PushStyleColor(ImGuiCol.Text,          sel ? Lighten(acc, 1.05f) : ChipText());
            if (ImGui.Button(labels[i] + "##seg" + id + i, new Vector2(i == n - 1 ? avail - w * (n - 1) : w, 0f))) clicked = i;
            ImGui.PopStyleColor(4);
        }
        return clicked;
    }

    // Reflowing equal-width button row: packs as many per row as fit at `minWidth`, each filling its row; wraps the
    // rest to new lines. `drawButton(i, width)` renders item i at the computed width.
    private void FlexButtons(int count, float minWidth, float gap, Action<int, float> drawButton)
    {
        if (count <= 0) return;
        float avail = ImGui.GetContentRegionAvail().X;
        int perRow = Math.Max(1, (int)((avail + gap) / (minWidth + gap)));
        if (perRow > count) perRow = count;
        float w = (avail - gap * (perRow - 1)) / perRow;
        for (int i = 0; i < count; i++)
        {
            if (i % perRow != 0) ImGui.SameLine(0f, gap);
            drawButton(i, w);
        }
    }

    // Boxed panel with a section label above it. Content between BeginPanel/EndPanel is enclosed by a drawn border
    // that auto-fits the content height (no BeginChild, so no fixed height needed). Content is inset for margins.
    // 柔雾玫瑰模式下面板是“卡片”：控件画在前景通道，EndPanel 切回背景通道补画圆角暗莓底和玫瑰细描边，再合并。
    // ChannelsSplit 不能在同一个 draw list 上嵌套，所以 BeginPanel 绝不能嵌套（panelSplit 兜底防止误用时崩溃）。
    private Vector2 panelStart;
    private float panelWidth;
    private bool panelSplit;                // 本面板是否做了 ChannelsSplit
    private ImDrawListPtr panelDrawList;    // ChannelsSplit 所在的 draw list（EndPanel 必须在同一个上合并）
    private const float PanelPad = 8f;
    private void BeginPanel(string label)
    {
        ImGui.TextColored(PanelLabelColor(), label);
        BeginPanelBody();
    }

    private Vector4 PanelLabelColor() => config.UseVelvetRoseTheme
        ? Lighten(Blend(VelvetText, Accent(), 0.55f), 1.05f)
        : new Vector4(0.52f, 0.52f, 0.55f, 1f);

    // 可折叠面板的标题行：三角箭头 + 标题（面板标题同款配色）+ 右对齐的灰色摘要，点整行切换 open。
    // 展开时调用方接着 BeginPanelBody() … EndPanel()；收起时只占这一行。三角自己画，不依赖游戏字体里的箭头字形。
    private bool PanelHeader(string id, string title, ref bool open, string? summary = null)
    {
        var p = ImGui.GetCursorScreenPos();
        float w = ImGui.GetContentRegionAvail().X;
        float h = ImGui.GetTextLineHeight();
        if (ImGui.Selectable("##panelhdr" + id, false, ImGuiSelectableFlags.None, new Vector2(w, h))) open = !open;
        bool hov = ImGui.IsItemHovered();
        var dl = ImGui.GetWindowDrawList();
        var col = hov ? Lighten(Accent(), 1.05f) : PanelLabelColor();
        uint colU = ImGui.GetColorU32(col);
        float s = h * 0.32f, cx = p.X + h * 0.5f, cy = p.Y + h * 0.5f;
        if (open) dl.AddTriangleFilled(new Vector2(cx - s, cy - s * 0.6f), new Vector2(cx + s, cy - s * 0.6f), new Vector2(cx, cy + s * 0.8f), colU);
        else dl.AddTriangleFilled(new Vector2(cx - s * 0.6f, cy - s), new Vector2(cx - s * 0.6f, cy + s), new Vector2(cx + s * 0.8f, cy), colU);
        float tx = p.X + h + 2f;
        dl.AddText(new Vector2(tx, p.Y), colU, title);
        if (!string.IsNullOrEmpty(summary))
        {
            float titleEnd = tx + ImGui.CalcTextSize(title).X + 16f;
            string shown = FitText(summary, p.X + w - titleEnd);
            if (shown.Length > 0)
            {
                float sw = ImGui.CalcTextSize(shown).X;
                dl.AddText(new Vector2(p.X + w - sw, p.Y), ImGui.GetColorU32(ImGuiCol.TextDisabled), shown);
            }
        }
        return open;
    }

    private void BeginPanelBody()
    {
        panelStart = ImGui.GetCursorScreenPos();
        if (config.UseVelvetRoseTheme && !panelSplit)
        {
            panelSplit = true;
            panelDrawList = ImGui.GetWindowDrawList();
            panelDrawList.ChannelsSplit(2);
            panelDrawList.ChannelsSetCurrent(1);   // 控件在前景通道
        }
        panelWidth = ImGui.GetContentRegionAvail().X;
        // Top inner padding. The bottom edge accrues an extra ItemSpacing.Y before EndPanel captures its cursor, so the
        // top must add the same to stay visually equidistant (previously top looked narrower than bottom).
        ImGui.Dummy(new Vector2(0f, 3f + ImGui.GetStyle().ItemSpacing.Y));
        ImGui.Indent(PanelPad);              // left inner margin (full-width content in panels uses -PanelPad for the right)
    }
    private void EndPanel()
    {
        ImGui.Unindent(PanelPad);
        ImGui.Dummy(new Vector2(0f, 3f));    // bottom inner padding
        var end = ImGui.GetCursorScreenPos();
        var max = new Vector2(panelStart.X + panelWidth, end.Y);
        if (panelSplit)
        {
            var acc = Accent();
            panelDrawList.ChannelsSetCurrent(0);   // 背景通道：卡片底 + 描边，落在控件下面
            panelDrawList.AddRectFilled(panelStart, max, ImGui.GetColorU32(VelvetCard), 6f);
            panelDrawList.AddRect(panelStart, max, ImGui.GetColorU32(new Vector4(acc.X, acc.Y, acc.Z, 0.24f)), 6f);
            panelDrawList.ChannelsMerge();
            panelSplit = false;
        }
        else
        {
            ImGui.GetWindowDrawList().AddRect(panelStart, max,
                ImGui.GetColorU32(new Vector4(0.32f, 0.34f, 0.40f, 0.85f)), 6f);
        }
        ImGui.Spacing();
    }

    // A CollapsingHeader whose frame respects the panel's right inset (PanelPad) instead of bleeding past the border.
    // CollapsingHeader always spans to the window WorkRect.Max.x and ignores SetNextItemWidth, so full-width headers
    // inside a BeginPanel (which only left-indents by PanelPad) bleed PanelPad past the right edge of the drawn border.
    //
    // We previously inset the right edge by wrapping the header in a 1-frame-tall BeginChild. That worked visually but
    // created a NESTED child window inside the scrolling tab body — its own nav/scroll context. Clicking the header made
    // it the NavId inside that sub-window, and ImGui repeatedly scrolled the sub-window "back into view" near the top of
    // the tab body, yanking the whole tab body to the top every frame. Result: with "Extra presets" expanded you could
    // not scroll down to the controls below it. Fix: keep the header a PLAIN item in the parent window (no child, no
    // sub-context, so no scroll fight) and just CLIP its frame draw to the inset width. The header's hit-rect still spans
    // full width, but the visible frame stops at the border — same look, no nested scroll context.
    private bool InsetCollapsingHeader(string label)
    {
        float w = ImGui.GetContentRegionAvail().X - PanelPad;
        if (w < 1f) w = 1f;
        Vector2 p = ImGui.GetCursorScreenPos();
        ImGui.PushClipRect(p, new Vector2(p.X + w, p.Y + ImGui.GetFrameHeight()), true);
        bool open = ImGui.CollapsingHeader(label);
        ImGui.PopClipRect();
        return open;
    }

    // b223: a horizontal divider that stops at the panel's right inset (PanelPad). ImGui.Separator() spans to the window
    // WorkRect.Max.x and so bleeds PanelPad past the drawn panel border — the same overrun InsetCollapsingHeader clips. We
    // draw the rule manually at the inset width and advance the cursor by 1px so layout still flows like a Separator.
    private void InsetSeparator()
    {
        float w = ImGui.GetContentRegionAvail().X - PanelPad;
        if (w < 1f) w = 1f;
        Vector2 p = ImGui.GetCursorScreenPos();
        ImGui.GetWindowDrawList().AddLine(p, new Vector2(p.X + w, p.Y), ImGui.GetColorU32(ImGuiCol.Separator), 1f);
        ImGui.Dummy(new Vector2(0f, 1f));
    }
}

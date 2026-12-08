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

// 数据包检查器（「设置 → 开发者」，调试模式）：入站数据包检查器。
public partial class HMSyncUI
{
    private void DrawPacketsBody()
    {
        bool active = CaptureActive?.Invoke() ?? false;

        // Toggle + opcode filter + clear, on one control row.
        if (active)
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.55f, 0.15f, 0.15f, 1f));
            if (ImGui.Button("停止捕获")) StopCapture?.Invoke();
            ImGui.PopStyleColor();
        }
        else
        {
            ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.15f, 0.45f, 0.20f, 1f));
            if (ImGui.Button("开始捕获")) SetCapture?.Invoke(string.IsNullOrWhiteSpace(pktFilterInput) ? null : pktFilterInput);
            ImGui.PopStyleColor();
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160f);
        ImGui.InputTextWithHint("##pktopcodes", "opcode，例如 103,356", ref pktFilterInput, 64);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("只捕获这些接收 opcode（逗号分隔）。留空 = 全部接收（数据量很大，建议在旅馆里用）。");
        ImGui.SameLine();
        if (ImGui.Button("清空")) ClearCapture?.Invoke();

        // Status line + a display-only filter (narrows what's shown without restarting capture).
        var packets = SnapshotCapture?.Invoke() ?? new List<PacketFilterService.CapturedPacket>();
        ImGui.TextDisabled((active ? "捕获中" : "已停止") + " - " + packets.Count + " 个数据包在缓冲区（最多 500）。");
        var mapStatus = OpcodeMapStatus?.Invoke();
        if (!string.IsNullOrEmpty(mapStatus)) ImGui.TextDisabled(mapStatus);
        ImGui.SetNextItemWidth(240f);
        ImGui.InputTextWithHint("##pktdisp", "按 opcode 筛选显示行…", ref pktDisplayFilter, 64);
        ImGui.SameLine();
        ImGui.Checkbox("仅自己的角色", ref pktLocalOnly);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("只显示角色 ID 与你匹配的数据包（payload+0），人多的地方很有用。");

        uint localEid = pktLocalOnly ? (LocalEntityId?.Invoke() ?? 0u) : 0u;

        HashSet<ushort>? dispSet = null;
        if (!string.IsNullOrWhiteSpace(pktDisplayFilter))
        {
            dispSet = new HashSet<ushort>();
            foreach (var p in pktDisplayFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (ushort.TryParse(p, out var op)) dispSet.Add(op);
            if (dispSet.Count == 0) dispSet = null;
        }

        ImGui.Separator();

        // The table - Index / Time / OpCode / Hex / Name / EntityId / Payload. Newest at the bottom (auto-scroll).
        var flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable;
        // 表格填满剩余高度，但至少 300px（上方开发者面板较高时整页滚动）。
        if (ImGui.BeginTable("##pkttable", 7, flags, new Vector2(0f, Math.Max(300f, ImGui.GetContentRegionAvail().Y))))
        {
            SuspendWrap();   // v0.7.432
            ImGui.TableSetupScrollFreeze(0, 1);
            ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 40f);
            ImGui.TableSetupColumn("时间", ImGuiTableColumnFlags.WidthFixed, 66f);
            ImGui.TableSetupColumn("Op", ImGuiTableColumnFlags.WidthFixed, 46f);
            ImGui.TableSetupColumn("Hex", ImGuiTableColumnFlags.WidthFixed, 50f);
            ImGui.TableSetupColumn("名称", ImGuiTableColumnFlags.WidthFixed, 150f);
            ImGui.TableSetupColumn("角色", ImGuiTableColumnFlags.WidthFixed, 130f);
            ImGui.TableSetupColumn("内容（前 32 字节）- 点击复制", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            for (int i = 0; i < packets.Count; i++)
            {
                var p = packets[i];
                if (dispSet != null && !dispSet.Contains(p.Opcode)) continue;
                if (pktLocalOnly && localEid != 0 && p.EntityId != localEid) continue;
                string name = OpcodeName?.Invoke(p.Opcode) ?? "";
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.TextUnformatted((i + 1).ToString());
                ImGui.TableNextColumn(); ImGui.TextUnformatted(p.WallClock.ToString("HH:mm:ss"));
                ImGui.TableNextColumn(); ImGui.TextUnformatted(p.Opcode.ToString());
                ImGui.TableNextColumn(); ImGui.TextUnformatted("0x" + p.Opcode.ToString("X3"));
                ImGui.TableNextColumn();
                if (name.Length > 0) ImGui.TextUnformatted(name);
                else ImGui.TextDisabled("-");
                ImGui.TableNextColumn();
                if (p.EntityId != 0)
                {
                    string an = EntityName?.Invoke(p.EntityId) ?? "";
                    if (an.Length > 0) ImGui.TextUnformatted(an);
                    else ImGui.TextDisabled("0x" + p.EntityId.ToString("X8"));
                }
                else ImGui.TextDisabled("-");
                ImGui.TableNextColumn();
                if (ImGui.Selectable(p.PayloadHex + "##pk" + i, false, ImGuiSelectableFlags.SpanAllColumns))
                    ImGui.SetClipboardText("op=" + p.Opcode + " (0x" + p.Opcode.ToString("X3") + ") " + (name.Length > 0 ? name + " " : "") + "eid=0x" + p.EntityId.ToString("X8") + " ts=" + p.Timestamp + " payload=" + p.PayloadHex);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("点击复制此数据包（opcode + 名称 + 内容）到剪贴板。");
            }

            if (ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 4f)
                ImGui.SetScrollHereY(1f);

            ResumeWrap();
            ImGui.EndTable();
        }
    }
}

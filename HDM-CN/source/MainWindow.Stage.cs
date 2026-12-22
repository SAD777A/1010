using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;

namespace HDM;

// b43: the STAGE tab, replacing the separate Spawn and Animations tabs (DM: "you need to hop between tabs and remember
// to click the right puppet"). One surface for running a scene like a board of chess pieces:
//   1. the CAST strip: You, every puppet, "All puppets", "+ Spawn". Clicking a chip makes it the subject; right-click a
//      puppet for Possess / Bring to me / Face me / Despawn. Spawning selects the new puppet; possessing selects it too.
//   2. the SUBJECT bar: who it is and what it wears, Possess/Release, Look (wear / disguise from favourites + search),
//      Despawn or Revert, and Reset on the right.
//   3. PLACEMENT & PLAYBACK (collapsible): position, facing, scale, elevation, speed / freeze, weapon, stances, raw id.
//   4. the animation LIBRARY (unchanged), always acting on the subject; with "All puppets" it plays on every puppet.
// Subject state reuses the existing fields: _animApplyToPuppet + _selectedPuppet (a puppet), plus _stageAll.
public sealed partial class MainWindow
{
    private bool _stageAll;              // "All puppets" chip: library plays and stance buttons fan out to every puppet
    private bool _stageBroadcasting;     // guard so a fanned-out play doesn't fan out again
    private bool _stagePlacementOpen = true;

    /// <summary>b44: HOutfits' dressing-target IPC (the Stage's "Dress…" button). Set by Plugin.</summary>
    public HOutfitsIpc? Outfits { get; set; }

    private void DrawStageTab()
    {
        var self = Self();
        PrunePuppetLabels();
        DrawCastStrip(self);
        var (target, guise) = StageSubject(self);
        DrawSubjectBar(self, target);
        DrawSubjectControls(self, target);
        DrawLibrary(target, guise);
    }

    /// <summary>The subject the Stage acts on: a puppet, the first puppet when "All puppets" is chosen (its body and
    /// guise scope the library lists), or you.</summary>
    private (ICharacter? Target, MobRow? Guise) StageSubject(ICharacter? self)
    {
        var puppets = _spawn.Spawned;
        if (puppets.Count < 2) _stageAll = false;
        if (_stageAll && _objects[puppets[0]] is ICharacter first)
            return (first, _puppetGuise.GetValueOrDefault(first.ObjectIndex));
        if (_animApplyToPuppet && FocusedPuppet() is { } p)
            return (p, _puppetGuise.GetValueOrDefault(p.ObjectIndex));
        _animApplyToPuppet = false;
        return (self, _wornGuise);
    }

    private void SelectSelf() { _animApplyToPuppet = false; _stageAll = false; }
    private void SelectPuppet(ushort idx) { _selectedPuppet = idx; _animApplyToPuppet = true; _stageAll = false; }

    // ---- 1. cast strip --------------------------------------------------------------------------------------

    /// <summary>The cast chips. b55: also drawn on the Catalog (spawnChip: false; its Spawn button does that).</summary>
    private void DrawCastStrip(ICharacter? self, bool spawnChip = true)
    {
        var puppets = _spawn.Spawned.ToList();
        var right = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;
        var first = true;

        void Next(string label)
        {
            if (first) { first = false; return; }
            ImGui.SameLine();
            var w = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2f + 18f;
            if (ImGui.GetCursorScreenPos().X + w > right) ImGui.NewLine();
        }

        // You
        var youLabel = self != null ? $"你 · {self.Name.TextValue}" : "你";
        Next(youLabel);
        CastDot(self?.ObjectIndex ?? -1);
        if (Chip(youLabel, "cast_you", !_animApplyToPuppet && !_stageAll)) SelectSelf();
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("为自己播放动作、更换外观。");

        // Puppets
        foreach (var idx in puppets)
        {
            var label = _puppetGuise.TryGetValue(idx, out var g) ? g.DisplayName : "空白傀儡";
            Next(label);
            CastDot(idx);
            if (Chip(label, $"cast_{idx}", _animApplyToPuppet && !_stageAll && _selectedPuppet == idx)) SelectPuppet(idx);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{CastStatus(idx)} · obj#{idx}\n单击选中它进行操作；右键打开快捷菜单。");
            if (ImGui.BeginPopupContextItem($"##castctx{idx}"))
            {
                DrawPuppetQuickMenu(idx);
                ImGui.EndPopup();
            }
        }

        // All puppets
        if (puppets.Count >= 2)
        {
            var allLabel = $"全部傀儡（{puppets.Count}）";
            Next(allLabel);
            if (Chip(allLabel, "cast_all", _stageAll)) { _stageAll = true; _animApplyToPuppet = false; }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("动作、姿态和重置会同时作用于所有傀儡。");
        }

        // + Spawn
        if (spawnChip)
        {
            Next("+ 生成");
            using (new Disabled(self == null))
                if (Chip("+ 生成", "cast_spawn", false)) { _spawnFilter = ""; ImGui.OpenPopup("##stage_spawn"); }
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(self == null ? "需要在游戏世界中才能生成。" : "从收藏、搜索结果生成傀儡，或生成一个空白傀儡。");
            ImGui.SetNextWindowSize(new Vector2(440, 420), ImGuiCond.Appearing);
            if (ImGui.BeginPopup("##stage_spawn"))
            {
                DrawLookPicker(spawn: true, self, null);
                ImGui.EndPopup();
            }
        }
        if (_spawnQueue.Count > 0)
        {
            ImGui.TextDisabled($"{_spawnQueue.Count} 个生成请求排队中（HMapSync 运行时每秒生成一个）");
            ImGui.SameLine();
            if (ImGui.SmallButton("取消##spawnq")) _spawnQueue.Clear();
        }
        ImGui.Spacing();
    }

    // A small status dot before a cast chip: gold = being driven, blue = frozen, green = animating, grey = idle.
    private void CastDot(int idx)
    {
        var col = idx < 0 ? HmUi.StarOff()
                : _possession.IsPossessing && _possession.PossessedIndex == idx ? new Vector4(1f, 0.75f, 0.20f, 1f)
                : _anim.IsFrozen(idx) ? new Vector4(0.45f, 0.70f, 1f, 1f)
                : _anim.IsPlaying(idx) ? new Vector4(0.36f, 0.80f, 0.45f, 1f)
                : HmUi.StarOff();
        var p = ImGui.GetCursorScreenPos();
        var h = ImGui.GetFrameHeight();
        ImGui.GetWindowDrawList().AddCircleFilled(new Vector2(p.X + 4f, p.Y + h / 2f), 3.5f, ImGui.GetColorU32(col), 12);
        ImGui.Dummy(new Vector2(10f, h));
        ImGui.SameLine(0f, 2f);
    }

    private string CastStatus(int idx)
        => _possession.IsPossessing && _possession.PossessedIndex == idx ? "操控中"
         : _anim.IsFrozen(idx) ? "已冻结"
         : _anim.IsPlaying(idx) ? "动作中"
         : "空闲";

    private void DrawPuppetQuickMenu(ushort idx)
    {
        var possessing = _possession.IsPossessing && _possession.PossessedIndex == idx;
        if (possessing) { if (ImGui.Selectable("解除操控")) _possession.Release(); }
        else if (_possession.CanPossess(idx) && ImGui.Selectable("操控")) { SelectPuppet(idx); _possession.Possess(idx); }
        if (ImGui.Selectable("拉到身边")) { _spawn.MoveToLocalPlayer(idx); if (_spawn.TryGetTransform(idx, out var p, out var r)) ReportPuppetMove(idx, p, r); }
        if (ImGui.Selectable("面向我")) { _spawn.FaceLocalPlayer(idx); if (_spawn.TryGetTransform(idx, out var p, out var r)) ReportPuppetMove(idx, p, r); }
        if (ImGui.Selectable("傀儡浮动栏")) { SelectPuppet(idx); _showPuppetBar = true; }
        ImGui.Separator();
        if (ImGui.Selectable("清除")) DespawnPuppet(idx);
    }

    private void DespawnPuppet(ushort idx)
    {
        SetPuppetMods(idx, false);
        _spawn.Despawn(idx);
        _puppetGuise.Remove(idx); _puppetTid.Remove(idx); _puppetSpeed.Remove(idx); _puppetScale.Remove(idx);
        if (_selectedPuppet == idx) { _selectedPuppet = ushort.MaxValue; _animApplyToPuppet = false; }
    }

    // ---- 2. subject bar -------------------------------------------------------------------------------------

    private void DrawSubjectBar(ICharacter? self, ICharacter? target)
    {
        var isSelf = !_stageAll && !_animApplyToPuppet;
        var idx = target != null ? (ushort)target.ObjectIndex : ushort.MaxValue;
        var style = ImGui.GetStyle();

        ImGui.AlignTextToFramePadding();
        if (_stageAll)
            ImGui.TextUnformatted($"全部傀儡 · {_spawn.Count}");
        else if (isSelf)
        {
            var worn = _wornGuise?.DisplayName;
            ImGui.TextUnformatted(worn != null ? $"你 · 已幻化为 {worn}" : $"你 · {self?.Name.TextValue ?? "（不在游戏世界中）"}");
        }
        else
            ImGui.TextUnformatted($"{(_puppetGuise.TryGetValue(idx, out var g) ? g.DisplayName : "空白傀儡")} · obj#{idx}");

        // Actions
        if (!_stageAll && !isSelf && target != null)
        {
            ImGui.SameLine();
            var possessing = _possession.IsPossessing && _possession.PossessedIndex == idx;
            if (possessing)
            {
                PushRed();
                if (ImGui.SmallButton("解除操控")) _possession.Release();
                PopColors();
            }
            else
            {
                using (new Disabled(!_possession.CanPossess(idx)))
                    if (ImGui.SmallButton("操控")) _possession.Possess(idx);
                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    ImGui.SetTooltip(_possession.CanPossess(idx)
                        ? "用 WASD 在环绕视角下操控它。空格上升 · Ctrl 下降 · Esc 解除。"
                        : "其他玩家的傀儡。可在 设置 > 操控 中允许操控他人的傀儡。");
            }
        }
        ImGui.SameLine();
        using (new Disabled(target == null && !_stageAll))
            if (ImGui.SmallButton(isSelf ? "幻化…" : "外观…")) { _spawnFilter = ""; ImGui.OpenPopup("##stage_look"); }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(isSelf ? "把自己幻化为怪物或 NPC。" : _stageAll ? "把所有傀儡换成同一个怪物或 NPC。" : "更换这个傀儡的外观。");
        ImGui.SetNextWindowSize(new Vector2(440, 420), ImGuiCond.Appearing);
        if (ImGui.BeginPopup("##stage_look"))
        {
            DrawLookPicker(spawn: false, self, target);
            ImGui.EndPopup();
        }
        // b44: Dress… opens HOutfits pointed at the subject (sets, pieces, NPC outfits, faces, weapons). Human bodies only
        // (Glamourer dresses humans); one character at a time. Greys out with a reason until HOutfits offers the target.
        ImGui.SameLine();
        var outfits = Outfits?.Available == true;
        var human = target != null && PoseLibrary.BodyOf(target) > 0;
        using (new Disabled(!outfits || _stageAll || !human))
            if (ImGui.SmallButton("换装…") && target != null && Outfits != null)
            {
                var label = isSelf ? "你" : $"{(_puppetGuise.TryGetValue(idx, out var dg) ? dg.DisplayName : "空白傀儡")}（HDM 傀儡）";
                if (!Outfits.DressTarget(target.ObjectIndex, label))
                    _log.Information($"Stage: HOutfits declined to dress obj#{target.ObjectIndex}.");
            }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(!outfits ? "需要支持换装目标的 HOutfits。"
                           : _stageAll ? "一次只能为一个角色换装：请先选中一个角色。"
                           : !human ? "HOutfits 只能为人形身体换装；当前是怪物或亚人。"
                           : "为这个角色打开 HOutfits：套装、单件、NPC 服装、脸型和武器。");
        if (isSelf && self != null && (_guise.IsGuised(self.ObjectIndex) || _humanGuise.IsGuised(self.ObjectIndex)))
        {
            ImGui.SameLine();
            if (ImGui.SmallButton("还原")) RevertGuise(self);
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("解除幻化：恢复你的真实模型和大小。");
        }
        if (!isSelf)
        {
            ImGui.SameLine();
            PushRed();
            var despawn = ImGui.SmallButton(_stageAll ? $"全部清除（{_spawn.Count}）" : "清除");
            PopColors();
            if (despawn)
            {
                if (_stageAll) { DespawnAllPuppets(); _puppetGuise.Clear(); _stageAll = false; }
                else DespawnPuppet(idx);
            }
        }

        // Reset, right-aligned
        var resetW = ImGui.CalcTextSize("重置").X + style.FramePadding.X * 2f;
        ImGui.SameLine(ImGui.GetContentRegionMax().X - resetW);
        PushRed();
        var reset = ImGui.Button("重置##stage_reset");
        PopColors();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("回到正常的待机状态（清除卡住或保持中的动作，外观不变）。");
        if (reset) ForSubject(target, ResetToNormal);

        ImGui.Spacing();   // b55: the "Driving …" line moved to the banner above the tabs
    }

    /// <summary>Run an action on the subject: every puppet when "All puppets" is chosen, else the one target.</summary>
    private void ForSubject(ICharacter? target, Action<ICharacter> act)
    {
        if (_stageAll) BroadcastAnim(act);
        else if (target != null) act(target);
    }

    // ---- look / spawn picker ----------------------------------------------------------------------------------

    /// <summary>Favourites + search. spawn = true: each row spawns a puppet wearing it (the new puppet becomes the
    /// subject), plus a blank dummy. spawn = false: each row is worn by the subject (you, the puppet, or all puppets).</summary>
    private void DrawLookPicker(bool spawn, ICharacter? self, ICharacter? target)
    {
        if (spawn)
        {
            if (ImGui.Button("空白傀儡") && self != null)
            {
                if (RequestSpawn(null) != SpawnRequest.Refused) ImGui.CloseCurrentPopup();
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("在你前方生成一个普通傀儡（你的复制体）；可用“外观”为它换装。");
            ImGui.SameLine();
            if (_index.TryGetByBase(TrainingDummyBase, out var dummy))
            {
                if (ImGui.Button("木人") && self != null && RequestSpawn(dummy) != SpawnRequest.Refused) ImGui.CloseCurrentPopup();
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(_spawn.ServerIsolated?.Invoke() == true
                        ? "在你前方生成一个木人，可直接选中并对它施放技能。"
                        : "在你前方生成一个木人。加载 HMapSync 地图后生成的木人才能作为技能目标。");
                ImGui.SameLine();
            }
        }
        ImGui.SetNextItemWidth(-1f);
        if (ImGui.IsWindowAppearing()) ImGui.SetKeyboardFocusHere();
        ImGui.InputTextWithHint("##pickfilter", "搜索名称（中/英）或 BaseId…", ref _spawnFilter, 64);

        var favRows = new List<MobRow>();
        foreach (var id in _config.Favorites)
            if (_index.TryGetByKey(id, out var fr) && IsRenderable(fr)) favRows.Add(fr);
        favRows.Sort(static (a, b) =>
        {
            var c = string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : a.BaseId.CompareTo(b.BaseId);
        });
        const int cap = 60;
        var q = _spawnFilter.Trim();
        var matches = MatchSpawnRows(q, cap + 1, _config.Favorites);
        var truncated = matches.Count > cap;
        if (truncated) matches.RemoveAt(matches.Count - 1);

        ImGui.BeginChild("##pickrows", new Vector2(0, 0), true);
        if (favRows.Count > 0)
        {
            ImGui.TextDisabled($"收藏 · {favRows.Count}");
            foreach (var r in favRows) DrawPickRow(r, spawn, self, target);
            ImGui.Separator();
        }
        if (matches.Count == 0)
            ImGui.TextDisabled(q.Length == 0 ? "输入以搜索整个目录。" : "没有匹配的可渲染怪物。");
        else
        {
            foreach (var r in matches) DrawPickRow(r, spawn, self, target);
            if (truncated) ImGui.TextDisabled($"…超过 {cap} 条结果，请细化搜索。");
        }
        ImGui.EndChild();
    }

    private void DrawPickRow(MobRow r, bool spawn, ICharacter? self, ICharacter? target)
    {
        ImGui.PushID(unchecked((int)r.RowKey));
        var fav = _config.Favorites.Contains(r.RowKey);
        if (FavStarButton(fav))
        {
            if (fav) _config.Favorites.Remove(r.RowKey); else _config.Favorites.Add(r.RowKey);
            _pi.SavePluginConfig(_config);
            _cachedFilterKey = "\0";
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(fav ? "取消收藏" : "加入收藏");
        ImGui.SameLine();
        var verb = spawn ? "生成" : "穿上";
        var btnW = ImGui.CalcTextSize(verb).X + ImGui.GetStyle().FramePadding.X * 2f;
        if (ImGui.Selectable($"{r.DisplayName}##pick", _selected?.RowKey == r.RowKey, ImGuiSelectableFlags.None,
                             new Vector2(ImGui.GetContentRegionAvail().X - btnW - ImGui.GetStyle().ItemSpacing.X, 0)))
            _selected = r;
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(r.OriginalName.Length > 0 && r.OriginalName != r.DisplayName
                ? $"{r.DisplayName}\n{r.OriginalName}\n{r.SkeletonCode} · mc{r.ModelCharaId} · #{r.BaseId}"
                : $"{r.DisplayName}\n{r.SkeletonCode} · mc{r.ModelCharaId} · #{r.BaseId}");
        ImGui.SameLine();
        if (ImGui.SmallButton(verb))
        {
            _selected = r;
            if (spawn)
            {
                RequestSpawn(r);
            }
            else if (_stageAll)
                BroadcastAnim(c => WearOn(c, r));
            else if (target != null)
            {
                if (self != null && target.ObjectIndex == self.ObjectIndex) ApplyGuise(self, r);
                else WearOn(target, r);
            }
            ImGui.CloseCurrentPopup();
        }
        ImGui.PopID();
    }

    // Dress a puppet, keeping a size the DM dialled for it.
    private void WearOn(ICharacter puppet, MobRow r)
    {
        var idx = (ushort)puppet.ObjectIndex;
        var forced = _puppetScale.TryGetValue(idx, out var ps) ? (float?)ps : null;
        // b48: a new look needs your mods resolved for the NEW model, then frozen again (the guise apply redraws it).
        if (_config.PuppetsUseMyMods && _spawn.IsOriginated(idx)) Mods?.Begin(idx);
        ApplyGuise(puppet, r, forcedScale: forced);
        _puppetGuise[idx] = r;
    }

    // ---- 3. placement & playback ----------------------------------------------------------------------------

    private void DrawSubjectControls(ICharacter? self, ICharacter? target)
    {
        ImGui.SetNextItemOpen(_stagePlacementOpen, ImGuiCond.Once);
        _stagePlacementOpen = ImGui.CollapsingHeader("位置与播放###stage_placement");
        if (!_stagePlacementOpen) return;
        if (target == null) { ImGui.TextDisabled("无可操作对象：不在游戏世界中。"); return; }

        var isSelf = !_stageAll && !_animApplyToPuppet;
        var idx = (ushort)target.ObjectIndex;
        var possessingThis = _possession.IsPossessing && _possession.PossessedIndex == idx;
        const float w = 200f;

        // Position + facing (one puppet)
        if (!isSelf && !_stageAll && _spawn.TryGetTransform(idx, out var pos, out var rot))
        {
            using (new Disabled(possessingThis))
            {
                var p = pos;
                ImGui.SetNextItemWidth(w + 60f);
                if (ImGui.DragFloat3("##st_pos", ref p, 0.05f)) { _spawn.SetPosition(idx, p); ReportPuppetMove(idx, p, rot); }
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("拖动调整（X / 高度 / Z）。Ctrl+单击可输入精确坐标。");
                ImGui.SameLine();
                if (ImGui.SmallButton("拉到身边")) { _spawn.MoveToLocalPlayer(idx); if (_spawn.TryGetTransform(idx, out var bp, out var br)) ReportPuppetMove(idx, bp, br); }
                var yaw = rot;
                ImGui.SetNextItemWidth(w + 60f);
                if (ImGui.SliderFloat("##st_yaw", ref yaw, -MathF.PI, MathF.PI, "朝向 %.2f")) { _spawn.SetRotation(idx, yaw); ReportPuppetMove(idx, p, yaw); }
                ImGui.SameLine();
                if (ImGui.SmallButton("面向我")) { _spawn.FaceLocalPlayer(idx); if (_spawn.TryGetTransform(idx, out var fp, out var fr)) ReportPuppetMove(idx, fp, fr); }
            }
            if (possessingThis) ImGui.TextDisabled("操控中：WASD 移动和转向。解除操控后可手动摆放。");
        }

        // Scale (puppets; your own size lives in the Catalog)
        if (!isSelf)
        {
            var scl = _stageAll ? _puppetScaleAll : _puppetScale.TryGetValue(idx, out var scv) ? scv : _guise.GetScale(target);
            ImGui.SetNextItemWidth(w);
            if (ImGui.SliderFloat("##st_scale", ref scl, 0.1f, 10f, "大小 x%.2f"))
            {
                if (_stageAll) { _puppetScaleAll = scl; BroadcastAnim(a => { _puppetScale[(ushort)a.ObjectIndex] = scl; ApplyScaleTo(a, scl, commit: false); }); }
                else { _puppetScale[idx] = scl; ApplyScaleTo(target, scl, commit: false); }
            }
            if (ImGui.IsItemDeactivatedAfterEdit()) ForSubject(target, a => ApplyScaleTo(a, scl, commit: true));
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("调整大小（0.1x 到 10x）。怪物的大小会在下次更换外观时稳定下来。");
            ImGui.SameLine();
            if (ImGui.SmallButton("1x##st_scale")) ForSubject(target, a => { _puppetScale[(ushort)a.ObjectIndex] = 1f; ApplyScaleTo(a, 1f, commit: true); });
            ImGui.SameLine();
        }

        // Elevation
        var voff = _guise.GetVerticalOffset(idx);
        ImGui.SetNextItemWidth(w);
        if (ImGui.SliderFloat("##st_elev", ref voff, -20f, 20f, "高度偏移 %+.2f")) ForSubject(target, a => ApplyElevationTo(a, voff, commit: false));
        if (ImGui.IsItemDeactivatedAfterEdit()) ForSubject(target, a => ApplyElevationTo(a, voff, commit: true));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("升高或降低模型的绘制位置（角色本身不移动）。");
        ImGui.SameLine();
        if (ImGui.SmallButton("0##st_elev")) ForSubject(target, a => ApplyElevationTo(a, 0f, commit: true));

        // Speed + freeze
        var frozen = _anim.IsFrozen(idx);
        if (ImGui.Checkbox("冻结", ref frozen))
            ForSubject(target, a => { _puppetSpeed[(ushort)a.ObjectIndex] = frozen ? 0f : 1f; ApplyFreeze(a, frozen); });
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("停在当前帧。取消勾选即可继续。");
        ImGui.SameLine();
        var spd = _puppetSpeed.TryGetValue(idx, out var sv) ? sv : 1f;
        ImGui.SetNextItemWidth(w - 60f);
        if (ImGui.SliderFloat("##st_speed", ref spd, 0f, 3f, "速度 %.2f"))
            ForSubject(target, a => { _puppetSpeed[(ushort)a.ObjectIndex] = spd; _anim.SetSpeed(a, spd); });
        ImGui.SameLine();
        if (ImGui.SmallButton("1x##st_speed")) ForSubject(target, a => { _puppetSpeed[(ushort)a.ObjectIndex] = 1f; _anim.SetSpeed(a, 1f); });

        // Stances + weapon
        var drawn = _anim.IsHoldingLoop(target, LocomotionData.BtlIdle);
        if (ImGui.SmallButton(drawn ? "收起武器" : "拔出武器"))
            ForSubject(target, a =>
            {
                if (drawn) StopAnim(a);
                else { _anim.Loop(a, LocomotionData.BtlIdle); ReportHeldLoop(a, LocomotionData.BtlIdle); }
            });
        ImGui.SameLine();
        ushort dieIntro = (ushort)_timeline.ResolveCommonId("battle/dead");
        ushort dieHold = (ushort)_timeline.ResolveCommonId("battle/dead_pose");
        using (new Disabled(dieIntro == 0 || dieHold == 0))
            if (ImGui.SmallButton("倒地")) ForSubject(target, a => { _anim.PlaySequence(a, dieIntro, dieHold); ReportHeldLoop(a, dieHold, dieIntro); });
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("播放倒地动作后保持躺倒。重置（或自己走动）即可起身。");
        ImGui.SameLine();
        if (ImGui.SmallButton("切换站姿")) ForSubject(target, a => _anim.CyclePose(a));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("依次切换站立待机姿势并保持。");
        if (!isSelf)
        {
            ImGui.SameLine();
            var shown = _guise.GetWeaponDrawn(idx);
            if (ImGui.Checkbox("显示武器", ref shown))
                ForSubject(target, a =>
                {
                    if (_humanGuise.IsGuised(a.ObjectIndex)) _humanGuise.SetWeaponShown(a.ObjectIndex, shown);
                    else _guise.SetWeaponDrawn(a.ObjectIndex, shown);
                });

            // 国服移植：技能目标开关（仅本机傀儡，且仅在 HMapSync 隔离期间）
            ImGui.SameLine();
            var isolated = _spawn.ServerIsolated?.Invoke() == true;
            var canTarget = isolated && (_stageAll || _spawn.IsOriginated(idx));
            var skillTarget = _spawn.IsSkillTarget(idx);
            using (new Disabled(!canTarget))
                if (ImGui.Checkbox("技能目标", ref skillTarget))
                    ForSubject(target, a => _spawn.SetSkillTarget((ushort)a.ObjectIndex, skillTarget));
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip(!isolated ? "只能在 HMapSync 已加载的地图中使用（需要支持此功能的 HMapSync-CN）。"
                               : !canTarget ? "这是其他玩家的傀儡，不能设为技能目标。"
                               : "变为可选中的敌对目标，用来施放需要目标的技能。不计算伤害。");
        }

        // Raw timeline id (power users)
        var tid = _puppetTid.TryGetValue(idx, out var t) ? t : _timelineId;
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("动作 ID");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(70);
        if (ImGui.InputInt("##st_tid", ref tid, 0)) { _puppetTid[idx] = tid; _timelineId = tid; }
        ImGui.SameLine();
        using (new Disabled(tid is <= 0 or > ushort.MaxValue))
        {
            if (ImGui.SmallButton("播放##st_tid")) ForSubject(target, a => { _anim.PlayOnce(a, (ushort)tid); ReportOneShot(a, (ushort)tid); });
            ImGui.SameLine();
            if (ImGui.SmallButton("循环##st_tid")) ForSubject(target, a => { _anim.Loop(a, (ushort)tid); ReportHeldLoop(a, (ushort)tid); });
        }
        ImGui.Spacing();
    }

    // ---- helpers kept from the old Spawn tab ------------------------------------------------------------------

    /// <summary>Renderable catalog rows matching a search (name or BaseId, case-insensitive), capped, minus any
    /// pinned-favourite ids (those show once, pinned above). Empty query returns nothing.</summary>
    private List<MobRow> MatchSpawnRows(string query, int cap, HashSet<uint>? exclude = null)
    {
        var results = new List<MobRow>();
        if (query.Length == 0) return results;
        var byId = uint.TryParse(query, out var qid);
        foreach (var r in _index.Rows)
        {
            if (!IsRenderable(r)) continue;
            if (exclude != null && exclude.Contains(r.RowKey)) continue;
            if (!(NameMatches(r, query)
                  || (byId && r.BaseId == qid)
                  || r.BaseId.ToString().Contains(query)))
                continue;
            results.Add(r);
            if (results.Count >= cap) break;
        }
        return results;
    }

    /// <summary>b48 (F-02): the DM's Penumbra mods on their puppets, frozen per puppet (see PuppetMods). Set by Plugin.</summary>
    public PuppetMods? Mods { get; set; }

    /// <summary>Penumbra (redraw), set by Plugin.</summary>
    public PenumbraIpc? Penumbra { get; set; }

    /// <summary>b46/b48 (F-02): a puppet the DM just spawned gets the DM's mods (frozen ~2 s later); off / despawn undoes it.
    /// Always called on spawn, also when off, because puppet names repeat across sessions and a stale assignment must not
    /// linger.</summary>
    private void SetPuppetMods(int idx, bool on)
    {
        if (Mods == null) return;
        if (on) Mods.Begin(idx); else Mods.End(idx, redraw: false, announce: false);   // b51: despawn / spawn paths stay silent
    }

    /// <summary>b58 (DM: "do clean up when we detect any map change, that would solve both hms in and out without
    /// relying on an ipc sniff and real map changes too"). Dalamud's MapIdChanged fires on a real zone change AND on an
    /// HM-Sync map load or return (those swap the scene without a territory change, so TerritoryChanged never fires and
    /// the puppets used to survive into the next map). Ends each puppet's mods (without touching a recycled slot),
    /// releases possession, empties the spawn queue, then SpawnService deletes what is still ours and forgets the rest.
    /// Peers' copies go too: their own map changed with the session, and our despawn notices reach them.</summary>
    private void OnMapChanged(uint mapId)
    {
        _spawnQueue.Clear();
        var orphans = Mods?.EndAbsent(_spawn.Spawned.ToList()) ?? 0;   // a real zone change may have dropped tracking first
        if (orphans > 0) _log.Information($"Spawn: map changed: ended the mods of {orphans} puppet(s) the game already freed.");
        if (_spawn.Count == 0) return;
        if (_possession.IsPossessing) _possession.Release();
        foreach (var idx in _spawn.Spawned.ToList())
            Mods?.End(idx, redraw: false, announce: false, objectGone: !_spawn.IsStillOurs(idx));
        var (deleted, dropped) = _spawn.ClearForMapChange();
        _puppetGuise.Clear(); _puppetTid.Clear(); _puppetSpeed.Clear(); _puppetScale.Clear();
        _stageAll = false; _animApplyToPuppet = false; _selectedPuppet = ushort.MaxValue;
        _log.Information($"Spawn: map changed (map {mapId}): cleared the scene's puppets ({deleted} despawned, {dropped} already freed by the game).");
    }

    private void DespawnAllPuppets()
    {
        _spawnQueue.Clear();
        foreach (var idx in _spawn.Spawned.ToList()) SetPuppetMods(idx, false);
        _spawn.DespawnAll();
    }

    // ---- spawn queue (DM: "a fast clicker cannot flood the lane with 10 prop spawns per second") -----------------
    // Every spawn the DM asks for goes through RequestSpawn. While HM-Sync is running, spawns leave at most one per
    // SpawnGapMs: each spawn sends several sync messages (spawn, position, look, the position again when ready, mods at
    // ~2 s, a top-up at ~6 s), and a burst reordered on the wire left peers with misplaced or orphan copies. Extra clicks
    // are QUEUED, not dropped (a DM who double-clicks three props expects three), up to MaxQueuedSpawns. Without HM-Sync
    // nothing waits: a purely local spawn has no lane to protect. Peers' mirror spawns never pass through here.
    public enum SpawnRequest { Done, Queued, Refused }
    private readonly Queue<MobRow?> _spawnQueue = new();
    private long _nextSpawnAt;
    private const int SpawnGapMs = 1000;
    private const int MaxQueuedSpawns = 10;

    /// <summary>b54: HM-Sync is running (spawns are paced). Set by Plugin.</summary>
    public Func<bool>? SyncRunning { get; set; }

    /// <summary>Spawn <paramref name="row"/> (null = a blank dummy) now, or queue it behind the pacing gap.</summary>
    private SpawnRequest RequestSpawn(MobRow? row)
    {
        if (Self() == null) return SpawnRequest.Refused;
        var paced = SyncRunning?.Invoke() == true;
        if (!paced || (_spawnQueue.Count == 0 && Environment.TickCount64 >= _nextSpawnAt))
        {
            SpawnNow(row, paced);
            return SpawnRequest.Done;
        }
        if (_spawnQueue.Count >= MaxQueuedSpawns)
        {
            _log.Information($"Spawn: queue full ({MaxQueuedSpawns}); request refused.");
            return SpawnRequest.Refused;
        }
        _spawnQueue.Enqueue(row);
        return SpawnRequest.Queued;
    }

    // 国服移植：BNpcName 541“木人”、13078“老朽的木人”；5459 是“+ 生成”里木人按钮用的外观。
    private const uint TrainingDummyBase = 5459;
    private static bool IsTrainingDummy(MobRow row) => row.Source == NpcSource.Battle && row.NameId is 541 or 13078;

    private void SpawnNow(MobRow? row, bool paced)
    {
        var p = row is null ? SpawnBlankPuppet() : SpawnPuppetAs(row);
        if (p != null && row != null && IsTrainingDummy(row)) _spawn.SetSkillTarget((ushort)p.ObjectIndex, true);   // 未隔离时不生效
        if (p != null) SelectPuppet((ushort)p.ObjectIndex);   // the new puppet becomes the Stage's subject
        if (paced) _nextSpawnAt = Environment.TickCount64 + SpawnGapMs;
    }

    /// <summary>Called every frame by Plugin (the window may be closed): release the next queued spawn when due.</summary>
    public void PumpSpawnQueue()
    {
        if (_spawnQueue.Count == 0 || Environment.TickCount64 < _nextSpawnAt) return;
        if (Self() == null) { _spawnQueue.Clear(); return; }   // logged out / zoning: drop the queue
        SpawnNow(_spawnQueue.Dequeue(), SyncRunning?.Invoke() == true);
    }

    /// <summary>Run an action on every live puppet. Resolves each puppet's ICharacter fresh.</summary>
    private void BroadcastAnim(Action<ICharacter> act)
    {
        foreach (var idx in _spawn.Spawned.ToList())
            if (_objects[idx] is ICharacter c)
                act(c);
    }

    /// <summary>Drop per-puppet UI state for indexes that are no longer live puppets (a zone change cleared them), so a
    /// recycled index can't inherit a stale label, timeline id, speed or size.</summary>
    private void PrunePuppetLabels()
    {
        if (_puppetGuise.Count == 0 && _puppetTid.Count == 0 && _puppetSpeed.Count == 0 && _puppetScale.Count == 0) return;
        var live = _spawn.Spawned;
        foreach (var key in _puppetGuise.Keys.ToList()) if (!live.Contains(key)) _puppetGuise.Remove(key);
        foreach (var key in _puppetTid.Keys.ToList())   if (!live.Contains(key)) _puppetTid.Remove(key);
        foreach (var key in _puppetSpeed.Keys.ToList()) if (!live.Contains(key)) _puppetSpeed.Remove(key);
        foreach (var key in _puppetScale.Keys.ToList()) if (!live.Contains(key)) _puppetScale.Remove(key);
    }

    /// <summary>"All puppets": a library click plays on every puppet (each through the usual funnel, so peers and
    /// held-pose sync behave exactly as for one). Returns true when it handled the broadcast.</summary>
    private bool BroadcastIfAll(Action<ICharacter> play)
    {
        if (!_stageAll || _stageBroadcasting) return false;
        _stageBroadcasting = true;
        try { BroadcastAnim(play); }
        finally { _stageBroadcasting = false; }
        return true;
    }
}

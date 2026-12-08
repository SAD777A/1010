using System;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Plugin.Services;
using HMSync.Features.CutsceneDressing;
using HMSync.Services;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace HMSync.Features.Movement;

/// <summary>
/// 本地移动控制：飞行、穿墙、浮空地板的开关，传送（含传送保持），出生点的解析、记录与清除，以及传送到成员。
/// 只作用于本地角色，不发同步消息。由插件主类转发命令和界面回调，每帧调用 <see cref="Tick"/>。
/// </summary>
public sealed class MovementController
{
    private const int TeleportHoldFrames = 12;

    private readonly IObjectTable objectTable;
    private readonly IChatGui chat;
    private readonly HMSyncConfig config;
    private readonly NoclipService noclip;
    private readonly CarpetService carpet;
    private readonly ZoneLoadService zoneLoad;
    private readonly CutsceneStageService cutscene;
    private readonly CutsceneDressingService dressing;
    private readonly StateApplyService stateApply;
    private readonly Func<string, string> peerName;

    // 传送后连续几帧重写位置，防止引擎把角色拉回地面或原位。
    private Vector3? holdTarget;
    private float? holdRotation;   // 非空时同时保持朝向（拍照收藏的机位还原）
    private int holdFrames;

    public MovementController(IObjectTable objectTable, IChatGui chat, HMSyncConfig config, NoclipService noclip,
        CarpetService carpet, ZoneLoadService zoneLoad, CutsceneStageService cutscene, CutsceneDressingService dressing,
        StateApplyService stateApply, Func<string, string> peerName)
    {
        this.objectTable = objectTable;
        this.chat = chat;
        this.config = config;
        this.noclip = noclip;
        this.carpet = carpet;
        this.zoneLoad = zoneLoad;
        this.cutscene = cutscene;
        this.dressing = dressing;
        this.stateApply = stateApply;
        this.peerName = peerName;

        // 穿墙每帧改写角色位置，和浮空地板同时开会互相拉扯（掉落、被拉回），两者互斥。从穿墙切过来时不直接关，
        // 而是先原地落到第一块地板上再关（HandOffToFloor），否则穿墙期间积累的下落速度会让角色嵌进地板卡住。
        carpet.Enabling = () =>
        {
            if (!noclip.NoclipActive) return;
            noclip.HandOffToFloor();
            chat.Print("[HMSync] 已开启浮空地板，穿墙已关闭。");
        };
    }

    /// <summary>
    /// 能否开启移动功能（飞行、穿墙、浮空地板、传送到成员）。v0.7.445：只在 HMS 加载的地图或过场
    /// （IsZoneLoaded 对两者都为真）或研究模式下允许；在真实地图上这些功能等同于传送外挂。关闭始终允许。
    /// </summary>
    public bool CanMove => zoneLoad.IsZoneLoaded || zoneLoad.ResearchMode;

    // ── 开关 ─────────────────────────────────────────────────────────────────────────────────────────────

    public void ToggleFly()
    {
        if (!noclip.FlightActive && !CanMove)
        {
            chat.Print("[HMSync] 飞行只能在已加载的地图或过场中使用。");
            return;
        }
        noclip.ToggleFlight();
        chat.Print("[HMSync] 飞行" + (noclip.FlightActive ? "已开启，骑上飞行坐骑后按跳跃起飞。" : "已关闭。"));
    }

    public void ToggleNoclip()
    {
        if (!noclip.NoclipActive && !CanMove)
        {
            chat.Print("[HMSync] 穿墙只能在已加载的地图或过场中使用。");
            return;
        }
        bool carpetWasOn = !noclip.NoclipActive && carpet.On;
        if (carpetWasOn) carpet.Disable();   // 与浮空地板互斥，见构造函数中的 carpet.Enabling
        noclip.ToggleNoclip();
        if (noclip.NoclipActive)
            chat.Print("[HMSync] 穿墙已开启：WASD 按镜头方向移动，空格上升，Shift 下降，可穿过所有墙。"
                + (carpetWasOn ? "浮空地板已关闭。" : ""));
        else
            chat.Print("[HMSync] 穿墙已关闭。");
    }

    public void ToggleCarpet()
    {
        if (!carpet.On && !CanMove)
        {
            chat.Print("[HMSync] 浮空地板只能在已加载的地图或过场中使用。");
            return;
        }
        carpet.Toggle();
    }

    /// <summary>
    /// 离开会话时关闭所有移动模式，并取消未完成的传送保持（否则会在回原地图的途中把角色拉回旧坐标）。
    /// 飞行必须在恢复原位之前关闭：飞行坐骑每帧写位置，会覆盖恢复用的 SetPosition（S292）。
    /// </summary>
    public void DisableAll()
    {
        noclip.Disable();
        carpet.Disable();
        holdFrames = 0;
    }

    // ── 位置与传送 ───────────────────────────────────────────────────────────────────────────────────────

    /// <summary>本地角色的实时坐标（GameObject.Position），没有角色时为 null。</summary>
    public unsafe Vector3? ReadLivePosition()
    {
        var player = objectTable.LocalPlayer;
        if (player == null) return null;
        var p = ((GameObject*)player.Address)->Position;
        return new Vector3(p.X, p.Y, p.Z);
    }

    /// <summary>界面「当前坐标」一行的文本。</summary>
    public string? ReadHereCoords()
    {
        var player = objectTable.LocalPlayer;
        var p = ReadLivePosition();
        if (player == null || p == null) return null;
        var v = p.Value;
        return "X " + v.X.ToString("F1") + "   Y " + v.Y.ToString("F1") + "   Z " + v.Z.ToString("F1") +
               "   (facing " + player.Rotation.ToString("F2") + ")";
    }

    /// <summary>
    /// 把本地角色传送到指定坐标。立即写入位置，穿墙从新位置继续，并在之后 12 帧保持位置，防止引擎拉回。
    /// facing 非空时同时设置并保持朝向。
    /// </summary>
    public unsafe void Teleport(Vector3 pos, float? facing = null)
    {
        var player = objectTable.LocalPlayer;
        if (player == null) return;
        var go = (GameObject*)player.Address;
        go->SetPosition(pos.X, pos.Y, pos.Z);
        noclip.Reanchor(pos);
        bool hasFacing = facing.HasValue && float.IsFinite(facing.Value);
        if (hasFacing) go->SetRotation(facing!.Value);
        holdTarget = pos;
        holdRotation = hasFacing ? facing : null;
        holdFrames = TeleportHoldFrames;
    }

    /// <summary>沿当前朝向在水平面上前进 units 米（FFXIV 前向为 (sin r, 0, cos r)），高度不变。</summary>
    public void TeleportForward(float units)
    {
        var player = objectTable.LocalPlayer;
        var p = ReadLivePosition();
        if (player == null || p == null) return;
        float r = player.Rotation;
        Teleport(new Vector3(p.Value.X + MathF.Sin(r) * units, p.Value.Y, p.Value.Z + MathF.Cos(r) * units));
    }

    /// <summary>
    /// 传送到会话成员当前渲染的位置。只移动自己，不需要房主权限，也不经过中继。和其他移动功能同一个限制：
    /// 在真实地图上等同于传送外挂，所以只在 <see cref="CanMove"/> 时允许。
    /// </summary>
    public void TeleportToPeer(string peerId)
    {
        if (!CanMove)
        {
            chat.Print("[HMSync] 传送到成员只能在已加载的地图或过场中使用。");
            return;
        }
        if (!stateApply.Peers.TryGetValue(peerId, out var info) || info.ObjectIndex is not { } idx
            || objectTable[idx] is not IPlayerCharacter pc)
        {
            chat.Print("[HMSync] 无法传送：" + peerName(peerId) + " 当前不在可见范围内。");
            return;
        }
        Teleport(pc.Position);
    }

    /// <summary>每帧调用：执行传送保持。</summary>
    public unsafe void Tick()
    {
        if (holdFrames <= 0 || !holdTarget.HasValue) return;
        var player = objectTable.LocalPlayer;
        if (player == null) { holdFrames = 0; return; }
        var go = (GameObject*)player.Address;
        var t = holdTarget.Value;
        go->SetPosition(t.X, t.Y, t.Z);
        if (holdRotation.HasValue) go->SetRotation(holdRotation.Value);
        holdFrames--;
    }

    // ── 出生点 ───────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// 会话地图的出生点，加载流程和「回到出生点」共用，保证两者一致。优先级：
    ///   过场舞台：用户为该 bg 记录的 → 预设舞台出生点 → 布景出生点 → ResolveSpawnPoint(donor)
    ///   普通地图：布景出生点 → 用户为该地图记录的 → ResolveSpawnPoint(territoryId)
    /// dressingRow 为生效的布景：加载中传 ArmedRow，加载完成后传 ActiveRow。用户出生点的 [3] 为朝向。
    /// </summary>
    public Vector3 ResolveSpawn(uint territoryId, string? stageBg, uint dressingRow, out float? facing)
    {
        facing = null;
        if (stageBg != null)
        {
            if (config.UserStageSpawns.TryGetValue(stageBg, out var uss) && uss.Length >= 3)
            {
                if (uss.Length >= 4) facing = uss[3];
                return new Vector3(uss[0], uss[1], uss[2]);
            }
            if (cutscene.TryGetCuratedStageSpawn(stageBg, out var curatedStage, out var curatedFacing, dressingRow))
            {
                facing = curatedFacing;
                return curatedStage;
            }
            if (dressing.TryGetSpawn(dressingRow, out var stageDressingSpawn))
                return stageDressingSpawn;   // b263：没有校准出生点的布景舞台，落在布景道具处
            return zoneLoad.ResolveSpawnPoint(territoryId);
        }
        if (dressing.TryGetSpawn(dressingRow, out var dressingSpawn))
            return dressingSpawn;   // b262：大地图上的布景（如莫德纳上的黑玫瑰）落在布景场景处，而不是地图默认点
        if (config.UserSpawns.TryGetValue(territoryId, out var us) && us.Length >= 3)
        {
            if (us.Length >= 4) facing = us[3];
            return new Vector3(us[0], us[1], us[2]);
        }
        return zoneLoad.ResolveSpawnPoint(territoryId);
    }

    /// <summary>「回到出生点」/ `/hms spawn`：传送到当前地图重新加载时的落点（有自定义出生点用自定义的），带朝向。</summary>
    public void ReturnToSpawn()
    {
        if (!zoneLoad.IsZoneLoaded || zoneLoad.IsTransitioning)
        {
            chat.Print("[HMSync] 加载地图后才能回到出生点。");
            return;
        }
        var spawn = ResolveSpawn(zoneLoad.CurrentLoadedZone, zoneLoad.ActiveStageBg, dressing.ActiveRow, out var facing);
        Teleport(spawn, facing);
        chat.Print("[HMSync] 已回到出生点。");
    }

    /// <summary>当前地图（或过场舞台）是否有用户记录的出生点。</summary>
    public bool HasUserSpawn(uint territoryId)
        => (zoneLoad.ActiveStageBg != null && config.UserStageSpawns.ContainsKey(zoneLoad.ActiveStageBg))
           || config.UserSpawns.ContainsKey(territoryId);

    /// <summary>
    /// 把当前位置记为出生点并保存。在过场舞台上按舞台 bg 记录（v0.7.227：donor 地图可能被多个舞台共用），
    /// 否则按地图记录；territoryId 为 0 时取当前加载的地图。成功返回 true。
    /// </summary>
    public bool CaptureSpawn(uint territoryId)
    {
        var player = objectTable.LocalPlayer;
        var pos = ReadLivePosition();
        if (player == null || pos == null) { chat.Print("[HMSync] 记录出生点失败：未找到本地角色。"); return false; }
        var p = pos.Value;
        var entry = new[] { p.X, p.Y, p.Z, player.Rotation };
        string where;

        var stageBg = zoneLoad.ActiveStageBg;
        if (stageBg != null)
        {
            config.UserStageSpawns[stageBg] = entry;
            where = "场景 " + stageBg;
        }
        else
        {
            if (territoryId == 0) territoryId = zoneLoad.IsZoneLoaded ? zoneLoad.CurrentLoadedZone : 0;
            if (territoryId == 0) { chat.Print("[HMSync] 记录出生点失败：没有地图（请先加载或选择一张地图）。"); return false; }
            config.UserSpawns[territoryId] = entry;
            where = "地图 " + territoryId;
        }
        config.Save();
        chat.Print("[HMSync] 已为" + where + " 记录出生点：X=" + p.X.ToString("F1") +
            " Y=" + p.Y.ToString("F1") + " Z=" + p.Z.ToString("F1") + "。");
        return true;
    }

    /// <summary>清除用户出生点，恢复预设或默认出生点。规则与 <see cref="CaptureSpawn"/> 相同。</summary>
    public void RevertSpawn(uint territoryId)
    {
        var stageBg = zoneLoad.ActiveStageBg;
        if (stageBg != null)
        {
            if (config.UserStageSpawns.Remove(stageBg))
            {
                config.Save();
                chat.Print("[HMSync] 已清除场景 " + stageBg + " 的自定义出生点（改用预设或默认出生点）。");
            }
            else chat.Print("[HMSync] 这个场景没有自定义出生点可清除。");
            return;
        }
        if (territoryId == 0) territoryId = zoneLoad.IsZoneLoaded ? zoneLoad.CurrentLoadedZone : 0;
        if (territoryId != 0 && config.UserSpawns.Remove(territoryId))
        {
            config.Save();
            chat.Print("[HMSync] 已清除地图 " + territoryId + " 的自定义出生点（改用默认出生点）。");
        }
        else chat.Print("[HMSync] 这张地图没有自定义出生点可清除。");
    }
}

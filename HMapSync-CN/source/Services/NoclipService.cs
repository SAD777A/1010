using System;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace HMSync.Services;

/// <summary>
/// Two movement modes:
///
/// 1. Flight (/hms fly) - hooks IsFlightProhibited, game-native smooth flight.
///    Respects collision. Jump to enter flight, WASD to move.
///
/// 2. Free flight (/hms noclip, shown as 穿墙) - the plugin owns the character's position. Ignores every
///    collider (walls, invisible boundaries, ceilings, floors) and gravity: you hover where you stop.
///    Movement is camera-relative (W flies where the camera looks once the pitch is past a small dead zone),
///    Space up, Shift down, with eased acceleration and frame-rate independent speed.
///
/// CN port rework of the old noclip, which stepped a fixed 0.5 per frame along the character heading and fought the
/// game every frame (the game's own walk / fall moved the actor too, so it stuttered and sank). Now:
///   • RMIWalk / RMIFly (sigs from OmenTools' MovementInputController) are hooked; while free flight is on, the game's
///     own move input is READ there (so key binds, legacy mode and gamepads all work) and then ZEROED, so the game
///     no longer moves the actor and the plugin's position is the only writer. Without the hooks it falls back to
///     GetAsyncKeyState WASD.
///   • The position is integrated from a smoothed velocity and written every frame, including while idle, which is
///     what keeps the actor hovering instead of sinking.
///   • The actor faces the camera while moving, and a locomotion clip (run / walk-back / strafe, mount run, mount
///     flight) is pinned through Timeline.BaseOverride so it does not glide in an idle pose.
/// </summary>
public unsafe class NoclipService : IDisposable
{
    private readonly IObjectTable objectTable;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly ISigScanner sigScanner;
    private readonly IGameInteropProvider hookProvider;

    // Flight hook - IsFlightProhibited returns a flight-allowed status (int).
    // Returning 0 from the detour forces "flight allowed" while FlightActive.
    private delegate int IsFlightProhibitedDelegate();
    private Hook<IsFlightProhibitedDelegate>? flightHook;

    // Movement input hooks (call-site sigs, resolved to the callee). Pass-through unless free flight is on.
    private const string RMIWalkSig = "E8 ?? ?? ?? ?? 80 7B 3E 00 48 8D 3D";
    private const string RMIFlySig = "E8 ?? ?? ?? ?? 0F B6 0D ?? ?? ?? ?? B8";
    private delegate void RMIWalkDelegate(void* self, float* sumLeft, float* sumForward, float* sumTurnLeft,
        byte* haveBackwardOrStrafe, byte* a6, byte bAdditiveUnk);
    private delegate void RMIFlyDelegate(void* self, FlyInput* result);
    private Hook<RMIWalkDelegate>? rmiWalkHook;
    private Hook<RMIFlyDelegate>? rmiFlyHook;

    [StructLayout(LayoutKind.Explicit, Size = 0x18)]
    private struct FlyInput
    {
        [FieldOffset(0x0)] public float Forward;
        [FieldOffset(0x4)] public float Left;
        [FieldOffset(0x8)] public float Up;
    }

    // Win32 key state (vertical keys, and the WASD fallback when the input hooks are unavailable)
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    private static bool IsKeyDown(int vKey) => (GetAsyncKeyState(vKey) & 0x8000) != 0;

    private const int VK_W = 0x57;
    private const int VK_A = 0x41;
    private const int VK_S = 0x53;
    private const int VK_D = 0x44;
    private const int VK_SPACE = 0x20;
    private const int VK_SHIFT = 0x10;

    public bool FlightActive { get; private set; }
    public bool NoclipActive { get; private set; }

    // Speed = FreeFlyBaseSpeed (yalms/second) × the user multiplier. The multiplier above 1 only applies while
    // BoostAllowed says we are on a virtual map behind the packet filter.
    public const float FreeFlyBaseSpeed = 15f;
    public const float MinSpeedMultiplier = 0.2f;
    public const float MaxSpeedMultiplier = 6f;
    public Func<float>? SpeedMultiplier { get; set; }
    public Func<bool>? BoostAllowed { get; set; }

    // Easing rates (1/s): how quickly the velocity reaches the target when pushing / releasing, and how quickly
    // the body turns to the camera heading.
    private const float AccelRate = 9f;
    private const float DecelRate = 7f;
    private const float TurnRate = 12f;
    // Below this camera pitch (|forward.Y|, ~14°) W stays level, so a slightly lowered camera doesn't sink you.
    private const float PitchDeadZone = 0.25f;
    // An external move larger than this between frames (area jump, map hop) re-anchors the flight position.
    // Downward drift is the game's own gravity (it runs after our write, see SagComp) and is pulled back instead,
    // unless it is far beyond any one-frame fall.
    private const float ResyncDistance = 4f;
    private const float ResyncDropDistance = 20f;
    // Upper bound of the per-frame gravity pre-compensation (yalms).
    private const float MaxSagComp = 3f;

    // Status reporter - set by the plugin so messages print to chat like the slash commands.
    public Action<string>? StatusReport { get; set; }

    // Transition guard predicate - set by the plugin; true while a zone load/revert is in progress.
    public Func<bool>? TransitionGuard { get; set; }

    // Cached game PID (the S234 lesson: don't call GetCurrentProcess() every frame; it allocates).
    private uint gamePid;

    // Free-flight state
    private Vector3 flyPos;
    private Vector3 flyVel;
    private bool flyAnchored;
    private float inForward, inLeft;     // latest game move input captured by the hooks (−1..1)
    private long inputFrame = -1;        // framework frame the input was captured on
    private long frameCounter;
    private ushort appliedOverride;      // BaseOverride we wrote (0 = none)
    // Dalamud's framework Update runs BEFORE the game tick, so the game still applies its fall step after our
    // SetPosition and the frame renders that much lower. We measure that step (what we wrote vs. where the actor is
    // next frame) and write that much higher, so the rendered position stays on flyPos.
    private Vector3 lastWritten;
    private float sagComp;
    // 交给浮空地板时剩余的落地帧数（见 HandOffToFloor），0 = 正常穿墙。
    private int landingFrames;
    private const int HandOffFrames = 8;
    private float prevDt;
    // 钩子连续多少帧没送来输入就改读键盘（约 0.1 秒），以及本次开启是否已记录过诊断日志。
    private const int HookStaleFrames = 6;
    private int staleFrames;
    private bool fallbackLogged;

    public NoclipService(
        IObjectTable objectTable,
        IFramework framework,
        IPluginLog log,
        ISigScanner sigScanner,
        IGameInteropProvider hookProvider)
    {
        this.objectTable = objectTable;
        this.framework = framework;
        this.log = log;
        this.sigScanner = sigScanner;
        this.hookProvider = hookProvider;
    }

    public void Initialize()
    {
        try
        {
            var addr = sigScanner.ScanText(
                "40 53 48 83 EC 20 48 8B 1D ?? ?? ?? ?? 48 85 DB 0F 84 ?? ?? ?? ?? 80 3D");
            flightHook = hookProvider.HookFromAddress<IsFlightProhibitedDelegate>(addr, IsFlightProhibitedDetour);
            flightHook.Enable();
            log.Information("[HMSync] Flight hook created");
        }
        catch (Exception ex)
        {
            log.Error("[HMSync] Flight hook failed: " + ex.Message);
        }

        if (ResolveUniqueCallee(RMIWalkSig, "RMIWalk") is { } walk)
        {
            rmiWalkHook = hookProvider.HookFromAddress<RMIWalkDelegate>(walk, RMIWalkDetour);
            rmiWalkHook.Enable();
        }
        if (ResolveUniqueCallee(RMIFlySig, "RMIFly") is { } fly)
        {
            rmiFlyHook = hookProvider.HookFromAddress<RMIFlyDelegate>(fly, RMIFlyDetour);
            rmiFlyHook.Enable();
        }

        // Cache the game PID once (used by focus checks; GetCurrentProcess allocates).
        try { gamePid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id; }
        catch (Exception ex) { log.Error("[HMSync] PID cache failed: " + ex.Message); }
    }

    // A call-site sig may match several calls; hook only if every match calls the same function.
    private nint? ResolveUniqueCallee(string sig, string name)
    {
        try
        {
            var sites = sigScanner.ScanAllText(sig);
            var targets = sites.Select(s => s + 5 + Marshal.ReadInt32(s + 1)).Distinct().ToArray();
            if (targets.Length == 1)
            {
                log.Information("[HMSync] " + name + " hook target resolved (" + sites.Length + " call site(s)).");
                return targets[0];
            }
            log.Warning("[HMSync] " + name + " sig resolved to " + targets.Length + " different targets; free flight falls back to raw keys.");
        }
        catch (Exception ex) { log.Warning("[HMSync] " + name + " sig failed: " + ex.Message); }
        return null;
    }

    private void RMIWalkDetour(void* self, float* sumLeft, float* sumForward, float* sumTurnLeft,
        byte* haveBackwardOrStrafe, byte* a6, byte bAdditiveUnk)
    {
        rmiWalkHook!.Original(self, sumLeft, sumForward, sumTurnLeft, haveBackwardOrStrafe, a6, bAdditiveUnk);
        if (!NoclipActive) return;
        try
        {
            if (bAdditiveUnk == 0)
            {
                inForward = *sumForward;
                // Legacy-mode A/D arrive as turn input; in free flight they strafe like standard mode.
                inLeft = *sumLeft != 0f ? *sumLeft : *sumTurnLeft;
                inputFrame = frameCounter;
            }
            *sumForward = 0f;
            *sumLeft = 0f;
            *sumTurnLeft = 0f;
        }
        catch { }
    }

    private void RMIFlyDetour(void* self, FlyInput* result)
    {
        rmiFlyHook!.Original(self, result);
        if (!NoclipActive) return;
        try
        {
            if (inputFrame != frameCounter)
            {
                inForward = result->Forward;
                inLeft = result->Left;
                inputFrame = frameCounter;
            }
            result->Forward = 0f;
            result->Left = 0f;
            result->Up = 0f;
        }
        catch { }
    }

    // ── Flight mode ──
    //
    // Flight is just native flight (IsFlightProhibited hook). It does NOT own any return logic: the
    // only "return" in HMS is ZoneLoadService.Revert (reload origin zone + origin coords), which is the
    // inverse of loading a foreign zone. Plain /hms fly with no HMS zone loaded is ordinary flight in
    // your current zone - stopping it just stops flight where you are, nothing to return from.

    public void ToggleFlight()
    {
        if (FlightActive)
        {
            FlightActive = false;
            log.Information("[HMSync] Flight mode OFF");
        }
        else
        {
            FlightActive = true;
            log.Information("[HMSync] Flight mode ON - jump to fly");
        }
    }

    // S204: idempotent enable/disable for auto-flight-on-mount. Enabling flight-readiness is SAFE on
    // any mount - FlightActive only makes IsFlightProhibited return 0 (flight-allowed); a ground-only
    // mount can't fly regardless, so it's a no-op there, and a flight-capable mount becomes ready to
    // take off on Space. Called from MountSelf so /hms mount on a flying mount auto-arms flight.
    public void EnableFlight()
    {
        if (!FlightActive)
        {
            FlightActive = true;
            log.Information("[HMSync] Flight armed on mount (Space to take off).");
        }
    }

    public void DisableFlight()
    {
        if (FlightActive)
        {
            FlightActive = false;
            log.Information("[HMSync] Flight disarmed (dismounted).");
        }
    }

    private int IsFlightProhibitedDetour()
    {
        try
        {
            if (FlightActive) return 0;
        }
        catch (Exception ex) { log.Debug("[HMSync] Flight detour: " + ex.Message); }
        return flightHook!.Original();
    }

    // ── Free flight (noclip) ──

    public void ToggleNoclip()
    {
        if (NoclipActive) StopNoclip();
        else
        {
            NoclipActive = true;
            flyAnchored = false;
            flyVel = Vector3.Zero;
            staleFrames = 0;
            fallbackLogged = false;
            framework.Update += OnNoclipUpdate;
            log.Information("[HMSync] Free flight ON (input hooks: walk=" + (rmiWalkHook != null) + " fly=" + (rmiFlyHook != null) + ")");
        }
    }

    // Moves the free-flight anchor to where the plugin just put the actor (teleport buttons, saved points), so the
    // next frame flies on from there instead of treating the jump as drift.
    public void Reanchor(Vector3 pos)
    {
        if (NoclipActive) Anchor(pos);
    }

    private void Anchor(Vector3 pos)
    {
        flyPos = pos;
        lastWritten = pos;
        flyVel = Vector3.Zero;
        sagComp = 0f;
        flyAnchored = true;
    }

    /// <summary>
    /// 把穿墙交给浮空地板。穿墙期间游戏一直以为角色在下落，下落速度越积越大（见 sagComp），直接关掉再铺地板，
    /// 角色会带着这股速度嵌进很薄的地板里卡住。这里先停掉移动输入，原地再写几帧位置：地板这时已铺在脚下，
    /// 游戏每帧的下落步正好落在地板上，落地后下落状态被清掉，然后才真正关闭穿墙。
    /// </summary>
    public void HandOffToFloor()
    {
        if (!NoclipActive || landingFrames > 0) return;
        landingFrames = HandOffFrames;
        flyVel = Vector3.Zero;
    }

    private void StopNoclip()
    {
        NoclipActive = false;
        landingFrames = 0;
        framework.Update -= OnNoclipUpdate;
        flyVel = Vector3.Zero;
        flyAnchored = false;
        sagComp = 0f;
        prevDt = 0f;
        ReleaseOverride();
        log.Information("[HMSync] Free flight OFF");
    }

    private bool GameHasFocus()
    {
        if (Dalamud.Bindings.ImGui.ImGui.GetIO().WantTextInput) return false;
        GetWindowThreadProcessId(GetForegroundWindow(), out var pid);
        return pid == gamePid;
    }

    private void OnNoclipUpdate(IFramework fw)
    {
        frameCounter++;
        if (!NoclipActive) return;
        var player = objectTable.LocalPlayer;
        if (player == null || TransitionGuard?.Invoke() == true)
        {
            flyAnchored = false;
            flyVel = Vector3.Zero;
            return;
        }

        try
        {
            var native = (GameObject*)player.Address;
            var chara = (Character*)player.Address;
            float dt = Math.Clamp((float)fw.UpdateDelta.TotalSeconds, 0f, 0.1f);

            var cur = player.Position;
            if (!flyAnchored) Anchor(cur);
            else
            {
                var dev = cur - lastWritten;
                float horiz = MathF.Sqrt(dev.X * dev.X + dev.Z * dev.Z);
                if (horiz > ResyncDistance || dev.Y > ResyncDistance || -dev.Y > ResyncDropDistance) Anchor(cur);
                else
                {
                    // dev.Y < 0: the fall step the game applied after last frame's write; expect about the same now.
                    float drop = -dev.Y;
                    float scale = prevDt > 1e-4f ? Math.Clamp(dt / prevDt, 0.5f, 2f) : 1f;
                    sagComp = drop > 0f ? Math.Min(drop * scale, MaxSagComp) : 0f;
                }
            }
            prevDt = dt;

            if (landingFrames > 0)
            {
                // 交接中：不读输入，停在原地，让游戏的下落步落到脚下的地板上（见 HandOffToFloor）。
                lastWritten = new Vector3(flyPos.X, flyPos.Y + sagComp, flyPos.Z);
                native->SetPosition(lastWritten.X, lastWritten.Y, lastWritten.Z);
                if (--landingFrames == 0) StopNoclip();
                return;
            }

            // ── Input ──
            bool focus = GameHasFocus();
            float fwd = 0f, left = 0f, up = 0f;
            bool hooked = rmiWalkHook != null || rmiFlyHook != null;
            // 游戏在跳跃、下落、上下坐骑等状态下可能不调用 RMIWalk / RMIFly，钩子就拿不到输入，角色悬停“卡住”。
            // 连续几帧没有新输入时改读键盘（只支持 WASD，不含改键和手柄），恢复后自动切回钩子。
            bool hookFresh = hooked && inputFrame >= frameCounter - 2;
            if (hooked && !hookFresh) staleFrames++;
            else staleFrames = 0;
            bool useKeys = !hooked || staleFrames > HookStaleFrames;
            if (hookFresh)
            {
                fwd = inForward; left = inLeft;
            }
            else if (useKeys && focus)
            {
                if (IsKeyDown(VK_W)) fwd += 1f;
                if (IsKeyDown(VK_S)) fwd -= 1f;
                if (IsKeyDown(VK_A)) left += 1f;
                if (IsKeyDown(VK_D)) left -= 1f;
            }
            if (focus)
            {
                if (IsKeyDown(VK_SPACE)) up += 1f;
                if (IsKeyDown(VK_SHIFT)) up -= 1f;
            }
            fwd = Math.Clamp(fwd, -1f, 1f);
            left = Math.Clamp(left, -1f, 1f);
            if (hooked && useKeys && !fallbackLogged && (fwd != 0f || left != 0f))
            {
                fallbackLogged = true;   // 每次开启只记一次，下次再卡住时日志能说明当时的状态
                var c = FFXIVClientStructs.FFXIV.Client.Game.Conditions.Instance();
                var io = Dalamud.Bindings.ImGui.ImGui.GetIO();
                log.Information("[HMSync] Free flight: no game move input for " + staleFrames + " frames, using raw WASD. "
                    + "jumping=" + (c != null && c->Jumping) + " inFlight=" + (c != null && c->InFlight)
                    + " mounted=" + (c != null && c->Mounted) + " occupied=" + (c != null && c->Occupied)
                    + " imguiText=" + io.WantTextInput + " imguiKeys=" + io.WantCaptureKeyboard);
            }

            // ── Camera basis ──
            var look = CameraForward(player.Rotation);
            var flat = Vector3.Normalize(new Vector3(look.X, 0f, look.Z));
            var leftDir = Vector3.Cross(Vector3.UnitY, flat);                 // +X when facing +Z, same as the game's strafe
            var fwdDir = MathF.Abs(look.Y) > PitchDeadZone ? look : flat;

            // ── Velocity ──
            float mult = SpeedMultiplier?.Invoke() ?? 1f;
            mult = Math.Clamp(mult, MinSpeedMultiplier, MaxSpeedMultiplier);
            if (BoostAllowed?.Invoke() != true) mult = Math.Min(mult, 1f);
            float speed = FreeFlyBaseSpeed * mult;

            var wish = fwdDir * fwd + leftDir * left + Vector3.UnitY * up;
            if (wish.LengthSquared() > 1f) wish = Vector3.Normalize(wish);
            var target = wish * speed;
            float rate = target.LengthSquared() > 0.0001f ? AccelRate : DecelRate;
            flyVel = Vector3.Lerp(flyVel, target, 1f - MathF.Exp(-rate * dt));
            if (target == Vector3.Zero && flyVel.LengthSquared() < 0.0004f) flyVel = Vector3.Zero;

            flyPos += flyVel * dt;
            lastWritten = new Vector3(flyPos.X, flyPos.Y + sagComp, flyPos.Z);
            native->SetPosition(lastWritten.X, lastWritten.Y, lastWritten.Z);

            // ── Facing + animation ──
            bool movingFlat = MathF.Abs(fwd) > 0.05f || MathF.Abs(left) > 0.05f;
            if (movingFlat)
            {
                float targetYaw = MathF.Atan2(flat.X, flat.Z);
                float yaw = chara->Rotation;
                float diff = MathF.IEEERemainder(targetYaw - yaw, MathF.Tau);
                native->SetRotation(yaw + diff * (1f - MathF.Exp(-TurnRate * dt)));
            }
            ApplyLocomotion(chara, fwd, left, flyVel.Length(), speed, sagComp > 0.001f);
        }
        catch (Exception ex)
        {
            log.Debug("[HMSync] Free flight update: " + ex.Message);
        }
    }

    // Camera look direction; falls back to the character's facing when no camera is available.
    private static Vector3 CameraForward(float fallbackYaw)
    {
        var mgr = CameraManager.Instance();
        var cam = mgr != null ? mgr->GetActiveCamera() : null;
        if (cam != null)
        {
            var sc = cam->SceneCamera;
            var d = new Vector3(sc.LookAtVector.X - sc.Position.X, sc.LookAtVector.Y - sc.Position.Y,
                                sc.LookAtVector.Z - sc.Position.Z);
            if (d.LengthSquared() > 1e-6f && (d.X * d.X + d.Z * d.Z) > 1e-6f) return Vector3.Normalize(d);
        }
        return new Vector3(MathF.Sin(fallbackYaw), 0f, MathF.Cos(fallbackYaw));
    }

    // Pins a locomotion clip while moving so the body doesn't glide in an idle pose. Stopped in mid-air, the game
    // still thinks the actor is falling and plays the fall pose, so the idle clip is pinned then too; stopped on
    // solid ground the base animation is handed back to the game.
    private void ApplyLocomotion(Character* chara, float fwd, float left, float vel, float speed, bool sagging)
    {
        var cond = FFXIVClientStructs.FFXIV.Client.Game.Conditions.Instance();
        bool mounted = chara->Mount.MountId != 0;
        byte mode = mounted
            ? (cond != null && cond->InFlight ? LocomotionData.ModeFlyMount : LocomotionData.ModeGroundMount)
            : LocomotionData.ModeGround;

        ushort tl = 0;
        if (vel > 0.5f && (MathF.Abs(fwd) > 0.05f || MathF.Abs(left) > 0.05f))
        {
            byte dir = fwd < -0.3f ? LocomotionData.DirBackward
                : fwd > 0.3f ? LocomotionData.DirForward
                : left > 0f ? LocomotionData.DirLeft : LocomotionData.DirRight;
            byte cls = dir == LocomotionData.DirBackward ? LocomotionData.SpeedWalk
                : speed > FreeFlyBaseSpeed * 1.5f ? LocomotionData.SpeedSprint : LocomotionData.SpeedRun;
            tl = LocomotionData.GetTimeline(mode, false, cls, dir);
        }
        else if (sagging || (cond != null && cond->Jumping))
        {
            tl = LocomotionData.GetTimeline(mode, false, LocomotionData.SpeedIdle, LocomotionData.DirForward);
        }
        if (tl == appliedOverride) return;
        chara->Timeline.BaseOverride = tl;
        appliedOverride = tl;
    }

    private void ReleaseOverride()
    {
        if (appliedOverride == 0) return;
        try
        {
            var player = objectTable.LocalPlayer;
            if (player != null) ((Character*)player.Address)->Timeline.BaseOverride = 0;
        }
        catch { }
        appliedOverride = 0;
    }

    private void Report(string msg)
    {
        if (StatusReport != null) StatusReport(msg);
        else log.Information(msg);
    }

    // IsActive: convenience aggregate used by the plugin to report/clear movement state.
    public bool IsActive => FlightActive || NoclipActive;

    // S285: full movement-state sanitize. Called on every return (stop/leave/disconnect) so NO session
    // condition leaks into the next session. Resets EVERY toggleable/settable movement state here -
    // when a new movement condition is added, it MUST be reset here too (single sanitize point). The
    // OnNoclipUpdate handler is detached.
    public void Disable()
    {
        if (FlightActive) FlightActive = false;
        if (NoclipActive) StopNoclip();
    }

    public void Dispose()
    {
        Disable();
        rmiWalkHook?.Dispose();
        rmiFlyHook?.Dispose();
        flightHook?.Dispose();
    }
}

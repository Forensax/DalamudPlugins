using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace WalkParade;

internal sealed unsafe class WalkMovement : IDisposable
{
    private const string SigRmiWalk = "E8 ?? ?? ?? ?? 80 7B 3E 00 48 8D 3D";
    private const string SigRmiWalkEnabled1 = "E8 ?? ?? ?? ?? 84 C0 75 10 38 43 3C";
    private const string SigRmiWalkEnabled2 = "E8 ?? ?? ?? ?? 84 C0 75 03 88 47 3F";
    private const float StandardTurnSpeedRadPerSec = 4.2f;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate bool RmiWalkIsInputEnabledDelegate(void* self);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void RmiWalkDelegate(
        void* self,
        float* sumLeft,
        float* sumForward,
        float* sumTurnLeft,
        byte* haveBackwardOrStrafe,
        byte* a6,
        byte bAdditiveUnk);

    private readonly IObjectTable objectTable;
    private readonly IGameConfig gameConfig;
    private readonly IPluginLog log;
    private readonly Hook<RmiWalkDelegate>? rmiWalkHook;
    private readonly RmiWalkIsInputEnabledDelegate? isInputEnabled1;
    private readonly RmiWalkIsInputEnabledDelegate? isInputEnabled2;

    private bool hasSavedWalkState;
    private bool savedWalkState;
    private long lastDetourTickMs;

    public bool IsReady { get; }
    public string StatusText { get; }
    public bool UserInputDetected { get; private set; }

    public bool DriveActive { get; set; }
    public Vector3? DesiredTarget { get; set; }
    public bool IgnoreUserInput { get; set; }
    public bool SmoothTurnInStandardMode { get; set; } = true;

    public WalkMovement(
        ISigScanner sigScanner,
        IGameInteropProvider gameInterop,
        IObjectTable objectTable,
        IGameConfig gameConfig,
        IPluginLog log)
    {
        this.objectTable = objectTable;
        this.gameConfig = gameConfig;
        this.log = log;

        try
        {
            if (!sigScanner.TryScanText(SigRmiWalk, out var rmiWalkAddr))
            {
                StatusText = "未匹配到移动函数签名";
                log.Warning("WalkParade: RMIWalk signature not found.");
                return;
            }

            if (!sigScanner.TryScanText(SigRmiWalkEnabled1, out var enabled1Addr) ||
                !sigScanner.TryScanText(SigRmiWalkEnabled2, out var enabled2Addr))
            {
                StatusText = "未匹配到输入状态签名";
                log.Warning("WalkParade: RMIWalkIsInputEnabled signature not found.");
                return;
            }

            isInputEnabled1 = Marshal.GetDelegateForFunctionPointer<RmiWalkIsInputEnabledDelegate>(enabled1Addr);
            isInputEnabled2 = Marshal.GetDelegateForFunctionPointer<RmiWalkIsInputEnabledDelegate>(enabled2Addr);
            rmiWalkHook = gameInterop.HookFromAddress<RmiWalkDelegate>(rmiWalkAddr, RmiWalkDetour);

            IsReady = true;
            StatusText = "就绪";
            log.Information($"WalkParade: hooks ready (RMIWalk=0x{rmiWalkAddr:X}).");
        }
        catch (Exception ex)
        {
            StatusText = "初始化挂钩失败";
            log.Error(ex, "WalkParade: failed to initialize movement hooks.");
        }
    }

    public bool IsHookEnabled => rmiWalkHook?.IsEnabled ?? false;

    public void BeginSession(bool forceWalkMode)
    {
        if (!IsReady || rmiWalkHook == null)
            return;

        if (!hasSavedWalkState)
        {
            var control = Control.Instance();
            if (control != null)
            {
                savedWalkState = control->IsWalking;
                hasSavedWalkState = true;
            }
        }

        if (forceWalkMode)
            SetGameWalkMode(true);

        lastDetourTickMs = Environment.TickCount64;
        UserInputDetected = false;
        DriveActive = false;
        if (!rmiWalkHook.IsEnabled)
            rmiWalkHook.Enable();
    }

    public void EndSession(bool restoreWalkMode)
    {
        DriveActive = false;
        DesiredTarget = null;
        UserInputDetected = false;

        if (rmiWalkHook != null && rmiWalkHook.IsEnabled)
            rmiWalkHook.Disable();

        if (hasSavedWalkState)
        {
            if (restoreWalkMode)
                SetGameWalkMode(savedWalkState);
            hasSavedWalkState = false;
        }
    }

    public static bool GetGameWalkMode()
    {
        var control = Control.Instance();
        return control != null && control->IsWalking;
    }

    public static void SetGameWalkMode(bool walking)
    {
        var control = Control.Instance();
        if (control == null)
            return;
        if (control->IsWalking != walking)
            control->IsWalking = walking;
    }

    public void Dispose()
    {
        EndSession(restoreWalkMode: true);
        rmiWalkHook?.Dispose();
    }

    private void RmiWalkDetour(
        void* self,
        float* sumLeft,
        float* sumForward,
        float* sumTurnLeft,
        byte* haveBackwardOrStrafe,
        byte* a6,
        byte bAdditiveUnk)
    {
        rmiWalkHook!.Original(self, sumLeft, sumForward, sumTurnLeft, haveBackwardOrStrafe, a6, bAdditiveUnk);

        if (bAdditiveUnk != 0)
            return;

        var hasUserInput = *sumLeft != 0f || *sumForward != 0f;
        UserInputDetected = hasUserInput;

        if (!DriveActive || DesiredTarget is not { } target)
            return;

        if (!isInputEnabled1!(self) || !isInputEnabled2!(self))
            return;

        if (!IgnoreUserInput && hasUserInput)
            return;

        var player = objectTable.LocalPlayer;
        if (player == null)
            return;

        var playerPos = player.Position;
        var dx = target.X - playerPos.X;
        var dz = target.Z - playerPos.Z;
        if (dx * dx + dz * dz < 0.0025f)
            return;

        var nowMs = Environment.TickCount64;
        var dt = Math.Clamp((nowMs - lastDetourTickMs) / 1000f, 0.001f, 0.1f);
        lastDetourTickMs = nowMs;

        var targetYaw = MathF.Atan2(dx, dz);
        var legacyMode = IsLegacyModeActive();

        if (legacyMode)
        {
            var cam = CameraManager.Instance()->GetActiveCamera();
            if (cam == null)
                return;

            var refDir = cam->DirH + MathF.PI;
            var relDir = CircleMath.NormalizeAngle(targetYaw - refDir);
            *sumLeft = MathF.Sin(relDir);
            *sumForward = MathF.Cos(relDir);
        }
        else if (SmoothTurnInStandardMode)
        {
            // 标准模式下平滑转向目标切线方向并保持前进，确保始终朝前走圈
            var gameObj = (GameObject*)player.Address;
            if (gameObj != null)
            {
                var nextYaw = CircleMath.MoveAngleTowards(
                    player.Rotation,
                    targetYaw,
                    StandardTurnSpeedRadPerSec * dt);
                gameObj->SetRotation(nextYaw);
            }

            *sumLeft = 0f;
            *sumForward = 1f;
        }
        else
        {
            var relDir = CircleMath.NormalizeAngle(targetYaw - player.Rotation);
            *sumLeft = MathF.Sin(relDir);
            *sumForward = MathF.Cos(relDir);
        }
    }

    private bool IsLegacyModeActive()
    {
        var isLegacy = gameConfig.UiControl.TryGetUInt("MoveMode", out var mode) && mode == 1;
        if (!isLegacy)
            return false;

        var cam = CameraManager.Instance()->GetActiveCamera();
        return cam != null && cam->ZoomMode != CameraZoomMode.FirstPerson;
    }
}

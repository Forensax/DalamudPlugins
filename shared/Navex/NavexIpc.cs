#nullable enable
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc.Exceptions;

namespace DalamudPlugins.Shared.Navex;

// These numeric values are part of the Navex IPC contract.
internal enum NavexPlanState
{
    Invalid = 0,
    Planning = 1,
    Ready = 2,
    Moving = 3,
    Paused = 4,
    Arrived = 5,
    Canceled = 6,
    UserCanceled = 7,
    PlanFailed = 8,
    StuckAborted = 9,
}

internal enum NavexMoveMode
{
    Auto = 0,
    Ground = 1,
    Flight = 2,
}

internal readonly record struct NavexStatus(
    bool Available,
    bool IsReady,
    bool GroundReady,
    bool FlightReady,
    bool IsBuilding,
    float GroundProgress,
    float FlightProgress)
{
    public static NavexStatus Unavailable => new(false, false, false, false, false, 0f, 0f);
}

internal readonly record struct NavexPlanInfo(
    NavexPlanState State,
    int PathStatus,
    int CurrentStep,
    int TotalSteps,
    int CurrentAction,
    Vector3? Destination,
    int WaypointCount);

internal sealed class NavexIpc(IDalamudPluginInterface pi)
{
    internal bool IsReady => pi.GetIpcSubscriber<bool>("Navex.Nav.IsReady").InvokeFunc();
    internal bool GroundReady => pi.GetIpcSubscriber<bool>("Navex.Nav.IsGroundReady").InvokeFunc();
    internal bool FlightReady => pi.GetIpcSubscriber<bool>("Navex.Nav.IsFlightReady").InvokeFunc();
    internal ulong CurrentPlanId => pi.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID").InvokeFunc();

    internal NavexStatus GetStatus()
    {
        try
        {
            var isReady = IsReady;
            var groundReady = GroundReady;
            var flightReady = FlightReady;
            var isBuilding = pi.GetIpcSubscriber<bool>("Navex.Nav.IsBuilding").InvokeFunc();
            var groundProgress = pi.GetIpcSubscriber<float>("Navex.Nav.GroundProgress").InvokeFunc();
            var flightProgress = pi.GetIpcSubscriber<float>("Navex.Nav.FlightProgress").InvokeFunc();
            return new NavexStatus(true, isReady, groundReady, flightReady, isBuilding, groundProgress, flightProgress);
        }
        catch (IpcError)
        {
            return NavexStatus.Unavailable;
        }
        catch
        {
            return NavexStatus.Unavailable;
        }
    }

    internal ulong CurrentPlanIdSafe()
    {
        try
        {
            return CurrentPlanId;
        }
        catch
        {
            return 0UL;
        }
    }

    internal Vector3? NearestGround(Vector3 point, Vector3 halfExtents) =>
        pi.GetIpcSubscriber<Vector3, Vector3, Vector3?>("Navex.Query.Ground.NearestPoint").InvokeFunc(point, halfExtents);

    internal Vector3? ResolveFlag() =>
        pi.GetIpcSubscriber<Vector3?>("Navex.Query.ResolveFlag").InvokeFunc();

    internal ulong CreatePlan(Vector3 from, Vector3 to, NavexMoveMode mode, float tolerance) =>
        CreatePlan(from, to, (int)mode, tolerance);

    internal ulong CreatePlan(Vector3 from, Vector3 to, int mode, float tolerance) =>
        pi.GetIpcSubscriber<Vector3, Vector3, int, float, ulong>("Navex.Plan.Create")
            .InvokeFunc(from, to, mode, tolerance);

    internal bool ExecutePlan(ulong planId) =>
        pi.GetIpcSubscriber<ulong, bool>("Navex.Move.Execute").InvokeFunc(planId);

    internal NavexPlanInfo GetPlanInfo(ulong planId)
    {
        var (state, pathStatus, currentStep, totalSteps, currentAction, destination, waypoints) =
            pi.GetIpcSubscriber<ulong, (int, int, int, int, int, Vector3?, List<Vector3>)>("Navex.Plan.GetInfo")
                .InvokeFunc(planId);
        return new NavexPlanInfo(
            (NavexPlanState)state,
            pathStatus,
            currentStep,
            totalSteps,
            currentAction,
            destination,
            waypoints?.Count ?? 0);
    }

    internal void ReleasePlan(ulong planId)
    {
        if (planId == 0UL)
            return;

        try
        {
            pi.GetIpcSubscriber<ulong, object>("Navex.Plan.Release").InvokeAction(planId);
        }
        catch (IpcError)
        {
            // Ignore cleanup errors when Navex is not loaded or already unloaded.
        }
    }
}

using System.Numerics;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc.Exceptions;

namespace NpcNavigator;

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

internal sealed class NavexClient(IDalamudPluginInterface pi)
{
    internal NavexStatus GetStatus()
    {
        try
        {
            var isReady = pi.GetIpcSubscriber<bool>("Navex.Nav.IsReady").InvokeFunc();
            var groundReady = pi.GetIpcSubscriber<bool>("Navex.Nav.IsGroundReady").InvokeFunc();
            var flightReady = pi.GetIpcSubscriber<bool>("Navex.Nav.IsFlightReady").InvokeFunc();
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

    internal ulong CreatePlan(Vector3 from, Vector3 to, int mode, float tolerance)
    {
        return pi.GetIpcSubscriber<Vector3, Vector3, int, float, ulong>("Navex.Plan.Create")
            .InvokeFunc(from, to, mode, tolerance);
    }

    internal bool ExecutePlan(ulong planId)
    {
        return pi.GetIpcSubscriber<ulong, bool>("Navex.Move.Execute").InvokeFunc(planId);
    }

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

    internal ulong CurrentPlanId()
    {
        try
        {
            return pi.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID").InvokeFunc();
        }
        catch
        {
            return 0UL;
        }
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
            // Navex 未加载或已卸载时忽略清理异常
        }
    }
}

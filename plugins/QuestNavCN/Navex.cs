using System.Numerics;
using Dalamud.Plugin;

namespace QuestNavCN;

// These numeric values are part of the Navex IPC contract.
internal enum NavexPlanState
{
    Invalid = 0,
    Planning = 1,
    Ready = 2,
    Paused = 4,
    Arrived = 5,
    Canceled = 6,
    UserCanceled = 7,
}

internal sealed class Navex(IDalamudPluginInterface pi)
{
    private enum Mode { Ground = 1, Flight = 2 }

    internal bool Ready => pi.GetIpcSubscriber<bool>("Navex.Nav.IsReady").InvokeFunc();
    internal bool GroundReady => pi.GetIpcSubscriber<bool>("Navex.Nav.IsGroundReady").InvokeFunc();
    internal bool FlightReady => pi.GetIpcSubscriber<bool>("Navex.Nav.IsFlightReady").InvokeFunc();
    internal ulong CurrentPlanId => pi.GetIpcSubscriber<ulong>("Navex.Move.CurrentPlanID").InvokeFunc();

    internal Vector3? FlagPoint() =>
        pi.GetIpcSubscriber<Vector3?>("Navex.Query.ResolveFlag").InvokeFunc();

    internal ulong CreatePlan(Vector3 from, Vector3 to, bool fly, float tolerance) =>
        pi.GetIpcSubscriber<Vector3, Vector3, int, float, ulong>("Navex.Plan.Create")
            .InvokeFunc(from, to, (int)(fly ? Mode.Flight : Mode.Ground), tolerance);

    internal (NavexPlanState State, Vector3? Destination) GetPlanInfo(ulong planId)
    {
        var (state, _, _, _, _, destination, _) = pi.GetIpcSubscriber<ulong,
            (int, int, int, int, int, Vector3?, List<Vector3>)>("Navex.Plan.GetInfo").InvokeFunc(planId);
        return ((NavexPlanState)state, destination);
    }

    internal bool Execute(ulong planId) =>
        pi.GetIpcSubscriber<ulong, bool>("Navex.Move.Execute").InvokeFunc(planId);

    internal void Release(ulong planId) =>
        pi.GetIpcSubscriber<ulong, object>("Navex.Plan.Release").InvokeAction(planId);
}

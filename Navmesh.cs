using System.Numerics;
using Dalamud.Plugin;

namespace QuestNavCN;

internal sealed class Navmesh(IDalamudPluginInterface pi)
{
    internal bool Ready => pi.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady").InvokeFunc();
    internal bool Busy => pi.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning").InvokeFunc() ||
        pi.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress").InvokeFunc();

    internal Vector3? FlagPoint() =>
        pi.GetIpcSubscriber<Vector3?>("vnavmesh.Query.Mesh.FlagToPoint").InvokeFunc();

    internal Vector3? Project(Vector3 target, bool fly, float extent) =>
        pi.GetIpcSubscriber<Vector3, float, float, Vector3?>(
            fly ? "vnavmesh.Query.Voxel.NearestPoint" : "vnavmesh.Query.Mesh.NearestPointReachable")
            .InvokeFunc(target, extent, extent);

    internal Task<List<Vector3>> Plan(Vector3 from, Vector3 to, bool fly, CancellationToken token) =>
        pi.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>>(
            "vnavmesh.Nav.PathfindCancelable").InvokeFunc(from, to, fly, token);

    internal void Move(List<Vector3> route, bool fly) =>
        pi.GetIpcSubscriber<List<Vector3>, bool, object>("vnavmesh.Path.MoveTo").InvokeAction(route, fly);

    internal bool IsFollowing(Vector3 endpoint)
    {
        var route = pi.GetIpcSubscriber<List<Vector3>>("vnavmesh.Path.ListWaypoints").InvokeFunc();
        return route.Count != 0 && Vector3.DistanceSquared(route[^1], endpoint) < 0.01f;
    }

    internal void Stop() => pi.GetIpcSubscriber<object>("vnavmesh.Path.Stop").InvokeAction();
}
